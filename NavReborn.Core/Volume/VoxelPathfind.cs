using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace NavReborn.Core.Volume;

public class VoxelPathfind(VoxelMap volume, Action<string>? logError = null)
{
	public struct Node
	{
		public float GScore;
		public float HScore;
		public ulong Voxel; // voxel map index corresponding to this node
		public int ParentIndex; // index in the node list of the node we entered from
		public int OpenHeapIndex; // -1 if in closed list, otherwise index in open list
		public Vector3 Position;
		public bool Closed;
		public bool NeedsLoSCheck;
	}

	private const int MaxRetainedLookup = 65536;
	private const float HeuristicWeight = 1.1f;

	private readonly VoxelMap _volume = volume;
	private readonly Action<string>? _logError = logError;
	private readonly List<Node> _nodes = []; // grow only (TODO: consider chunked vector)
	private readonly VoxelNodeTable _nodeLookup = new(); // voxel -> node index
	private readonly List<int> _openList = []; // heap containing node indices
	private readonly List<ulong> _neighbourBuffer = [];
	private int _bestNodeIndex;
	private ulong _goalVoxel;
	private Vector3 _goalPos;
	private float _goalRange;
	private Vector3? _arrival;
	private bool _useRaycast;
	private Vector3 _avoidCenter;
	private float _avoidRadius;
	private float _minAvoidDistSq; // don't go closer to center than this (start dist if inside, else full radius)
	private float _randomnessMultiplier;

	public VoxelMap Volume => _volume;
	public Span<Node> NodeSpan => CollectionsMarshal.AsSpan(_nodes);

	public List<(ulong voxel, Vector3 p)> FindPath(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool useRaycast, CancellationToken cancel, Vector3? avoidCenter = null, float avoidRadius = 0, float range = 0, float randomnessMultiplier = 1f)
	{
		_useRaycast = useRaycast;
		_avoidCenter = avoidCenter ?? default;
		_avoidRadius = avoidRadius > 0 && avoidCenter.HasValue ? avoidRadius : 0;
		var avoidRadiusSq = _avoidRadius * _avoidRadius;
		_minAvoidDistSq = _avoidRadius > 0 ? MathF.Min(avoidRadiusSq, FlatDistSq(fromPos)) : 0;
		_randomnessMultiplier = randomnessMultiplier;

		if (_avoidRadius > 0 && Query.NavmeshQuery.GoalInsideAvoid(fromPos, toPos, range, _avoidCenter, _avoidRadius))
		{
			return [];
		}

		var startPos = _volume.FindLeafVoxel(fromPos) == (fromVoxel, true)
			? fromPos : VoxelSearch.FindClosestVoxelPoint(_volume, fromVoxel, fromPos);
		if (SegmentViolatesAvoid(fromPos, startPos))
		{
			return [];
		}
		if (range > 0)
		{
			var distance = Vector3.Distance(startPos, toPos);
			if (distance <= range)
			{
				return [(fromVoxel, startPos)];
			}

			var boundary = Vector3.Lerp(toPos, startPos, range / distance);
			if (_avoidRadius > 0 && FlatDistSq(boundary) < _minAvoidDistSq)
			{
				var outward = toPos - _avoidCenter;
				outward.Y = 0;
				if (outward == Vector3.Zero)
				{
					outward = startPos - _avoidCenter;
					outward.Y = 0;
				}
				if (outward != Vector3.Zero)
				{
					boundary = toPos + Vector3.Normalize(outward) * range;
				}
			}
			if (Vector3.Distance(boundary, toPos) > range)
			{
				var inset = toPos + Vector3.Normalize(boundary - toPos) * MathF.Max(0, range - 0.00025f);
				if (FlatDistSq(inset) >= _minAvoidDistSq)
				{
					boundary = inset;
				}
			}

			var (voxel, empty) = _volume.FindLeafVoxel(boundary);
			if (empty)
			{
				if (SegmentViolatesAvoid(startPos, boundary))
				{
					if (TryFindPathAroundAvoid(fromVoxel, voxel, startPos, boundary, useRaycast, cancel) is { Count: > 0 } aroundRange)
					{
						return aroundRange;
					}
				}
				else if (VoxelSearch.LineOfSight(_volume, fromVoxel, voxel, startPos, boundary))
				{
					return [(fromVoxel, startPos), (voxel, boundary)];
				}
			}

			return Search(fromVoxel, toVoxel, startPos, toPos, range, randomnessMultiplier, cancel);
		}
		var endPos = _volume.FindLeafVoxel(toPos) == (toVoxel, true)
			? toPos : VoxelSearch.FindClosestVoxelPoint(_volume, toVoxel, toPos);

		if (!SegmentViolatesAvoid(startPos, endPos))
		{
			if (fromVoxel == toVoxel)
			{
				return startPos == endPos ? [(fromVoxel, startPos)] : [(fromVoxel, startPos), (toVoxel, endPos)];
			}

			if (VoxelSearch.LineOfSight(_volume, fromVoxel, toVoxel, startPos, endPos))
			{
				return [(fromVoxel, startPos), (toVoxel, endPos)];
			}
		}

		if (_avoidRadius > 0)
		{
			// Identical to a normal pathfind when the straight line never enters the disc
			if (!SegmentViolatesAvoid(startPos, endPos))
			{
				var fast = FindPathUnavoided(fromVoxel, toVoxel, startPos, endPos, useRaycast, cancel);
				if (fast.Count > 0 && fast[^1].voxel == toVoxel && !PathViolatesAvoid(fast))
				{
					return fast;
				}
			}

			// Hard guarantee without searching around the whole cylinder: corridor of short normal pathfinds
			if (TryFindPathAroundAvoid(fromVoxel, toVoxel, startPos, endPos, useRaycast, cancel) is { Count: > 0 } around)
			{
				return around;
			}
		}

		// fallback to A* when there's terrain blocks
		return Search(fromVoxel, toVoxel, startPos, endPos, 0, randomnessMultiplier, cancel);
	}

