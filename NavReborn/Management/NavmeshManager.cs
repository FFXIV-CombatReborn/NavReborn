using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using NavReborn.Core;
using NavReborn.Core.Build;
using NavReborn.Core.Mesh;
using NavReborn.Core.Query;
using NavReborn.Core.Utils;
using NavReborn.Customizations;
using NavReborn.Plugin;
using NavReborn.Scene;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace NavReborn.Management;

// manager that loads navmesh matching current zone and performs async pathfinding queries
public sealed class NavmeshManager : IDisposable
{
	public bool UseRaycasts = true;
	public bool UseStringPulling = true;

	public string CurrentKey { get; private set; } = ""; // unique string representing currently loaded navmesh
	public bool HasActiveZone => CurrentKey.Length > 0 || GetCurrentKeyThrottled().Length > 0;
	public Navmesh? Navmesh { get; private set; }
	public NavmeshQuery? Query { get; private set; }
	internal Guid GroundId => _queryContext?.Id ?? Guid.Empty;
	public bool IsReady => _queryContext != null;
	public bool IsVolumeLoading => _queryContext?.VolumePending == true;
	public bool HasVolume => _queryContext?.Navmesh.Volume != null;
	internal NavmeshQuery? DebugQuery { get; private set; }
	public event Action<Navmesh?, NavmeshQuery?>? OnNavmeshChanged;
	internal event Action<Navmesh, NavmeshQuery>? OnVolumeReady;

	private volatile float _loadTaskProgress = -1;
	public float LoadTaskProgress => _loadTaskProgress; // negative if load task is not running, otherwise in [0, 1] range

	private sealed class QueryContext(Navmesh navmesh, NavmeshQuery.SharedLinkData linkData, CancellationTokenSource cts, bool volumePending = false, Guid? id = null)
	{
		public readonly Guid Id = id ?? Guid.NewGuid();
		public readonly bool VolumePending = volumePending;
		public readonly Navmesh Navmesh = navmesh;
		public readonly NavmeshQuery.SharedLinkData LinkData = linkData;
		public readonly CancellationTokenSource Cts = cts;
		public readonly NavmeshQuery DebugQuery = CreateQuery(navmesh, linkData);
		private int _debugQueryInUse;

		private readonly Stack<NavmeshQuery> _pool = new();

		public NavmeshQuery Rent()
		{
			if (Interlocked.CompareExchange(ref _debugQueryInUse, 1, 0) == 0)
			{
				return DebugQuery;
			}
			lock (_pool)
			{
				if (_pool.TryPop(out var query))
				{
					return query;
				}
			}
			return CreateQuery(Navmesh, LinkData);
		}

		public void Return(NavmeshQuery query)
		{
			if (ReferenceEquals(query, DebugQuery))
			{
				Volatile.Write(ref _debugQueryInUse, 0);
				return;
			}
			query.TrimScratchBuffers();
			lock (_pool)
			{
				if (_pool.Count < MaxQueries - 1)
				{
					_pool.Push(query);
				}
			}
		}
	}

	private static NavmeshQuery CreateQuery(Navmesh navmesh, NavmeshQuery.SharedLinkData? linkData = null) =>
		new(navmesh, linkData, msg => Service.Log.Debug(msg), msg => Service.Log.Error(msg), () => Service.Log.MinimumLogLevel <= Serilog.Events.LogEventLevel.Debug);

	private CancellationTokenSource? _currentCTS; // this is signalled when mesh is unloaded, all pathfinding tasks that use it are then cancelled
	private volatile QueryContext? _queryContext;
	private volatile Task _groundTask = Task.CompletedTask;
	private volatile Task _loadTask = Task.CompletedTask;
	private int _loadRetries;
	private long _retryAt;
	private Task _lastLoadQueryTask; // serializes mesh loads/clears on main thread; note that each task completes on main thread!

