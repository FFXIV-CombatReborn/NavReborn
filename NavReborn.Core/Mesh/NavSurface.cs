using System;
using System.Numerics;

namespace NavReborn.Core.Mesh;

internal readonly struct NavSurface(NavTileData data, int index)
{
	private readonly NavPoly _poly = data.Polys[index];
	private readonly NavPolyDetail _detail = index < data.DetailMeshes.Length ? data.DetailMeshes[index] : default;

	public int Count => _poly.IsOffMesh ? 0 : _detail.TriCount > 0 ? _detail.TriCount : _poly.VertCount - 2;

	private Vector3 Vertex(int i) => i < _poly.VertCount
		? data.Verts[data.PolyVerts[_poly.DataOffset + i]]
		: data.DetailVerts[_detail.VertBase + i - _poly.VertCount];

	public int Clip(int triangle, Vector3 min, Vector3 max, Span<Vector3> vertices)
	{
		if (_detail.TriCount > 0)
		{
			var tri = data.DetailTris[_detail.TriBase + triangle];
			vertices[0] = Vertex(tri.V0);
			vertices[1] = Vertex(tri.V1);
			vertices[2] = Vertex(tri.V2);
		}
		else
		{
			vertices[0] = Vertex(0);
			vertices[1] = Vertex(triangle + 1);
			vertices[2] = Vertex(triangle + 2);
		}

		Span<Vector3> scratch = stackalloc Vector3[9];
		var count = 3;
		for (var axis = 0; axis < 3 && count > 0; ++axis)
		{
			count = ClipPlane(vertices[..count], scratch, axis, min[axis], true);
			count = ClipPlane(scratch[..count], vertices, axis, max[axis], false);
		}
		return count;
	}

	private static int ClipPlane(ReadOnlySpan<Vector3> input, Span<Vector3> output, int axis, float bound, bool lower)
	{
		if (input.IsEmpty)
		{
			return 0;
		}
		var count = 0;
		var prev = input[^1];
		foreach (var point in input)
		{
			if (prev[axis] < bound && point[axis] > bound || prev[axis] > bound && point[axis] < bound)
			{
				var cut = Vector3.Lerp(prev, point, (bound - prev[axis]) / (point[axis] - prev[axis]));
				cut[axis] = bound;
				output[count++] = cut;
			}
			if (lower ? point[axis] >= bound : point[axis] <= bound)
			{
				output[count++] = point;
			}
			prev = point;
		}
		return count;
	}

	public bool ClosestPoint(Vector3 p, Vector3 extent, out Vector3 closest)
	{
		var best = float.PositiveInfinity;
		closest = default;
		Span<Vector3> vertices = stackalloc Vector3[9];
		for (var i = 0; i < Count; ++i)
		{
			var count = Clip(i, p - extent, p + extent, vertices);
			for (var j = 0; j < count; ++j)
			{
				var a = vertices[j];
				var b = vertices[(j + 1) % count];
				var ab = b - a;
				var len = ab.LengthSquared();
				var candidate = len == 0 ? a : a + ab * Math.Clamp(Vector3.Dot(p - a, ab) / len, 0, 1);
				var distance = Vector3.DistanceSquared(candidate, p);
				if (distance < best)
				{
					closest = candidate;
					best = distance;
				}
				if (j == 0 || j + 1 >= count)
				{
					continue;
				}
				var normal = Vector3.Cross(ab, vertices[0] - a);
				var normSq = normal.LengthSquared();
				if (normSq == 0)
				{
					continue;
				}
				var projected = p - normal * (Vector3.Dot(p - a, normal) / normSq);
				if (NavGeom.ClosestHeightPointTriangle(projected, a, b, vertices[0], out var y))
				{
					projected.Y = y;
					distance = Vector3.DistanceSquared(projected, p);
					if (distance < best)
					{
						closest = projected;
						best = distance;
					}
				}
			}
		}
		return float.IsFinite(best);
	}
}
