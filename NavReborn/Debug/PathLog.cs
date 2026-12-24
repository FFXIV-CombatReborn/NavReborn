using Dalamud.Game.ClientState.Conditions;
using NavReborn.Core;
using NavReborn.Core.Query;
using NavReborn.Movement;
using NavReborn.Plugin;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NavReborn.Debug;

internal readonly record struct PathQueryInfo(string Source, Vector3 Start, DateTime QueuedAt, string MeshKey, bool UseRaycasts, bool UseStringPulling);

internal static class PathLog
{
	public const int KeepEntries = 2;
	public const string FileName = "pathlog.json";

	private const int SampleIntervalMs = 100;
	private const int MaxSamples = 3000;

	private sealed class Entry
	{
		public int Id;
		public DateTime StartedAt;
		public DateTime? EndedAt;
		public JObject Header = new();
		public List<Waypoint> Waypoints = [];
		public List<JArray> Trail = [];
		public int TrailDropped;
		public string? Outcome;
		public Vector3? LastPosition;
		public int LastNext;
		public long LastSampleTick;

		public Entry Snapshot()
		{
			var copy = (Entry)MemberwiseClone();
			copy.Trail = [.. Trail];
			copy.Outcome = "InProgress";
			return copy;
		}
	}

	private static readonly Lock _lock = new();
	private static readonly Lock _writeLock = new();
	private static readonly LinkedList<Entry> _entries = [];
	private static Entry? _active;
	private static int _nextId = 1;
	private static long _writeSerial;

	public static bool Enabled => Service.Config.LogRecentPaths;

	public static void OnEnabledChanged()
	{
		lock (_lock)
		{
			if (!Enabled && EndLocked("Disabled"))
			{
				FlushLocked();
			}
		}
	}

	public static string FilePath => Path.Combine(Service.PluginInterface.GetPluginConfigDirectory(), FileName);

	public static void Begin(List<Waypoint> waypoints, MovementRequest request, PathQueryInfo? query, float waypointTolerance)
	{
		if (!Enabled)
		{
			return;
		}

		var header = BuildHeader(request, query, waypointTolerance);
		header["queryMs"] = query is { } q ? Math.Round((DateTime.UtcNow - q.QueuedAt).TotalMilliseconds, 1) : null;

		lock (_lock)
		{
			if (!Enabled)
			{
				return;
			}
			EndLocked("Replaced");
			var entry = new Entry
			{
				Id = _nextId++,
				StartedAt = DateTime.UtcNow,
				Header = header,
				Waypoints = [.. waypoints],
			};
			_active = entry;
			PushLocked(entry);
			FlushLocked();
		}
	}

	public static void RecordFailedQuery(MovementRequest request, PathQueryInfo? query, string reason, string? error)
	{
		if (!Enabled)
		{
			return;
		}

		var header = BuildHeader(request, query, null);
		header["queryMs"] = query is { } q ? Math.Round((DateTime.UtcNow - q.QueuedAt).TotalMilliseconds, 1) : null;
		if (error != null)
		{
			header["error"] = error;
		}

		lock (_lock)
		{
			if (!Enabled)
			{
				return;
			}
			var now = DateTime.UtcNow;
			PushLocked(new Entry
			{
				Id = _nextId++,
				StartedAt = now,
				EndedAt = now,
				Header = header,
				Outcome = reason,
				LastPosition = query?.Start,
			});
			FlushLocked();
		}
	}

	public static void Sample(Vector3 position, int nextWaypoint, Vector3? steeringTarget, bool movementEnabled, bool force = false)
	{
		lock (_lock)
		{
			if (!Enabled || _active is not { } entry)
			{
				return;
			}

			entry.LastPosition = position;
			entry.LastNext = nextWaypoint;

			var now = Environment.TickCount64;
			if (!force && entry.Trail.Count > 0 && now - entry.LastSampleTick < SampleIntervalMs)
			{
				return;
			}

			entry.LastSampleTick = now;
			if (entry.Trail.Count >= MaxSamples)
			{
				entry.Trail.RemoveAt(0);
				++entry.TrailDropped;
			}

			entry.Trail.Add(new JArray(
				(long)(DateTime.UtcNow - entry.StartedAt).TotalMilliseconds,
				R(position.X), R(position.Y), R(position.Z),
				nextWaypoint,
				steeringTarget is { } t ? new JValue(R(Vector3.Distance(position, t))) : JValue.CreateNull(),
				Flags(movementEnabled)));
		}
	}

	public static void End(string outcome)
	{
		lock (_lock)
		{
			if (EndLocked(outcome))
			{
				FlushLocked();
			}
		}
	}

	public static void Clear()
	{
		lock (_lock)
		{
			_entries.Clear();
			_active = null;
			Interlocked.Increment(ref _writeSerial);
			try
			{
				File.Delete(FilePath);
			}
			catch (Exception ex)
			{
				Service.Log.Warning($"Failed to delete path log: {ex.Message}");
			}
		}
	}

	private static bool EndLocked(string outcome)
	{
		if (_active is not { } entry)
		{
			return false;
		}

		entry.Outcome = outcome;
		entry.EndedAt = DateTime.UtcNow;
		_active = null;
		return true;
	}

