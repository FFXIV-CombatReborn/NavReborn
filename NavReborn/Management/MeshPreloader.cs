using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using NavReborn.Core;
using NavReborn.Customizations;
using NavReborn.Plugin;
using NavReborn.Scene;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NavReborn.Management;

public sealed class MeshPreloader(NavmeshManager manager) : IDisposable
{
	public enum ZoneState
	{
		None,
		Queued,
		Building,
		Skipped,
		Failed,
	}

	private enum Outcome
	{
		Present,
		Built,
		Skipped,
		Failed,
	}

	private sealed class Build(uint territory, CancellationTokenSource cts, Task<Outcome> task)
	{
		public readonly uint Territory = territory;
		public readonly CancellationTokenSource Cts = cts;
		public readonly Task<Outcome> Task = task;
		public bool Requeue;

		public bool Cancelled => Cts.IsCancellationRequested;
		public bool Wanted => !Cancelled || Requeue;
	}

	private readonly List<uint> _queue = [];
	private readonly Dictionary<uint, ZoneState> _results = [];
	private Build? _build;
	private volatile float _progress;
	private bool _batchActive;
	private int _batchBuilt;
	private int _batchSkipped;
	private int _batchFailed;

	public float Progress => _progress;
	public int Revision { get; private set; }

	public static string? UnavailableReason
	{
		get
		{
			if (!Service.ClientState.IsLoggedIn)
			{
				return "Log in to a character to preload meshes.";
			}

			if (!Service.Config.UseOutOfProcessBuilder)
			{
				return "Turn on \"Build in separate process\" in General settings to preload meshes.";
			}

			return OutOfProcessBuilder.Status switch
			{
				OutOfProcessBuilder.AvailabilityState.Available => null,
				OutOfProcessBuilder.AvailabilityState.Unavailable => "The separate builder process is unavailable. General settings shows the reason.",
				_ => "Checking the separate builder process.",
			};
		}
	}

	public ZoneState GetState(uint territory)
	{
		if (_build is { Wanted: true } build && build.Territory == territory)
		{
			return build.Cancelled ? ZoneState.Queued : ZoneState.Building;
		}

		return _queue.Contains(territory) ? ZoneState.Queued : _results.GetValueOrDefault(territory);
	}

	public bool IsActive(uint[] territories)
	{
		foreach (var territory in territories)
		{
			if (GetState(territory) is ZoneState.Queued or ZoneState.Building)
			{
				return true;
			}
		}

		return false;
	}

	public void Queue(uint[] territories)
	{
		if (!_batchActive)
		{
			_batchActive = true;
			_batchBuilt = _batchSkipped = _batchFailed = 0;
		}

		foreach (var territory in territories)
		{
			if (GetState(territory) is not (ZoneState.Queued or ZoneState.Building))
			{
				_results.Remove(territory);
				_queue.Add(territory);
			}
		}
	}

	public void Stop(uint[] territories)
	{
		foreach (var territory in territories)
		{
			_queue.Remove(territory);
			if (_build is { } build && build.Territory == territory)
			{
				build.Requeue = false;
				build.Cts.Cancel();
			}
		}

		if (_queue.Count == 0 && _build is not { Wanted: true })
		{
			_batchActive = false;
		}
	}

	public void Update()
	{
		if (_build == null && !_batchActive)
		{
			return;
		}

		var blocked = manager.LoadTaskProgress >= 0 || UnavailableReason != null;
		if (_build is { } build)
		{
			if (!build.Task.IsCompleted)
			{
				if (blocked && !build.Cancelled)
				{
					build.Requeue = true;
					build.Cts.Cancel();
				}

				return;
			}

			_build = null;
			Finish(build);
		}

		if (_queue.Count > 0)
		{
			if (!blocked)
			{
				var territory = _queue[0];
				_queue.RemoveAt(0);
				Start(territory);
			}
		}
		else if (_batchActive)
		{
			_batchActive = false;
			ReportBatch();
		}
	}

	public void Dispose()
	{
		_queue.Clear();
		_batchActive = false;
		_build?.Cts.Cancel();
		_build = null;
	}

