using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour.Extras.Jumplink;
using DotRecast.Recast;
using NavReborn.Core.Mesh;
using NavReborn.Core.Utils;
using NavReborn.Core.Volume;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace NavReborn.Core.Build;

public sealed class CoreNavmeshBuilder
{
	public NavmeshSettings Settings;
	public Vector3 BoundsMin;
	public Vector3 BoundsMax;
	public int NumTilesX;
	public int NumTilesZ;
	public Navmesh Navmesh;

	private readonly List<BuildOffMeshLink> _offMeshLinks;
	private readonly Action<string>? _log;

	private readonly int _walkableClimbVoxels;
	private readonly int _walkableHeightVoxels;
	private readonly int _walkableRadiusVoxels;
	private readonly float _walkableNormalThreshold;
	private readonly int _borderSizeVoxels;
	private readonly float _borderSizeWorld;
	private readonly int _tileSizeXVoxels;
	private readonly int _tileSizeZVoxels;
	private readonly int _voxelizerNumX = 1;
	private readonly int _voxelizerNumY = 1;
	private readonly int _voxelizerNumZ = 1;
	private readonly List<(BuildMesh Mesh, BuildMeshInstance Instance)>?[] _tileInstances;

	public CoreNavmeshBuilder(BuildJob job, Action<string>? log = null)
	{
		Settings = job.Settings;
		_offMeshLinks = job.OffMeshLinks;
		_log = log;

		BoundsMin = new(-1024);
		BoundsMax = new(1024);
		NumTilesX = NumTilesZ = Settings.NumTiles[0];

		var navmeshParams = new NavMeshParams
		{
			Origin = BoundsMin,
			TileWidth = (BoundsMax.X - BoundsMin.X) / NumTilesX,
			TileHeight = (BoundsMax.Z - BoundsMin.Z) / NumTilesZ,
			MaxTiles = NumTilesX * NumTilesZ,
			MaxPolys = 1 << NavMesh.PolyBits
		};

		var navmesh = new NavMesh(navmeshParams, Settings.PolyMaxVerts);
		var volume = job.Flyable ? new VoxelMap(BoundsMin, BoundsMax, Settings.NumTiles) : null;
		if (volume != null)
		{
			var size = volume.Levels[^1].CellSize;
			ValidateCellSize(size.X, Settings.CellSize, nameof(Settings.CellSize));
			ValidateCellSize(size.Y, Settings.CellHeight, nameof(Settings.CellHeight));
		}
		Navmesh = new(job.CustomizationVersion, navmesh, volume);

		_walkableClimbVoxels = (int)MathF.Floor(Settings.AgentMaxClimb / Settings.CellHeight);
		_walkableHeightVoxels = (int)MathF.Ceiling(Settings.AgentHeight / Settings.CellHeight);
		_walkableRadiusVoxels = (int)MathF.Ceiling(Settings.AgentRadius / Settings.CellSize);
		_walkableNormalThreshold = Settings.AgentMaxSlopeDeg.Degrees().Cos();
		_borderSizeVoxels = 3 + _walkableRadiusVoxels;
		_borderSizeWorld = _borderSizeVoxels * Settings.CellSize;
		_tileInstances = new List<(BuildMesh, BuildMeshInstance)>[NumTilesX * NumTilesZ];
		var tileW = navmeshParams.TileWidth;
		var tileH = navmeshParams.TileHeight;
		for (var mi = 0; mi < job.Meshes.Count; ++mi)
		{
			var mesh = job.Meshes[mi];
			if (mesh.Instances.Count > 0)
			{
				for (var pi = 0; pi < mesh.Parts.Count; ++pi)
				{
					mesh.Parts[pi].PrepareSoA();
				}
			}

			for (var ii = 0; ii < mesh.Instances.Count; ++ii)
			{
				var instance = mesh.Instances[ii];
				var bmin = instance.WorldBounds.Min;
				var bmax = instance.WorldBounds.Max;
				var tx0 = (int)MathF.Floor((bmin.X - _borderSizeWorld - BoundsMin.X) / tileW);
				var tx1 = (int)MathF.Floor((bmax.X + _borderSizeWorld - BoundsMin.X) / tileW);
				var tz0 = (int)MathF.Floor((bmin.Z - _borderSizeWorld - BoundsMin.Z) / tileH);
				var tz1 = (int)MathF.Floor((bmax.Z + _borderSizeWorld - BoundsMin.Z) / tileH);
				if (tx1 < 0 || tx0 >= NumTilesX || tz1 < 0 || tz0 >= NumTilesZ)
				{
					continue;
				}
				tx0 = Math.Max(0, tx0);
				tx1 = Math.Min(NumTilesX - 1, tx1);
				tz0 = Math.Max(0, tz0);
				tz1 = Math.Min(NumTilesZ - 1, tz1);
				for (var tz = tz0; tz <= tz1; ++tz)
				{
					for (var tx = tx0; tx <= tx1; ++tx)
					{
						var idx = tz * NumTilesX + tx;
						(_tileInstances[idx] ??= []).Add((mesh, instance));
					}
				}
			}
		}

		_tileSizeXVoxels = (int)MathF.Ceiling(navmeshParams.TileWidth / Settings.CellSize) + 2 * _borderSizeVoxels;
		_tileSizeZVoxels = (int)MathF.Ceiling(navmeshParams.TileHeight / Settings.CellSize) + 2 * _borderSizeVoxels;
		if (volume != null)
		{
			_voxelizerNumY = Settings.NumTiles[0];
			for (var i = 1; i < Settings.NumTiles.Length; ++i)
			{
				var n = Settings.NumTiles[i];
				_voxelizerNumX *= n;
				_voxelizerNumY *= n;
				_voxelizerNumZ *= n;
			}
		}
	}

