using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace NavReborn.Core.Mesh;

public interface INavQueryFilter
{
	bool PassFilter(long polyRef, NavTile tile, int polyIdx);
	float GetCost(Vector3 pa, Vector3 pb,
		long prevRef, NavTile? prevTile, int prevPolyIdx,
		long curRef, NavTile curTile, int curPolyIdx,
		long nextRef, NavTile? nextTile, int nextPolyIdx);
}

public sealed class DefaultNavQueryFilter : INavQueryFilter
{
	public static readonly DefaultNavQueryFilter Default = new();

	public bool PassFilter(long polyRef, NavTile tile, int polyIdx) => true;

	public float GetCost(Vector3 pa, Vector3 pb,
		long prevRef, NavTile? prevTile, int prevPolyIdx,
		long curRef, NavTile curTile, int curPolyIdx,
		long nextRef, NavTile? nextTile, int nextPolyIdx)
	{
		return Vector3.Distance(pa, pb);
	}
}

public interface INavQueryHeuristic
{
	// return < 0 to signal goal tolerance reached (early exit with partial result)
	float GetCost(Vector3 pos, Vector3 goal);
}

public sealed class DefaultNavQueryHeuristic(float scale = DefaultNavQueryHeuristic.HScale) : INavQueryHeuristic
{
	public const float HScale = 0.999f;
	public static readonly DefaultNavQueryHeuristic Default = new();

	private readonly float _scale = scale;

	public float GetCost(Vector3 pos, Vector3 goal) => Vector3.Distance(pos, goal) * _scale;
}

public sealed class NavMeshQueryEngine(NavMesh nav)
{
	public struct SearchNode
	{
		public Vector3 Pos;
		public float Cost;
		public float Total;
		public long Id;
		public int ParentIdx;
		public int HeapIdx;
		public byte Flags;
	}

	private const int MaxRetainedNodes = 65536;
	private const byte FlagOpen = 1;
	private const byte FlagClosed = 2;

	private readonly NavMesh _nav = nav;
	private readonly List<SearchNode> _nodes = [];
	private int[] _tilePolyOffset = [];
	private uint[] _nodeStamp = [];
	private int[] _nodeIndex = [];
	private int _cachedTopologyVersion = -1;
	private uint _searchGen;
	private readonly List<int> _openHeap = [];
	private readonly List<long> _polyScratch = [];

	public NavMesh Mesh => _nav;
	public ReadOnlySpan<SearchNode> SearchNodes => CollectionsMarshal.AsSpan(_nodes);

	internal void TrimScratchBuffers()
	{
		_nodes.Clear();
		_openHeap.Clear();
		_polyScratch.Clear();
		if (_nodes.Capacity > MaxRetainedNodes)
		{
			_nodes.Capacity = 4096;
		}
		if (_openHeap.Capacity > MaxRetainedNodes / 4)
		{
			_openHeap.Capacity = 1024;
		}
		if (_polyScratch.Capacity > 4096)
		{
			_polyScratch.Capacity = 256;
		}
	}

	private void EnsureSearchTable()
	{
		if (_cachedTopologyVersion == _nav.TopologyVersion)
		{
			return;
		}

		var maxTiles = _nav.GetMaxTiles();
		if (_tilePolyOffset.Length < maxTiles)
		{
			_tilePolyOffset = new int[maxTiles];
		}

		var totalPolys = 0;
		for (var t = 0; t < maxTiles; ++t)
		{
			_tilePolyOffset[t] = totalPolys;
			var data = _nav.GetTile(t).Data;
			if (data != null)
			{
				totalPolys += data.Header.PolyCount;
			}
		}

		if (_nodeStamp.Length < totalPolys)
		{
			_nodeStamp = new uint[totalPolys];
			_nodeIndex = new int[totalPolys];
		}

		_searchGen = 0;
		Array.Clear(_nodeStamp);
		_cachedTopologyVersion = _nav.TopologyVersion;
	}