	private List<(ulong voxel, Vector3 p)> Search(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, float range, float randomnessMultiplier, CancellationToken cancel)
	{
		Start(fromVoxel, toVoxel, fromPos, toPos, range, randomnessMultiplier);
		try
		{
			Execute(cancel);
			return BuildPathToVisitedNode(_bestNodeIndex);
		}
		finally
		{
			TrimScratchBuffers();
		}
	}

	internal void ReleaseSearch()
	{
		TrimScratchBuffers();
		_nodes.Clear();
		_nodeLookup.Clear(MaxRetainedLookup);
		if (_nodes.Capacity > 32768)
		{
			_nodes.Capacity = 4096;
		}
	}

	private void TrimScratchBuffers()
	{
		if (_nodeLookup.Capacity > MaxRetainedLookup)
		{
			_nodeLookup.Clear(MaxRetainedLookup);
		}
		_openList.Clear();
		if (_openList.Capacity > 4096)
		{
			_openList.Capacity = 1024;
		}
		_neighbourBuffer.Clear();
		if (_neighbourBuffer.Capacity > 1024)
		{
			_neighbourBuffer.Capacity = 256;
		}
	}

	private List<(ulong voxel, Vector3 p)> FindPathUnavoided(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool useRaycast, CancellationToken cancel)
	{
		var savedRadius = _avoidRadius;
		var savedMin = _minAvoidDistSq;
		_avoidRadius = 0;
		_minAvoidDistSq = 0;
		_useRaycast = useRaycast;
		try
		{
			return Search(fromVoxel, toVoxel, fromPos, toPos, 0, _randomnessMultiplier, cancel);
		}
		finally
		{
			_avoidRadius = savedRadius;
			_minAvoidDistSq = savedMin;
		}
	}

