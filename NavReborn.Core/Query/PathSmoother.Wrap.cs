using System;
using System.Collections.Generic;
using System.Numerics;

namespace NavReborn.Core.Query;

public static partial class PathSmoother
{
	private const float MaxClearance = 0.5f;
	private const float ClearanceShare = 0.2f;
	private const float MinWrapRadius = 0.3f;
	private const float MaxArcStep = 12f * MathF.PI / 180f;

	private readonly record struct Wrapping(int Previous, float Radius, Vector2 Incoming, Vector2 Outgoing);

	private struct Corner
	{
		public PathPoint Point;
		public Vector2 Position;
		public Vector2 Inward;
		public float Side;
		public float Radius;
		public int Previous;
		public bool Skipped;
		public Vector2 Heading;
		public Wrapping Applied;
		public int EndPoint;

		public readonly float SignedRadius => Side * Radius;
		public readonly Vector2 Center => Position + Inward * (Radius - MathF.Min(MaxClearance, Radius * ClearanceShare));
	}

	private static List<PathPoint> WrapCorners<T>(List<PathPoint> points, T validator, float radius) where T : IValidator
	{
		var result = new List<PathPoint>(points.Count * 3) { points[0] };
		var corners = new Corner[points.Count];
		for (var start = 0; start < points.Count - 1;)
		{
			var end = start + 1;
			while (end < points.Count - 1 && !points[end].Anchor && IsPlainArea(points[end].Type))
			{
				++end;
			}

			var section = corners.AsSpan(0, end - start + 1);
			CollectCorners(points, start, radius, section);
			section[0].EndPoint = result.Count;
			while (!TryFindHeadings(section, out var first, out var last) || !TryWrap(section, validator, result, out first, out last))
			{
				Shrink(section, first, last);
			}
			start = end;
		}
		return result;
	}

	private static void CollectCorners(List<PathPoint> points, int start, float radius, Span<Corner> corners)
	{
		for (var i = 0; i < corners.Length; ++i)
		{
			var point = points[start + i];
			corners[i] = new() { Point = point, Position = Flat(point), Applied = new(-1, 0, default, default) };
			if (i == 0 || i == corners.Length - 1)
			{
				continue;
			}

			var incoming = Vector2.Normalize(corners[i].Position - Flat(points[start + i - 1]));
			var outgoing = Vector2.Normalize(Flat(points[start + i + 1]) - corners[i].Position);
			var inward = outgoing - incoming;
			var turn = Cross(incoming, outgoing);
			if (inward.LengthSquared() > 1e-6f && turn != 0)
			{
				corners[i].Side = MathF.Sign(turn);
				corners[i].Inward = Vector2.Normalize(inward);
				corners[i].Radius = radius;
			}
		}
	}

	private static bool TryFindHeadings(Span<Corner> corners, out int first, out int last)
	{
		first = 0;
		for (last = 1; last < corners.Length; ++last)
		{
			corners[last].Skipped = false;
			while (true)
			{
				if (!TryFindTangent(corners[first], corners[last], out corners[first].Heading))
				{
					return false;
				}

				ref var previous = ref corners[first];
				if (first == 0 || !CanSkip(corners[previous.Previous], previous, corners[last]))
				{
					break;
				}
				previous.Skipped = true;
				first = previous.Previous;
			}
			corners[last].Previous = first;
			first = last;
		}
		return true;
	}

	private static bool CanSkip(in Corner previous, in Corner corner, in Corner next)
	{
		var isOriginal = previous.Radius == 0 && corner.Radius == 0 && next.Radius == 0;
		return !isOriginal && corner.Side != 0 && Cross(previous.Heading, corner.Heading) * corner.Side <= 0;
	}

	private static bool TryFindTangent(in Corner from, in Corner to, out Vector2 heading)
	{
		heading = default;
		var offset = to.Center - from.Center;
		var distance = offset.Length();
		var sine = (to.SignedRadius - from.SignedRadius) / MathF.Max(distance, 1e-6f);
		if (MathF.Abs(sine) >= 1)
		{
			return false;
		}

		var direction = distance > 0 ? offset / distance : Vector2.UnitX;
		heading = direction * MathF.Sqrt(1 - sine * sine) - Left(direction) * sine;
		return true;
	}

	private static bool TryWrap<T>(Span<Corner> corners, T validator, List<PathPoint> result, out int first, out int last) where T : IValidator
	{
		var reused = true;
		(first, last) = (0, 0);
		for (var i = 1; i < corners.Length; ++i)
		{
			ref var corner = ref corners[i];
			if (corner.Skipped)
			{
				continue;
			}

			ref readonly var previous = ref corners[corner.Previous];
			var wrapping = new Wrapping(corner.Previous, corner.Radius, previous.Heading, corner.Heading);
			if (reused && corner.Applied == wrapping)
			{
				continue;
			}

			if (reused)
			{
				reused = false;
				result.RemoveRange(previous.EndPoint, result.Count - previous.EndPoint);
				foreach (ref var stale in corners[i..])
				{
					stale.Applied = new(-1, 0, default, default);
				}
			}

			if (!TryAppend(corners, i, validator, result, out var reachedCorner))
			{
				(first, last) = (reachedCorner ? i : corner.Previous, i);
				return false;
			}
			corner.Applied = wrapping;
			corner.EndPoint = result.Count;
		}
		return true;
	}

	private static bool TryAppend<T>(Span<Corner> corners, int index, T validator, List<PathPoint> result, out bool reachedCorner) where T : IValidator
	{
		ref readonly var corner = ref corners[index];
		ref readonly var previous = ref corners[corner.Previous];
		reachedCorner = false;
		if (corner.Radius == 0)
		{
			var point = corner.Point;
			var from = result[^1];
			if ((previous.Radius > 0 || corner.Previous != index - 1) && !validator.Segment(ref from, ref point))
			{
				return false;
			}
			result.Add(point);
			return true;
		}

		var turn = MathF.Atan2(Cross(previous.Heading, corner.Heading), Vector2.Dot(previous.Heading, corner.Heading));
		var steps = Math.Min((int)MathF.Ceiling(MathF.Abs(turn) / MaxArcStep), (int)(MathF.Abs(turn) * corner.Radius / MinSegmentLength));
		for (var step = 0; step <= steps; ++step)
		{
			var progress = steps == 0 ? 0.5f : (float)step / steps;
			var position = corner.Center - corner.SignedRadius * Left(Rotate(previous.Heading, turn * progress));
			var point = new PathPoint(new(position.X, corner.Point.Position.Y, position.Y), corner.Point.Type, 0, false);
			var from = result[^1];
			if (!validator.Segment(ref from, ref point))
			{
				return false;
			}
			result.Add(point);
			reachedCorner = true;
		}
		return true;
	}

	private static void Shrink(Span<Corner> corners, int first, int last)
	{
		for (var shrunk = false; !shrunk; first = Math.Max(0, first - 1), last = Math.Min(corners.Length - 1, last + 1))
		{
			var isWhole = first == 0 && last == corners.Length - 1;
			foreach (ref var corner in corners[first..(last + 1)])
			{
				shrunk |= corner.Radius > 0 || isWhole;
				corner.Radius = corner.Radius * 0.5f < MinWrapRadius ? 0 : corner.Radius * 0.5f;
			}
		}
	}

	private static Vector2 Flat(in PathPoint point) => new(point.Position.X, point.Position.Z);
	private static Vector2 Left(Vector2 v) => new(-v.Y, v.X);
	private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

	private static Vector2 Rotate(Vector2 v, float angle)
	{
		var (sin, cos) = MathF.SinCos(angle);
		return new(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
	}
}
