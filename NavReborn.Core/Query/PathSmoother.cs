using NavReborn.Core.Mesh;
using NavReborn.Core.Volume;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace NavReborn.Core.Query;

// post-processing for finished paths: drops waypoints that are directly reachable from an earlier one, then rounds the remaining corners;
// every replacement segment is validated against the navmesh or the volume, and points marked as anchors are never moved or skipped
public static partial class PathSmoother
{
	public struct PathPoint(Vector3 position, Navmesh.AreaId type, long poly, bool anchor)
	{
		public Vector3 Position = position;
		public Navmesh.AreaId Type = type;
		public long Poly = poly; // navmesh only: polygon containing the point, 0 if unknown
		public bool Anchor = anchor;
	}

	private const float MinTurnDegrees = 4f;
	private const int MaxCurveSegments = 12;
	private const float MinSegmentLength = 0.2f;
	private const float MaxCornerPush = 1.5f;
	private const float CornerClearance = 0.75f;
	private const int MaxTightenPasses = 6;
	private const float MinTightenGain = 0.01f;

	public static bool IsPlainArea(Navmesh.AreaId type) => type is Navmesh.AreaId.None or Navmesh.AreaId.Default;

	public static List<Waypoint> SmoothMesh(NavMeshQueryEngine query, INavQueryFilter filter, List<PathPoint> points, float cornerRadius, CancellationToken cancel = default)
	{
		cancel.ThrowIfCancellationRequested();
		var mesh = new MeshValidator(query, filter, cancel);
		var simplified = Simplify(points, mesh);
		if (cornerRadius <= 0 || simplified.Count <= 2)
		{
			return ToWaypoints(simplified);
		}

		return ToWaypoints(WrapCorners(simplified, mesh, cornerRadius));
	}

	public static List<Waypoint> SmoothVolume(VoxelMap volume, List<PathPoint> points, float cornerRadius, Vector3? avoidCenter = null, float avoidRadius = 0, CancellationToken cancel = default)
	{
		cancel.ThrowIfCancellationRequested();
		var validator = new VolumeValidator(volume, avoidCenter, avoidRadius, cancel);
		var simplified = Tighten(Simplify(points, validator), validator);
		if (cornerRadius <= 0 || simplified.Count <= 2)
		{
			return ToWaypoints(simplified);
		}

		var effectiveRadius = cornerRadius * 2.5f;
		var pushed = PushOutCorners(simplified, validator, effectiveRadius);
		var rounded = RoundCorners(pushed, validator, effectiveRadius);
		var ribbon = ChaikinPass(rounded, validator);
		return ToWaypoints(Decimate(ribbon, validator));
	}

	private interface IValidator
	{
		// true if the straight segment between the two points is free; on success, fills in the end point's polygon and height where applicable
		bool Segment(ref PathPoint from, ref PathPoint to);
	}

	private static List<PathPoint> Simplify<T>(List<PathPoint> points, T validator) where T : IValidator
	{
		if (points.Count <= 2)
		{
			return points;
		}

		var result = new List<PathPoint>(points.Count) { points[0] };
		var i = 0;
		var window = 32;
		var anchor = 0;
		while (i < points.Count - 1)
		{
			var from = points[i];
			if (anchor <= i)
			{
				anchor = i + 1;
				while (anchor < points.Count - 1 && !points[anchor].Anchor)
				{
					++anchor;
				}
			}

			var limit = Math.Min(anchor, i + window);

			var next = i + 1;
			if (anchor > limit && (i == 0 || points[i].Anchor))
			{
				var end = points[anchor];
				if (validator.Segment(ref from, ref end))
				{
					result.Add(points[anchor]);
					i = anchor;
					continue;
				}
			}
			for (var j = limit; j >= i + 2; --j)
			{
				var to = points[j];
				if (validator.Segment(ref from, ref to))
				{
					next = j;
					break;
				}
			}

			window = next == limit ? Math.Min(64, window * 2) : Math.Max(8, window / 2);
			result.Add(points[next]);
			i = next;
		}

		return result;
	}

	private static List<PathPoint> Tighten<T>(List<PathPoint> points, T validator) where T : IValidator
	{
		var result = new List<PathPoint>(points);
		for (var pass = 0; pass < MaxTightenPasses; ++pass)
		{
			var changed = false;
			for (var k = 1; k < result.Count - 1; ++k)
			{
				if (result[k].Anchor)
				{
					continue;
				}

				var from = result[k - 1];
				var to = result[k + 1];
				if (validator.Segment(ref from, ref to))
				{
					result.RemoveAt(k--);
					changed = true;
				}
				else if (TryPullTaut(result[k - 1], result[k], result[k + 1], validator, out var pulled))
				{
					result[k] = pulled;
					changed = true;
				}
			}

			if (!changed)
			{
				break;
			}
		}
		return result;
	}