	private long _meshGeneration;
	internal long MeshGeneration => Interlocked.Read(ref _meshGeneration);
	internal CancellationToken MeshLifetime => _currentCTS?.Token ?? new CancellationToken(true);
	private readonly Lock _queryCancelLock = new();
	private CancellationTokenSource? _queryBatch;
	private static readonly int MaxQueries = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
	private readonly SemaphoreSlim _querySlots = new(MaxQueries);
	private int _numRunningPathfinds;
	private int _numActivePathfinds;
	public int NumRunningPathfindRequests => Volatile.Read(ref _numRunningPathfinds);
	public bool PathfindInProgress => Volatile.Read(ref _numActivePathfinds) > 0;
	public int NumQueuedPathfindRequests => Math.Max(0, Volatile.Read(ref _numActivePathfinds) - NumRunningPathfindRequests);

	private const string CacheKeySeparator = "__";
	private readonly DirectoryInfo _cacheDir;

	// building the full layout key is relatively expensive (lumina lookups, native calls, several strings), so it is only rebuilt when the cheap fingerprint changes, or periodically to catch zone shared group changes
	private readonly record struct LayoutFingerprint(nint Layout, int InitState, uint FestivalStatus, nint Filter, uint TerritoryTypeId, int Festivals);
	private const long LayoutKeyRefreshMs = 1000;
	private LayoutFingerprint _lastFingerprint;
	private string _lastLayoutKey = "";
	private long _nextLayoutKeyRefresh;

	public unsafe NavmeshManager(DirectoryInfo cacheDir)
	{
		_cacheDir = cacheDir;
		cacheDir.Create(); // ensure directory exists

		// prepare a task with correct task scheduler that other tasks can be chained off
		_lastLoadQueryTask = Service.Framework.Run(() => Log("Tasks kicked off"));
	}

	public void Dispose()
	{
		Log("Disposing");
		CancelAllQueries();
		_queryContext = null;
		var cts = _currentCTS;
		_currentCTS = null;
		if (cts != null)
		{
			cts.Cancel();
			cts.Dispose();
		}
		OnNavmeshChanged?.Invoke(null, null);
		DebugQuery = null;
		Query = null;
		Navmesh = null;
	}

	public void Update()
	{
		var curKey = GetCurrentKeyThrottled();
		if (curKey != CurrentKey)
		{
			// navmesh needs to be reloaded
			if (!Service.Config.AutoLoadNavmesh)
			{
				if (CurrentKey.Length == 0)
				{
					return; // nothing is loaded, and auto-load is forbidden
				}

				CurrentKey = "";
				ClearState();
				return;
			}
			Log($"Starting transition from '{CurrentKey}' to '{curKey}'");
			CurrentKey = curKey;
			Reload(true);
			// mesh load is now in progress
		}
		else if (Service.Config.AutoLoadNavmesh && _currentCTS != null && _loadTask.IsCompleted
			&& (!IsReady || IsVolumeLoading) && _loadRetries < 3)
		{
			if (_retryAt == 0)
			{
				var delay = 5000 << _loadRetries;
				_retryAt = Environment.TickCount64 + delay;
				Service.Log.Warning($"Mesh load incomplete. Retrying in {delay / 1000}s.");
			}
			else if (Environment.TickCount64 >= _retryAt)
			{
				StartLoad(true, _loadRetries + 1);
			}
		}
	}

	public bool Reload(bool allowLoadFromCache) => StartLoad(allowLoadFromCache, 0);