	public bool IsInClosedList(long polyRef)
	{
		if (_nodes.Count == 0 || _searchGen == 0 || _cachedTopologyVersion != _nav.TopologyVersion || !_nav.IsValidPolyRef(polyRef))
		{
			return false;
		}

		var slot = _tilePolyOffset[NavMesh.DecodePolyIdTile(polyRef)] + NavMesh.DecodePolyIdPoly(polyRef);
		return _nodeStamp[slot] == _searchGen && (_nodes[_nodeIndex[slot]].Flags & FlagClosed) != 0;
	}

	public void QueryPolygons(Vector3 center, Vector3 halfExtents, INavQueryFilter filter, List<long> results)
	{
		results.Clear();
		var bmin = center - halfExtents;
		var bmax = center + halfExtents;
		_nav.CalcTileLoc(bmin, out var minX, out var minY);
		_nav.CalcTileLoc(bmax, out var maxX, out var maxY);

		if ((long)maxX - minX >= _nav.GetMaxTiles() || (long)maxY - minY >= _nav.GetMaxTiles())
		{
			for (var i = 0; i < _nav.GetMaxTiles(); ++i)
			{
				var tile = _nav.GetTile(i);
				if (tile.Data is { } data && data.Header.X >= minX && data.Header.X <= maxX && data.Header.Y >= minY && data.Header.Y <= maxY)
				{
					_nav.QueryPolygonsInTile(tile, bmin, bmax, filter, results);
				}
			}
			return;
		}

		for (var y = minY; y <= maxY; ++y)
		{
			for (var x = minX; x <= maxX; ++x)
			{
				var tiles = _nav.GetTilesAt(x, y);
				if (tiles == null)
				{
					continue;
				}

				for (var t = 0; t < tiles.Count; ++t)
				{
					var tile = tiles[t];
					if (tile.Data == null)
					{
						continue;
					}

					_nav.QueryPolygonsInTile(tile, bmin, bmax, filter, results);
				}
			}
		}
	}

	public bool FindNearestPoly(Vector3 center, Vector3 halfExtents, INavQueryFilter filter,
		out long nearestRef, out Vector3 nearestPt, out bool isOverPoly, bool constrainPoint = false)
	{
		nearestRef = 0;
		nearestPt = center;
		isOverPoly = false;

		QueryPolygons(center, halfExtents, filter, _polyScratch);
		var nearestDistSq = float.MaxValue;

		for (var i = 0; i < _polyScratch.Count; ++i)
		{
			var r = _polyScratch[i];
			_nav.ClosestPointOnPoly(r, center, out var closestPt, out var posOverPoly);
			var diff = center - closestPt;
			if (constrainPoint && (MathF.Abs(diff.X) > halfExtents.X || MathF.Abs(diff.Y) > halfExtents.Y || MathF.Abs(diff.Z) > halfExtents.Z))
			{
				continue;
			}
			float d;
			if (posOverPoly)
			{
				_nav.GetTileAndPolyByRefUnsafe(r, out var tile, out _);
				var dy = MathF.Abs(diff.Y) - tile.Data!.Header.WalkableClimb;
				d = dy > 0 ? dy * dy : 0;
			}
			else
			{
				d = diff.LengthSquared();
			}

			if (d < nearestDistSq)
			{
				nearestDistSq = d;
				nearestRef = r;
				nearestPt = closestPt;
				isOverPoly = posOverPoly;
				if (d == 0)
				{
					break;
				}
			}
		}

		if (_polyScratch.Capacity > 1024)
		{
			_polyScratch.Clear();
			_polyScratch.Capacity = 256;
		}

		return nearestRef != 0;
	}

	public bool ClosestPointOnPoly(long polyRef, Vector3 pos, out Vector3 closest, out bool posOverPoly)
	{
		if (!_nav.IsValidPolyRef(polyRef))
		{
			closest = Vector3.Zero;
			posOverPoly = false;
			return false;
		}

		_nav.ClosestPointOnPoly(polyRef, pos, out closest, out posOverPoly);
		return true;
	}