	private static bool TryPullTaut<T>(PathPoint prev, PathPoint corner, PathPoint next, T validator, out PathPoint pulled) where T : IValidator
	{
		pulled = corner;
		var length = Vector3.Distance(prev.Position, corner.Position) + Vector3.Distance(corner.Position, next.Position);
		var original = length;
		for (var direction = 0; direction < 4; ++direction)
		{
			var chord = next.Position - prev.Position;
			var along = Math.Clamp(Vector3.Dot(pulled.Position - prev.Position, chord) / MathF.Max(chord.LengthSquared(), 1e-6f), 0f, 1f);
			var offset = prev.Position + chord * along - pulled.Position;
			offset *= direction switch
			{
				0 => Vector3.One,
				1 => Vector3.UnitX,
				2 => Vector3.UnitY,
				_ => Vector3.UnitZ
			};
			for (var scale = 1f; scale >= 0.125f; scale *= 0.5f)
			{
				var candidate = new PathPoint(pulled.Position + offset * scale, corner.Type, 0, false);
				var candidateLength = Vector3.Distance(prev.Position, candidate.Position) + Vector3.Distance(candidate.Position, next.Position);
				if (candidateLength > length - MinTightenGain)
				{
					break;
				}

				var from = prev;
				var to = next;
				if (validator.Segment(ref from, ref candidate) && validator.Segment(ref candidate, ref to))
				{
					pulled = candidate;
					length = candidateLength;
					break;
				}
			}
		}
		return length < original;
	}

	// pulls wall-hugging funnel corners slightly into open space along the outward bisector so curves can swing smoothly around obstacles
	private static List<PathPoint> PushOutCorners<T>(List<PathPoint> points, T validator, float cornerRadius) where T : IValidator
	{
		var result = new List<PathPoint>(points);
		for (var k = 1; k < result.Count - 1; ++k)
		{
			var corner = result[k];
			if (corner.Anchor || !IsPlainArea(corner.Type))
			{
				continue;
			}

			var prev = result[k - 1];
			var next = result[k + 1];
			var inVec = corner.Position - prev.Position;
			var outVec = next.Position - corner.Position;
			var inLen = inVec.Length();
			var outLen = outVec.Length();
			if (inLen < 0.5f || outLen < 0.5f)
			{
				continue;
			}

			var bisector = inVec / inLen - outVec / outLen;
			var bLen = bisector.Length();
			if (bLen < 0.25f)
			{
				continue;
			}

			bisector /= bLen;
			var rounding = 0.25f * bLen * MathF.Min(cornerRadius, 0.48f * MathF.Min(inLen, outLen));
			var push = MathF.Min(MathF.Min(MaxCornerPush, cornerRadius * 0.45f), rounding + CornerClearance);
			for (var dist = push; dist >= 0.25f; dist *= 0.5f)
			{
				var candidate = new PathPoint(corner.Position + bisector * dist, corner.Type, 0, false);
				var fromPrev = prev;
				var toCandidate = candidate;
				if (!validator.Segment(ref fromPrev, ref toCandidate))
				{
					continue;
				}

				var fromCandidate = toCandidate;
				var toNext = next;
				if (validator.Segment(ref fromCandidate, ref toNext))
				{
					result[k] = toCandidate;
					break;
				}
			}
		}

		return result;
	}

