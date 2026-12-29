using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using NavReborn.Core;
using NavReborn.Core.Query;
using NavReborn.Core.Utils;
using NavReborn.Debug;
using NavReborn.Management;
using NavReborn.Plugin;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace NavReborn.Movement;

public class FollowPath : IDisposable
{
	public bool MovementAllowed = true;
	public bool IgnoreDeltaY;
	public float Tolerance
	{
		get;
		set => field = MovementTolerance.Waypoint(value);
	} = 0.25f;
	public float DestinationTolerance;
	private List<Waypoint> _waypoints = [];
	private int _next;
	private int Remaining => _waypoints.Count - _next;

	private readonly IDalamudPluginInterface _dalamud;
	private readonly NavmeshManager _manager;
	private readonly OverrideCamera _camera = null!;
	private readonly OverrideMovement _movement = null!;
	private long _nextJumpTick;
	private readonly Lock _waypointsLock = new();

	private Vector3? posPreviousFrame;
	private MovementRequest _request;

	private double _millisecondsWithNoSignificantMovement;

	internal event Action<MovementRequest>? OnStuck;
	public event Action<Vector3, string>? OnFailed;
	public event Action<Vector3>? OnCompleted;
	public event Action? OnStopped;

	public bool IsRunning { get { lock (_waypointsLock) { return Remaining > 0; } } }
	public int WaypointCount { get { lock (_waypointsLock) { return Remaining; } } }
	public bool IsFlying { get { lock (_waypointsLock) { return Remaining > 0 && !IgnoreDeltaY; } } }
	public Vector3? Destination { get { lock (_waypointsLock) { return Remaining > 0 ? _request.Destination : null; } } }

	private readonly bool[] _sharedPathIsRunning;

	private const string _sharedPathTag = "NavReborn.PathIsRunning";