	private unsafe void Start(uint territory)
	{
		_progress = 0;
		var festivals = GameMain.Instance()->ActiveFestivals.ToArray();
		var zoneSharedGroups = LayoutUtils.GetZoneSharedGroupsEnabled(territory);
		var cts = new CancellationTokenSource();
		var cancel = cts.Token;
		_build = new(territory, cts, Task.Run(() => Run(territory, festivals, zoneSharedGroups, cancel)));
	}

	private Outcome Run(uint territory, GameMain.Festival[] festivals, uint[] zoneSharedGroups, CancellationToken cancel)
	{
		var scene = SceneFileReader.Read(territory, festivals, zoneSharedGroups, cancel);
		var customization = NavmeshCustomizationRegistry.ForTerritory(territory);
		var cache = manager.GetCacheFile(NavmeshManager.GetCacheKey(scene));
		if (cache.Exists && IsCurrent(cache, customization.Version))
		{
			return Outcome.Present;
		}

		if (HasUnfinishedCollision(scene))
		{
			return Outcome.Skipped;
		}

		var job = NavmeshBuilder.ExtractBuildJob(scene, customization).Job;
		cancel.ThrowIfCancellationRequested();
		return OutOfProcessBuilder.TryBuild(job, cache.FullName, cache.Directory!, p => _progress = p, cancel) ? Outcome.Built : Outcome.Failed;
	}

	private void Finish(Build build)
	{
		var outcome = build.Task.IsCompletedSuccessfully ? build.Task.Result : Outcome.Failed;
		var error = build.Task.Exception;
		var cancelled = build.Cancelled;
		build.Cts.Dispose();
		if (cancelled && outcome == Outcome.Failed)
		{
			if (build.Requeue && !_queue.Contains(build.Territory))
			{
				_queue.Insert(0, build.Territory);
			}

			return;
		}

		++Revision;
		switch (outcome)
		{
			case Outcome.Built:
			++_batchBuilt;
			break;
			case Outcome.Skipped:
			++_batchSkipped;
			_results[build.Territory] = ZoneState.Skipped;
			break;
			case Outcome.Failed:
			++_batchFailed;
			_results[build.Territory] = ZoneState.Failed;
			Service.Log.Error(error, $"[MeshPreloader] Failed to build territory {build.Territory}.");
			break;
		}
	}

	private void ReportBatch()
	{
		if (_batchBuilt == 0 && _batchSkipped == 0 && _batchFailed == 0)
		{
			M3Snackbar.Show("These meshes are already up to date.");
			return;
		}

		var message = $"Preload finished: {_batchBuilt} built";
		if (_batchSkipped > 0)
		{
			message += $", {_batchSkipped} skipped";
		}

		if (_batchFailed > 0)
		{
			message += $", {_batchFailed} failed";
		}

		M3Snackbar.Show($"{message}.", severity: _batchFailed > 0 ? M3Severity.Error : M3Severity.Neutral);
	}

	private static bool IsCurrent(FileInfo cache, int customizationVersion)
	{
		try
		{
			using var reader = new BinaryReader(cache.OpenRead());
			return Navmesh.ReadHeader(reader, customizationVersion);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	private static bool HasUnfinishedCollision(SceneDefinition scene)
	{
		if (Service.LuminaRow<TerritoryType>(scene.TerritoryID)?.ZoneSharedGroup.Value is not { } groups)
		{
			return false;
		}

		for (var i = 0; i < groups.Count; ++i)
		{
			if (scene.ZoneSGs[i] != LayoutUtils.GetZoneSharedGroupFinalIndex(groups[i]) && HasCollision(scene, groups[i].LGBSharedGroup))
			{
				return true;
			}
		}

		return false;
	}

	private static bool HasCollision(SceneDefinition scene, uint instanceKey)
	{
		foreach (var part in scene.BgParts)
		{
			if (part.key >> 32 == instanceKey)
			{
				return true;
			}
		}

		foreach (var collider in scene.Colliders)
		{
			if (collider.key >> 32 == instanceKey)
			{
				return true;
			}
		}

		return false;
	}
}
