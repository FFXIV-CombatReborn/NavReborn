using NavReborn.Core.Query;
using NavReborn.Debug;
using NavReborn.Management;
using NavReborn.Plugin;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace NavReborn.Movement;

internal readonly record struct MovementRequest(Vector3 Destination, bool Fly, float Range, Vector3? AvoidCenter = null, float AvoidRadius = 0, int Retries = 0);

public class AsyncMoveRequest : IDisposable
{
	private readonly NavmeshManager _manager;
	private readonly FollowPath _follow;
	private readonly Lock _lock = new();
	private Task<List<Waypoint>>? _pendingTask;
	private CancellationTokenSource? _pendingCancel;
	private MovementRequest _pending;
	private long _pendingMeshGeneration;
	private PathQueryInfo _pendingInfo;
	private const int MaxRetries = 3;

	public event Action? OnCancelled;
	public event Action<Vector3, string>? OnFailed;

	public bool IsActive => TaskInProgress || _follow.IsRunning;

	public bool IsFlying
	{
		get
		{
			lock (_lock)
			{
				if (_pendingTask != null)
				{
					return _pending.Fly;
				}
			}
			return _follow.IsFlying;
		}
	}

	public Vector3? Destination
	{
		get
		{
			lock (_lock)
			{
				if (_pendingTask != null)
				{
					return _pending.Destination;
				}
			}
			return _follow.Destination;
		}
	}

	public bool TaskInProgress
	{
		get
		{
			lock (_lock)
			{
				return _pendingTask != null;
			}
		}
	}

	public AsyncMoveRequest(NavmeshManager manager, FollowPath follow)
	{
		_manager = manager;
		_follow = follow;

		_follow.OnStuck += OnStuck;
		Service.ClientState.TerritoryChanged += OnTerritoryChanged;
		Service.ClientState.Logout += OnLogout;
	}

	private void OnTerritoryChanged(uint territory)
	{
		PathLog.End("TerritoryChanged");
		Stop();
	}

	private void OnLogout(int type, int code)
	{
		PathLog.End("Logout");
		Stop();
	}

	private void OnStuck(MovementRequest request)
	{
		if (!Service.Config.RetryOnStuck || request.Retries >= MaxRetries || !Queue(request with { Retries = request.Retries + 1 }))
		{
			OnFailed?.Invoke(request.Destination, "Stuck");
		}
	}

	public void Dispose()
	{
		Service.ClientState.TerritoryChanged -= OnTerritoryChanged;
		Service.ClientState.Logout -= OnLogout;
		_follow.OnStuck -= OnStuck;
		Stop();
		GC.SuppressFinalize(this);
	}

	public void Stop()
	{
		Task<List<Waypoint>>? task;
		CancellationTokenSource? cancel;
		bool hadPendingTask;
		bool followWasRunning;
		lock (_lock)
		{
			followWasRunning = _follow.IsRunning;
			cancel = _pendingCancel;
			_pendingCancel = null;
			task = _pendingTask;
			_pendingTask = null;
			hadPendingTask = task != null;
			_follow.Stop();
		}
		cancel?.Cancel();
		cancel?.Dispose();
		if (task != null)
		{
			_ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
		}
		if (hadPendingTask && !followWasRunning)
		{
			OnCancelled?.Invoke();
		}
	}

	public void Update()
	{
		lock (_lock)
		{
			if (_pendingTask == null || !_pendingTask.IsCompleted)
			{
				return;
			}

			var task = _pendingTask;
			var request = _pending;
			_pendingCancel?.Dispose();
			_pendingCancel = null;
			_pendingTask = null;

			if (task.IsCanceled || _pendingMeshGeneration != _manager.MeshGeneration)
			{
				_ = task.Exception;
				OnCancelled?.Invoke();
				return;
			}

			if (task.Exception is { } error)
			{
				Plugin.Plugin.DuoLog(error.GetBaseException(), "Failed to find a path.");
				PathLog.RecordFailedQuery(request, _pendingInfo, "PathfindingError", error.GetBaseException().Message);
				OnFailed?.Invoke(request.Destination, "PathfindingError");
				return;
			}

			var path = task.GetAwaiter().GetResult();
			if (path.Count == 0)
			{
				PathLog.RecordFailedQuery(request, _pendingInfo, "NoPath", null);
				OnFailed?.Invoke(request.Destination, "NoPath");
				return;
			}
			_follow.Move(path, request, _pendingInfo);
		}
	}

	public bool MoveTo(Vector3 dest, bool fly, float range = 0, Vector3? avoidCenter = null, float avoidRadius = 0)
		=> Queue(new(dest, fly, range, avoidCenter, avoidRadius));

	private bool Queue(MovementRequest request)
	{
		var (dest, fly, range, avoidCenter, avoidRadius, _) = request;
		var player = Service.ObjectTable.LocalPlayer;
		if (player == null)
		{
			return false;
		}

		var toleranceStr = range > 0 ? $" within {range}y" : "";
		lock (_lock)
		{
			if (_pendingTask != null)
			{
				Service.Log.Error($"Pathfinding task is in progress...");
				return false;
			}

			Service.Log.Info($"Queueing {(fly ? "fly" : "move")}-to {dest:f3}{toleranceStr}");
			var cancel = new CancellationTokenSource();
			try
			{
				_pending = request;
				_pendingMeshGeneration = _manager.MeshGeneration;
				_pendingInfo = new("MoveTo", player.Position, DateTime.UtcNow, _manager.CurrentKey, _manager.UseRaycasts, _manager.UseStringPulling);
				_pendingCancel = cancel;
				_pendingTask = _manager.QueryPath(player.Position, dest, fly, range, cancel.Token, avoidCenter, avoidRadius);
			}
			catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
			{
				_pendingCancel = null;
				_pendingTask = null;
				cancel.Dispose();
				if (ex is InvalidOperationException)
				{
					Plugin.Plugin.DuoLog(ex, "Unable to start moving.");
				}
				return false;
			}
			catch
			{
				_pendingCancel = null;
				_pendingTask = null;
				cancel.Dispose();
				throw;
			}
			_follow.Stop();
			return true;
		}
	}
}