	private List<(ulong voxel, Vector3 p)>? TryFindPathAroundAvoid(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool useRaycast, CancellationToken cancel)
	{
		if (BuildAroundAvoidWaypoints(fromPos, toPos) is not { Count: > 1 } corners)
		{
			return null;
		}

		var merged = new List<(ulong voxel, Vector3 p)> { (fromVoxel, fromPos) };
		var curPos = fromPos;
		var curVoxel = fromVoxel;
		for (var i = 1; i < corners.Count; ++i)
		{
			cancel.ThrowIfCancellationRequested();
			var nextPos = corners[i];
			var nextVoxel = i == corners.Count - 1 ? toVoxel : VoxelAt(nextPos);
			if (nextVoxel == VoxelMap.InvalidVoxel)
			{
				return null;
			}

			if (i != corners.Count - 1 && _volume.FindLeafVoxel(nextPos) != (nextVoxel, true))
			{
				nextPos = VoxelSearch.FindClosestVoxelPoint(_volume, nextVoxel, nextPos);
			}

			// prefer LoS along the geometric corridor, otherwise pathfind and make sure it still clears
			List<(ulong voxel, Vector3 p)> leg;
			var hasCorridorLoS = !SegmentViolatesAvoid(curPos, nextPos)
				&& VoxelSearch.LineOfSight(_volume, curVoxel, nextVoxel, curPos, nextPos);
			if (hasCorridorLoS)
			{
				leg = [(nextVoxel, nextPos)];
			}
			else
			{
				leg = FindPathUnavoided(curVoxel, nextVoxel, curPos, nextPos, useRaycast, cancel);
				if (leg.Count == 0 || leg[^1].voxel != nextVoxel || PathViolatesAvoid(leg))
				{
					return null;
				}

				leg.RemoveAt(0); // already have curPos in merged
				if (leg.Count == 0 || (leg[^1].p - nextPos).LengthSquared() > 0.01f)
				{
					leg.Add((nextVoxel, nextPos));
				}
			}

			merged.AddRange(leg);
			curPos = nextPos;
			curVoxel = nextVoxel;
		}

		if (merged.Count == 0 || (merged[^1].p - toPos).LengthSquared() > 0.01f)
		{
			merged.Add((toVoxel, toPos));
		}

		return PathViolatesAvoid(merged) ? null : merged;
	}

	private bool PathViolatesAvoid(List<(ulong voxel, Vector3 p)> path)
	{
		for (var i = 1; i < path.Count; ++i)
		{
			if (SegmentViolatesAvoid(path[i - 1].p, path[i].p))
			{
				return true;
			}
		}
		return false;
	}

	private List<Vector3>? BuildAroundAvoidWaypoints(Vector3 from, Vector3 to)
	{
		if (_minAvoidDistSq <= 0)
		{
			return null;
		}

		var r = Query.MovementTolerance.DetourRadius(MathF.Sqrt(_minAvoidDistSq));
		var c = _avoidCenter;
		var start = PushOutOfAvoid(from, r);
		var end = PushOutOfAvoid(to, r);

		if (!TryCircleTangentsXZ(start, c, r, out var s1, out var s2))
		{
			return null;
		}

		if (!TryCircleTangentsXZ(end, c, r, out var e1, out var e2))
		{
			return null;
		}

		// match Y along the corridor
		s1.Y = start.Y;
		s2.Y = start.Y;
		e1.Y = end.Y;
		e2.Y = end.Y;

		List<Vector3>? best = null;
		var bestLen = float.MaxValue;
		foreach (var (ts, te) in new[] { (s1, e1), (s1, e2), (s2, e1), (s2, e2) })
		{
			var path = new List<Vector3> { from };
			if (from != start)
			{
				path.Add(start);
			}

			path.Add(ts);
			SampleCircleArc(ts, te, c, r, start.Y, end.Y, path);
			path.Add(te);
			if (end != to)
			{
				path.Add(end);
			}

			path.Add(to);

			// only keep corridors whose straight legs stay outside the disc
			var ok = true;
			for (var i = 1; i < path.Count; ++i)
			{
				if (SegmentViolatesAvoid(path[i - 1], path[i]))
				{
					ok = false;
					break;
				}
			}
			if (!ok)
			{
				continue;
			}

			var len = 0f;
			for (var i = 1; i < path.Count; ++i)
			{
				len += (path[i] - path[i - 1]).Length();
			}

			if (len < bestLen)
			{
				bestLen = len;
				best = path;
			}
		}
		return best;
	}