	private bool StartLoad(bool allowLoadFromCache, int retries)
	{
		_loadRetries = retries;
		_retryAt = 0;
		ClearState();
		if (_currentCTS != null)
		{
			return true;
		}
		if (CurrentKey.Length == 0 && Service.ClientState.IsLoggedIn)
		{
			CurrentKey = GetCurrentKey();
		}
		if (CurrentKey.Length > 0 && Service.ClientState.IsLoggedIn)
		{
			var groundReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var cts = _currentCTS = new();
			ExecuteWhenIdle(async cancel =>
			{
				_loadTaskProgress = 0;

				using var resetLoadProgress = new OnDispose(() => _loadTaskProgress = -1);

				var waitStart = Environment.TickCount64;

				while (InCutscene)
				{
					if (Environment.TickCount64 - waitStart >= 5000)
					{
						waitStart = Environment.TickCount64;
						Log("waiting for cutscene");
					}
					await Service.Framework.DelayTicks(1, cancel);
				}

				var metadata = await CaptureScene(true, cancel);
				var cacheKey = GetCacheKey(metadata);
				var territoryId = metadata.TerritoryID;
				var cache = GetCacheFile(cacheKey);
				var customization = NavmeshCustomizationRegistry.ForTerritory(territoryId);
				var seeds = FloodFill.GetAsync();
				var generation = MeshGeneration;

				void Validate()
				{
					cancel.ThrowIfCancellationRequested();
					if (generation != MeshGeneration || !ReferenceEquals(_currentCTS, cts))
					{
						throw new OperationCanceledException(cancel);
					}
				}

				async Task<NavmeshQuery.SharedLinkData> Prepare(Navmesh mesh)
				{
					var ff = await seeds.WaitAsync(cancel);
					return await Task.Run(() =>
					{
						customization.CustomizeMesh(mesh, [.. metadata.FestivalLayers]);
						var links = NavmeshQuery.BuildLinkData(mesh.Mesh);
						if (ff.TryLookup(territoryId, out var points))
						{
							Prune(mesh, CreateQuery(mesh, links), points);
						}
						return links;
					}, cancel);
				}

				void Publish(Navmesh mesh, NavmeshQuery.SharedLinkData links, bool pending)
				{
					Validate();
					var sameGround = ReferenceEquals(Navmesh?.Mesh, mesh.Mesh);
					var ctx = new QueryContext(mesh, links, cts, pending, sameGround ? _queryContext?.Id : null);
					Navmesh = mesh;
					Query = CreateQuery(mesh, links);
					DebugQuery = ctx.DebugQuery;
					_queryContext = ctx;
					_loadTaskProgress = -1;
					groundReady.TrySetResult();
					if (sameGround)
					{
						OnVolumeReady?.Invoke(mesh, Query);
					}
					else
					{
						OnNavmeshChanged?.Invoke(mesh, Query);
					}
				}

				async Task<bool> LoadCache()
				{
					try
					{
						using var reader = new BinaryReader(cache.OpenRead());
						using var data = await Task.Run(() => new Navmesh.CacheReader(reader, customization.Version), cancel);
						var links = await Prepare(data.Ground);
						Publish(data.Ground, links, data.HasVolume);
						if (data.HasVolume)
						{
							var full = await Task.Run(() => data.ReadRemaining(cancel), cancel);
							Publish(full, links, false);
						}
						return true;
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						Validate();
						Log($"Failed to read '{cacheKey}': {ex}");
						return false;
					}
				}

				if (allowLoadFromCache && cache.Exists && await LoadCache())
				{
					return;
				}

				Validate();
				var scene = await CaptureScene(false, cancel);
				if (scene.TerritoryID != territoryId || GetCacheKey(scene) != cacheKey)
				{
					throw new OperationCanceledException(cancel);
				}

				var job = await Task.Run(() => NavmeshBuilder.ExtractBuildJob(scene, customization).Job, cancel);
				scene = null!;
				Validate();
				if (Service.Config.UseOutOfProcessBuilder && OutOfProcessBuilder.Status != OutOfProcessBuilder.AvailabilityState.Unavailable
					&& await Task.Run(() => OutOfProcessBuilder.TryBuild(job, cache.FullName, _cacheDir, p => _loadTaskProgress = p, cancel), cancel)
					&& await LoadCache())
				{
					return;
				}

				Validate();
				var built = await Task.Run(() => BuildFreshNavmesh(job, cache, cancel), cancel);
				Publish(built, await Prepare(built), false);
			}, cts.Token);
			_loadTask = _lastLoadQueryTask;
			_groundTask = Task.WhenAny(groundReady.Task, _loadTask);
			return true;
		}
		return false;
	}

