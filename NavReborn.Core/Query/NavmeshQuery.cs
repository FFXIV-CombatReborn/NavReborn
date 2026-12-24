using NavReborn.Core.Mesh;
using NavReborn.Core.Utils;
using NavReborn.Core.Volume;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Threading;
using Timer = NavReborn.Core.Utils.Timer;

namespace NavReborn.Core.Query;

public class NavmeshQuery
{
	private const float DefaultPolyExtent = 5;
	private const int MaxPocketVoxels = 64;

	public class GoalRadiusHeuristic(float tolerance) : INavQueryHeuristic
	{
		float INavQueryHeuristic.GetCost(Vector3 neighbourPos, Vector3 endPos)
		{
			var dist = Vector3.Distance(neighbourPos, endPos);
			return dist <= tolerance ? -1 : dist * DefaultNavQueryHeuristic.HScale;
		}
	}

	// a link whose start->end edge TeleportAwareFilter makes cheaper than ordinary movement
	public readonly record struct DiscountedLink(Vector3 Start, Vector3 End, float Cost);

	// admissible and consistent lower bound on the remaining TeleportAwareFilter cost: the cheapest route in a relaxed world where you can move in a straight
	// line anywhere at the normal cost, and take any discounted link at its real cost; with no links nearby this is just the normal cost of the straight line
	public sealed class SharedLinkData(DiscountedLink[] links, float[] pairCost)
	{
		public readonly DiscountedLink[] Links = links;
		public readonly float[] PairCost = pairCost; // length n*n: cost to traverse link i then walk from i.End to j.Start
	}

	public static SharedLinkData BuildLinkData(NavMesh mesh)
	{
		var links = FindDiscountedLinks(mesh);
		var n = links.Length;
		var pairCost = n > 0 ? new float[n * n] : [];
		const float costPerYalm = TeleportAwareFilter.NormalCostMultiplier * DefaultNavQueryHeuristic.HScale;
		for (var i = 0; i < n; ++i)
		{
			var baseCost = links[i].Cost * DefaultNavQueryHeuristic.HScale;
			for (var j = 0; j < n; ++j)
			{
				pairCost[i * n + j] = baseCost + costPerYalm * Vector3.Distance(links[i].End, links[j].Start);
			}
		}
		return new(links, pairCost);
	}

	public sealed class LinkAwareHeuristic : INavQueryHeuristic
	{
		private const float CostPerYalm = TeleportAwareFilter.NormalCostMultiplier * DefaultNavQueryHeuristic.HScale;
		private const float InvCostPerYalm = 1f / CostPerYalm;

		private readonly DiscountedLink[] _links;
		private readonly float[] _pairCost;
		private readonly float[] _costViaLink;
		private readonly bool[] _settled;
		private readonly Vector3[] _sortedStarts;
		private readonly float[] _sortedCosts;
		private float _goalTolerance;

		public LinkAwareHeuristic(SharedLinkData data)
		{
			_links = data.Links;
			_pairCost = data.PairCost;
			var n = _links.Length;
			_costViaLink = n > 0 ? new float[n] : [];
			_settled = n > 0 ? new bool[n] : [];
			_sortedStarts = n > 0 ? new Vector3[n] : [];
			_sortedCosts = n > 0 ? new float[n] : [];
		}

		public void Prepare(Vector3 goal, float goalTolerance)
		{
			_goalTolerance = goalTolerance;
			var n = _links.Length;
			if (n == 0)
			{
				return;
			}

			for (var i = 0; i < n; ++i)
			{
				_costViaLink[i] = _links[i].Cost * DefaultNavQueryHeuristic.HScale + CostPerYalm * Vector3.Distance(_links[i].End, goal);
				_settled[i] = false;
			}

			for (var iter = 0; iter < n; ++iter)
			{
				var best = -1;
				for (var i = 0; i < n; ++i)
				{
					if (!_settled[i] && (best < 0 || _costViaLink[i] < _costViaLink[best]))
					{
						best = i;
					}
				}

				_settled[best] = true;
				var bestCost = _costViaLink[best];
				for (var i = 0; i < n; ++i)
				{
					if (!_settled[i])
					{
						var viaBest = _pairCost[i * n + best] + bestCost;
						if (viaBest < _costViaLink[i])
						{
							_costViaLink[i] = viaBest;
						}
					}
				}
			}

			for (var i = 0; i < n; ++i)
			{
				var cost = _costViaLink[i];
				var start = _links[i].Start;
				var pos = i;
				while (pos > 0 && _sortedCosts[pos - 1] > cost)
				{
					_sortedCosts[pos] = _sortedCosts[pos - 1];
					_sortedStarts[pos] = _sortedStarts[pos - 1];
					--pos;
				}
				_sortedCosts[pos] = cost;
				_sortedStarts[pos] = start;
			}
		}

		public bool CanAnyLinkBeat(float directDist) => _sortedCosts.Length > 0 && _sortedCosts[0] < CostPerYalm * directDist;

		public float GetCost(Vector3 neighbourPos, Vector3 endPos)
		{
			var direct = Vector3.Distance(neighbourPos, endPos);
			if (_goalTolerance > 0 && direct <= _goalTolerance)
			{
				return -1;
			}

			var best = CostPerYalm * direct;
			for (var i = 0; i < _sortedCosts.Length && _sortedCosts[i] < best; ++i)
			{
				var maxWalk = (best - _sortedCosts[i]) * InvCostPerYalm;
				var dSq = Vector3.DistanceSquared(neighbourPos, _sortedStarts[i]);
				if (dSq < maxWalk * maxWalk)
				{
					var viaLink = CostPerYalm * MathF.Sqrt(dSq) + _sortedCosts[i];
					if (viaLink < best)
					{
						best = viaLink;
					}
				}
			}

			return best;
		}
	}