	public bool GetPolyHeight(long polyRef, Vector3 pos, out float height)
	{
		if (!_nav.GetTileAndPolyByRef(polyRef, out var tile, out var polyIdx))
		{
			height = 0;
			return false;
		}

		return _nav.GetPolyHeight(tile, polyIdx, pos, out height);
	}

	// Portal A* over polygon adjacency (zero in-search raycasts)
	public bool FindPath(long startRef, long endRef, Vector3 startPos, Vector3 endPos,
		INavQueryFilter filter, INavQueryHeuristic heuristic, List<long> path, CancellationToken cancel = default, float range = 0, HashSet<long>? rangeGoals = null)
	{
		path.Clear();
		var radiusOnly = endRef == 0 && range > 0;
		if (!_nav.IsValidPolyRef(startRef) || (!radiusOnly && !_nav.IsValidPolyRef(endRef)))
		{
			return false;
		}

		if (startRef == endRef && (rangeGoals == null || rangeGoals.Contains(startRef)))
		{
			path.Add(startRef);
			return true;
		}

		var startH = heuristic.GetCost(startPos, endPos);
		if (startH < 0)
		{
			path.Add(startRef);
			return true;
		}

		EnsureSearchTable();
		if (++_searchGen == 0)
		{
			Array.Clear(_nodeStamp);
			_searchGen = 1;
		}

		_nodes.Clear();
		if (_nodes.Capacity > MaxRetainedNodes)
		{
			_nodes.Capacity = 4096;
		}
		_openHeap.Clear();
		if (_openHeap.Capacity > MaxRetainedNodes / 4)
		{
			_openHeap.Capacity = 1024;
		}

		_nodes.Add(new SearchNode
		{
			Pos = startPos,
			Cost = 0,
			Total = startH,
			Id = startRef,
			ParentIdx = -1,
			HeapIdx = -1,
			Flags = FlagOpen
		});
		var startSlot = _tilePolyOffset[NavMesh.DecodePolyIdTile(startRef)] + NavMesh.DecodePolyIdPoly(startRef);
		_nodeStamp[startSlot] = _searchGen;
		_nodeIndex[startSlot] = 0;
		HeapPush(0);

		var lastBestIdx = 0;
		var lastBestCost = startH;
		var iters = 0;

		while (_openHeap.Count > 0)
		{
			if ((++iters & 0xFF) == 0)
			{
				cancel.ThrowIfCancellationRequested();
			}

			var bestIdx = HeapPop();
			var nodeSpan = CollectionsMarshal.AsSpan(_nodes);
			ref var bestNode = ref nodeSpan[bestIdx];
			bestNode.Flags = FlagClosed;

			if (rangeGoals?.Contains(bestNode.Id) ?? (bestNode.Id == endRef || range > 0 && WithinRange(bestNode.Id, endPos, range)))
			{
				lastBestIdx = bestIdx;
				break;
			}

			var bestRef = bestNode.Id;
			var bestPos = bestNode.Pos;
			var bestCost = bestNode.Cost;
			var bestParentIdx = bestNode.ParentIdx;
			_nav.GetTileAndPolyByRefUnsafe(bestRef, out var bestTile, out var bestPolyIdx);

			long parentRef = 0;
			NavTile? parentTile = null;
			var parentPolyIdx = 0;
			if (bestParentIdx >= 0)
			{
				parentRef = nodeSpan[bestParentIdx].Id;
				_nav.GetTileAndPolyByRefUnsafe(parentRef, out parentTile, out parentPolyIdx);
			}

			for (var i = bestTile.PolyLinks[bestPolyIdx]; i != NavMesh.NullLink; i = bestTile.Links[i].Next)
			{
				var link = bestTile.Links[i];
				var neiRef = link.Ref;
				if (neiRef == 0 || neiRef == parentRef)
				{
					continue;
				}

				_nav.GetTileAndPolyByRefUnsafe(neiRef, out var neiTile, out var neiPolyIdx);
				if (!filter.PassFilter(neiRef, neiTile, neiPolyIdx))
				{
					continue;
				}

				var neiSlot = _tilePolyOffset[NavMesh.DecodePolyIdTile(neiRef)] + NavMesh.DecodePolyIdPoly(neiRef);
				int neiIdx;
				if (_nodeStamp[neiSlot] != _searchGen)
				{
					_nodeStamp[neiSlot] = _searchGen;
					neiIdx = _nodes.Count;
					_nodeIndex[neiSlot] = neiIdx;
					_nodes.Add(new SearchNode { Id = neiRef, ParentIdx = -1, HeapIdx = -1 });
				}
				else
				{
					neiIdx = _nodeIndex[neiSlot];
				}

				nodeSpan = CollectionsMarshal.AsSpan(_nodes);
				ref var neiNode = ref nodeSpan[neiIdx];
				var neiPos = neiNode.Pos;
				GetEdgeIntersectionPoint(bestPos, bestTile, bestPolyIdx, endPos, neiTile, neiPolyIdx, in link, ref neiPos);

				var curCost = filter.GetCost(bestPos, neiPos,
					parentRef, parentTile, parentPolyIdx,
					bestRef, bestTile, bestPolyIdx,
					neiRef, neiTile, neiPolyIdx);
				var cost = bestCost + curCost;

				float heuristicCost = 0;
				if (neiRef == endRef)
				{
					cost += filter.GetCost(neiPos, endPos,
						bestRef, bestTile, bestPolyIdx,
						neiRef, neiTile, neiPolyIdx,
						0, null, 0);
				}
				else
				{
					heuristicCost = heuristic.GetCost(neiPos, endPos);
					if (heuristicCost < 0 && rangeGoals != null && !rangeGoals.Contains(neiRef))
					{
						heuristicCost = 0;
					}
					if (heuristicCost < 0)
					{
						neiNode.ParentIdx = bestIdx;
						neiNode.Cost = cost;
						neiNode.Total = cost;
						neiNode.Pos = neiPos;
						lastBestIdx = neiIdx;
						goto break_outer;
					}
				}

				var total = cost + heuristicCost;
				if ((neiNode.Flags & (FlagOpen | FlagClosed)) != 0 && total >= neiNode.Total)
				{
					continue;
				}

				neiNode.ParentIdx = bestIdx;
				neiNode.Flags = (byte)(neiNode.Flags & ~FlagClosed);
				neiNode.Cost = cost;
				neiNode.Total = total;
				neiNode.Pos = neiPos;

				if ((neiNode.Flags & FlagOpen) != 0)
				{
					HeapModify(neiIdx);
				}
				else
				{
					neiNode.Flags |= FlagOpen;
					HeapPush(neiIdx);
				}

				if (heuristicCost < lastBestCost)
				{
					lastBestCost = heuristicCost;
					lastBestIdx = neiIdx;
				}
			}
		}

		break_outer:
		var cur = lastBestIdx;
		while (cur >= 0)
		{
			path.Add(_nodes[cur].Id);
			cur = _nodes[cur].ParentIdx;
		}
		path.Reverse();
		_openHeap.Clear();
		if (_openHeap.Capacity > MaxRetainedNodes / 4)
		{
			_openHeap.Capacity = 1024;
		}
		return path.Count > 0;
	}