	private static List<PathPoint> RoundCorners<T>(List<PathPoint> points, T validator, float cornerRadius) where T : IValidator
	{
		if (points.Count <= 2)
		{
			return points;
		}

		var result = new List<PathPoint>(points.Count * 3) { points[0] };
		Span<PathPoint> curve = stackalloc PathPoint[MaxCurveSegments + 1];
		var minTurnCos = MathF.Cos(MinTurnDegrees * MathF.PI / 180f);
		for (var k = 1; k < points.Count - 1; ++k)
		{
			var corner = points[k];
			var prev = result[^1];
			var next = points[k + 1];
			if (corner.Anchor || !IsPlainArea(corner.Type))
			{
				result.Add(corner);
				continue;
			}

			var inDir = corner.Position - prev.Position;
			var outDir = next.Position - corner.Position;
			var inLen = inDir.Length();
			var outLen = outDir.Length();
			if (inLen < 1e-3f || outLen < 1e-3f)
			{
				result.Add(corner);
				continue;
			}

			var inUnit = inDir / inLen;
			var outUnit = outDir / outLen;
			var cosTheta = Math.Clamp(Vector3.Dot(inUnit, outUnit), -1f, 1f);
			if (cosTheta > minTurnCos)
			{
				result.Add(corner);
				continue;
			}

			var maxRIn = MathF.Min(cornerRadius, 0.48f * inLen);
			var maxROut = MathF.Min(cornerRadius, 0.48f * outLen);
			if (maxRIn <= 0.15f && maxROut <= 0.15f)
			{
				result.Add(corner);
				continue;
			}

			var turnRad = MathF.Acos(cosTheta);
			var segments = Math.Clamp((int)MathF.Ceiling(turnRad / (MathF.PI / 18f)), 4, MaxCurveSegments);

			var bestScale = 0f;
			if (TryCurve(prev, corner, next, inUnit, outUnit, maxRIn, maxROut, segments, validator, curve))
			{
				bestScale = 1f;
			}
			else
			{
				// binary search for the largest valid corner-cut scale instead of giving up after 2 halvings
				var lo = 0f;
				var hi = 1f;
				for (var step = 0; step < 4; ++step)
				{
					var mid = 0.5f * (lo + hi);
					if (maxRIn * mid <= 0.12f && maxROut * mid <= 0.12f)
					{
						break;
					}

					if (TryCurve(prev, corner, next, inUnit, outUnit, maxRIn * mid, maxROut * mid, segments, validator, curve))
					{
						bestScale = mid;
						lo = mid;
					}
					else
					{
						hi = mid;
					}
				}

				if (bestScale > 0f)
				{
					TryCurve(prev, corner, next, inUnit, outUnit, maxRIn * bestScale, maxROut * bestScale, segments, validator, curve);
				}
			}

			if (bestScale > 0f)
			{
				for (var s = 0; s <= segments; ++s)
				{
					result.Add(curve[s]);
				}
			}
			else
			{
				result.Add(corner);
			}
		}

		result.Add(points[^1]);
		return result;
	}

	// quadratic bezier from a point before the corner to a point after it, with the corner as the control point; the curve stays inside the triangle they form
	private static bool TryCurve<T>(PathPoint prev, PathPoint corner, PathPoint next, Vector3 inDir, Vector3 outDir, float rIn, float rOut, int segments, T validator, Span<PathPoint> curve) where T : IValidator
	{
		var p1 = corner.Position - inDir * rIn;
		var p2 = corner.Position + outDir * rOut;
		var from = prev;
		for (var s = 0; s <= segments; ++s)
		{
			var t = (float)s / segments;
			var u = 1 - t;
			var point = new PathPoint(u * u * p1 + 2 * u * t * corner.Position + t * t * p2, corner.Type, 0, false);
			if (!validator.Segment(ref from, ref point))
			{
				return false;
			}

			curve[s] = point;
			from = point;
		}

		var end = next;
		return validator.Segment(ref from, ref end);
	}

	// blends straight-to-curve and curve-to-curve transitions into a continuous string-like ribbon
	private static List<PathPoint> ChaikinPass<T>(List<PathPoint> points, T validator) where T : IValidator
	{
		var current = points;
		for (var pass = 0; pass < 2; ++pass)
		{
			if (current.Count <= 2)
			{
				return current;
			}

			var next = new List<PathPoint>(current.Count * 2) { current[0] };
			for (var i = 0; i < current.Count - 1; ++i)
			{
				var a = current[i];
				var b = current[i + 1];
				var segLenSq = Vector3.DistanceSquared(a.Position, b.Position);
				if ((a.Anchor && b.Anchor) || segLenSq < 0.75f * 0.75f || !IsPlainArea(a.Type) || !IsPlainArea(b.Type))
				{
					if (i > 0)
					{
						next.Add(a);
					}
					continue;
				}

				var from = next[^1];
				var p = new PathPoint(Vector3.Lerp(a.Position, b.Position, 0.25f), a.Type, 0, false);
				var q = new PathPoint(Vector3.Lerp(a.Position, b.Position, 0.75f), b.Type, 0, false);

				var added = false;
				if (!a.Anchor && !b.Anchor)
				{
					var f1 = from;
					if (validator.Segment(ref f1, ref p))
					{
						var f2 = p;
						if (validator.Segment(ref f2, ref q))
						{
							var f3 = q;
							var endB = b;
							if (validator.Segment(ref f3, ref endB))
							{
								next.Add(p);
								next.Add(q);
								added = true;
							}
						}
					}
				}
				else if (a.Anchor)
				{
					if (i > 0)
					{
						next.Add(a);
					}

					var f1 = a;
					if (validator.Segment(ref f1, ref q))
					{
						var f2 = q;
						var endB = b;
						if (validator.Segment(ref f2, ref endB))
						{
							next.Add(q);
							added = true;
						}
					}
				}
				else // b.Anchor
				{
					var f1 = from;
					if (validator.Segment(ref f1, ref p))
					{
						var f2 = p;
						var endB = b;
						if (validator.Segment(ref f2, ref endB))
						{
							next.Add(p);
							added = true;
						}
					}
				}

				if (!added && i > 0 && !a.Anchor)
				{
					next.Add(a);
				}
			}

			next.Add(current[^1]);
			current = next;
		}

		return current;
	}

