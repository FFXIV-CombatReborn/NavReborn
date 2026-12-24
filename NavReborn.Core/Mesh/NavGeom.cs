using System;
using System.Numerics;

namespace NavReborn.Core.Mesh;

public static class NavGeom
{
	public const float EqualThreshold = (1f / 16384f) * (1f / 16384f);

	public static float Perp2D(Vector3 u, Vector3 v) => u.Z * v.X - u.X * v.Z;

	// exact Detour TriArea2D sign convention
	public static float TriArea2D(Vector3 a, Vector3 b, Vector3 c)
	{
		var abx = b.X - a.X;
		var abz = b.Z - a.Z;
		var acx = c.X - a.X;
		var acz = c.Z - a.Z;
		return acx * abz - abx * acz;
	}

	public static bool VEqual(Vector3 a, Vector3 b) => Vector3.DistanceSquared(a, b) < EqualThreshold;

	public static bool OverlapQuantBounds(ReadOnlySpan<int> amin, ReadOnlySpan<int> amax, ReadOnlySpan<int> bmin, ReadOnlySpan<int> bmax)
	{
		return amin[0] <= bmax[0] && amax[0] >= bmin[0]
			&& amin[1] <= bmax[1] && amax[1] >= bmin[1]
			&& amin[2] <= bmax[2] && amax[2] >= bmin[2];
	}

	public static bool OverlapBounds(Vector3 amin, Vector3 amax, Vector3 bmin, Vector3 bmax)
	{
		return amin.X <= bmax.X && amax.X >= bmin.X
			&& amin.Y <= bmax.Y && amax.Y >= bmin.Y
			&& amin.Z <= bmax.Z && amax.Z >= bmin.Z;
	}

	public static bool PointInPolygon(Vector3 pt, ReadOnlySpan<Vector3> verts)
	{
		var c = false;
		for (int i = 0, j = verts.Length - 1; i < verts.Length; j = i++)
		{
			var vi = verts[i];
			var vj = verts[j];
			if (((vi.Z > pt.Z) != (vj.Z > pt.Z))
				&& (pt.X < (vj.X - vi.X) * (pt.Z - vi.Z) / (vj.Z - vi.Z) + vi.X))
			{
				c = !c;
			}
		}
		return c;
	}

	public static bool ClosestHeightPointTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c, out float h)
	{
		const float eps = 1e-6f;
		h = 0;
		var v0 = c - a;
		var v1 = b - a;
		var v2 = p - a;

		var denom = v0.X * v1.Z - v0.Z * v1.X;
		if (MathF.Abs(denom) < eps)
		{
			return false;
		}

		var u = v1.Z * v2.X - v1.X * v2.Z;
		var v = v0.X * v2.Z - v0.Z * v2.X;
		if (denom < 0)
		{
			denom = -denom;
			u = -u;
			v = -v;
		}

		if (u >= 0f && v >= 0f && (u + v) <= denom)
		{
			h = a.Y + (v0.Y * u + v1.Y * v) / denom;
			return true;
		}

		return false;
	}

	public static float DistancePtSegSqr2D(Vector3 pt, Vector3 p, Vector3 q, out float t)
	{
		var pqx = q.X - p.X;
		var pqz = q.Z - p.Z;
		var dx = pt.X - p.X;
		var dz = pt.Z - p.Z;
		var d = pqx * pqx + pqz * pqz;
		t = pqx * dx + pqz * dz;
		if (d > 0)
		{
			t /= d;
		}

		t = Math.Clamp(t, 0f, 1f);
		dx = p.X + t * pqx - pt.X;
		dz = p.Z + t * pqz - pt.Z;
		return dx * dx + dz * dz;
	}

	public static float ShortestCrossing(Vector3 from, Vector3 to, Vector3 left, Vector3 right)
	{
		var edge = new Vector2(right.X - left.X, right.Z - left.Z);
		var lengthSq = edge.LengthSquared();
		if (lengthSq < 1e-12f)
		{
			return 0.5f;
		}

		var a = new Vector2(from.X - left.X, from.Z - left.Z);
		var b = new Vector2(to.X - left.X, to.Z - left.Z);
		var alongA = Vector2.Dot(a, edge);
		var alongB = Vector2.Dot(b, edge);
		var acrossA = MathF.Abs(a.X * edge.Y - a.Y * edge.X);
		var acrossB = MathF.Abs(b.X * edge.Y - b.Y * edge.X);
		var across = acrossA + acrossB;
		var along = across > 1e-6f ? (alongA * acrossB + alongB * acrossA) / across : alongA;
		return Math.Clamp(along / lengthSq, 0f, 1f);
	}

	public static bool IntersectSegmentPoly2D(Vector3 p0, Vector3 p1, ReadOnlySpan<Vector3> verts,
		out float tmin, out float tmax, out int segMin, out int segMax)
	{
		const float eps = 1e-6f;
		tmin = 0;
		tmax = 1;
		segMin = -1;
		segMax = -1;

		var dir = p1 - p0;
		var nverts = verts.Length;
		for (int i = 0, j = nverts - 1; i < nverts; j = i++)
		{
			var vpj = verts[j];
			var vpi = verts[i];
			var edge = vpi - vpj;
			var diff = p0 - vpj;
			var n = Perp2D(edge, diff);
			var d = Perp2D(dir, edge);
			if (MathF.Abs(d) < eps)
			{
				if (n < 0)
				{
					return false;
				}
				continue;
			}

			var t = n / d;
			if (d < 0)
			{
				if (t > tmin)
				{
					tmin = t;
					segMin = j;
					if (tmin > tmax)
					{
						return false;
					}
				}
			}
			else
			{
				if (t < tmax)
				{
					tmax = t;
					segMax = j;
					if (tmax < tmin)
					{
						return false;
					}
				}
			}
		}

		return true;
	}

	public static int OppositeTile(int side) => (side + 4) & 0x7;
}