	// Simple Stupid Funnel Algorithm matching Detour's FindStraightPath
	public bool FindStraightPath(Vector3 startPos, Vector3 endPos, List<long> polyPath, List<StraightPathPoint> result, int maxPoints = 1024, bool endOnSurface = false)
	{
		result.Clear();
		if (polyPath.Count == 0 || maxPoints <= 0)
		{
			return false;
		}

		var closestEnd = endPos;
		if (!_nav.ClosestPointOnPolyBoundary(polyPath[0], startPos, out var closestStart)
			|| !endOnSurface && !_nav.ClosestPointOnPolyBoundary(polyPath[^1], endPos, out closestEnd))
		{
			return false;
		}

		AppendStraightVertex(closestStart, polyPath[0], false, result, maxPoints);
		if (result.Count >= maxPoints)
		{
			return true;
		}

		if (polyPath.Count > 1)
		{
			var portalApex = closestStart;
			var portalLeft = portalApex;
			var portalRight = portalApex;
			var apexIndex = 0;
			var leftIndex = 0;
			var rightIndex = 0;
			var leftOffMesh = false;
			var rightOffMesh = false;
			var leftPolyRef = polyPath[0];
			var rightPolyRef = polyPath[0];

			for (var i = 0; i < polyPath.Count; ++i)
			{
				Vector3 left;
				Vector3 right;
				bool toOffMesh;

				if (i + 1 < polyPath.Count)
				{
					if (!GetPortalPoints(polyPath[i], polyPath[i + 1], out left, out right, out toOffMesh))
					{
						if (!_nav.ClosestPointOnPolyBoundary(polyPath[i], endPos, out closestEnd))
						{
							return false;
						}

						AppendStraightVertex(closestEnd, polyPath[i], false, result, maxPoints);
						return false;
					}

					if (toOffMesh && NavGeom.VEqual(portalApex, left))
					{
						AppendStraightVertex(left, polyPath[i + 1], true, result, maxPoints);
					}

					if (i == 0 && !toOffMesh && NavGeom.DistancePtSegSqr2D(portalApex, left, right, out _) < 0.001f * 0.001f)
					{
						continue;
					}
				}
				else
				{
					left = closestEnd;
					right = closestEnd;
					toOffMesh = false;
				}

				if (NavGeom.TriArea2D(portalApex, portalRight, right) <= 0f)
				{
					if (NavGeom.VEqual(portalApex, portalRight) || NavGeom.TriArea2D(portalApex, portalLeft, right) > 0f)
					{
						portalRight = right;
						rightPolyRef = i + 1 < polyPath.Count ? polyPath[i + 1] : 0;
						rightOffMesh = toOffMesh;
						rightIndex = i;
					}
					else
					{
						portalApex = portalLeft;
						apexIndex = leftIndex;

						AppendStraightVertex(portalApex, leftPolyRef, leftOffMesh, result, maxPoints);
						if (leftPolyRef == 0 || result.Count >= maxPoints)
						{
							return true;
						}

						portalLeft = portalApex;
						portalRight = portalApex;
						leftIndex = apexIndex;
						rightIndex = apexIndex;
						i = apexIndex;
						continue;
					}
				}

				if (NavGeom.TriArea2D(portalApex, portalLeft, left) >= 0f)
				{
					if (NavGeom.VEqual(portalApex, portalLeft) || NavGeom.TriArea2D(portalApex, portalRight, left) < 0f)
					{
						portalLeft = left;
						leftPolyRef = i + 1 < polyPath.Count ? polyPath[i + 1] : 0;
						leftOffMesh = toOffMesh;
						leftIndex = i;
					}
					else
					{
						portalApex = portalRight;
						apexIndex = rightIndex;

						AppendStraightVertex(portalApex, rightPolyRef, rightOffMesh, result, maxPoints);
						if (rightPolyRef == 0 || result.Count >= maxPoints)
						{
							return true;
						}

						portalLeft = portalApex;
						portalRight = portalApex;
						leftIndex = apexIndex;
						rightIndex = apexIndex;
						i = apexIndex;
						continue;
					}
				}
			}
		}

		AppendStraightVertex(closestEnd, 0, false, result, maxPoints);
		return true;
	}

