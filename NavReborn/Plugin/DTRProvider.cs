using Dalamud.Game.Gui.Dtr;
using NavReborn.Management;
using NavReborn.Movement;
using System;

namespace NavReborn.Plugin;

public class DTRProvider(NavmeshManager manager, AsyncMoveRequest asyncMove, FollowPath followPath) : IDisposable
{
	private readonly NavmeshManager _manager = manager;
	private readonly AsyncMoveRequest _asyncMove = asyncMove;
	private readonly FollowPath _followPath = followPath;
	private readonly IDtrBarEntry _dtrBarEntry = Service.DtrBar.Get("NavReborn");

	private readonly record struct State(bool Detailed, int ProgressPercent, bool Ready, int Running, int NumQueued, bool AsyncMoveActive, bool IsMoving);
	private State? _lastState;

	public void Dispose()
	{
		_dtrBarEntry.Remove();
		GC.SuppressFinalize(this);
	}

	public void Update()
	{
		var shown = Service.Config.EnableDTR;
		if (_dtrBarEntry.Shown != shown)
		{
			_dtrBarEntry.Shown = shown;
		}

		if (!shown)
		{
			_lastState = null;
			return;
		}

		var detailed = Service.Config.ShowQueryStatusInDTR;
		var loadProgress = _manager.LoadTaskProgress;
		var state = new State(
			detailed,
			loadProgress >= 0 ? (int)MathF.Round(loadProgress * 100, MidpointRounding.AwayFromZero) : -1,
			_manager.Navmesh != null,
			detailed ? _manager.NumRunningPathfindRequests : 0,
			detailed ? _manager.NumQueuedPathfindRequests : 0,
			_asyncMove.TaskInProgress,
			_followPath.IsRunning);
		if (state == _lastState)
		{
			return;
		}

		_lastState = state;
		_dtrBarEntry.Text = BuildText(state);
	}

	private static string BuildText(State s)
	{
		var meshStatus = s.ProgressPercent >= 0 ? $"{s.ProgressPercent}%" : s.Ready ? "Ready" : "Not Ready";
		var statusText = "Mesh: " + meshStatus;

		if (s.Detailed)
		{
			if (s.Running > 0 || s.NumQueued > 0)
			{
				statusText += $" | Queries: {s.Running}";
				if (s.NumQueued > 0)
				{
					statusText += $" (+{s.NumQueued} queued)";
				}
			}

			if (s.AsyncMoveActive)
			{
				statusText += " | Pathfinding";
			}

			if (s.IsMoving)
			{
				statusText += " | Moving";
			}
		}
		else
		{
			if (s.AsyncMoveActive || s.IsMoving)
			{
				statusText = "Mesh: Pathfinding";
			}
		}

		return statusText;
	}
}
