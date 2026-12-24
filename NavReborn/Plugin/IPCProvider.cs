using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using NavReborn.Core;
using NavReborn.Core.Query;
using NavReborn.Management;
using NavReborn.Movement;
using NavReborn.UI;
using NavReborn.Utils;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace NavReborn.Plugin;

internal sealed class IPCProvider : IDisposable
{
	private const string Prefix = "NavReborn.";

	private readonly List<Action> _disposeActions = [];

	public IPCProvider(NavmeshManager navmeshManager, FollowPath followPath, AsyncMoveRequest move, MainWindow mainWindow)
	{
		try
		{
			// Version
			RegisterFunc("ApiVersion", () => (1, 2));

			// Mesh
			RegisterFunc("Mesh.GroundId", () => navmeshManager.GroundId);
			RegisterFunc("Mesh.IsReady", () => navmeshManager.IsReady);
			RegisterFunc("Mesh.IsVolumeLoading", () => navmeshManager.IsVolumeLoading);
			RegisterFunc("Mesh.HasVolume", () => navmeshManager.HasVolume);
			RegisterFunc("Mesh.BuildProgress", () => navmeshManager.LoadTaskProgress);
			RegisterFunc("Mesh.CurrentKey", () => navmeshManager.CurrentKey);
			RegisterFunc("Mesh.Reload", () => navmeshManager.Reload(true));
			RegisterFunc("Mesh.Rebuild", () => navmeshManager.Reload(false));
			RegisterFunc("Mesh.ExportBitmap", (Vector3 startingPos, string filename, float pixelSize) => navmeshManager.BuildBitmap([startingPos], filename, pixelSize));
			RegisterFunc("Mesh.ExportBitmapBounded", (Vector3 startingPos, string filename, float pixelSize, Vector3 minBounds, Vector3 maxBounds) => navmeshManager.BuildBitmap([startingPos], filename, pixelSize, new AABB { Min = minBounds, Max = maxBounds }));
			RegisterFunc("Mesh.ExportBitmapMulti", (List<Vector3> starting, string filename, float pixelSize) => navmeshManager.BuildBitmap(starting, filename, pixelSize));
			RegisterFunc("Mesh.ExportBitmapMultiBounded", (List<Vector3> starting, string filename, float pixelSize, Vector3 minBounds, Vector3 maxBounds) => navmeshManager.BuildBitmap(starting, filename, pixelSize, new AABB { Min = minBounds, Max = maxBounds }));

			var onReadyChanged = Service.PluginInterface.GetIpcProvider<bool, object>(Prefix + "Mesh.OnReadyChanged");
			void HandleNavmeshChanged(Navmesh? mesh, NavmeshQuery? _) => SafeSend(() => onReadyChanged.SendMessage(mesh != null), "Mesh.OnReadyChanged");
			navmeshManager.OnNavmeshChanged += HandleNavmeshChanged;
			_disposeActions.Add(() => navmeshManager.OnNavmeshChanged -= HandleNavmeshChanged);

			// Pathfind
			RegisterFunc("Pathfind.Compute", (Vector3 from, Vector3 to, bool fly) => navmeshManager.QueryPathBasic(from, to, fly));
			RegisterFunc("Pathfind.ComputeTyped", (Vector3 from, Vector3 to, bool fly) => TypedPath(navmeshManager.QueryPath(from, to, fly)));
			RegisterFunc("Pathfind.ComputeTypedEx", (Vector3 from, Vector3 to, bool fly, float range, Vector3? avoidCenter, float avoidRadius, CancellationToken cancel) => TypedPath(navmeshManager.QueryPath(from, to, fly, range, cancel, avoidCenter, avoidRadius)));
			RegisterFunc("Pathfind.ComputeInRange", (Vector3 from, Vector3 to, bool fly, float range) => navmeshManager.QueryPathBasic(from, to, fly, range));
			RegisterFunc("Pathfind.ComputeAvoiding", (Vector3 from, Vector3 to, bool fly, Vector3 avoidCenter, float avoidRadius) => navmeshManager.QueryPathBasic(from, to, fly, avoidCenter: avoidCenter, avoidRadius: avoidRadius));
			RegisterFunc("Pathfind.ComputeCancelable", (Vector3 from, Vector3 to, bool fly, CancellationToken cancel) => navmeshManager.QueryPathBasic(from, to, fly, externalCancel: cancel));
			RegisterFunc("Pathfind.ComputeEx", (Vector3 from, Vector3 to, bool fly, float range, Vector3? avoidCenter, float avoidRadius, CancellationToken cancel) => navmeshManager.QueryPathBasic(from, to, fly, range, cancel, avoidCenter, avoidRadius));
			RegisterAction("Pathfind.CancelAll", navmeshManager.CancelAllQueries);
			RegisterFunc("Pathfind.IsInProgress", () => navmeshManager.PathfindInProgress);
			RegisterFunc("Pathfind.RunningCount", () => navmeshManager.NumRunningPathfindRequests);
			RegisterFunc("Pathfind.QueuedCount", () => navmeshManager.NumQueuedPathfindRequests);

			// Spatial Queries
			RegisterFunc("Query.Mesh.GetLocalBitmap", (Vector3 start, Vector2 center, float pixelSize, int size, CancellationToken cancel) => navmeshManager.GetLocalBitmap(start, center, pixelSize, size, cancel));
			RegisterFunc("Query.Mesh.FindNearestPoint", (Vector3 point, float halfExtentXZ, float halfExtentY, bool allowUnreachable) => navmeshManager.WithQuery(q => q.FindNearestPointOnMesh(point, halfExtentXZ, halfExtentY, allowUnreachable)));
			RegisterFunc("Query.Mesh.FindPointOnFloor", (Vector3 point, float halfExtentXZ, bool allowUnreachable) => navmeshManager.WithQuery(q => q.FindPointOnFloor(point, halfExtentXZ, allowUnreachable)));
			RegisterFunc("Query.Mesh.IsPointOnMesh", (Vector3 point, float halfExtentY, bool allowUnreachable) => navmeshManager.WithQuery(q => q.IsPointOnMesh(point, halfExtentY, allowUnreachable)));
			RegisterFunc("Query.Mesh.HasLineOfSight", (Vector3 from, Vector3 to, bool allowUnreachable) => navmeshManager.WithQuery(q => q.HasLineOfSightOnMesh(from, to, allowUnreachable)));
			RegisterFunc("Query.Mesh.FindMapFlagPoint", () => navmeshManager.WithQuery(MapUtils.FlagToPoint));

			RegisterFunc("Query.Volume.FindNearestPoint", (Vector3 point, float halfExtentXZ, float halfExtentY) => navmeshManager.WithQuery(q => q.FindNearestPointInVolume(point, halfExtentXZ, halfExtentY)));
			RegisterFunc("Query.Volume.IsPointEmpty", (Vector3 point) => navmeshManager.WithQuery(q => q.IsPointInEmptyVolume(point)));
			RegisterFunc("Query.Volume.HasLineOfSight", (Vector3 from, Vector3 to) => navmeshManager.WithQuery(q => q.HasLineOfSightInVolume(from, to)));

			// Movement
			RegisterFunc("Move.To", (Vector3 destination, bool fly) => move.MoveTo(destination, fly));
			RegisterFunc("Move.ToInRange", (Vector3 destination, bool fly, float range) => move.MoveTo(destination, fly, range));
			RegisterFunc("Move.ToAvoiding", (Vector3 destination, bool fly, float range, Vector3 avoidCenter, float avoidRadius) => move.MoveTo(destination, fly, range, avoidCenter, avoidRadius));
			RegisterFunc("Move.ToMapFlag", (bool fly) =>
			{
				var pt = navmeshManager.WithQuery(MapUtils.FlagToPoint);
				return pt.HasValue && move.MoveTo(pt.Value, fly);
			});
			RegisterAction("Move.FollowWaypoints", (List<Vector3> waypoints, bool fly) => FollowWaypoints(move, followPath, waypoints, fly));
			RegisterAction("Move.FollowWaypointsInRange", (List<Vector3> waypoints, bool fly, float destinationTolerance) => FollowWaypoints(move, followPath, waypoints, fly, destinationTolerance));
			RegisterAction("Move.FollowTypedWaypoints", (List<(Vector3 Position, byte Type)> waypoints, bool fly) => FollowTypedWaypoints(move, followPath, waypoints, fly, 0));
			RegisterAction("Move.FollowTypedWaypointsInRange", (List<(Vector3 Position, byte Type)> waypoints, bool fly, float destinationTolerance) => FollowTypedWaypoints(move, followPath, waypoints, fly, destinationTolerance));
			RegisterAction("Move.Stop", move.Stop);

			RegisterFunc("Move.IsActive", () => move.IsActive);
			RegisterFunc("Move.IsPathfinding", () => move.TaskInProgress);
			RegisterFunc("Move.IsFollowing", () => followPath.IsRunning);
			RegisterFunc("Move.IsFlying", () => move.IsFlying);
			RegisterFunc("Move.Destination", () => move.Destination);
			RegisterFunc("Move.RemainingDistance", followPath.RemainingDistance);
			RegisterFunc("Move.WaypointCount", () => followPath.WaypointCount);
			RegisterFunc("Move.GetWaypoints", followPath.CopyWaypoints);
			RegisterFunc("Move.GetTypedWaypoints", followPath.CopyTypedWaypoints);

			RegisterFunc("Move.GetMovementAllowed", () => followPath.MovementAllowed);
			RegisterAction("Move.SetMovementAllowed", (bool v) => followPath.MovementAllowed = v);
			RegisterFunc("Move.GetWaypointTolerance", () => followPath.Tolerance);
			RegisterAction("Move.SetWaypointTolerance", (float v) =>
			{
				if (float.IsFinite(v) && v >= 0f)
				{
					followPath.Tolerance = v;
				}
			});
			RegisterFunc("Move.GetDestinationTolerance", () => followPath.DestinationTolerance);
			RegisterAction("Move.SetDestinationTolerance", (float v) =>
			{
				if (float.IsFinite(v) && v >= 0f)
				{
					followPath.DestinationTolerance = v;
				}
			});

			var onStuck = Service.PluginInterface.GetIpcProvider<Vector3, bool, float, object>(Prefix + "Move.OnStuck");
			void HandleStuck(MovementRequest request) => SafeSend(() => onStuck.SendMessage(request.Destination, request.Fly, request.Range), "Move.OnStuck");
			followPath.OnStuck += HandleStuck;
			_disposeActions.Add(() => followPath.OnStuck -= HandleStuck);

			var onFailed = Service.PluginInterface.GetIpcProvider<Vector3, string, object>(Prefix + "Move.OnFailed");
			void HandleFailed(Vector3 dest, string reason) => SafeSend(() => onFailed.SendMessage(dest, reason), "Move.OnFailed");
			move.OnFailed += HandleFailed;
			followPath.OnFailed += HandleFailed;
			_disposeActions.Add(() =>
			{
				move.OnFailed -= HandleFailed;
				followPath.OnFailed -= HandleFailed;
			});

			var onCompleted = Service.PluginInterface.GetIpcProvider<Vector3, object>(Prefix + "Move.OnCompleted");
			void HandleCompleted(Vector3 dest) => SafeSend(() => onCompleted.SendMessage(dest), "Move.OnCompleted");
			followPath.OnCompleted += HandleCompleted;
			_disposeActions.Add(() => followPath.OnCompleted -= HandleCompleted);

			var onStopped = Service.PluginInterface.GetIpcProvider<object>(Prefix + "Move.OnStopped");
			void HandleStopped() => SafeSend(() => onStopped.SendMessage(), "Move.OnStopped");
			followPath.OnStopped += HandleStopped;
			move.OnCancelled += HandleStopped;
			_disposeActions.Add(() =>
			{
				followPath.OnStopped -= HandleStopped;
				move.OnCancelled -= HandleStopped;
			});

			// Config
			RegisterFunc("Config.GetAutoLoad", () => Service.Config.AutoLoadNavmesh);
			RegisterAction("Config.SetAutoLoad", (bool v) => SetConfig(nameof(Config.AutoLoadNavmesh), v));
			RegisterFunc("Config.GetAlignCamera", () => Service.Config.AlignCameraToMovement);
			RegisterAction("Config.SetAlignCamera", (bool v) => SetConfig(nameof(Config.AlignCameraToMovement), v));
			RegisterFunc("Config.GetAlignCameraHeight", () => Service.Config.AlignCameraHeight);
			RegisterAction("Config.SetAlignCameraHeight", (float v) => SetConfig(nameof(Config.AlignCameraHeight), v));
			RegisterFunc("Config.GetCancelOnUserInput", () => Service.Config.CancelMoveOnUserInput);
			RegisterAction("Config.SetCancelOnUserInput", (bool v) => SetConfig(nameof(Config.CancelMoveOnUserInput), v));
			RegisterFunc("Config.GetStopOnStuck", () => Service.Config.StopOnStuck);
			RegisterAction("Config.SetStopOnStuck", (bool v) => SetConfig(nameof(Config.StopOnStuck), v));
			RegisterFunc("Config.GetStuckTolerance", () => Service.Config.StuckTolerance);
			RegisterAction("Config.SetStuckTolerance", (float v) => SetConfig(nameof(Config.StuckTolerance), v));
			RegisterFunc("Config.GetStuckTimeoutMs", () => Service.Config.StuckTimeoutMs);
			RegisterAction("Config.SetStuckTimeoutMs", (int v) => SetConfig(nameof(Config.StuckTimeoutMs), v));
			RegisterFunc("Config.GetRetryOnStuck", () => Service.Config.RetryOnStuck);
			RegisterAction("Config.SetRetryOnStuck", (bool v) => SetConfig(nameof(Config.RetryOnStuck), v));
			RegisterFunc("Config.GetSmoothPath", () => Service.Config.SmoothPath);
			RegisterAction("Config.SetSmoothPath", (bool v) => SetConfig(nameof(Config.SmoothPath), v));
			RegisterFunc("Config.GetSmoothCornerRadius", () => Service.Config.SmoothCornerRadius);
			RegisterAction("Config.SetSmoothCornerRadius", (float v) => SetConfig(nameof(Config.SmoothCornerRadius), v));
			RegisterFunc("Config.GetRandomnessMultiplier", () => Service.Config.RandomnessMultiplier);
			RegisterAction("Config.SetRandomnessMultiplier", (float v) => SetConfig(nameof(Config.RandomnessMultiplier), v));
			RegisterFunc("Config.GetShowDTR", () => Service.Config.EnableDTR);
			RegisterAction("Config.SetShowDTR", (bool v) => SetConfig(nameof(Config.EnableDTR), v));
			RegisterFunc("Config.GetShowWaypoints", () => Service.Config.ShowWaypoints);
			RegisterAction("Config.SetShowWaypoints", (bool v) => SetConfig(nameof(Config.ShowWaypoints), v));

			// Window
			RegisterFunc("Window.IsOpen", () => mainWindow.IsOpen);
			RegisterAction("Window.SetOpen", (bool v) => mainWindow.IsOpen = v);
			RegisterAction("Window.Toggle", mainWindow.Toggle);
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	public void Dispose()
	{
		foreach (var a in _disposeActions)
		{
			try
			{
				a();
			}
			catch (Exception ex)
			{
				Service.Log.Error($"Failed to unregister IPC endpoint: {ex}");
			}
		}
		_disposeActions.Clear();
	}

	private static async Task<List<(Vector3 Position, byte Type)>> TypedPath(Task<List<Waypoint>> task)
		=> (await task.ConfigureAwait(false)).ConvertAll(static wp => (wp.Position, (byte)wp.Type));

	private static void FollowTypedWaypoints(AsyncMoveRequest move, FollowPath followPath, List<(Vector3 Position, byte Type)>? waypoints, bool fly, float destinationTolerance)
	{
		if (waypoints != null)
		{
			StartFollowing(move, followPath, waypoints.ConvertAll(static wp => new Waypoint(wp.Position, (Navmesh.AreaId)wp.Type)), fly, destinationTolerance);
		}
	}

	private static void FollowWaypoints(AsyncMoveRequest move, FollowPath followPath, List<Vector3>? waypoints, bool fly, float destinationTolerance = 0f)
	{
		if (waypoints == null)
		{
			return;
		}

		StartFollowing(move, followPath, waypoints.ConvertAll(static p => new Waypoint(p)), fly, destinationTolerance);
	}

	private static void StartFollowing(AsyncMoveRequest move, FollowPath followPath, List<Waypoint> converted, bool fly, float destinationTolerance)
	{
		move.Stop();
		var range = float.IsFinite(destinationTolerance) && destinationTolerance > 0f ? destinationTolerance : 0f;
		if (converted.Count > 0)
		{
			followPath.Move(converted, new(converted[^1].Position, fly, range));
		}
	}

	private static void SetConfig<T>(string key, T value)
	{
		if (value is not float number || float.IsFinite(number))
		{
			Config.Set(key, value);
		}
	}

	private static void SafeSend(Action send, string name)
	{
		try
		{
			send();
		}
		catch (Exception ex)
		{
			Service.Log.Error($"Failed to send IPC event '{Prefix}{name}': {ex}");
		}
	}

	private void RegisterFunc<TRet>(string name, Func<TRet> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<TRet>(Prefix + name);
		p.RegisterFunc(func);
		_disposeActions.Add(p.UnregisterFunc);
	}

	private void RegisterFunc<TRet, T1>(string name, Func<T1, TRet> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, TRet>(Prefix + name);
		p.RegisterFunc(func);
		_disposeActions.Add(p.UnregisterFunc);
	}

	private void RegisterFunc<TRet, T1, T2>(string name, Func<T1, T2, TRet> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, T2, TRet>(Prefix + name);
		p.RegisterFunc(func);
		_disposeActions.Add(p.UnregisterFunc);
	}

	private void RegisterFunc<TRet, T1, T2, T3>(string name, Func<T1, T2, T3, TRet> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, TRet>(Prefix + name);
		p.RegisterFunc(func);
		_disposeActions.Add(p.UnregisterFunc);
	}

	private void RegisterFunc<TRet, T1, T2, T3, T4>(string name, Func<T1, T2, T3, T4, TRet> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, T4, TRet>(Prefix + name);
		p.RegisterFunc(func);
		_disposeActions.Add(p.UnregisterFunc);
	}

	private void RegisterFunc<TRet, T1, T2, T3, T4, T5>(string name, Func<T1, T2, T3, T4, T5, TRet> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, T4, T5, TRet>(Prefix + name);
		p.RegisterFunc(func);
		_disposeActions.Add(p.UnregisterFunc);
	}

	private void RegisterFunc<TRet, T1, T2, T3, T4, T5, T6>(string name, Func<T1, T2, T3, T4, T5, T6, TRet> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, T4, T5, T6, TRet>(Prefix + name);
		p.RegisterFunc(func);
		_disposeActions.Add(p.UnregisterFunc);
	}

	private void RegisterFunc<TRet, T1, T2, T3, T4, T5, T6, T7>(string name, Func<T1, T2, T3, T4, T5, T6, T7, TRet> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, T4, T5, T6, T7, TRet>(Prefix + name);
		p.RegisterFunc(func);
		_disposeActions.Add(p.UnregisterFunc);
	}

	private void RegisterAction(string name, Action func)
	{
		var p = Service.PluginInterface.GetIpcProvider<object>(Prefix + name);
		p.RegisterAction(func);
		_disposeActions.Add(p.UnregisterAction);
	}

	private void RegisterAction<T1>(string name, Action<T1> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, object>(Prefix + name);
		p.RegisterAction(func);
		_disposeActions.Add(p.UnregisterAction);
	}

	private void RegisterAction<T1, T2>(string name, Action<T1, T2> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, T2, object>(Prefix + name);
		p.RegisterAction(func);
		_disposeActions.Add(p.UnregisterAction);
	}

	private void RegisterAction<T1, T2, T3>(string name, Action<T1, T2, T3> func)
	{
		var p = Service.PluginInterface.GetIpcProvider<T1, T2, T3, object>(Prefix + name);
		p.RegisterAction(func);
		_disposeActions.Add(p.UnregisterAction);
	}
}