	private static void AppendStraightVertex(Vector3 pos, long polyRef, bool isOffMesh, List<StraightPathPoint> result, int maxPoints)
	{
		if (result.Count > 0 && NavGeom.VEqual(result[^1].Pos, pos))
		{
			if (polyRef != 0)
			{
				result[^1] = new StraightPathPoint(pos, polyRef, isOffMesh);
			}
			return;
		}

		if (result.Count < maxPoints)
		{
			result.Add(new StraightPathPoint(pos, polyRef, isOffMesh));
		}
	}

	// 2D XZ polygon-walking raycast
	public bool Raycast(long startRef, Vector3 startPos, Vector3 endPos, INavQueryFilter filter, out float t, List<long> corridor, int maxSteps = 1024)
	{
		t = 0;
		corridor.Clear();
		if (!_nav.IsValidPolyRef(startRef))
		{
			return false;
		}

		var maxVerts = _nav.GetMaxVertsPerPoly() + 1;
		var verts = maxVerts <= 32 ? stackalloc Vector3[maxVerts] : new Vector3[maxVerts];

		var curRef = startRef;
		long prevRef = 0;
		var steps = 0;
		_nav.GetTileAndPolyByRefUnsafe(curRef, out var tile, out var polyIdx);

		while (curRef != 0)
		{
			if (++steps > maxSteps)
			{
				t = MathF.Min(t, 0.999f);
				return true;
			}
			var data = tile.Data!;
			ref readonly var poly = ref data.Polys[polyIdx];
			var nv = poly.VertCount;
			for (var i = 0; i < nv; ++i)
			{
				verts[i] = data.Verts[data.PolyVerts[poly.DataOffset + i]];
			}

			if (!NavGeom.IntersectSegmentPoly2D(startPos, endPos, verts[..nv], out _, out var tmax, out _, out var segMax))
			{
				return true;
			}

			if (tmax > t)
			{
				t = tmax;
			}

			corridor.Add(curRef);

			if (segMax == -1)
			{
				t = float.MaxValue;
				return true;
			}

			long nextRef = 0;
			NavTile nextTile = null!;
			var nextPolyIdx = 0;

			for (var i = tile.PolyLinks[polyIdx]; i != NavMesh.NullLink; i = tile.Links[i].Next)
			{
				var link = tile.Links[i];
				if (link.Edge != segMax || link.Ref == prevRef)
				{
					continue;
				}

				_nav.GetTileAndPolyByRefUnsafe(link.Ref, out nextTile, out nextPolyIdx);
				if (nextTile.Data!.Polys[nextPolyIdx].IsOffMesh)
				{
					continue;
				}

				if (!filter.PassFilter(link.Ref, nextTile, nextPolyIdx))
				{
					continue;
				}

				if (link.Side == 0xff || (link.BMin == 0 && link.BMax == 255))
				{
					nextRef = link.Ref;
					break;
				}

				var v0 = data.Verts[data.PolyVerts[poly.DataOffset + link.Edge]];
				var v1 = data.Verts[data.PolyVerts[poly.DataOffset + (link.Edge + 1) % nv]];
				const float s = 1f / 255f;

				if (link.Side == 0 || link.Side == 4)
				{
					var lmin = v0.Z + (v1.Z - v0.Z) * (link.BMin * s);
					var lmax = v0.Z + (v1.Z - v0.Z) * (link.BMax * s);
					if (lmin > lmax)
					{
						(lmin, lmax) = (lmax, lmin);
					}

					var z = startPos.Z + (endPos.Z - startPos.Z) * tmax;
					if (z >= lmin && z <= lmax)
					{
						nextRef = link.Ref;
						break;
					}
				}
				else if (link.Side == 2 || link.Side == 6)
				{
					var lmin = v0.X + (v1.X - v0.X) * (link.BMin * s);
					var lmax = v0.X + (v1.X - v0.X) * (link.BMax * s);
					if (lmin > lmax)
					{
						(lmin, lmax) = (lmax, lmin);
					}

					var x = startPos.X + (endPos.X - startPos.X) * tmax;
					if (x >= lmin && x <= lmax)
					{
						nextRef = link.Ref;
						break;
					}
				}
			}

			prevRef = curRef;
			curRef = nextRef;
			tile = nextTile;
			polyIdx = nextPolyIdx;
		}

		return true;
	}