	private static void PushLocked(Entry entry)
	{
		_entries.AddLast(entry);
		while (_entries.Count > KeepEntries)
		{
			_entries.RemoveFirst();
		}
	}

	private static JObject BuildHeader(MovementRequest request, PathQueryInfo? query, float? waypointTolerance)
	{
		var config = Service.Config;
		var header = new JObject
		{
			["territory"] = Service.ClientState.TerritoryType,
			["source"] = query?.Source ?? "Waypoints",
			["meshKey"] = query?.MeshKey,
			["start"] = query is { } q ? V(q.Start) : null,
			["destination"] = V(request.Destination),
			["fly"] = request.Fly,
			["range"] = R(request.Range),
			["retries"] = request.Retries,
			["avoidCenter"] = request.AvoidCenter is { } c ? V(c) : null,
			["avoidRadius"] = R(request.AvoidRadius),
			["startFlags"] = Flags(true),
			["settings"] = new JObject
			{
				["smoothPath"] = config.SmoothPath,
				["smoothCornerRadius"] = R(config.SmoothCornerRadius),
				["randomness"] = R(config.RandomnessMultiplier),
				["useRaycasts"] = query?.UseRaycasts,
				["useStringPulling"] = query?.UseStringPulling,
				["waypointTolerance"] = waypointTolerance is { } wt ? R(wt) : null,
				["stopOnStuck"] = config.StopOnStuck,
				["stuckTolerance"] = R(config.StuckTolerance),
				["stuckTimeoutMs"] = config.StuckTimeoutMs,
				["retryOnStuck"] = config.RetryOnStuck,
				["cancelOnInput"] = config.CancelMoveOnUserInput,
			},
		};
		return header;
	}

	private static string Flags(bool movementEnabled)
	{
		var sb = new StringBuilder(8);
		var cond = Service.Condition;
		if (cond[ConditionFlag.Mounted])
		{
			sb.Append('M');
		}
		if (cond[ConditionFlag.InFlight])
		{
			sb.Append('F');
		}
		if (cond[ConditionFlag.Diving])
		{
			sb.Append('D');
		}
		if (cond[ConditionFlag.Jumping])
		{
			sb.Append('J');
		}
		if (cond[ConditionFlag.Jumping61] || cond[ConditionFlag.Unknown101])
		{
			sb.Append('C');
		}
		if (cond[ConditionFlag.InCombat])
		{
			sb.Append('X');
		}
		if (!movementEnabled)
		{
			sb.Append('P');
		}
		return sb.ToString();
	}

	private static void FlushLocked()
	{
		var serial = Interlocked.Increment(ref _writeSerial);
		var path = FilePath;
		var snapshot = new List<Entry>(_entries.Count);
		foreach (var entry in _entries)
		{
			snapshot.Add(ReferenceEquals(entry, _active) ? entry.Snapshot() : entry);
		}
		_ = Task.Run(() =>
		{
			lock (_writeLock)
			{
				if (serial != Interlocked.Read(ref _writeSerial))
				{
					return;
				}
				try
				{
					var arr = new JArray();
					foreach (var entry in snapshot)
					{
						arr.Add(Serialize(entry));
					}
					var root = new JObject
					{
						["format"] = 1,
						["plugin"] = typeof(PathLog).Assembly.GetName().Version?.ToString(),
						["writtenAt"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
						["trailColumns"] = new JArray("tMs", "x", "y", "z", "nextWp", "distToSteer", "flags"),
						["entries"] = arr,
					};
					var tmp = path + ".tmp";
					File.WriteAllText(tmp, root.ToString(Formatting.Indented));
					lock (_lock)
					{
						if (serial == _writeSerial)
						{
							File.Move(tmp, path, true);
						}
						else
						{
							File.Delete(tmp);
						}
					}
				}
				catch (Exception ex)
				{
					Service.Log.Warning($"Failed to write path log: {ex.Message}");
				}
			}
		});
	}

	private static JObject Serialize(Entry entry)
	{
		var obj = new JObject
		{
			["id"] = entry.Id,
			["startedAt"] = entry.StartedAt.ToString("o", CultureInfo.InvariantCulture),
			["endedAt"] = entry.EndedAt?.ToString("o", CultureInfo.InvariantCulture),
			["durationMs"] = entry.EndedAt is { } end ? (long)(end - entry.StartedAt).TotalMilliseconds : null,
			["outcome"] = entry.Outcome,
			["endPosition"] = entry.LastPosition is { } p ? V(p) : null,
			["endNextWaypoint"] = entry.LastNext,
		};
		obj.Merge(entry.Header);

		var wps = new JArray();
		foreach (var wp in entry.Waypoints)
		{
			var w = V(wp.Position);
			if (wp.Type != Navmesh.AreaId.Default)
			{
				w.Add(wp.Type.ToString());
			}
			wps.Add(w);
		}
		obj["waypointCount"] = entry.Waypoints.Count;
		obj["waypoints"] = wps;
		obj["trailDropped"] = entry.TrailDropped;
		var trail = new JArray();
		foreach (var s in entry.Trail)
		{
			trail.Add(s.DeepClone());
		}
		obj["trail"] = trail;
		return obj;
	}

	private static JArray V(Vector3 v) => new(R(v.X), R(v.Y), R(v.Z));

	private static double R(float v) => Math.Round(v, 3);
}
