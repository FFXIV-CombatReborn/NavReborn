using Dalamud.Bindings.ImGui;
using NavReborn.Core;
using NavReborn.Core.Query;
using NavReborn.Core.Volume;
using NavReborn.Management;
using NavReborn.Movement;
using NavReborn.Plugin;
using NavReborn.Scene;
using NavReborn.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;

namespace NavReborn.Debug;

class DebugNavmeshManager : IDisposable
{
	private readonly NavmeshManager _manager;
	private readonly FollowPath _path;
	private readonly AsyncMoveRequest _asyncMove;
	private readonly UITree _tree = new();
	private readonly DebugDrawer _dd;
	private Vector3 _target;

	private DebugDetourNavmesh? _drawNavmesh;
	private DebugVoxelMap? _debugVoxelMap;
	private DebugLinks? _debugLinks;
	private Vector2? _cachedFlagInput;
	private Vector3 _cachedFlagPoint;
	private bool _hasCachedFlag;
	private Vector3 _cachedFloorInput;
	private Vector3 _cachedFloorPoint;
	private bool _hasCachedFloor;
	private readonly Dictionary<string, (Vector3 pos, int tx, int tz, long poly, ulong voxel)> _posCache = [];

	public DebugNavmeshManager(DebugDrawer dd, NavmeshManager manager, FollowPath path, AsyncMoveRequest move)
	{
		_manager = manager;
		_path = path;
		_asyncMove = move;
		_dd = dd;
		_manager.OnNavmeshChanged += OnNavmeshChanged;
		_manager.OnVolumeReady += OnNavmeshChanged;
	}

	public void Dispose()
	{
		_manager.OnNavmeshChanged -= OnNavmeshChanged;
		_manager.OnVolumeReady -= OnNavmeshChanged;
		_drawNavmesh?.Dispose();
		_debugVoxelMap?.Dispose();
	}

	public void Draw()
	{
		var progress = _manager.LoadTaskProgress;
		if (progress >= 0)
		{
			ImGui.ProgressBar(progress, new Vector2(200, 0));
		}
		else
		{
			ImGui.SetNextItemWidth(100);
			if (ImGui.Button("Reload"))
			{
				_manager.Reload(true);
			}

			ImGui.SameLine();
			if (ImGui.Button("Rebuild"))
			{
				_manager.Reload(false);
			}
		}
		ImGui.SameLine();
		ImGui.TextUnformatted(_manager.CurrentKey);
		ImGui.TextUnformatted($"Num pathfinding tasks: {_manager.NumRunningPathfindRequests} in progress, {_manager.NumQueuedPathfindRequests} queued");

		if (_manager.Navmesh == null || _manager.Query == null)
		{
			return;
		}

		var player = Service.ObjectTable.LocalPlayer;
		var playerPos = player?.Position ?? default;
		ImGui.TextUnformatted($"Player pos: {playerPos}");
		if (ImGui.Button("Set target to current pos"))
		{
			_target = player?.Position ?? default;
		}

		ImGui.SameLine();
		if (ImGui.Button("Set target to target pos"))
		{
			_target = player?.TargetObject?.Position ?? default;
		}

		ImGui.SameLine();
		if (ImGui.Button("Set target to flag position"))
		{
			_target = MapUtils.FlagToPoint(_manager.Query) ?? default;
		}

		ImGui.SameLine();
		ImGui.TextUnformatted($"Current target: {_target}");

		if (ImGui.Button("Export bitmap"))
		{
			ExportBitmap(playerPos);
		}

		if (player != null)
		{
			ImGui.SameLine();
			if (ImGui.Button("Record seed point"))
			{
				_ = _manager.RecordSeed(Service.ClientState.TerritoryType, playerPos);
			}

			ImGui.SameLine();
			if (ImGui.Button("Dump all polygons connected to player (to clipboard)"))
			{
				_manager.Envelope(playerPos);
			}
		}

		ImGui.Checkbox("Allow movement", ref _path.MovementAllowed);
		ImGui.Checkbox("Use raycasts", ref _manager.UseRaycasts);
		ImGui.Checkbox("Use string pulling", ref _manager.UseStringPulling);
		if (ImGui.Button("Pathfind to target using navmesh"))
		{
			_asyncMove.MoveTo(_target, false);
		}

		ImGui.SameLine();
		if (ImGui.Button("Pathfind to target using volume"))
		{
			_asyncMove.MoveTo(_target, true);
		}

		var curFlag = MapUtils.GetFlagPosition();
		if (!_hasCachedFlag || curFlag != _cachedFlagInput)
		{
			_cachedFlagInput = curFlag;
			_cachedFlagPoint = curFlag != null ? (_manager.Query.FindPointOnFloor(new(curFlag.Value.X, 1024, curFlag.Value.Y)) ?? default) : default;
			_hasCachedFlag = true;
		}
		if (!_hasCachedFloor || Vector3.DistanceSquared(playerPos, _cachedFloorInput) > 1e-6f)
		{
			_cachedFloorInput = playerPos;
			_cachedFloorPoint = _manager.Query.FindPointOnFloor(playerPos) ?? default;
			_hasCachedFloor = true;
		}
		DrawPosition("Player", playerPos);
		DrawPosition("Target", _target);
		DrawPosition("Flag", _cachedFlagPoint);
		DrawPosition("Floor", _cachedFloorPoint);

		var dbgQuery = _manager.DebugQuery ?? _manager.Query;
		if (Monitor.TryEnter(dbgQuery))
		{
			try
			{
				DrawQuery(_manager.Navmesh, dbgQuery);
			}
			finally
			{
				Monitor.Exit(dbgQuery);
			}
		}

		_debugLinks ??= new(_manager.Navmesh, _dd);
		_debugLinks.Draw();
	}