	private bool GetPortalPoints(long from, long to, out Vector3 left, out Vector3 right, out bool toOffMesh)
	{
		left = Vector3.Zero;
		right = Vector3.Zero;
		toOffMesh = false;

		if (!_nav.GetTileAndPolyByRef(from, out var fromTile, out var fromPolyIdx)
			|| !_nav.GetTileAndPolyByRef(to, out var toTile, out var toPolyIdx))
		{
			return false;
		}

		toOffMesh = toTile.Data!.Polys[toPolyIdx].IsOffMesh;

		for (var i = fromTile.PolyLinks[fromPolyIdx]; i != NavMesh.NullLink; i = fromTile.Links[i].Next)
		{
			if (fromTile.Links[i].Ref == to)
			{
				return GetPortalPoints(fromTile, fromPolyIdx, toTile, toPolyIdx, in fromTile.Link(i), out left, out right);
			}
		}

		return false;
	}

	private static bool GetPortalPoints(NavTile fromTile, int fromPolyIdx, NavTile toTile, int toPolyIdx, in NavLink link,
		out Vector3 left, out Vector3 right)
	{
		var fromData = fromTile.Data!;
		var toData = toTile.Data!;
		ref readonly var fromPoly = ref fromData.Polys[fromPolyIdx];
		ref readonly var toPoly = ref toData.Polys[toPolyIdx];

		if (fromPoly.IsOffMesh && toPoly.IsOffMesh)
		{
			left = right = toData.Verts[toData.PolyVerts[toPoly.DataOffset]];
			return true;
		}

		if (fromPoly.IsOffMesh)
		{
			left = right = fromData.Verts[fromData.PolyVerts[fromPoly.DataOffset + link.Edge]];
			return true;
		}

		if (toPoly.IsOffMesh)
		{
			var fromRef = NavMesh.GetPolyRefBase(fromTile) | (long)fromPolyIdx;
			for (var i = toTile.PolyLinks[toPolyIdx]; i != NavMesh.NullLink; i = toTile.Links[i].Next)
			{
				if (toTile.Links[i].Ref == fromRef)
				{
					left = right = toData.Verts[toData.PolyVerts[toPoly.DataOffset + toTile.Links[i].Edge]];
					return true;
				}
			}

			left = right = Vector3.Zero;
			return false;
		}

		var v0 = fromData.Verts[fromData.PolyVerts[fromPoly.DataOffset + link.Edge]];
		var v1 = fromData.Verts[fromData.PolyVerts[fromPoly.DataOffset + (link.Edge + 1) % fromPoly.VertCount]];
		left = v0;
		right = v1;

		if (link.Side != 0xff && (link.BMin != 0 || link.BMax != 255))
		{
			const float s = 1f / 255f;
			left = Vector3.Lerp(v0, v1, link.BMin * s);
			right = Vector3.Lerp(v0, v1, link.BMax * s);
		}

		return true;
	}