	private static void ValidateCellSize(float voxelSize, float cellSize, string name)
	{
		var count = (int)(voxelSize / cellSize);
		if (!BitOperations.IsPow2(count) || count * cellSize != voxelSize)
		{
			throw new ArgumentOutOfRangeException(name, cellSize, $"A flight voxel of size {voxelSize} must contain an exact power of two cells.");
		}
	}

	private sealed class TileOutput(NavTileData? mesh, VoxelMap.Column? column, RcBuilderResult? intermediates)
	{
		public readonly RcBuilderResult? Intermediates = intermediates;
		public readonly NavTileData? Mesh = mesh;
		public readonly VoxelMap.Column? Column = column;
	}

	private sealed class WorkerScratch(RcHeightfield heightfield, Voxelizer? voxelizer, CoreNavmeshRasterizer.IntersectionSet? iset)
	{
		public readonly RcHeightfield Heightfield = heightfield;
		public readonly Voxelizer? Voxelizer = voxelizer;
		public readonly CoreNavmeshRasterizer.IntersectionSet? IntersectionSet = iset;
		public readonly RcBuildScratch Recast = new();
	}

	public void BuildTiles(Action? onTileFinished = null, Action<RcBuilderResult>? onIntermediates = null, CancellationToken cancel = default, bool useAllAvailableThreads = false)
	{
		var (workerCount, combinedMask) = Win32Affinity.SelectWorkerConfig(useAllAvailableThreads);
		var numTiles = NumTilesX * NumTilesZ;
		var threadCount = Math.Min(workerCount, numTiles);
		var errors = new Exception?[threadCount];
		_log?.Invoke($"building {numTiles} tiles on {threadCount} threads (affinity=0x{combinedMask:X})");

		var tileOrder = new int[numTiles];
		var tileWeights = new int[numTiles];
		for (var i = 0; i < numTiles; ++i)
		{
			tileOrder[i] = i;
			var items = _tileInstances[i];
			if (items != null)
			{
				var weight = 0;
				for (var j = 0; j < items.Count; ++j)
				{
					var parts = items[j].Mesh.Parts;
					for (var k = 0; k < parts.Count; ++k)
					{
						weight += parts[k].Primitives.Length;
					}
				}
				tileWeights[i] = weight;
			}
		}
		Array.Sort(tileWeights, tileOrder);
		Array.Reverse(tileOrder);

		var pending = new TileOutput?[numTiles];
		using var completed = new BlockingCollection<(int Index, TileOutput Output)>();
		var nextTile = -1;
		var nextCommit = 0;
		using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancel);
		var token = abort.Token;
		var keepIntermediates = onIntermediates != null;