	private void DrawQuery(Navmesh navmesh, NavmeshQuery dbgQuery)
	{
		_drawNavmesh ??= new(navmesh.Mesh, dbgQuery.MeshQuery, dbgQuery.LastPath, _tree, _dd);
		_drawNavmesh.Draw();
		if (navmesh.Volume != null)
		{
			_debugVoxelMap ??= new(navmesh.Volume, dbgQuery.VolumeQuery, _tree, _dd);
			_debugVoxelMap.Draw();
		}
	}

	private void DrawPosition(string tag, Vector3 position)
	{
		if (!_posCache.TryGetValue(tag, out var cached) || Vector3.DistanceSquared(cached.pos, position) > 1e-6f)
		{
			_manager.Navmesh!.Mesh.CalcTileLoc(position, out var tileX, out var tileZ);
			cached = (position, tileX, tileZ, _manager.Query!.FindNearestMeshPoly(position), _manager.Query.FindNearestVolumeVoxel(position));
			_posCache[tag] = cached;
		}
		_tree.LeafNode($"{tag} position: {position:f3}, tile: {cached.tx}x{cached.tz}, poly: {cached.poly:X}");
		if (_tree.LeafNode($"{tag} voxel: {cached.voxel:X}###{tag}voxel").SelectedOrHovered && cached.voxel != VoxelMap.InvalidVoxel)
		{
			_debugVoxelMap?.VisualizeVoxel(cached.voxel);
		}
	}

	private void ExportBitmap(Vector3 startingPos)
	{
		try
		{
			var path = Path.Combine(Service.PluginInterface.GetPluginConfigDirectory(), "navmesh.bmp");
			_manager.BuildBitmap([startingPos], path, 0.5f);
		}
		catch (Exception ex)
		{
			Service.Log.Error($"Failed to export bitmap: {ex}");
		}
	}

	public void ReleaseVisualizers()
	{
		_drawNavmesh?.Dispose();
		_drawNavmesh = null;
		_debugVoxelMap?.Dispose();
		_debugVoxelMap = null;
		_debugLinks = null;
	}

	private void OnNavmeshChanged(Navmesh? navmesh, NavmeshQuery? query)
	{
		ReleaseVisualizers();
		_posCache.Clear();
		_hasCachedFlag = false;
		_hasCachedFloor = false;
	}
}