	public FollowPath(IDalamudPluginInterface dalamud, NavmeshManager manager)
	{
		_dalamud = dalamud;
		_manager = manager;
		try
		{
			_camera = new();
			_movement = new();
			_sharedPathIsRunning = _dalamud.GetOrCreateData<bool[]>(_sharedPathTag, () => [false]);
			_manager.OnNavmeshChanged += OnNavmeshChanged;
			OnNavmeshChanged(_manager.Navmesh, _manager.Query);
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	public void Dispose()
	{
		if (_sharedPathIsRunning != null)
		{
			UpdateSharedState(false);
			_dalamud.RelinquishData(_sharedPathTag);
		}
		_manager.OnNavmeshChanged -= OnNavmeshChanged;
		_camera?.Dispose();
		_movement?.Dispose();
		GC.SuppressFinalize(this);
	}

	private void UpdateSharedState(bool isRunning)
	{
		_sharedPathIsRunning[0] = isRunning;
	}

	public float RemainingDistance()
	{
		var player = Service.ObjectTable.LocalPlayer;
		if (player == null)
		{
			return 0f;
		}

		lock (_waypointsLock)
		{
			if (Remaining == 0)
			{
				return 0f;
			}

			var total = 0f;
			var prev = player.Position;
			for (var i = _next; i < _waypoints.Count; ++i)
			{
				var next = _waypoints[i].Position;
				total += Vector3.Distance(prev, next);
				prev = next;
			}
			return total;
		}
	}

	public List<Vector3> CopyWaypoints()
	{
		lock (_waypointsLock)
		{
			var positions = new List<Vector3>(Remaining);
			for (var i = _next; i < _waypoints.Count; ++i)
			{
				positions.Add(_waypoints[i].Position);
			}
			return positions;
		}
	}

	public List<(Vector3 Position, byte Type)> CopyTypedWaypoints()
	{
		lock (_waypointsLock)
		{
			var result = new List<(Vector3, byte)>(Remaining);
			for (var i = _next; i < _waypoints.Count; ++i)
			{
				result.Add((_waypoints[i].Position, (byte)_waypoints[i].Type));
			}
			return result;
		}
	}

	public void Update(IFramework fwk)
	{
		var player = Service.ObjectTable.LocalPlayer;
		if (player == null)
		{
			_movement.Enabled = _camera.Enabled = false;
			posPreviousFrame = null;
			return;
		}

		Vector3? destination = null;
		Vector3 steeringTarget = default;
		Vector3? previousDestination;
		var arrived = false;
		var reached = false;
		var nextIndex = 0;
		lock (_waypointsLock)
		{
			previousDestination = Remaining > 0 ? _request.Destination : null;
			var radius = DestinationTolerance > 0 ? DestinationTolerance : Tolerance;
			if (previousDestination.HasValue)
			{
				var target = _request.Destination;
				var previous = posPreviousFrame ?? player.Position;
				arrived = MovementTolerance.Arrived(DistanceToLineSegment(target, player.Position, previous), DestinationTolerance, Tolerance);
				reached = arrived;
				if (IgnoreDeltaY && DestinationTolerance <= 0)
				{
					reached = MovementTolerance.Arrived(DistanceToLineSegment(target with { Y = 0 }, player.Position with { Y = 0 }, previous with { Y = 0 }), 0, Tolerance);
					arrived |= reached && MathF.Abs(target.Y - player.Position.Y) <= MovementTolerance.GroundHeight;
				}
			}
			while (Remaining > 0)
			{
				var (a, iid) = _waypoints[_next];
				var b = player.Position;
				var c = posPreviousFrame ?? b;

				if (DestinationTolerance > 0 && arrived)
				{
					_next = _waypoints.Count;
					break;
				}

				if (CheckCondition(iid, out var proceed))
				{
					if (proceed)
					{
						++_next;
					}

					break;
				}

				if (IgnoreDeltaY)
				{
					a.Y = 0;
					b.Y = 0;
					c.Y = 0;
				}

				var approachBoundary = Remaining == 1 && !reached
					&& Vector3.Distance(_waypoints[_next].Position, _request.Destination) <= radius + 0.0001f;
				var tolerance = approachBoundary ? MovementTolerance.Precision : Tolerance;
				if (DistanceToLineSegment(a, b, c) > tolerance)
				{
					break;
				}

				if (Remaining > 1 && Vector3.DistanceSquared(a, b) > MovementTolerance.Precision * MovementTolerance.Precision
					&& !CanAdvance(player.Position, _waypoints[_next], _waypoints[_next + 1]))
				{
					break;
				}

				++_next;
			}
			if (Remaining > 0 && EntersAvoidance(player.Position, _waypoints[_next].Position))
			{
				_next = _waypoints.Count;
			}
			if (Remaining > 0)
			{
				destination = _request.Destination;
				steeringTarget = _waypoints[_next].Position;
			}
			nextIndex = _next;
		}

		if (destination == null)
		{
			posPreviousFrame = player.Position;
			_movement.Enabled = _camera.Enabled = false;
			_camera.SpeedH = _camera.SpeedV = default;
			_movement.DesiredPosition = player.Position;
			UpdateSharedState(false);
			if (previousDestination is { } completedDest)
			{
				PathLog.Sample(player.Position, nextIndex, null, MovementAllowed, true);
				PathLog.End(arrived ? "Completed" : "PartialPath");
				if (arrived)
				{
					OnCompleted?.Invoke(completedDest);
				}
				else
				{
					OnFailed?.Invoke(completedDest, "PartialPath");
				}
			}
		}
		else
		{
			PathLog.Sample(player.Position, nextIndex, steeringTarget, MovementAllowed);
			if (!MovementAllowed)
			{
				_movement.Enabled = _camera.Enabled = false;
				_millisecondsWithNoSignificantMovement = 0;
				posPreviousFrame = player.Position;
				return;
			}

			var pausedForTakeoff = steeringTarget.Y > player.Position.Y && !Service.Condition[ConditionFlag.InFlight] && !Service.Condition[ConditionFlag.Diving] && !IgnoreDeltaY && !Service.Condition[ConditionFlag.Mounted];
			if (Service.Config.StopOnStuck && Service.Config.StuckTimeoutMs > 0 && !pausedForTakeoff && posPreviousFrame.HasValue)
			{
				var delta = fwk.UpdateDelta.TotalSeconds;
				if (delta > 0)
				{
					var distance = Vector3.Distance(player.Position, posPreviousFrame.Value) / delta;
					if (distance <= Service.Config.StuckTolerance)
					{
						_millisecondsWithNoSignificantMovement += fwk.UpdateDelta.TotalMilliseconds;
					}
					else
					{
						_millisecondsWithNoSignificantMovement = 0;
					}

					if (_millisecondsWithNoSignificantMovement >= Service.Config.StuckTimeoutMs)
					{
						var request = _request with { Range = DestinationTolerance };
						PathLog.Sample(player.Position, nextIndex, steeringTarget, MovementAllowed, true);
						PathLog.End("Stuck");
						Stop(false);
						OnStuck?.Invoke(request);
						return;
					}
				}
			}

			posPreviousFrame = player.Position;

			if (Service.Config.CancelMoveOnUserInput && _movement.UserInput)
			{
				PathLog.End("UserInput");
				Stop();
				return;
			}

			OverrideAFK.ResetTimers();
			_movement.Enabled = true;
			_movement.DesiredPosition = steeringTarget;
			if (_movement.DesiredPosition.Y > player.Position.Y && !Service.Condition[ConditionFlag.InFlight] && !Service.Condition[ConditionFlag.Diving] && !IgnoreDeltaY) //Only do this bit if on a flying path
			{
				// walk->fly transition (TODO: reconsider?)
				if (Service.Condition[ConditionFlag.Mounted])
				{
					ExecuteJump(); // Spam jump to take off
				}
				else
				{
					_movement.Enabled = false;
					_camera.Enabled = false;
					return;
				}
			}

			_camera.Enabled = Service.Config.AlignCameraToMovement;
			_camera.SpeedH = _camera.SpeedV = 360.Degrees();
			_camera.DesiredAzimuth = Angle.FromDirectionXZ(_movement.DesiredPosition - player.Position) + 180.Degrees();
			_camera.DesiredAltitude = Service.Config.AlignCameraHeight.Degrees();
		}
	}

	private bool EntersAvoidance(Vector3 from, Vector3 to)
		=> _request.AvoidCenter is { } center && _request.AvoidRadius > 0
			&& NavmeshQuery.SegmentEntersAvoid(from, to, center, _request.AvoidRadius);

	private bool CanAdvance(Vector3 position, Waypoint current, Waypoint next)
	{
		if (EntersAvoidance(position, next.Position))
		{
			return false;
		}
		if (_manager.Query is not { } query || !PathSmoother.IsPlainArea(current.Type) || !PathSmoother.IsPlainArea(next.Type))
		{
			return true;
		}
		return HasLineOfSight(query, position, next.Position) || !HasLineOfSight(query, current.Position, next.Position);
	}

	private bool HasLineOfSight(NavmeshQuery query, Vector3 from, Vector3 to)
		=> _request.Fly
			? query.VolumeQuery == null || query.HasLineOfSightInVolume(from, to)
			: query.HasLineOfSightOnMesh(from, to);

	private static float DistanceToLineSegment(Vector3 v, Vector3 a, Vector3 b)
	{
		var ab = b - a;
		var av = v - a;

		if (ab.Length() == 0 || Vector3.Dot(av, ab) <= 0)
		{
			return av.Length();
		}

		var bv = v - b;
		if (Vector3.Dot(bv, ab) >= 0)
		{
			return bv.Length();
		}

		return Vector3.Cross(ab, av).Length() / ab.Length();
	}

	private static bool CheckCondition(Navmesh.AreaId areaId, out bool proceed)
	{
		proceed = false;

		switch (areaId)
		{
			case Navmesh.AreaId.Warp:
			// TODO: teleport via aetheryte
			return false;
			case Navmesh.AreaId.ClientPath:
			// 61 is most dungeon clientpaths, 101 is cosmoliners
			proceed = Service.Condition[ConditionFlag.Jumping61] || Service.Condition[ConditionFlag.Unknown101];
			return true;
			case Navmesh.AreaId.ClientPathEnd:
			// if we don't check the condition here, a path of two consecutive clientpaths will be terminated early (common in cosmic exploration)
			proceed = !(Service.Condition[ConditionFlag.Jumping61] || Service.Condition[ConditionFlag.Unknown101]);
			return true;
			default:
			return false;
		}
	}

	public void Stop() => Stop(true);

	private void Stop(bool notify)
	{
		_movement.Enabled = _camera.Enabled = false;
		UpdateSharedState(false);
		_millisecondsWithNoSignificantMovement = 0;
		bool wasRunning;
		lock (_waypointsLock)
		{
			wasRunning = Remaining > 0;
			_next = _waypoints.Count;
		}
		if (wasRunning)
		{
			PathLog.End(notify ? "Stopped" : "Stuck");
		}
		if (wasRunning && notify)
		{
			OnStopped?.Invoke();
		}
	}

	private unsafe void ExecuteJump()
	{
		if (Service.Condition[ConditionFlag.Diving])
		{
			return;
		}

		var now = Environment.TickCount64;
		if (now >= _nextJumpTick)
		{
			ActionManager.Instance()->UseAction(ActionType.GeneralAction, 2);
			_nextJumpTick = now + 100;
		}
	}

	internal void Move(List<Waypoint> waypoints, MovementRequest request, PathQueryInfo? query = null)
	{
		PathLog.Begin(waypoints, request, query, Tolerance);
		_millisecondsWithNoSignificantMovement = 0;
		posPreviousFrame = null;
		UpdateSharedState(waypoints.Count > 0);
		lock (_waypointsLock)
		{
			_waypoints = waypoints;
			_next = 0;
			IgnoreDeltaY = !request.Fly;
			DestinationTolerance = request.Range;
			_request = request;
		}
	}

	private void OnNavmeshChanged(Navmesh? navmesh, NavmeshQuery? query)
	{
		PathLog.End("NavmeshChanged");
		Stop();
	}
}