		void worker(int workerIdx)
		{
			try
			{
				if (combinedMask != 0)
				{
					Win32Affinity.ApplyThreadAffinity(combinedMask);
				}

				WorkerScratch? scratch = null;
				if (!keepIntermediates)
				{
					var shf = new RcHeightfield(_tileSizeXVoxels, _tileSizeZVoxels, default, default, Settings.CellSize, Settings.CellHeight, _borderSizeVoxels);
					var vox = Navmesh.Volume != null ? new Voxelizer(_voxelizerNumX, _voxelizerNumY, _voxelizerNumZ) : null;
					var iset = Settings.Filtering.HasFlag(NavmeshSettings.Filter.Interiors) ? new CoreNavmeshRasterizer.IntersectionSet(_tileSizeXVoxels, _tileSizeZVoxels) : null;
					scratch = new(shf, vox, iset);
				}
				buildLoop(scratch);
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested) { }
			catch (Exception ex)
			{
				errors[workerIdx] = ex;
				abort.Cancel();
			}
		}

		void buildLoop(WorkerScratch? scratch)
		{
			int orderIdx;
			while ((orderIdx = Interlocked.Increment(ref nextTile)) < numTiles)
			{
				token.ThrowIfCancellationRequested();
				var index = tileOrder[orderIdx];
				var x = index % NumTilesX;
				var z = index / NumTilesX;
				var (mesh, vox, rc) = BuildTileCore(x, z, token, keepIntermediates, scratch);
				var column = vox != null && Navmesh.Volume != null ? Navmesh.Volume.BuildColumn(vox, x, z) : null;

				completed.Add((index, new(mesh, column, rc)), token);
			}
		}

		void assemble()
		{
			for (var i = 0; i < numTiles; ++i)
			{
				var (index, output) = completed.Take(token);
				if (output.Intermediates is { } rc)
				{
					onIntermediates?.Invoke(rc);
				}
				onTileFinished?.Invoke();
				pending[index] = output;
				while (nextCommit < numTiles && pending[nextCommit] is { } ready)
				{
					token.ThrowIfCancellationRequested();
					pending[nextCommit] = null;
					if (ready.Mesh != null)
					{
						Navmesh.Mesh.AddTile(ready.Mesh, 0, 0);
					}
					if (ready.Column != null)
					{
						Navmesh.Volume!.MergeColumn(ready.Column, nextCommit % NumTilesX, nextCommit / NumTilesX);
					}
					++nextCommit;
				}
			}
		}