	private Vector3 PushOutOfAvoid(Vector3 p, float r)
	{
		var dx = p.X - _avoidCenter.X;
		var dz = p.Z - _avoidCenter.Z;
		var dSq = dx * dx + dz * dz;
		if (dSq > r * r)
		{
			return p;
		}

		if (dSq < 1e-6f)
		{
			dx = 1;
			dz = 0;
			dSq = 1;
		}
		var scale = (r + Query.MovementTolerance.Precision) / MathF.Sqrt(dSq);
		return new Vector3(_avoidCenter.X + dx * scale, p.Y, _avoidCenter.Z + dz * scale);
	}

	private static bool TryCircleTangentsXZ(Vector3 p, Vector3 c, float r, out Vector3 t1, out Vector3 t2)
	{
		t1 = t2 = default;
		var dx = p.X - c.X;
		var dz = p.Z - c.Z;
		var dSq = dx * dx + dz * dz;
		if (dSq <= r * r)
		{
			return false;
		}

		var inv = r * r / dSq;
		var h = r * MathF.Sqrt(dSq - r * r) / dSq;
		var mx = c.X + inv * dx;
		var mz = c.Z + inv * dz;
		t1 = new Vector3(mx - h * dz, p.Y, mz + h * dx);
		t2 = new Vector3(mx + h * dz, p.Y, mz - h * dx);
		return true;
	}