	internal void ReplaceMesh(Navmesh mesh)
	{
		Interlocked.Increment(ref _meshGeneration);
		CancelAllQueries();
		var linkData = NavmeshQuery.BuildLinkData(mesh.Mesh);
		Navmesh = mesh;
		Query = new(Navmesh, linkData);
		if (_currentCTS is { } cts)
		{
			var ctx = new QueryContext(Navmesh, linkData, cts);
			DebugQuery = ctx.DebugQuery;
			_queryContext = ctx;
		}
		else
		{
			DebugQuery = null;
			_queryContext = null;
		}
		Log($"Mesh replaced");
		OnNavmeshChanged?.Invoke(Navmesh, Query);
	}

	private static bool InCutscene => Service.Condition[ConditionFlag.WatchingCutscene] || Service.Condition[ConditionFlag.OccupiedInCutSceneEvent];

	public void CancelAllQueries()
	{
		CancellationTokenSource? batch;
		lock (_queryCancelLock)
		{
			batch = _queryBatch;
			_queryBatch = null;
		}
		batch?.Cancel();
		batch?.Dispose();
	}

	public Task<List<Waypoint>> QueryPath(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0)
	{
		var cts = _currentCTS ?? throw new InvalidOperationException($"Can't initiate query - navmesh is not loaded");

		// task can be cancelled either by internal request (i.e. when navmesh is reloaded) or external
		CancellationTokenSource combined;
		try
		{
			lock (_queryCancelLock)
			{
				_queryBatch ??= new();
				combined = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, externalCancel, _queryBatch.Token);
			}
		}
		catch (ObjectDisposedException)
		{
			throw new OperationCanceledException();
		}