		var workers = new Thread[threadCount];
		var started = 0;
		try
		{
			for (var i = 0; i < workers.Length; ++i)
			{
				var idx = i;
				workers[i] = new Thread(() => worker(idx))
				{
					Name = $"NavReborn.Build.{idx}",
					IsBackground = true,
					Priority = ThreadPriority.BelowNormal,
				};
				workers[i].Start();
				started = i + 1;
			}
			assemble();
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested) { }
		finally
		{
			abort.Cancel();
			for (var i = 0; i < started; ++i)
			{
				workers[i].Join();
			}
		}
		cancel.ThrowIfCancellationRequested();
		List<Exception>? failures = null;
		foreach (var error in errors)
		{
			if (error != null)
			{
				(failures ??= []).Add(error);
			}
		}
		if (failures is { Count: 1 })
		{
			ExceptionDispatchInfo.Throw(failures[0]);
		}
		if (failures != null)
		{
			throw new AggregateException(failures);
		}
	}

	public (NavTileData?, Voxelizer?, RcBuilderResult?) BuildTile(int x, int z, CancellationToken cancel = default, bool keepIntermediates = true)
	{
		return BuildTileCore(x, z, cancel, keepIntermediates, null);
	}

	private (NavTileData?, Voxelizer?, RcBuilderResult?) BuildTileCore(int x, int z, CancellationToken cancel, bool keepIntermediates, WorkerScratch? scratch)
	{
		var tileItems = _tileInstances[z * NumTilesX + x];
		if (tileItems == null && !keepIntermediates)
		{
			return (null, null, null);
		}
		var telemetry = new RcContext();
		var generatesLinks = Settings.GenerateEdgeClimbLinks || Settings.GenerateEdgeJumpLinks;

		var widthWorld = Navmesh.Mesh.GetParams().TileWidth;
		var heightWorld = Navmesh.Mesh.GetParams().TileHeight;
		var tileBoundsMin = new Vector3(BoundsMin.X + x * widthWorld, BoundsMin.Y, BoundsMin.Z + z * heightWorld);
		var tileBoundsMax = new Vector3(tileBoundsMin.X + widthWorld, BoundsMax.Y, tileBoundsMin.Z + heightWorld);
		tileBoundsMin.X -= _borderSizeWorld;
		tileBoundsMin.Z -= _borderSizeWorld;
		tileBoundsMax.X += _borderSizeWorld;
		tileBoundsMax.Z += _borderSizeWorld;

		RcHeightfield shf;
		Voxelizer? vox;
		CoreNavmeshRasterizer.IntersectionSet? iset;
		if (scratch != null)
		{
			shf = scratch.Heightfield;
			shf.Reset(tileBoundsMin.SystemToRecast(), tileBoundsMax.SystemToRecast());
			vox = scratch.Voxelizer;
			vox?.Clear();
			iset = scratch.IntersectionSet;
			iset?.Clear();
		}
		else
		{
			shf = new RcHeightfield(_tileSizeXVoxels, _tileSizeZVoxels, tileBoundsMin.SystemToRecast(), tileBoundsMax.SystemToRecast(), Settings.CellSize, Settings.CellHeight, _borderSizeVoxels);
			vox = Navmesh.Volume != null ? new Voxelizer(_voxelizerNumX, _voxelizerNumY, _voxelizerNumZ) : null;
			iset = null;
		}
		var rasterizer = new CoreNavmeshRasterizer(shf, _walkableNormalThreshold, _walkableHeightVoxels, Settings.Filtering.HasFlag(NavmeshSettings.Filter.Interiors), vox, iset);
		rasterizer.RasterizeList(tileItems, BuildMeshType.FileMesh | BuildMeshType.CylinderMesh | BuildMeshType.AnalyticShape, true, true);
		rasterizer.RasterizeList(tileItems, BuildMeshType.Terrain | BuildMeshType.AnalyticPlane, false, true);
		cancel.ThrowIfCancellationRequested();

		var chf = RcCompacts.BuildCompactHeightfield(telemetry, _walkableHeightVoxels, _walkableClimbVoxels, shf, Settings.Filtering, scratch?.Recast ?? new(), keepIntermediates || generatesLinks);
		if (scratch == null)
		{
			shf.raw = null!;
		}
		if (chf.spanCount == 0 && !keepIntermediates)
		{
			return (null, vox, null);
		}

		RcAreas.ErodeWalkableArea(telemetry, _walkableRadiusVoxels, chf);

		var regionMinArea = (int)(Settings.RegionMinSize * Settings.RegionMinSize);
		var regionMergeArea = (int)(Settings.RegionMergeSize * Settings.RegionMergeSize);
		if (Settings.Partitioning == RcPartition.WATERSHED)
		{
			RcRegions.BuildDistanceField(telemetry, chf);
			RcRegions.BuildRegions(telemetry, chf, regionMinArea, regionMergeArea);
		}
		else if (Settings.Partitioning == RcPartition.MONOTONE)
		{
			RcRegions.BuildRegionsMonotone(telemetry, chf, regionMinArea, regionMergeArea);
		}
		else
		{
			RcRegions.BuildLayerRegions(telemetry, chf, regionMinArea);
		}

		cancel.ThrowIfCancellationRequested();

		var polyMaxEdgeLenVoxels = (int)(Settings.PolyMaxEdgeLen / Settings.CellSize);
		var cset = RcContours.BuildContours(telemetry, chf, Settings.PolyMaxSimplificationError, polyMaxEdgeLenVoxels, RcBuildContoursFlags.RC_CONTOUR_TESS_WALL_EDGES);

		var pmesh = RcMeshs.BuildPolyMesh(telemetry, cset, Settings.PolyMaxVerts);
		if (pmesh.npolys == 0)
		{
			chf.DetachScratch();
			return (null, vox, keepIntermediates ? new RcBuilderResult(x, z, shf, chf, cset, pmesh, null, telemetry) : null);
		}
		for (var i = 0; i < pmesh.npolys; ++i)
		{
			pmesh.flags[i] = 1;
		}

		var detailSampleDist = Settings.DetailSampleDist < 0.9f ? 0 : Settings.CellSize * Settings.DetailSampleDist;
		var detailSampleMaxError = Settings.CellHeight * Settings.DetailMaxSampleError;
		var dmesh = RcMeshDetails.BuildPolyMeshDetail(telemetry, pmesh, chf, detailSampleDist, detailSampleMaxError);

		var navmeshConfig = new NavTileCreateParams()
		{
			Verts = pmesh.verts,
			VertCount = pmesh.nverts,
			Polys = pmesh.polys,
			PolyFlags = pmesh.flags,
			PolyAreas = pmesh.areas,
			PolyCount = pmesh.npolys,
			Nvp = pmesh.nvp,

			DetailMeshes = dmesh?.meshes,
			DetailVerts = dmesh?.verts,
			DetailVertsCount = dmesh?.nverts ?? 0,
			DetailTris = dmesh?.tris,
			DetailTriCount = dmesh?.ntris ?? 0,

			TileX = x,
			TileZ = z,
			TileLayer = 0,
			BMin = pmesh.bmin.RecastToSystem(),
			BMax = pmesh.bmax.RecastToSystem(),

			WalkableHeight = Settings.AgentHeight,
			WalkableRadius = Settings.AgentRadius,
			WalkableClimb = Settings.AgentMaxClimb,
			Cs = Settings.CellSize,
			Ch = Settings.CellHeight,

			BuildBvTree = true,
		};

		for (var i = 0; i < _offMeshLinks.Count; ++i)
		{
			var l = _offMeshLinks[i];
			navmeshConfig.AddOffMeshConnection(l.Start, l.End, l.Radius, l.Bidirectional, l.UserId);
		}

		var builderResult = keepIntermediates || generatesLinks
			? new RcBuilderResult(x, z, shf, chf, cset, pmesh, dmesh, telemetry)
			: null;
		var bl = generatesLinks ? new JumpLinkBuilder([builderResult!]) : null;

		void addConnections(List<JumpLink> links)
		{
			foreach (var link in links)
			{
				RcVec3f prev = default;
				for (var i = 0; i < link.startSamples.Length; i++)
				{
					var p = link.startSamples[i].p;
					var q = link.endSamples[i].p;
					if (i == 0 || RcVec.Dist2D(prev, p) > Settings.AgentRadius)
					{
						navmeshConfig.AddOffMeshConnection(p.RecastToSystem(), q.RecastToSystem(), Settings.AgentRadius, false);
						prev = p;
					}
				}
			}
		}

		if (Settings.GenerateEdgeClimbLinks)
		{
			var cfg = new JumpLinkBuilderConfig(
				Settings.CellSize,
				Settings.CellHeight,
				Settings.AgentRadius,
				Settings.AgentHeight,
				Settings.AgentMaxClimb,
				Settings.GroundTolerance,
				-Settings.AgentRadius * 0.2f,
				Settings.CellSize + 2 * Settings.AgentRadius + Settings.ClimbDownDistance,
				-Settings.ClimbDownMaxHeight,
				-Settings.ClimbDownMinHeight,
				0
			);
			addConnections(bl!.Build(cfg, JumpLinkType.EDGE_CLIMB_DOWN));
		}

		if (Settings.GenerateEdgeJumpLinks)
		{
			var cfg = new JumpLinkBuilderConfig(
				Settings.CellSize,
				Settings.CellHeight,
				Settings.AgentRadius,
				Settings.AgentHeight,
				Settings.AgentMaxClimb,
				Settings.GroundTolerance,
				-Settings.AgentRadius * 0.2f,
				Settings.EdgeJumpEndDistance,
				-Settings.EdgeJumpMaxDrop,
				-Settings.EdgeJumpMinDrop,
				Settings.EdgeJumpHeight
			);
			addConnections(bl!.Build(cfg, JumpLinkType.EDGE_JUMP));
		}

		chf.DetachScratch();
		var navmeshData = NavTileBuilder.CreateTileData(navmeshConfig);
		return (navmeshData, vox, keepIntermediates ? builderResult : null);
	}
}