	private static DiscountedLink[] FindDiscountedLinks(NavMesh mesh)
	{
		var links = new List<DiscountedLink>();
		for (var t = 0; t < mesh.GetMaxTiles(); ++t)
		{
			var tile = mesh.GetTile(t);
			var data = tile.Data;
			if (data == null)
			{
				continue;
			}

			for (var p = 0; p < data.Header.PolyCount; ++p)
			{
				ref readonly var poly = ref data.Polys[p];
				var area = (Navmesh.AreaId)poly.Area;
				var multiplier = TeleportAwareFilter.LinkCostMultiplier(area);
				if (multiplier >= TeleportAwareFilter.NormalCostMultiplier || poly.VertCount == 0)
				{
					continue;
				}

				var start = data.Verts[data.PolyVerts[poly.DataOffset]];
				for (var k = tile.PolyLinks[p]; k != NavMesh.NullLink; k = tile.Links[k].Next)
				{
					mesh.GetTileAndPolyByRefUnsafe(tile.Links[k].Ref, out var endTile, out var endPolyIdx);
					var endData = endTile.Data!;
					ref readonly var endPoly = ref endData.Polys[endPolyIdx];
					if ((Navmesh.AreaId)endPoly.Area == (area | Navmesh.AreaId.Endpoint) && endPoly.VertCount > 0)
					{
						var end = endData.Verts[endData.PolyVerts[endPoly.DataOffset]];
						links.Add(new(start, end, Vector3.Distance(start, end) * multiplier));
					}
				}
			}
		}
		return links.ToArray();
	}

	public class TeleportAwareFilter : INavQueryFilter
	{
		// cost per yalm of ordinary movement; only the edge from a link's start point to its endpoint can be cheaper
		public const float NormalCostMultiplier = 10f;

		public static float LinkCostMultiplier(Navmesh.AreaId linkArea) => linkArea switch
		{
			Navmesh.AreaId.Warp => 1,
			Navmesh.AreaId.ClientPath => 3,
			Navmesh.AreaId.Shortcut => 8,
			_ => NormalCostMultiplier
		};

		public float GetCost(Vector3 pa, Vector3 pb,
			long prevRef, NavTile? prevTile, int prevPolyIdx,
			long curRef, NavTile curTile, int curPolyIdx,
			long nextRef, NavTile? nextTile, int nextPolyIdx)
		{
			var cst = Vector3.Distance(pa, pb);
			var curArea = (Navmesh.AreaId)curTile.Data!.Polys[curPolyIdx].Area;
			var nextArea = (Navmesh.AreaId)(nextTile?.Data?.Polys[nextPolyIdx].Area ?? 0);
			var costMulti = (curArea ^ nextArea) == Navmesh.AreaId.Endpoint ? LinkCostMultiplier(curArea) : NormalCostMultiplier;
			return cst * costMulti;
		}

		public virtual bool PassFilter(long polyRef, NavTile tile, int polyIdx) => true;
	}

	public class FloodFillAwareFilter : TeleportAwareFilter
	{
		public override bool PassFilter(long polyRef, NavTile tile, int polyIdx)
		{
			return (tile.Data!.Polys[polyIdx].Flags & Navmesh.FLAG_UNREACHABLE) == 0;
		}
	}

	private sealed class RangedAvoidFilter(AvoidRadiusFilter avoid, HashSet<long> goals) : TeleportAwareFilter
	{
		public override bool PassFilter(long polyRef, NavTile tile, int polyIdx)
			=> goals.Contains(polyRef) || avoid.PassFilter(polyRef, tile, polyIdx);
	}

	public class AvoidRadiusFilter(Vector3 center, float radius) : TeleportAwareFilter
	{
		internal bool ExcludesGoal(Vector3 from, Vector3 to, float range) => GoalInsideAvoid(from, to, range, _center, MathF.Sqrt(_radiusSq));

		internal bool TryApproach(NavMeshQueryEngine query, long poly, Vector3 from, Vector3 target, float range, ref Vector3 endpoint)
		{
			if (!ExcludesGoal(from, endpoint, 0))
			{
				return true;
			}

			if (TryApproachFrom(query, poly, from, target, range, from, ref endpoint))
			{
				return true;
			}

			var outward = target - _center;
			outward.Y = 0;
			return outward.LengthSquared() > 0 && TryApproachFrom(query, poly, from, target, range,
				target + Vector3.Normalize(outward) * range, ref endpoint);
		}

		private bool TryApproachFrom(NavMeshQueryEngine query, long poly, Vector3 from, Vector3 target, float range, Vector3 directionPoint, ref Vector3 endpoint)
		{
			if (!query.ClosestPointOnPoly(poly, directionPoint, out var approach, out _))
			{
				return false;
			}
			var inside = endpoint;
			if (Vector3.DistanceSquared(approach, target) <= range * range)
			{
				inside = approach;
			}
			else
			{
				for (var i = 0; i < 20; ++i)
				{
					var mid = (approach + inside) * 0.5f;
					if (!query.ClosestPointOnPoly(poly, mid, out var projected, out _))
					{
						return false;
					}
					if (Vector3.DistanceSquared(projected, target) <= range * range)
					{
						inside = projected;
					}
					else
					{
						approach = projected;
					}
				}
			}
			if (ExcludesGoal(from, inside, 0))
			{
				return false;
			}
			endpoint = inside;
			return true;
		}