	private static void SampleCircleArc(Vector3 from, Vector3 to, Vector3 c, float r, float y0, float y1, List<Vector3> path)
	{
		var a0 = MathF.Atan2(from.Z - c.Z, from.X - c.X);
		var a1 = MathF.Atan2(to.Z - c.Z, to.X - c.X);
		var dccw = a1 - a0;
		while (dccw < 0)
		{
			dccw += MathF.PI * 2;
		}

		var dcw = dccw - MathF.PI * 2;
		var delta = MathF.Abs(dcw) < dccw ? dcw : dccw;
		// keep chords outside the avoid radius: r*cos(δ/2) >= r/1.02 -> δ ~< 22°, use 15°
		var steps = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(delta) / (MathF.PI / 12)));
		for (var i = 1; i < steps; ++i)
		{
			var t = (float)i / steps;
			var a = a0 + delta * t;
			path.Add(new Vector3(c.X + r * MathF.Cos(a), y0 + (y1 - y0) * t, c.Z + r * MathF.Sin(a)));
		}
	}

	private ulong VoxelAt(Vector3 p)
	{
		var (voxel, empty) = _volume.FindLeafVoxel(p);
		if (empty)
		{
			return voxel;
		}

		return VoxelSearch.FindNearestEmptyVoxel(_volume, p, new Vector3(5, 5, 5));
	}

	private bool SegmentViolatesAvoid(Vector3 a, Vector3 b)
	{
		return _avoidRadius > 0 && Query.NavmeshQuery.SegmentEntersAvoid(a, b, _avoidCenter, _avoidRadius);
	}

	public void Start(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, float range = 0, float randomnessMultiplier = 1f)
	{
		_nodeLookup.Clear(MaxRetainedLookup);
		_nodes.Clear();
		if (_nodes.Capacity > 32768)
		{
			_nodes.Capacity = 4096;
		}
		_openList.Clear();
		if (_openList.Capacity > 4096)
		{
			_openList.Capacity = 1024;
		}
		_neighbourBuffer.Clear();
		if (_neighbourBuffer.Capacity > 1024)
		{
			_neighbourBuffer.Capacity = 256;
		}
		_bestNodeIndex = 0;
		_arrival = null;
		_goalRange = range;
		if (fromVoxel == VoxelMap.InvalidVoxel || (range <= 0 && toVoxel == VoxelMap.InvalidVoxel))
		{
			_logError?.Invoke($"Bad input cells: {fromVoxel:X} -> {toVoxel:X}");
			return;
		}

		_goalVoxel = toVoxel;
		_goalPos = toPos;
		_randomnessMultiplier = randomnessMultiplier;

		_nodes.Add(new() { HScore = HeuristicDistance(fromVoxel, fromPos), Voxel = fromVoxel, ParentIndex = 0, OpenHeapIndex = -1, Position = fromPos, Closed = false, NeedsLoSCheck = false }); // start's parent is self
		_nodeLookup.Add(fromVoxel, 0);
		AddToOpen(0);
	}

	public void Execute(CancellationToken cancel, int maxSteps = 1000000)
	{
		for (var i = 0; i < maxSteps; ++i)
		{
			if (!ExecuteStep())
			{
				return;
			}

			if ((i & 0x3ff) == 0)
			{
				cancel.ThrowIfCancellationRequested();
			}
		}
	}

	// returns whether search is to be terminated; on success, _bestNodeIndex holds the goal (or closest visited node)
	public bool ExecuteStep()
	{
		if (_openList.Count == 0)
		{
			return false;
		}

		var curNodeIndex = PopMinOpen();
		var (fellBack, valid, neighboursCollected) = SetVertex(curNodeIndex);

		var nodeSpan = NodeSpan;
		ref var curNode = ref nodeSpan[curNodeIndex];
		if (!valid)
		{
			curNode.GScore = float.MaxValue;
			return true;
		}
		if (fellBack && _openList.Count > 0 && HeapLess(ref nodeSpan[_openList[0]], ref curNode))
		{
			AddToOpen(curNodeIndex);
			return true;
		}
		curNode.Closed = true;

		if (curNode.HScore < nodeSpan[_bestNodeIndex].HScore)
		{
			_bestNodeIndex = curNodeIndex;
		}

		if (TryFinish(curNode, out var arrival))
		{
			_arrival = arrival;
			_bestNodeIndex = curNodeIndex;
			return false;
		}

		var curVoxel = curNode.Voxel;
		var neighbours = _neighbourBuffer;
		if (!neighboursCollected)
		{
			CollectNeighbours(curVoxel, neighbours);
		}
		for (var i = 0; i < neighbours.Count; ++i)
		{
			VisitNeighbour(curNodeIndex, neighbours[i]);
		}

		return true;
	}

	private bool TryFinish(in Node node, out Vector3 arrival)
	{
		arrival = _goalPos;
		if (_goalRange <= 0)
		{
			return node.Voxel == _goalVoxel && !SegmentViolatesAvoid(node.Position, arrival);
		}

		if (Vector3.Distance(node.Position, _goalPos) <= _goalRange)
		{
			arrival = node.Position;
			return true;
		}

		var nearest = VoxelSearch.FindClosestVoxelPoint(_volume, node.Voxel, _goalPos, 0);
		if (Vector3.Distance(nearest, _goalPos) > _goalRange)
		{
			return false;
		}

		if (_volume.FindLeafVoxel(nearest).voxel != node.Voxel)
		{
			nearest = VoxelSearch.FindClosestVoxelPoint(_volume, node.Voxel, _goalPos, 0.0001f);
		}

		if (Vector3.Distance(nearest, _goalPos) > _goalRange)
		{
			return false;
		}

		var outside = node.Position;
		arrival = nearest;
		for (var i = 0; i < 20; ++i)
		{
			var mid = (outside + arrival) * 0.5f;
			if (Vector3.Distance(mid, _goalPos) <= _goalRange)
			{
				arrival = mid;
			}
			else
			{
				outside = mid;
			}
		}
		return !SegmentViolatesAvoid(node.Position, arrival);
	}

	// Lazy Theta* vertex validation: verify optimistic grandparent LoS on pop; if blocked, fall back to best closed neighbor
	private (bool fellBack, bool valid, bool neighboursCollected) SetVertex(int nodeIndex)
	{
		var nodeSpan = NodeSpan;
		ref var node = ref nodeSpan[nodeIndex];
		if (!node.NeedsLoSCheck)
		{
			return (false, true, false);
		}

		node.NeedsLoSCheck = false;
		if (node.ParentIndex == nodeIndex)
		{
			return (false, true, false);
		}

		ref var parent = ref nodeSpan[node.ParentIndex];
		var hasLoS = !SegmentViolatesAvoid(parent.Position, node.Position)
			&& VoxelSearch.LineOfSight(_volume, parent.Voxel, node.Voxel, parent.Position, node.Position);

		if (hasLoS)
		{
			return (false, true, false);
		}

		var neighbours = _neighbourBuffer;
		CollectNeighbours(node.Voxel, neighbours);

		var bestParent = -1;
		var bestG = float.MaxValue;
		Vector3 bestPos = default;

		for (var i = 0; i < neighbours.Count; ++i)
		{
			var nVoxel = neighbours[i];
			if (!_nodeLookup.TryGetValue(nVoxel, out var neiIdx) || neiIdx == nodeIndex)
			{
				continue;
			}

			ref var nei = ref nodeSpan[neiIdx];
			if (!nei.Closed)
			{
				continue;
			}

			if (!TryEnterNeighbour(nei, node.Voxel, out var enterPos))
			{
				continue;
			}

			if ((_avoidRadius > 0 && node.Voxel != _goalVoxel && FlatDistSq(enterPos) < _minAvoidDistSq)
				|| SegmentViolatesAvoid(nei.Position, enterPos))
			{
				continue;
			}

			var dist = (nei.Position - enterPos).Length();
			var g = nei.GScore + dist + 0.2f * MathF.Abs(nei.Position.Y - enterPos.Y);
			if (g < bestG)
			{
				bestG = g;
				bestParent = neiIdx;
				bestPos = enterPos;
			}
		}

		if (bestParent < 0)
		{
			return (true, false, true);
		}

		node.ParentIndex = bestParent;
		node.GScore = bestG;
		node.Position = bestPos;
		node.HScore = HeuristicDistance(node.Voxel, bestPos);
		return (true, true, true);
	}

	private List<(ulong voxel, Vector3 p)> BuildPathToVisitedNode(int nodeIndex)
	{
		var res = new List<(ulong voxel, Vector3 p)>();
		if (nodeIndex < _nodes.Count)
		{
			var nodeSpan = NodeSpan;
			ref var lastNode = ref nodeSpan[nodeIndex];
			if (_arrival is { } arrival && arrival != lastNode.Position)
			{
				res.Add((lastNode.Voxel, arrival));
			}

			res.Add((lastNode.Voxel, lastNode.Position));
			while (nodeSpan[nodeIndex].ParentIndex != nodeIndex)
			{
				ref var prevNode = ref nodeSpan[nodeIndex];
				var nextIndex = prevNode.ParentIndex;
				ref var nextNode = ref nodeSpan[nextIndex];
				res.Add((nextNode.Voxel, nextNode.Position));
				nodeIndex = nextIndex;
			}
			res.Reverse();
		}
		return res;
	}

	private void CollectNeighbours(ulong voxel, List<ulong> result)
	{
		result.Clear();
		_volume.CollectNeighbours(voxel, 0, -1, 0, result);
		_volume.CollectNeighbours(voxel, 0, +1, 0, result);
		_volume.CollectNeighbours(voxel, -1, 0, 0, result);
		_volume.CollectNeighbours(voxel, +1, 0, 0, result);
		_volume.CollectNeighbours(voxel, 0, 0, -1, result);
		_volume.CollectNeighbours(voxel, 0, 0, +1, result);
	}

	private bool TryEnterNeighbour(in Node parent, ulong voxel, out Vector3 position)
	{
		var mustReachGoal = _avoidRadius > 0 && voxel == _goalVoxel && _goalRange <= 0;
		if (mustReachGoal && !SegmentViolatesAvoid(parent.Position, _goalPos)
			&& VoxelSearch.LineOfSight(_volume, parent.Voxel, voxel, parent.Position, _goalPos))
		{
			position = _goalPos;
			return true;
		}

		position = VoxelSearch.FindClosestVoxelPoint(_volume, voxel, parent.Position);
		if ((!mustReachGoal || !SegmentViolatesAvoid(position, _goalPos))
			&& VoxelSearch.LineOfSight(_volume, parent.Voxel, voxel, parent.Position, position))
		{
			return true;
		}

		var (aMin, aMax) = _volume.VoxelBounds(parent.Voxel, 0);
		var (bMin, bMax) = _volume.VoxelBounds(voxel, 0);
		var faceCenter = (Vector3.Max(aMin, bMin) + Vector3.Min(aMax, bMax)) * 0.5f;
		position = VoxelSearch.FindClosestVoxelPoint(_volume, voxel, faceCenter);
		return (!mustReachGoal || !SegmentViolatesAvoid(position, _goalPos))
			&& VoxelSearch.LineOfSight(_volume, parent.Voxel, voxel, parent.Position, position);
	}

	private void VisitNeighbour(int parentIndex, ulong nodeVoxel)
	{
		var nodeSpan = NodeSpan;
		ref var parentNode = ref nodeSpan[parentIndex];
		var exists = _nodeLookup.TryGetValue(nodeVoxel, out var nodeIndex);
		if (exists && nodeSpan[nodeIndex].Closed)
		{
			return;
		}
		if (!TryEnterNeighbour(parentNode, nodeVoxel, out var enterPos))
		{
			return;
		}

		// hard-avoid: reject if enter point is closer than allowed (goal always allowed so we can reach the boundary)
		if (_avoidRadius > 0 && nodeVoxel != _goalVoxel && FlatDistSq(enterPos) < _minAvoidDistSq)
		{
			return;
		}

		if (!exists)
		{
			// first time we're visiting this node, calculate heuristic
			nodeIndex = _nodes.Count;
			_nodeLookup.Add(nodeVoxel, nodeIndex);
			_nodes.Add(new() { GScore = float.MaxValue, HScore = float.MaxValue, Voxel = nodeVoxel, ParentIndex = parentIndex, OpenHeapIndex = -1 });
		}

		nodeSpan = NodeSpan;
		parentNode = ref nodeSpan[parentIndex];
		var nodeG = CalculateGScore(ref parentNode, enterPos, ref parentIndex, out var needsLoS);
		if (!needsLoS && SegmentViolatesAvoid(parentNode.Position, enterPos))
		{
			return;
		}

		ref var curNode = ref nodeSpan[nodeIndex];
		if (nodeG + 0.00001f < curNode.GScore)
		{
			// new path is better
			curNode.GScore = nodeG;
			curNode.HScore = HeuristicDistance(nodeVoxel, enterPos);
			curNode.ParentIndex = parentIndex;
			curNode.Position = enterPos;
			curNode.NeedsLoSCheck = needsLoS;
			AddToOpen(nodeIndex);
		}
	}

	private readonly Random _rng = new();
	private float CalculateGScore(ref Node parent, Vector3 destPos, ref int parentIndex, out bool needsLoS)
	{
		float baseDistance;
		float parentBaseG;
		Vector3 fromPos;
		needsLoS = false;

		if (_useRaycast)
		{
			var grandParentIndex = parent.ParentIndex;
			if (grandParentIndex != parentIndex)
			{
				ref var grandParentNode = ref NodeSpan[grandParentIndex];
				var distanceSquared = (grandParentNode.Position - destPos).LengthSquared();
				if (!SegmentViolatesAvoid(grandParentNode.Position, destPos))
				{
					parentIndex = grandParentIndex;
					baseDistance = MathF.Sqrt(distanceSquared);
					parentBaseG = grandParentNode.GScore;
					fromPos = grandParentNode.Position;
					needsLoS = true;
				}
				else
				{
					baseDistance = (parent.Position - destPos).Length();
					parentBaseG = parent.GScore;
					fromPos = parent.Position;
				}
			}
			else
			{
				baseDistance = (parent.Position - destPos).Length();
				parentBaseG = parent.GScore;
				fromPos = parent.Position;
			}
		}
		else
		{
			baseDistance = (parent.Position - destPos).Length();
			parentBaseG = parent.GScore;
			fromPos = parent.Position;
		}

		var randomFactor = _randomnessMultiplier > 0 ? (float)_rng.NextDouble() * _randomnessMultiplier * (baseDistance * 0.1f) : 0f;
		var verticalDifference = MathF.Abs(fromPos.Y - destPos.Y);
		var verticalPenalty = 0.2f * verticalDifference;

		return parentBaseG + baseDistance + randomFactor + verticalPenalty;
	}

	private float FlatDistSq(Vector3 p)
	{
		var dx = p.X - _avoidCenter.X;
		var dz = p.Z - _avoidCenter.Z;
		return dx * dx + dz * dz;
	}

	private float HeuristicDistance(ulong nodeVoxel, Vector3 v)
	{
		return _goalRange > 0 || nodeVoxel != _goalVoxel
			? ((v - _goalPos).Length() + 0.2f * MathF.Abs(v.Y - _goalPos.Y)) * HeuristicWeight
			: 0;
	}

	private void AddToOpen(int nodeIndex)
	{
		ref var node = ref NodeSpan[nodeIndex];
		if (node.OpenHeapIndex < 0)
		{
			node.OpenHeapIndex = _openList.Count;
			_openList.Add(nodeIndex);
			PercolateUp(node.OpenHeapIndex);
			return;
		}

		var index = node.OpenHeapIndex;
		if (index > 0 && HeapLess(ref node, ref NodeSpan[_openList[(index - 1) >> 1]]))
		{
			PercolateUp(index);
		}
		else
		{
			PercolateDown(index);
		}
	}

	// remove first (minimal) node from open heap and mark as closed
	private int PopMinOpen()
	{
		var nodeSpan = NodeSpan;
		var nodeIndex = _openList[0];
		_openList[0] = _openList[_openList.Count - 1];
		_openList.RemoveAt(_openList.Count - 1);
		nodeSpan[nodeIndex].OpenHeapIndex = -1;
		if (_openList.Count > 0)
		{
			nodeSpan[_openList[0]].OpenHeapIndex = 0;
			PercolateDown(0);
		}
		return nodeIndex;
	}

	private void PercolateUp(int heapIndex)
	{
		var nodeSpan = NodeSpan;
		var nodeIndex = _openList[heapIndex];
		var parent = (heapIndex - 1) >> 1;
		while (heapIndex > 0 && HeapLess(ref nodeSpan[nodeIndex], ref nodeSpan[_openList[parent]]))
		{
			_openList[heapIndex] = _openList[parent];
			nodeSpan[_openList[heapIndex]].OpenHeapIndex = heapIndex;
			heapIndex = parent;
			parent = (heapIndex - 1) >> 1;
		}
		_openList[heapIndex] = nodeIndex;
		nodeSpan[nodeIndex].OpenHeapIndex = heapIndex;
	}

	private void PercolateDown(int heapIndex)
	{
		var nodeSpan = NodeSpan;
		var nodeIndex = _openList[heapIndex];
		var maxSize = _openList.Count;
		while (true)
		{
			var child1 = (heapIndex << 1) + 1;
			if (child1 >= maxSize)
			{
				break;
			}

			var child2 = child1 + 1;
			if (child2 == maxSize || HeapLess(ref nodeSpan[_openList[child1]], ref nodeSpan[_openList[child2]]))
			{
				if (HeapLess(ref nodeSpan[_openList[child1]], ref nodeSpan[nodeIndex]))
				{
					_openList[heapIndex] = _openList[child1];
					nodeSpan[_openList[heapIndex]].OpenHeapIndex = heapIndex;
					heapIndex = child1;
				}
				else
				{
					break;
				}
			}
			else if (HeapLess(ref nodeSpan[_openList[child2]], ref nodeSpan[nodeIndex]))
			{
				_openList[heapIndex] = _openList[child2];
				nodeSpan[_openList[heapIndex]].OpenHeapIndex = heapIndex;
				heapIndex = child2;
			}
			else
			{
				break;
			}
		}
		_openList[heapIndex] = nodeIndex;
		nodeSpan[nodeIndex].OpenHeapIndex = heapIndex;
	}

	private bool HeapLess(ref Node nodeL, ref Node nodeR)
	{
		var fl = nodeL.GScore + nodeL.HScore;
		var fr = nodeR.GScore + nodeR.HScore;
		if (fl < fr)
		{
			return true;
		}
		else if (fr < fl)
		{
			return false;
		}
		else
		{
			return nodeL.GScore > nodeR.GScore; // tie-break towards larger g-values
		}
	}
}