	private static List<PathPoint> Decimate<T>(List<PathPoint> points, T validator) where T : IValidator
	{
		if (points.Count <= 2)
		{
			return points;
		}

		var result = new List<PathPoint>(points.Count) { points[0] };
		const float minSq = MinSegmentLength * MinSegmentLength;
		for (var i = 1; i < points.Count - 1; ++i)
		{
			var p = points[i];
			var from = result[^1];
			var next = points[i + 1];
			if (p.Anchor || !IsPlainArea(p.Type) || Vector3.DistanceSquared(from.Position, p.Position) >= minSq || !validator.Segment(ref from, ref next))
			{
				result.Add(p);
			}
		}
		result.Add(points[^1]);
		return result;
	}

	private static List<Waypoint> ToWaypoints(List<PathPoint> points)
	{
		var result = new List<Waypoint>(points.Count);
		foreach (var p in points)
		{
			result.Add(new Waypoint(p.Position, p.Type));
		}

		return result;
	}

	// navmesh raycasts work in the XZ plane by walking polygon adjacency, so a ray that ends in a different polygon than the one the target point was
	// found in (e.g. the floor under a bridge) is rejected; heights of new points come from the polygon the ray ends in
	private readonly struct MeshValidator(NavMeshQueryEngine query, INavQueryFilter filter, CancellationToken cancel) : IValidator
	{
		private readonly List<long> _corridor = [];

		public bool Segment(ref PathPoint from, ref PathPoint to)
		{
			cancel.ThrowIfCancellationRequested();
			if (from.Poly == 0)
			{
				return false;
			}

			var corridor = _corridor;
			corridor.Clear();
			if (!query.Raycast(from.Poly, from.Position, to.Position, filter, out var t, corridor) || t < 1 || corridor.Count == 0)
			{
				return false;
			}

			var endPoly = corridor[^1];
			if (to.Poly != 0)
			{
				if (endPoly == to.Poly)
				{
					return true;
				}

				query.Mesh.GetTileAndPolyByRefUnsafe(endPoly, out var endTile, out _);
				var climb = MathF.Max(endTile.Data!.Header.WalkableClimb, 0.5f);
				if (query.GetPolyHeight(endPoly, to.Position, out var h))
				{
					return MathF.Abs(h - to.Position.Y) <= climb;
				}

				if (query.ClosestPointOnPoly(endPoly, to.Position, out var closest, out _))
				{
					var dx = closest.X - to.Position.X;
					var dz = closest.Z - to.Position.Z;
					return dx * dx + dz * dz <= 0.05f * 0.05f && MathF.Abs(closest.Y - to.Position.Y) <= climb;
				}

				return false;
			}

			if (!query.GetPolyHeight(endPoly, to.Position, out var height))
			{
				return false;
			}

			to.Poly = endPoly;
			to.Position.Y = height;
			return true;
		}
	}

	private readonly struct VolumeValidator(VoxelMap volume, Vector3? avoidCenter, float avoidRadius, CancellationToken cancel) : IValidator
	{
		public bool Segment(ref PathPoint from, ref PathPoint to)
		{
			cancel.ThrowIfCancellationRequested();
			if (avoidRadius > 0 && avoidCenter is { } center && NavmeshQuery.SegmentEntersAvoid(from.Position, to.Position, center, avoidRadius))
			{
				return false;
			}

			var (fromVoxel, fromEmpty) = from.Poly != 0 ? ((ulong)from.Poly, true) : volume.FindLeafVoxel(from.Position);
			var (toVoxel, toEmpty) = to.Poly != 0 ? ((ulong)to.Poly, true) : volume.FindLeafVoxel(to.Position);
			if (!fromEmpty || !toEmpty || fromVoxel == VoxelMap.InvalidVoxel || toVoxel == VoxelMap.InvalidVoxel)
			{
				return false;
			}

			if (fromVoxel != toVoxel && !VoxelSearch.LineOfSight(volume, fromVoxel, toVoxel, from.Position, to.Position))
			{
				return false;
			}

			if (to.Poly == 0)
			{
				to.Poly = (long)toVoxel;
			}
			return true;
		}
	}
}