		internal List<Waypoint> ValidatePath(NavmeshQuery query, Vector3 from, List<Waypoint> path, CancellationToken cancel)
		{
			var radius = MathF.Sqrt(_radiusSq);
			if (PathClearsAvoid(from, path, _center, radius))
			{
				return path;
			}

			var result = new List<Waypoint>(path.Count);
			for (var i = 0; i < path.Count; ++i)
			{
				cancel.ThrowIfCancellationRequested();
				var start = result.Count == 0 ? from : result[^1].Position;
				if (SegmentEntersAvoid(start, path[i].Position, _center, radius))
				{
					if (result.Count > 0 && !PathSmoother.IsPlainArea(result[^1].Type))
					{
						return [];
					}
					while (i < path.Count && PathSmoother.IsPlainArea(path[i].Type) && ExcludesGoal(start, path[i].Position, 0))
					{
						++i;
					}
					if (i == path.Count || !PathSmoother.IsPlainArea(path[i].Type)
						|| !TryDetour(query, start, path[i].Position, radius, result, cancel))
					{
						return [];
					}
				}
				result.Add(path[i]);
			}
			return PathClearsAvoid(from, result, _center, radius) ? result : [];
		}

		private bool TryDetour(NavmeshQuery query, Vector3 start, Vector3 end, float radius, List<Waypoint> result, CancellationToken cancel)
		{
			var startPoly = query.FindSurfacePoly(start, DefaultPolyExtent, true);
			if (startPoly == 0)
			{
				return false;
			}
			var startAngle = MathF.Atan2(start.Z - _center.Z, start.X - _center.X);
			var endAngle = MathF.Atan2(end.Z - _center.Z, end.X - _center.X);
			var shortArc = MathF.IEEERemainder(endAngle - startAngle, MathF.Tau);
			var clearance = MovementTolerance.DetourRadius(radius);
			var original = result.Count;
			foreach (var arc in new[] { shortArc, shortArc - MathF.CopySign(MathF.Tau, shortArc) })
			{
				var steps = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(arc) / (MathF.PI / 12)));
				var poly = startPoly;
				var prev = start;
				for (var i = 0; i <= steps + 1; ++i)
				{
					cancel.ThrowIfCancellationRequested();
					var angle = startAngle + arc * i / steps;
					var last = i > steps;
					var p = last ? end : new Vector3(_center.X + clearance * MathF.Cos(angle), prev.Y, _center.Z + clearance * MathF.Sin(angle));
					var corridor = query._raycastScratch;
					if (SegmentEntersAvoid(prev, p, _center, radius)
						|| !query.MeshQuery.Raycast(poly, prev, p, query._filter, out var t, corridor) || t < 1 || corridor.Count == 0
						|| !query.MeshQuery.ClosestPointOnPoly(corridor[^1], p, out var projected, out _)
						|| MathF.Abs(projected.X - p.X) > 0.001f || MathF.Abs(projected.Z - p.Z) > 0.001f)
					{
						break;
					}
					if (last)
					{
						if (MathF.Abs(projected.Y - end.Y) <= 0.5f)
						{
							return true;
						}
						break;
					}
					poly = corridor[^1];
					prev = projected;
					result.Add(new(projected));
				}
				result.RemoveRange(original, result.Count - original);
			}
			return false;
		}

		private readonly Vector3 _center = center;
		private readonly float _radiusSq = radius * radius;
		private readonly float _minX = center.X - radius;
		private readonly float _maxX = center.X + radius;
		private readonly float _minZ = center.Z - radius;
		private readonly float _maxZ = center.Z + radius;

		public override bool PassFilter(long polyRef, NavTile tile, int polyIdx)
		{
			var data = tile.Data!;
			ref readonly var h = ref data.Header;
			if (h.BoundsMax.X < _minX || h.BoundsMin.X > _maxX || h.BoundsMax.Z < _minZ || h.BoundsMin.Z > _maxZ)
			{
				return true;
			}

			ref readonly var poly = ref data.Polys[polyIdx];
			var nv = poly.VertCount;
			if (nv == 0)
			{
				return true;
			}

			var verts = nv <= 32 ? stackalloc Vector3[nv] : new Vector3[nv];
			float pMinX = float.MaxValue, pMaxX = float.MinValue, pMinZ = float.MaxValue, pMaxZ = float.MinValue;
			for (var i = 0; i < nv; ++i)
			{
				var v = data.Verts[data.PolyVerts[poly.DataOffset + i]];
				verts[i] = v;
				if (v.X < pMinX)
				{
					pMinX = v.X;
				}

				if (v.X > pMaxX)
				{
					pMaxX = v.X;
				}

				if (v.Z < pMinZ)
				{
					pMinZ = v.Z;
				}

				if (v.Z > pMaxZ)
				{
					pMaxZ = v.Z;
				}
			}

			if (pMaxX < _minX || pMinX > _maxX || pMaxZ < _minZ || pMinZ > _maxZ)
			{
				return true;
			}

			if (NavGeom.PointInPolygon(_center, verts))
			{
				return false;
			}

			for (int i = 0, j = nv - 1; i < nv; j = i++)
			{
				if (NavGeom.DistancePtSegSqr2D(_center, verts[j], verts[i], out _) <= _radiusSq)
				{
					return false;
				}
			}

			return true;
		}
	}

	// true if XZ seg passes closer to center than allowed since you may start from inside 
	public static bool SegmentEntersAvoid(Vector3 from, Vector3 to, Vector3 center, float radius, float toleranceSq = 0)
	{
		var abx = to.X - from.X;
		var abz = to.Z - from.Z;
		var lenSq = abx * abx + abz * abz;
		float t;
		if (lenSq == 0)
		{
			t = 0;
		}
		else
		{
			t = ((center.X - from.X) * abx + (center.Z - from.Z) * abz) / lenSq;
			t = Math.Clamp(t, 0f, 1f);
		}
		var dx = t == 1 ? to.X - center.X : from.X + abx * t - center.X;
		var dz = t == 1 ? to.Z - center.Z : from.Z + abz * t - center.Z;
		var fromDx = from.X - center.X;
		var fromDz = from.Z - center.Z;
		var minAllowedSq = MathF.Min(radius * radius, fromDx * fromDx + fromDz * fromDz);
		return dx * dx + dz * dz + toleranceSq < minAllowedSq;
	}

	internal static bool GoalInsideAvoid(Vector3 from, Vector3 to, float range, Vector3 center, float radius)
	{
		var start = new Vector2(from.X - center.X, from.Z - center.Z);
		var target = new Vector2(to.X - center.X, to.Z - center.Z);
		var furthest = target.Length() + MathF.Max(range, 0);
		return furthest * furthest < MathF.Min(radius * radius, start.LengthSquared());
	}

	public static bool PathClearsAvoid(Vector3 from, List<Waypoint> path, Vector3 center, float radius)
	{
		foreach (var waypoint in path)
		{
			if (SegmentEntersAvoid(from, waypoint.Position, center, radius))
			{
				return false;
			}

			from = waypoint.Position;
		}
		return true;
	}

	public NavMeshQueryEngine MeshQuery;
	public VoxelPathfind? VolumeQuery;
	private readonly INavQueryFilter _filter = DefaultNavQueryFilter.Default;
	private readonly INavQueryFilter _pathFilter = new TeleportAwareFilter();
	private readonly LinkAwareHeuristic _linkHeuristic;
	private readonly INavQueryFilter _reachableFilter = new FloodFillAwareFilter();
	private readonly List<StraightPathPoint> _straightPathScratch = [];
	private readonly List<long> _intersectScratch = [];
	private readonly HashSet<long> _rangeGoals = [];
	private readonly List<long> _raycastScratch = [];
	private readonly Action<string>? _logDebug;
	private readonly Action<string>? _logError;
	private readonly Func<bool>? _isDebugLogEnabled;

	public void TrimScratchBuffers()
	{
		MeshQuery.TrimScratchBuffers();
		VolumeQuery?.ReleaseSearch();
		_lastPath.Clear();
		_intersectScratch.Clear();
		_rangeGoals.Clear();
		_raycastScratch.Clear();
		_straightPathScratch.Clear();
		if (_rangeGoals.Capacity > 4096)
		{
			_rangeGoals.TrimExcess();
		}
		if (_intersectScratch.Capacity > 4096)
		{
			_intersectScratch.Capacity = 256;
		}
		if (_raycastScratch.Capacity > 4096)
		{
			_raycastScratch.Capacity = 256;
		}
		if (_straightPathScratch.Capacity > 4096)
		{
			_straightPathScratch.Capacity = 256;
		}
		if (_lastPath.Capacity > 4096)
		{
			_lastPath.Capacity = 256;
		}
	}

	public List<long> LastPath => _lastPath;
	private readonly List<long> _lastPath = [];

	public NavmeshQuery(Navmesh navmesh, SharedLinkData? linkData = null, Action<string>? logDebug = null, Action<string>? logError = null, Func<bool>? isDebugLogEnabled = null)
	{
		_logDebug = logDebug;
		_logError = logError;
		_isDebugLogEnabled = isDebugLogEnabled;
		MeshQuery = new(navmesh.Mesh);
		_linkHeuristic = new(linkData ?? BuildLinkData(navmesh.Mesh));
		if (navmesh.Volume != null)
		{
			VolumeQuery = new(navmesh.Volume, logError);
		}
	}

	public List<Waypoint> PathfindMesh(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, INavQueryFilter? filter = null, bool smooth = false, float cornerRadius = 0)
	{
		filter ??= _pathFilter;
		var path = BuildMeshPath(from, to, useRaycast, useStringPulling, range, cancel, filter, smooth, cornerRadius);
		if (filter is not AvoidRadiusFilter avoid || avoid.ExcludesGoal(from, to, range))
		{
			return path;
		}
		var safe = avoid.ValidatePath(this, from, path, cancel);
		if (safe.Count > 0 && (range > 0 ? Vector3.Distance(safe[^1].Position, to) <= range : _lastPath[^1] == FindNearestMeshPoly(to)))
		{
			return safe;
		}
		var retry = BuildMeshPath(from, to, useRaycast, true, range, cancel, avoid, smooth, cornerRadius, true);
		var detour = avoid.ValidatePath(this, from, retry, cancel);
		return detour.Count > 0 && (safe.Count == 0 || Vector3.DistanceSquared(detour[^1].Position, to) < Vector3.DistanceSquared(safe[^1].Position, to)) ? detour : safe;
	}

	private List<Waypoint> BuildMeshPath(Vector3 from, Vector3 to, bool useRaycast, bool useStringPulling, float range, CancellationToken cancel, INavQueryFilter filter, bool smooth, float cornerRadius, bool allowIntersecting = false)
	{
		_lastPath.Clear();
		if (_lastPath.Capacity > 2048)
		{
			_lastPath.Capacity = 256;
		}
		if (range > 0 && Vector3.Distance(from, to) <= range)
		{
			return [new(from)];
		}

		if (filter is AvoidRadiusFilter avoid && avoid.ExcludesGoal(from, to, range))
		{
			return [];
		}
		var startRef = FindNearestMeshPoly(from);
		var endRef = FindNearestMeshPoly(to);
		_logDebug?.Invoke($"[pathfind] poly {startRef:X} -> {endRef:X}");
		if (startRef == 0 || (endRef == 0 && !(range > DefaultPolyExtent)))
		{
			_logError?.Invoke($"Failed to find a path from {from} ({startRef:X}) to {to} ({endRef:X}): failed to find polygon on a mesh");
			return [];
		}

		var timer = Timer.Create();
		INavQueryHeuristic heuristic;
		if (filter is TeleportAwareFilter)
		{
			_linkHeuristic.Prepare(to, range);
			heuristic = _linkHeuristic;
		}
		else
		{
			heuristic = range > 0 ? new GoalRadiusHeuristic(range) : DefaultNavQueryHeuristic.Default;
		}

		if (range > 0 && endRef != 0 && !TryRangePoint(endRef, to, range, out _))
		{
			endRef = 0;
		}

		var rangedAvoid = range > 0 ? filter as AvoidRadiusFilter : null;
		if (allowIntersecting)
		{
			filter = _pathFilter;
		}
		if (endRef != 0 && startRef != endRef && useRaycast && rangedAvoid == null)
		{
			var directDist = Vector3.Distance(from, to);
			if (heuristic is not LinkAwareHeuristic lh || !lh.CanAnyLinkBeat(directDist))
			{
				if (!(MeshQuery.Raycast(startRef, from, to, filter, out var rayT, _lastPath) && rayT >= 1f && _lastPath.Count > 0 && _lastPath[^1] == endRef))
				{
					_lastPath.Clear();
					if (_lastPath.Capacity > 2048)
					{
						_lastPath.Capacity = 256;
					}
				}
			}
		}

		if (_lastPath.Count == 0)
		{
			if (range > 0)
			{
				_rangeGoals.Clear();
				foreach (var candidate in FindIntersectingMeshPolys(to, new(range)))
				{
					cancel.ThrowIfCancellationRequested();
					if (TryRangePoint(candidate, to, range, out var closest)
						&& (rangedAvoid == null || rangedAvoid.TryApproach(MeshQuery, candidate, from, to, range, ref closest)))
					{
						_rangeGoals.Add(candidate);
					}
				}
				if (_rangeGoals.Count == 0)
				{
					return [];
				}
			}
			var searchFilter = rangedAvoid != null && !allowIntersecting ? new RangedAvoidFilter(rangedAvoid, _rangeGoals) : filter;
			MeshQuery.FindPath(startRef, endRef, from, to, searchFilter, heuristic, _lastPath, cancel, range, range > 0 ? _rangeGoals : null);
		}
		if (_lastPath.Count == 0)
		{
			_logError?.Invoke($"Failed to find a path from {from} ({startRef:X}) to {to} ({endRef:X}): failed to find path on mesh");
			return [];
		}
		if (_isDebugLogEnabled?.Invoke() == true)
		{
			_logDebug?.Invoke($"Pathfind took {timer.Value().TotalSeconds:f3}s: {Extensions.JoinHex(_lastPath)}");
		}

		cancel.ThrowIfCancellationRequested();
		if (!(range > 0 && TryRangePoint(_lastPath[^1], to, range, out var endpoint))
			&& !MeshQuery.ClosestPointOnPoly(_lastPath[^1], to, out endpoint, out _))
		{
			return [];
		}

		if (rangedAvoid != null && !rangedAvoid.TryApproach(MeshQuery, _lastPath[^1], from, to, range, ref endpoint))
		{
			return [];
		}
		var reachedEnd = range > 0 ? Vector3.Distance(endpoint, to) <= range : _lastPath[^1] == endRef;
		if (endRef == 0 && !reachedEnd)
		{
			return [];
		}

		if (useStringPulling)
		{
			var straightPath = _straightPathScratch;
			if (!MeshQuery.FindStraightPath(from, endpoint, _lastPath, straightPath, int.MaxValue, endOnSurface: true))
			{
				_logError?.Invoke($"Failed to find a path from {from} ({startRef:X}) to {to} ({endRef:X}): failed to find straight path");
			}

			if (smooth)
			{
				List<PathSmoother.PathPoint> points = new(straightPath.Count + 1);
				for (var i = 0; i < straightPath.Count; ++i)
				{
					var sp = straightPath[i];
					var area = GetAreaId(sp.PolyRef);
					var poly = sp.PolyRef != 0 ? sp.PolyRef : _lastPath[^1];
					var anchor = i == 0 || sp.IsOffMesh || !PathSmoother.IsPlainArea(area);
					points.Add(new(sp.Pos, area, poly, anchor));
				}

				if (points.Count > 0)
				{
					var last = points[^1];
					last.Anchor = true;
					points[^1] = last;
				}
				if (_straightPathScratch.Capacity > 1024)
				{
					_straightPathScratch.Clear();
					_straightPathScratch.Capacity = 256;
				}
				return PathSmoother.SmoothMesh(MeshQuery, filter, points, cornerRadius, cancel);
			}

			var res = new List<Waypoint>(straightPath.Count + 1);
			for (var i = 0; i < straightPath.Count; ++i)
			{
				res.Add(new Waypoint(straightPath[i].Pos, GetAreaId(straightPath[i].PolyRef)));
			}

			if (straightPath.Capacity > 1024)
			{
				straightPath.Clear();
				straightPath.Capacity = 256;
			}

			return res;
		}
		else
		{
			var mesh = MeshQuery.Mesh;
			var centerCount = _lastPath.Count;
			if (rangedAvoid != null && reachedEnd)
			{
				--centerCount;
			}
			if (smooth)
			{
				List<PathSmoother.PathPoint> points = new(_lastPath.Count + 1);
				for (var i = 0; i < centerCount; ++i)
				{
					var poly = _lastPath[i];
					var area = GetAreaId(poly);
					var anchor = i == 0 || IsOffMeshPoly(poly) || !PathSmoother.IsPlainArea(area);
					points.Add(new(mesh.GetPolyCenter(poly), area, poly, anchor));
				}

				if (reachedEnd)
				{
					points.Add(new(endpoint, Navmesh.AreaId.Default, _lastPath[^1], true));
				}
				else if (points.Count > 0)
				{
					var last = points[^1];
					last.Anchor = true;
					points[^1] = last;
				}
				return PathSmoother.SmoothMesh(MeshQuery, filter, points, cornerRadius, cancel);
			}

			var res = new List<Waypoint>(_lastPath.Count + 1);
			for (var i = 0; i < centerCount; ++i)
			{
				res.Add(new Waypoint(mesh.GetPolyCenter(_lastPath[i]), GetAreaId(_lastPath[i])));
			}

			if (reachedEnd)
			{
				res.Add(new(endpoint));
			}
			return res;
		}
	}

	private bool IsOffMeshPoly(long refs)
	{
		return refs != 0
			&& MeshQuery.Mesh.GetTileAndPolyByRef(refs, out var tile, out var polyIdx)
			&& tile.Data!.Polys[polyIdx].IsOffMesh;
	}

	private bool TryRangePoint(long poly, Vector3 target, float range, out Vector3 point)
	{
		point = default;
		if (!MeshQuery.Mesh.GetTileAndPolyByRef(poly, out var tile, out var index) || tile.Data!.Polys[index].IsOffMesh)
		{
			return false;
		}
		if (MeshQuery.ClosestPointOnPoly(poly, target, out point, out _) && Vector3.DistanceSquared(point, target) <= range * range)
		{
			return true;
		}
		return new NavSurface(tile.Data, index).ClosestPoint(target, new(range), out point)
			&& Vector3.DistanceSquared(point, target) <= range * range;
	}

	private Navmesh.AreaId GetAreaId(long refs)
	{
		MeshQuery.Mesh.GetPolyArea(refs, out var area);
		return (Navmesh.AreaId)area;
	}

	public List<Waypoint> PathfindVolume(Vector3 from, Vector3 to, bool useRaycast, CancellationToken cancel, Vector3? avoidCenter = null, float avoidRadius = 0, bool smooth = false, float cornerRadius = 0, float range = 0, float randomnessMultiplier = 1f)
	{
		if (VolumeQuery == null)
		{
			_logError?.Invoke("Nav volume was not built");
			return [];
		}

		if (range > 0 && Vector3.Distance(from, to) <= range)
		{
			return [new(from)];
		}

		var (startVoxel, endVoxel) = SelectFlightVoxels(from, to, ref range);
		_logDebug?.Invoke($"[pathfind] voxel {startVoxel:X} -> {endVoxel:X}");
		if (startVoxel == VoxelMap.InvalidVoxel || (range <= 0 && endVoxel == VoxelMap.InvalidVoxel))
		{
			_logError?.Invoke($"Failed to find a path from {from} ({startVoxel:X}) to {to} ({endVoxel:X}): failed to find empty voxel");
			return [];
		}

		var timer = Timer.Create();
		var voxelPath = VolumeQuery.FindPath(startVoxel, endVoxel, from, to, useRaycast, cancel, avoidCenter, avoidRadius, range, randomnessMultiplier);
		if (voxelPath.Count == 0)
		{
			_logError?.Invoke($"Failed to find a path from {from} ({startVoxel:X}) to {to} ({endVoxel:X}): failed to find path on volume");
			return [];
		}

		var exactEnd = range <= 0 && voxelPath[^1].voxel == endVoxel && VolumeQuery.Volume.FindLeafVoxel(to) == (endVoxel, true)
			&& !(avoidCenter is { } center && avoidRadius > 0 && SegmentEntersAvoid(voxelPath[^1].p, to, center, avoidRadius));
		var logDebug = _isDebugLogEnabled?.Invoke() == true;
		var sb = logDebug ? new StringBuilder() : null;
		if (smooth)
		{
			List<PathSmoother.PathPoint> points = new(voxelPath.Count);
			for (var i = 0; i < voxelPath.Count; ++i)
			{
				var (voxel, p) = voxelPath[i];
				if (sb != null)
				{
					if (i > 0)
					{
						sb.Append(", ");
					}

					sb.Append(p).Append(' ').Append(voxel.ToString("X"));
				}
				points.Add(new(p, Navmesh.AreaId.Default, (long)voxel, i == 0 || i == voxelPath.Count - 1));
			}
			if (sb != null)
			{
				_logDebug?.Invoke($"Pathfind took {timer.Value().TotalSeconds:f3}s: {sb}");
			}

			var smoothed = PathSmoother.SmoothVolume(VolumeQuery.Volume, points, cornerRadius, avoidCenter, avoidRadius, cancel);
			if (exactEnd && smoothed.Count > 0 && (smoothed[^1].Position - to).LengthSquared() > 1e-4f)
			{
				smoothed.Add(new(to));
			}
			if (avoidCenter is not { } avoid || avoidRadius <= 0 || PathClearsAvoid(from, smoothed, avoid, avoidRadius))
			{
				return smoothed;
			}
		}

		var res = new List<Waypoint>(voxelPath.Count + 1);
		for (var i = 0; i < voxelPath.Count; ++i)
		{
			var (voxel, p) = voxelPath[i];
			if (sb != null)
			{
				if (i > 0)
				{
					sb.Append(", ");
				}

				sb.Append(p).Append(' ').Append(voxel.ToString("X"));
			}
			res.Add(new Waypoint(p));
		}
		if (sb != null)
		{
			_logDebug?.Invoke($"Pathfind took {timer.Value().TotalSeconds:f3}s: {sb}");
		}

		if (exactEnd && (res[^1].Position - to).LengthSquared() > 1e-4f)
		{
			res.Add(new(to));
		}
		return avoidCenter is { } obstacle && avoidRadius > 0 && !PathClearsAvoid(from, res, obstacle, avoidRadius) ? [] : res;
	}

	private (ulong Start, ulong End) SelectFlightVoxels(Vector3 from, Vector3 to, ref float range)
	{
		var volume = VolumeQuery!.Volume;
		var start = FindNearestVolumeVoxel(from);
		var end = FindNearestVolumeVoxel(to);
		if (start == VoxelMap.InvalidVoxel || range <= 0 && end == VoxelMap.InvalidVoxel || volume.Regions is not { } regions)
		{
			return (start, end);
		}

		var region = regions.Find(start);
		var endRegion = regions.Find(end);
		if (region == endRegion)
		{
			return (start, end);
		}

		var extent = new Vector3(DefaultPolyExtent);
		if (endRegion != 0 && regions.Size(region) <= MaxPocketVoxels && !volume.FindLeafVoxel(from).empty)
		{
			var outside = VoxelSearch.FindNearestEmptyVoxel(volume, from, extent, endRegion);
			if (outside != VoxelMap.InvalidVoxel)
			{
				return (outside, end);
			}
		}

		var closest = regions.FindClosest(to, region);
		if (range > 0 && Vector3.Distance(VoxelSearch.FindClosestVoxelPoint(volume, closest, to, 0), to) <= range)
		{
			return (start, end);
		}

		range = 0;
		var nearby = VoxelSearch.FindNearestEmptyVoxel(volume, to, extent, region);
		return (start, nearby != VoxelMap.InvalidVoxel ? nearby : closest);
	}

	public NavmeshBitmap? BuildLocalBitmap(Vector3 start, Vector2 center, float pixelSize, int size, CancellationToken cancel)
	{
		cancel.ThrowIfCancellationRequested();
		var p = Vector3.Abs(start);
		if (size is < 1 or > 512 || pixelSize is not (0.25f or 0.5f or 1f or 2f) || size * pixelSize > 320
			|| !float.IsFinite(start.LengthSquared()) || !float.IsFinite(center.LengthSquared())
			|| MathF.Max(p.X, MathF.Max(p.Y, p.Z)) > 32768)
		{
			return null;
		}

		var half = size * pixelSize * 0.5f;
		if (MathF.Abs(start.X - center.X) >= half || MathF.Abs(start.Z - center.Y) >= half)
		{
			return null;
		}

		var seed = FindSurfacePoly(start, 1.5f, true);
		if (seed == 0)
		{
			return null;
		}

		const float halfHeight = 3f;
		var origin = new Vector3(center.X, start.Y, center.Y);
		var candidates = new HashSet<long>(FindIntersectingMeshPolys(origin, new(half, halfHeight, half)));
		if (!candidates.Remove(seed))
		{
			return null;
		}

		var bitmap = new NavmeshBitmap(origin, size, pixelSize, halfHeight);
		var mesh = MeshQuery.Mesh;
		var pending = new Stack<long>();
		pending.Push(seed);
		while (pending.TryPop(out var current))
		{
			cancel.ThrowIfCancellationRequested();
			mesh.GetTileAndPolyByRefUnsafe(current, out var tile, out var index);
			if (tile.Data!.Polys[index].IsOffMesh || !bitmap.RasterizeBounded(tile, index, bitmap.MinBounds, bitmap.MaxBounds))
			{
				continue;
			}
			for (var i = tile.PolyLinks[index]; i != NavMesh.NullLink; i = tile.Links[i].Next)
			{
				var next = tile.Links[i].Ref;
				if (candidates.Remove(next))
				{
					pending.Push(next);
				}
			}
		}
		var x = (int)MathF.Floor((start.X - center.X) / pixelSize + size * 0.5f);
		var z = (int)MathF.Floor((start.Z - center.Y) / pixelSize + size * 0.5f);
		if ((uint)x < size && (uint)z < size)
		{
			bitmap[x, z] = false;
		}
		return bitmap;
	}

	public bool IsPointOnMesh(Vector3 p, float halfExtentY = 5, bool allowUnreachable = true)
	{
		return FindSurfacePoly(p, halfExtentY, allowUnreachable) != 0;
	}

	private long FindSurfacePoly(Vector3 p, float halfExtentY, bool allowUnreachable)
	{
		MeshQuery.FindNearestPoly(p, new(0, halfExtentY, 0), allowUnreachable ? _filter : _reachableFilter, out var poly, out _, out _, constrainPoint: true);
		return poly;
	}

	// returns 0 if not found, otherwise polygon ref
	public long FindNearestMeshPoly(Vector3 p, float halfExtentXZ = DefaultPolyExtent, float halfExtentY = DefaultPolyExtent, bool allowUnreachable = true)
	{
		MeshQuery.FindNearestPoly(p, new(halfExtentXZ, halfExtentY, halfExtentXZ), allowUnreachable ? _filter : _reachableFilter, out var nearestRef, out _, out _);
		return nearestRef;
	}

	public List<long> FindIntersectingMeshPolys(Vector3 p, Vector3 halfExtent, bool allowUnreachable = true)
	{
		MeshQuery.QueryPolygons(p, halfExtent, allowUnreachable ? _filter : _reachableFilter, _intersectScratch);
		return _intersectScratch;
	}

	public Vector3? FindNearestPointOnMeshPoly(Vector3 p, long poly)
	{
		return MeshQuery.ClosestPointOnPoly(poly, p, out var closest, out _) ? closest : null;
	}

	public Vector3? FindNearestPointOnMesh(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5, bool allowUnreachable = true)
	{
		var extent = new Vector3(halfExtentXZ, halfExtentY, halfExtentXZ);
		Vector3? nearest = null;
		var best = float.PositiveInfinity;
		foreach (var poly in FindIntersectingMeshPolys(p, extent, allowUnreachable))
		{
			MeshQuery.Mesh.GetTileAndPolyByRefUnsafe(poly, out var tile, out var index);
			if (new NavSurface(tile.Data!, index).ClosestPoint(p, extent, out var point))
			{
				var distance = Vector3.DistanceSquared(p, point);
				if (distance < best)
				{
					nearest = point;
					best = distance;
				}
			}
		}
		return nearest;
	}

	public bool HasLineOfSightOnMesh(Vector3 from, Vector3 to, bool allowUnreachable = true)
	{
		var startRef = FindSurfacePoly(from, 5, allowUnreachable);
		var endRef = FindSurfacePoly(to, 5, allowUnreachable);
		if (startRef == 0 || endRef == 0)
		{
			return false;
		}

		if (startRef == endRef)
		{
			return true;
		}

		var hit = MeshQuery.Raycast(startRef, from, to, allowUnreachable ? _filter : _reachableFilter, out var rayT, _raycastScratch);
		var clear = hit && rayT >= 1f && _raycastScratch.Count > 0 && _raycastScratch[^1] == endRef;
		if (_raycastScratch.Capacity > 1024)
		{
			_raycastScratch.Clear();
			_raycastScratch.Capacity = 256;
		}
		return clear;
	}

	// finds the point on the mesh within specified x/z tolerance and with largest Y that is still smaller than p.Y
	public Vector3? FindPointOnFloor(Vector3 p, float halfExtentXZ = 5, bool allowUnreachable = true)
	{
		var polys = FindIntersectingMeshPolys(p, new(halfExtentXZ, 2048, halfExtentXZ), allowUnreachable);
		Vector3? best = null;
		for (var i = 0; i < polys.Count; ++i)
		{
			var pt = FindNearestPointOnMeshPoly(p, polys[i]);
			if (pt is { } v && v.Y <= p.Y && MathF.Abs(v.X - p.X) <= halfExtentXZ && MathF.Abs(v.Z - p.Z) <= halfExtentXZ
				&& (best == null || v.Y > best.Value.Y))
			{
				best = v;
			}
		}
		if (_intersectScratch.Capacity > 1024)
		{
			_intersectScratch.Clear();
			_intersectScratch.Capacity = 256;
		}
		return best;
	}

	// returns VoxelMap.InvalidVoxel if not found, otherwise voxel index
	public ulong FindNearestVolumeVoxel(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5)
	{
		return VolumeQuery != null ? VoxelSearch.FindNearestEmptyVoxel(VolumeQuery.Volume, p, new(halfExtentXZ, halfExtentY, halfExtentXZ)) : VoxelMap.InvalidVoxel;
	}

	public Vector3? FindNearestPointInVolume(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5)
	{
		if (VolumeQuery == null)
		{
			return null;
		}

		var volume = VolumeQuery.Volume;
		if (volume.FindLeafVoxel(p).empty)
		{
			return p;
		}

		var voxel = FindNearestVolumeVoxel(p, halfExtentXZ, halfExtentY);
		if (voxel == VoxelMap.InvalidVoxel)
		{
			return null;
		}

		var extent = new Vector3(halfExtentXZ, halfExtentY, halfExtentXZ);
		var nearest = Vector3.Clamp(VoxelSearch.FindClosestVoxelPoint(volume, voxel, p), p - extent, p + extent);
		return volume.FindLeafVoxel(nearest).empty ? nearest : null;
	}

	public bool IsPointInEmptyVolume(Vector3 p)
	{
		if (VolumeQuery == null)
		{
			return false;
		}

		return VolumeQuery.Volume.FindLeafVoxel(p).empty;
	}

	public bool HasLineOfSightInVolume(Vector3 from, Vector3 to)
	{
		if (VolumeQuery == null)
		{
			return false;
		}

		var (fromVoxel, fromEmpty) = VolumeQuery.Volume.FindLeafVoxel(from);
		var (toVoxel, toEmpty) = VolumeQuery.Volume.FindLeafVoxel(to);
		if (!fromEmpty || !toEmpty)
		{
			return false;
		}

		return VoxelSearch.LineOfSight(VolumeQuery.Volume, fromVoxel, toVoxel, from, to);
	}

	// collect all mesh polygons reachable from specified polygon
	public HashSet<long> FindReachableMeshPolys(params long[] starting)
	{
		HashSet<long> result = [];

		List<long> queue = [];
		foreach (var seed in starting)
		{
			if (seed != 0 && result.Add(seed))
			{
				queue.Add(seed);
			}
		}

		while (queue.Count > 0)
		{
			var next = queue[^1];
			queue.RemoveAt(queue.Count - 1);


			MeshQuery.Mesh.GetTileAndPolyByRefUnsafe(next, out var nextTile, out var nextPolyIdx);
			for (var i = nextTile.PolyLinks[nextPolyIdx]; i != NavMesh.NullLink; i = nextTile.Links[i].Next)
			{
				var neighbourRef = nextTile.Links[i].Ref;
				if (neighbourRef != 0 && result.Add(neighbourRef))
				{
					queue.Add(neighbourRef);
				}
			}
		}

		return result;
	}
}