		var smooth = Service.Config.SmoothPath;
		var cornerRadius = Service.Config.SmoothCornerRadius;
		var useRaycasts = UseRaycasts;
		var useStringPulling = UseStringPulling;
		var activeCtx = _queryContext;
		var loadTask = flying ? _loadTask : _groundTask;
		Interlocked.Increment(ref _numActivePathfinds);
		return Task.Run(async () =>
		{
			using var autoDisposeCombined = combined;
			using var autoDecrementCounter = new OnDispose(() => Interlocked.Decrement(ref _numActivePathfinds));
			if (activeCtx == null || !ReferenceEquals(activeCtx.Cts, cts) || flying && activeCtx.VolumePending)
			{
				await loadTask.WaitAsync(combined.Token).ConfigureAwait(false);
				activeCtx = _queryContext;
			}

			combined.Token.ThrowIfCancellationRequested();
			if (activeCtx == null || !ReferenceEquals(activeCtx.Cts, cts) || flying && activeCtx.VolumePending)
			{
				throw new Exception($"Can't pathfind, navmesh did not build successfully");
			}

			await _querySlots.WaitAsync(combined.Token).ConfigureAwait(false);
			using var releaseSlot = new OnDispose(() => _querySlots.Release());
			var query = activeCtx.Rent();
			Monitor.Enter(query);
			Interlocked.Increment(ref _numRunningPathfinds);
			try
			{
				combined.Token.ThrowIfCancellationRequested();
				LogInfo($"Kicking off pathfind from {from} to {to}");
				List<Waypoint> path;
				if (flying)
				{
					path = query.PathfindVolume(from, to, useRaycasts, combined.Token, avoidCenter, avoidRadius, smooth, cornerRadius, range, Service.Config.RandomnessMultiplier);
				}
				else
				{
					if (avoidRadius > 0 && avoidCenter is { } center)
					{
						if (NavmeshQuery.SegmentEntersAvoid(from, to, center, avoidRadius))
						{
							path = query.PathfindMesh(from, to, useRaycasts, useStringPulling, range, combined.Token, new NavmeshQuery.AvoidRadiusFilter(center, avoidRadius), smooth, cornerRadius);
						}
						else
						{
							path = query.PathfindMesh(from, to, useRaycasts, useStringPulling, range, combined.Token, null, smooth, cornerRadius);
							if (!NavmeshQuery.PathClearsAvoid(from, path, center, avoidRadius))
							{
								path = query.PathfindMesh(from, to, useRaycasts, useStringPulling, range, combined.Token, new NavmeshQuery.AvoidRadiusFilter(center, avoidRadius), smooth, cornerRadius);
							}
						}
					}
					else
					{
						path = query.PathfindMesh(from, to, useRaycasts, useStringPulling, range, combined.Token, null, smooth, cornerRadius);
					}
				}
				combined.Token.ThrowIfCancellationRequested();
				Log($"Pathfinding done: {path.Count} waypoints");
				return path;
			}
			finally
			{
				Interlocked.Decrement(ref _numRunningPathfinds);
				Monitor.Exit(query);
				activeCtx.Return(query);
			}
		});
	}

	internal async Task<byte[]> GetLocalBitmap(Vector3 start, Vector2 center, float pixelSize, int size, CancellationToken cancel)
	{
		var ctx = _queryContext;
		if (ctx == null)
		{
			return [];
		}
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.Cts.Token, cancel);
		var token = linked.Token;
		return await Task.Run(async () =>
		{
			await _querySlots.WaitAsync(token).ConfigureAwait(false);
			try
			{
				var query = ctx.Rent();
				try
				{
					lock (query)
					{
						var bitmap = query.BuildLocalBitmap(start, center, pixelSize, size, token);
						return ctx.Id == GroundId && bitmap != null ? bitmap.Pixels : Array.Empty<byte>();
					}
				}
				finally
				{
					ctx.Return(query);
				}
			}
			finally
			{
				_querySlots.Release();
			}
		}, token).ConfigureAwait(false);
	}

	internal T? WithQuery<T>(Func<NavmeshQuery, T> action)
	{
		var ctx = _queryContext;
		if (ctx == null)
		{
			return default;
		}

		var query = ctx.Rent();
		try
		{
			lock (query)
			{
				return action(query);
			}
		}
		finally
		{
			ctx.Return(query);
		}
	}

	public async Task<List<Vector3>> QueryPathBasic(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0)
	{
		var result = await QueryPath(from, to, flying, range, externalCancel, avoidCenter, avoidRadius).ConfigureAwait(false);
		var positions = new List<Vector3>(result.Count);
		for (var i = 0; i < result.Count; ++i)
		{
			positions.Add(result[i].Position);
		}

		return positions;
	}

	// note: pixelSize should be power-of-2
	public (Vector3 min, Vector3 max) BuildBitmap(List<Vector3> starting, string filename, float pixelSize, AABB? mapBounds = null)
	{
		if (starting == null || starting.Count == 0)
		{
			throw new ArgumentException("At least one starting position is required.", nameof(starting));
		}

		var ctx = _queryContext ?? throw new InvalidOperationException("Can't build bitmap - navmesh is not loaded");
		var query = ctx.Rent();
		try
		{
			lock (query)
			{
				var navmesh = ctx.Navmesh;
				var startPolys = new long[starting.Count];
				for (var i = 0; i < starting.Count; ++i)
				{
					startPolys[i] = query.FindNearestMeshPoly(starting[i]);
				}

				var reachablePolys = query.FindReachableMeshPolys(startPolys);

				List<long> polysInbounds = [];

				Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
				foreach (var p in reachablePolys)
				{
					navmesh.Mesh.GetTileAndPolyByRefUnsafe(p, out var tile, out var polyIdx);
					var data = tile.Data!;
					ref readonly var poly = ref data.Polys[polyIdx];
					if (poly.VertCount < 3)
					{
						continue;
					}

					Vector3 polyMin = new(float.PositiveInfinity), polyMax = new(float.NegativeInfinity);
					for (var i = 0; i < poly.VertCount; ++i)
					{
						var v = NavmeshBitmap.GetVertex(tile, data.PolyVerts[poly.DataOffset + i]);
						polyMin = Vector3.Min(polyMin, v);
						polyMax = Vector3.Max(polyMax, v);
					}

					if (mapBounds is { } bounds)
					{
						polyMin = Vector3.Max(polyMin, bounds.Min);
						polyMax = Vector3.Min(polyMax, bounds.Max);
						if (polyMin.X >= polyMax.X || polyMin.Y > polyMax.Y || polyMin.Z >= polyMax.Z)
						{
							continue;
						}
					}
					min = Vector3.Min(min, polyMin);
					max = Vector3.Max(max, polyMax);
					polysInbounds.Add(p);
				}

				if (polysInbounds.Count == 0)
				{
					throw new InvalidOperationException("No reachable polygons within the bitmap bounds.");
				}

				var bitmap = new NavmeshBitmap(min, max, pixelSize);
				foreach (var p in polysInbounds)
				{
					if (mapBounds is { } bounds)
					{
						bitmap.RasterizeBounded(navmesh.Mesh, p, bounds.Min, bounds.Max);
					}
					else
					{
						bitmap.RasterizePolygon(navmesh.Mesh, p);
					}
				}
				bitmap.Save(filename);
				Service.Log.Debug($"Generated nav bitmap '{filename}' @ {string.Join(", ", starting)}: {bitmap.MinBounds}-{bitmap.MaxBounds}");
				return (bitmap.MinBounds, bitmap.MaxBounds);
			}
		}
		finally
		{
			ctx.Return(query);
		}
	}

	public void Envelope(Vector3 starting)
	{
		if (Query == null || Navmesh == null)
		{
			return;
		}

		var startPoly = Query.FindNearestMeshPoly(starting);
		var reachablePolys = Query.FindReachableMeshPolys([startPoly]);

		using var mw = new MemoryStream();
		using (var b = new StreamWriter(mw))
		{
			foreach (var p in reachablePolys)
			{
				Navmesh.Mesh.GetTileAndPolyByRefUnsafe(p, out var tile, out var polyIdx);
				var data = tile.Data!;
				ref readonly var poly = ref data.Polys[polyIdx];
				for (var i = 0; i < poly.VertCount; i++)
				{
					var v = NavmeshBitmap.GetVertex(tile, data.PolyVerts[poly.DataOffset + i]);
					b.Write($"{v.X:f3},{v.Z:f3};");
				}
				b.Write("\n");
			}

			b.Flush();
		}
		ImGui.SetClipboardText(mw.GetBuffer());
	}

	// if non-empty string is returned, active layout is ready
	private unsafe string GetCurrentKeyThrottled()
	{
		if (!Service.ClientState.IsLoggedIn)
		{
			_lastFingerprint = default;
			_nextLayoutKeyRefresh = 0;
			return _lastLayoutKey = "";
		}

		var layout = LayoutWorld.Instance()->ActiveLayout;
		var fingerprint = layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5 ? default : new LayoutFingerprint((nint)layout, layout->InitState, layout->FestivalStatus, (nint)LayoutUtils.FindFilter(layout), layout->TerritoryTypeId, FestivalsHash(layout->ActiveFestivals));
		var now = Environment.TickCount64;
		if (fingerprint == _lastFingerprint && now < _nextLayoutKeyRefresh)
		{
			return _lastLayoutKey;
		}

		_lastFingerprint = fingerprint;
		_nextLayoutKeyRefresh = now + LayoutKeyRefreshMs;
		return _lastLayoutKey = GetCurrentKey();
	}

	private static int FestivalsHash(ReadOnlySpan<FFXIVClientStructs.FFXIV.Client.Game.GameMain.Festival> festivals)
	{
		var hash = new HashCode();
		foreach (var f in festivals)
		{
			hash.Add(f.Id);
			hash.Add(f.Phase);
		}
		return hash.ToHashCode();
	}

	private unsafe string GetCurrentKey()
	{
		if (!Service.ClientState.IsLoggedIn)
		{
			return "";
		}

		var layout = LayoutWorld.Instance()->ActiveLayout;
		if (layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
		{
			return ""; // layout not ready
		}

		var filter = LayoutUtils.FindFilter(layout);
		var filterKey = filter != null ? filter->Key : 0;

		var terrRow = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId);

		// CE always has a festival layer (i hope). the non-festival layout is briefly loaded when entering the zone, which triggers a useless mesh build (which is also expensive because the zone is large)
		if (terrRow?.TerritoryIntendedUse.RowId == 60)
		{
			var fest = layout->ActiveFestivals[0];
			if (fest.Id == 0 && fest.Phase == 0)
			{
				return "";
			}
		}

		var sgs = LayoutUtils.GetZoneSharedGroupsEnabled(filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId);

		return $"{terrRow?.Bg}//{filterKey:X}//{LayoutUtils.FestivalsString(layout->ActiveFestivals)}//{string.Join('.', sgs)}";
	}

	internal static string GetCacheKey(SceneDefinition scene)
	{
		// note: festivals are active globally, but majority of zones don't have festival-specific layers, so we only want real ones in the cache key
		var filterKey = scene.FilterKey;
		var terrRow = Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(scene.TerritoryID);

		return $"{GetCacheZone(terrRow, filterKey)}{CacheKeySeparator}{Extensions.JoinHex(scene.CollisionFestivalLayers, ".")}{CacheKeySeparator}{Extensions.JoinHex(scene.ZoneSGs, ".")}";
	}

	internal static string GetCacheZone(Lumina.Excel.Sheets.TerritoryType? territory, uint filterKey) => $"{territory?.Bg.ToString().Replace('/', '_')}{CacheKeySeparator}{filterKey:X}";

	internal FileInfo GetCacheFile(string cacheKey) => new(Path.Combine(_cacheDir.FullName, cacheKey + ".navmesh"));

	internal void FindCachedZones(Dictionary<string, long> zoneSizes)
	{
		zoneSizes.Clear();
		if (!Directory.Exists(_cacheDir.FullName))
		{
			return;
		}

		try
		{
			foreach (var file in _cacheDir.EnumerateFiles("*.navmesh"))
			{
				var filter = file.Name.IndexOf(CacheKeySeparator, StringComparison.Ordinal);
				var end = filter > 0 ? file.Name.IndexOf(CacheKeySeparator, filter + CacheKeySeparator.Length, StringComparison.Ordinal) : -1;
				if (end > 0)
				{
					var zone = file.Name[..end];
					zoneSizes[zone] = zoneSizes.GetValueOrDefault(zone) + file.Length;
				}
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Service.Log.Warning(ex, "Unable to read the navmesh cache folder.");
		}
	}

	private void ClearState()
	{
		if (_currentCTS == null)
		{
			return; // already cleared
		}

		Interlocked.Increment(ref _meshGeneration);
		_queryContext = null;
		var cts = _currentCTS;
		_currentCTS = null;
		cts.Cancel();
		ExecuteWhenIdle(cts.Dispose, default);
		DebugQuery = null;
		Query = null;
		Navmesh = null;
		if (Service.Framework.IsInFrameworkUpdateThread)
		{
			OnNavmeshChanged?.Invoke(null, null);
		}
		else
		{
			_ = Service.Framework.Run(() => OnNavmeshChanged?.Invoke(null, null));
		}
	}

	private Task<SceneDefinition> CaptureScene(bool metadataOnly, CancellationToken cancel)
	{
		return Service.Framework.Run(() =>
		{
			cancel.ThrowIfCancellationRequested();
			if (!Service.ClientState.IsLoggedIn || GetCurrentKey() != CurrentKey)
			{
				throw new OperationCanceledException(cancel);
			}
			var scene = new SceneDefinition();
			scene.FillFromActiveLayout(metadataOnly);
			return scene;
		}, cancel);
	}

	private Navmesh BuildFreshNavmesh(BuildJob job, FileInfo cache, CancellationToken cancel)
	{
		_loadTaskProgress = 0;
		var builder = new CoreNavmeshBuilder(job, msg => Service.Log.Debug(msg));
		var deltaProgress = 0.99f / (builder.NumTilesX * builder.NumTilesZ);
		builder.BuildTiles(() => _loadTaskProgress += deltaProgress, cancel: cancel);
		var builtMesh = builder.Navmesh;
		_ = builtMesh.Volume?.Regions;

		Service.Log.Debug($"Writing cache: {cache.FullName}");
		var tempPath = cache.FullName + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			using (var writer = new BinaryWriter(File.Open(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
			{
				builtMesh.Serialize(writer);
			}

			cancel.ThrowIfCancellationRequested();
			File.Move(tempPath, cache.FullName, true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Service.Log.Warning(ex, "Unable to cache the built navmesh.");
		}
		finally
		{
			try
			{ File.Delete(tempPath); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Service.Log.Warning(ex, "Unable to remove temporary navmesh cache."); }
		}
		return builtMesh;
	}

	private void ExecuteWhenIdle(Action task, CancellationToken token)
	{
		var prev = _lastLoadQueryTask;
		_lastLoadQueryTask = Service.Framework.Run(async () =>
		{
			await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			_ = prev.Exception;
			task();
		}, token);
	}

	private void ExecuteWhenIdle(Func<CancellationToken, Task> task, CancellationToken token)
	{
		var prev = _lastLoadQueryTask;
		_lastLoadQueryTask = Service.Framework.Run(async () =>
		{
			await prev.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			_ = prev.Exception;
			token.ThrowIfCancellationRequested();
			var t = task(token);
			await t.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
			LogTaskError(t);
		}, CancellationToken.None);
	}

	private static void Log(string message)
	{
		Service.Log.Debug($"[NavmeshManager] [{Environment.CurrentManagedThreadId}] {message}");
	}

	private static void LogInfo(string message)
	{
		Service.Log.Info($"[NavmeshManager] [{Environment.CurrentManagedThreadId}] {message}");
	}

	private static void LogTaskError(Task task)
	{
		if (task.IsFaulted)
		{
			Service.Log.Error($"[NavmeshManager] Task failed with error: {task.Exception}");
		}
	}

	internal async Task RecordSeed(uint territory, Vector3 point)
	{
		var ctx = _queryContext;
		if (ctx == null)
		{
			return;
		}
		try
		{
			var mesh = ctx.Navmesh.Mesh;
			var seed = WithQuery(q => q.FindNearestMeshPoly(point));
			if (seed == 0)
			{
				Service.Log.Warning("Cannot record a seed outside the navigation mesh.");
				return;
			}
			var seeds = await FloodFill.GetAsync();
			await seeds.AddPoint(territory, point);
			if (ReferenceEquals(_queryContext?.Navmesh.Mesh, mesh))
			{
				await Task.Run(() =>
				{
					var query = CreateQuery(ctx.Navmesh, ctx.LinkData);
					foreach (var poly in query.FindReachableMeshPolys(seed))
					{
						mesh.GetTileAndPolyByRefUnsafe(poly, out var tile, out var index);
						tile.Data!.Polys[index].Flags &= unchecked((ushort)~Navmesh.FLAG_UNREACHABLE);
					}
				});
			}
		}
		catch (Exception ex)
		{
			Service.Log.Error(ex, "Failed to record navigation seed.");
		}
	}

	private static void Prune(Navmesh navmesh, NavmeshQuery query, List<Vector3> points)
	{
		var startPolys = new long[points.Count];
		for (var i = 0; i < points.Count; ++i)
		{
			startPolys[i] = query.FindNearestMeshPoly(points[i]);
		}

		Log($"seeding from start polys: {Extensions.JoinHex(startPolys)}");
		var reachablePolys = query.FindReachableMeshPolys(startPolys);

		var pruneCount = 0;
		for (var i = 0; i < navmesh.Mesh.GetMaxTiles(); i++)
		{
			var t = navmesh.Mesh.GetTile(i);
			if (t.Data == null)
			{
				continue;
			}

			var prBase = NavMesh.GetPolyRefBase(t);
			for (var j = 0; j < t.Data.Header.PolyCount; j++)
			{
				var pref = prBase | (long)j;
				var fl = t.Data.Polys[j].Flags;
				if (reachablePolys.Contains(pref))
				{
					t.Data.Polys[j].Flags = (ushort)(fl & ~Navmesh.FLAG_UNREACHABLE);
				}
				else
				{
					pruneCount++;
					t.Data.Polys[j].Flags = (ushort)(fl | Navmesh.FLAG_UNREACHABLE);
				}
			}
		}

		Log($"pruned {pruneCount} unreachable polygons");
	}
}