	private static void GetEdgeIntersectionPoint(Vector3 fromPos, NavTile fromTile, int fromPolyIdx,
		Vector3 toPos, NavTile toTile, int toPolyIdx, in NavLink link, ref Vector3 pt)
	{
		if (!GetPortalPoints(fromTile, fromPolyIdx, toTile, toPolyIdx, in link, out var left, out var right))
		{
			return;
		}

		pt = Vector3.Lerp(left, right, NavGeom.ShortestCrossing(fromPos, toPos, left, right));
	}

	private bool WithinRange(long polyRef, Vector3 goal, float range)
	{
		_nav.GetTileAndPolyByRefUnsafe(polyRef, out var tile, out var index);
		var data = tile.Data!;
		if (data.Polys[index].IsOffMesh || Vector3.DistanceSquared(goal, Vector3.Clamp(goal, data.Header.BoundsMin, data.Header.BoundsMax)) > range * range)
		{
			return false;
		}

		_nav.ClosestPointOnPoly(polyRef, goal, out var point, out _);
		return Vector3.DistanceSquared(point, goal) <= range * range;
	}

	private void HeapPush(int nodeIdx)
	{
		var idx = _openHeap.Count;
		_openHeap.Add(nodeIdx);
		CollectionsMarshal.AsSpan(_nodes)[nodeIdx].HeapIdx = idx;
		BubbleUp(idx);
	}

	private int HeapPop()
	{
		var nodeSpan = CollectionsMarshal.AsSpan(_nodes);
		var result = _openHeap[0];
		nodeSpan[result].HeapIdx = -1;
		var lastIdx = _openHeap.Count - 1;
		if (lastIdx > 0)
		{
			var last = _openHeap[lastIdx];
			_openHeap[0] = last;
			nodeSpan[last].HeapIdx = 0;
			_openHeap.RemoveAt(lastIdx);
			TrickleDown(0);
		}
		else
		{
			_openHeap.RemoveAt(0);
		}
		return result;
	}

	private void HeapModify(int nodeIdx)
	{
		var idx = _nodes[nodeIdx].HeapIdx;
		if (idx < 0)
		{
			return;
		}

		BubbleUp(idx);
		if (_nodes[nodeIdx].HeapIdx == idx)
		{
			TrickleDown(idx);
		}
	}

	private void BubbleUp(int idx)
	{
		var nodeSpan = CollectionsMarshal.AsSpan(_nodes);
		var nodeIdx = _openHeap[idx];
		var total = nodeSpan[nodeIdx].Total;
		while (idx > 0)
		{
			var parentHeapIdx = (idx - 1) >> 1;
			var parentNodeIdx = _openHeap[parentHeapIdx];
			var parentTotal = nodeSpan[parentNodeIdx].Total;
			if (!(total < parentTotal || (total == parentTotal && nodeIdx < parentNodeIdx)))
			{
				break;
			}

			_openHeap[idx] = parentNodeIdx;
			nodeSpan[parentNodeIdx].HeapIdx = idx;
			idx = parentHeapIdx;
		}

		_openHeap[idx] = nodeIdx;
		nodeSpan[nodeIdx].HeapIdx = idx;
	}

	private void TrickleDown(int idx)
	{
		var nodeSpan = CollectionsMarshal.AsSpan(_nodes);
		var nodeIdx = _openHeap[idx];
		var total = nodeSpan[nodeIdx].Total;
		var count = _openHeap.Count;
		while (true)
		{
			var child1 = (idx << 1) + 1;
			if (child1 >= count)
			{
				break;
			}

			var child2 = child1 + 1;
			var bestChildHeapIdx = child1;
			var bestChildNodeIdx = _openHeap[child1];
			var bestChildTotal = nodeSpan[bestChildNodeIdx].Total;

			if (child2 < count)
			{
				var c2NodeIdx = _openHeap[child2];
				var c2Total = nodeSpan[c2NodeIdx].Total;
				if (c2Total < bestChildTotal || (c2Total == bestChildTotal && c2NodeIdx < bestChildNodeIdx))
				{
					bestChildHeapIdx = child2;
					bestChildNodeIdx = c2NodeIdx;
					bestChildTotal = c2Total;
				}
			}

			if (!(bestChildTotal < total || (bestChildTotal == total && bestChildNodeIdx < nodeIdx)))
			{
				break;
			}

			_openHeap[idx] = bestChildNodeIdx;
			nodeSpan[bestChildNodeIdx].HeapIdx = idx;
			idx = bestChildHeapIdx;
		}

		_openHeap[idx] = nodeIdx;
		nodeSpan[nodeIdx].HeapIdx = idx;
	}
}
