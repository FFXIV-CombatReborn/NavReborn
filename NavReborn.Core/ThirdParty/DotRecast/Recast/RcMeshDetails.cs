#nullable disable
/*
Copyright (c) 2009-2010 Mikko Mononen memon@inside.org
recast4j copyright (c) 2015-2019 Piotr Piastucki piotr@jtilia.org
DotRecast Copyright (c) 2023 Choi Ikpil ikpil@naver.com

This software is provided 'as-is', without any express or implied
warranty.  In no event will the authors be held liable for any damages
arising from the use of this software.
Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:
1. The origin of this software must not be misrepresented; you must not
 claim that you wrote the original software. If you use this software
 in a product, an acknowledgment in the product documentation would be
 appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
 misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
*/

using DotRecast.Core;
using DotRecast.Core.Numerics;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using static DotRecast.Recast.RcConstants;

namespace DotRecast.Recast
{
	using static RcCommons;


	public static class RcMeshDetails
	{
		public const int MAX_VERTS = 127;
		public const int MAX_TRIS = 255; // Max tris for delaunay is 2n-2-k (n=num verts, k=num hull verts).
		public const int MAX_VERTS_PER_EDGE = 32;

		public const int RC_UNSET_HEIGHT = RcConstants.RC_SPAN_MAX_HEIGHT;
		public const int EV_UNDEF = -1;
		public const int EV_HULL = -2;


		private static float Vdot2(float[] a, float[] b)
		{
			return a[0] * b[0] + a[2] * b[2];
		}

		private static float Vdot2(RcVec3f a, RcVec3f b)
		{
			return a.X * b.X + a.Z * b.Z;
		}


		private static float VdistSq2(float[] verts, int p, int q)
		{
			var dx = verts[q + 0] - verts[p + 0];
			var dy = verts[q + 2] - verts[p + 2];
			return dx * dx + dy * dy;
		}

		private static float Vdist2(float[] verts, int p, int q)
		{
			return MathF.Sqrt(VdistSq2(verts, p, q));
		}

		private static float VdistSq2(float[] p, float[] q)
		{
			var dx = q[0] - p[0];
			var dy = q[2] - p[2];
			return dx * dx + dy * dy;
		}

		private static float VdistSq2(float[] p, RcVec3f q)
		{
			var dx = q.X - p[0];
			var dy = q.Z - p[2];
			return dx * dx + dy * dy;
		}


		private static float VdistSq2(RcVec3f p, RcVec3f q)
		{
			var dx = q.X - p.X;
			var dy = q.Z - p.Z;
			return dx * dx + dy * dy;
		}


		private static float Vdist2(float[] p, float[] q)
		{
			return MathF.Sqrt(VdistSq2(p, q));
		}

		private static float Vdist2(RcVec3f p, RcVec3f q)
		{
			return MathF.Sqrt(VdistSq2(p, q));
		}

		private static float Vdist2(float[] p, RcVec3f q)
		{
			return MathF.Sqrt(VdistSq2(p, q));
		}


		private static float VdistSq2(float[] p, float[] verts, int q)
		{
			var dx = verts[q + 0] - p[0];
			var dy = verts[q + 2] - p[2];
			return dx * dx + dy * dy;
		}

		private static float VdistSq2(RcVec3f p, float[] verts, int q)
		{
			var dx = verts[q + 0] - p.X;
			var dy = verts[q + 2] - p.Z;
			return dx * dx + dy * dy;
		}


		private static float Vdist2(float[] p, float[] verts, int q)
		{
			return MathF.Sqrt(VdistSq2(p, verts, q));
		}

		private static float Vdist2(RcVec3f p, float[] verts, int q)
		{
			return MathF.Sqrt(VdistSq2(p, verts, q));
		}


		private static float Vcross2(float[] verts, int p1, int p2, int p3)
		{
			var u1 = verts[p2 + 0] - verts[p1 + 0];
			var v1 = verts[p2 + 2] - verts[p1 + 2];
			var u2 = verts[p3 + 0] - verts[p1 + 0];
			var v2 = verts[p3 + 2] - verts[p1 + 2];
			return u1 * v2 - v1 * u2;
		}

		private static float Vcross2(float[] p1, float[] p2, float[] p3)
		{
			var u1 = p2[0] - p1[0];
			var v1 = p2[2] - p1[2];
			var u2 = p3[0] - p1[0];
			var v2 = p3[2] - p1[2];
			return u1 * v2 - v1 * u2;
		}

		private static float Vcross2(RcVec3f p1, RcVec3f p2, RcVec3f p3)
		{
			var u1 = p2.X - p1.X;
			var v1 = p2.Z - p1.Z;
			var u2 = p3.X - p1.X;
			var v2 = p3.Z - p1.Z;
			return u1 * v2 - v1 * u2;
		}


		private static bool CircumCircle(float[] verts, int p1, int p2, int p3, ref RcVec3f c, ref float r)
		{
			const float EPS = 1e-6f;
			// Calculate the circle relative to p1, to avoid some precision issues.
			var p1v = RcVec.ToVec3(verts, p1);
			var v1 = new RcVec3f();
			var v2 = RcVec.ToVec3(verts, p2) - p1v;
			var v3 = RcVec.ToVec3(verts, p3) - p1v;

			var cp = Vcross2(v1, v2, v3);
			if (MathF.Abs(cp) > EPS)
			{
				var v1Sq = Vdot2(v1, v1);
				var v2Sq = Vdot2(v2, v2);
				var v3Sq = Vdot2(v3, v3);
				c.X = (v1Sq * (v2.Z - v3.Z) + v2Sq * (v3.Z - v1.Z) + v3Sq * (v1.Z - v2.Z)) / (2 * cp);
				c.Y = 0;
				c.Z = (v1Sq * (v3.X - v2.X) + v2Sq * (v1.X - v3.X) + v3Sq * (v2.X - v1.X)) / (2 * cp);
				r = Vdist2(c, v1);
				c += p1v;
				return true;
			}

			c = p1v;
			r = 0f;
			return false;
		}

		private static void AddTriangleDistances(DetailSamples samples, float[] verts, int a, int b, int c)
		{
			const float EPS = 1e-4f;
			var va = RcVec.ToVec3(verts, a);
			var v0 = RcVec.ToVec3(verts, c) - va;
			var v1 = RcVec.ToVec3(verts, b) - va;

			var dot00 = Vdot2(v0, v0);
			var dot01 = Vdot2(v0, v1);
			var dot11 = Vdot2(v1, v1);

			// Compute barycentric coordinates
			var invDenom = 1.0f / (dot00 * dot11 - dot01 * dot01);
			for (var i = 0; i < samples.count; i += Vector<float>.Count)
			{
				var v2x = new Vector<float>(samples.xs, i) - new Vector<float>(va.X);
				var v2z = new Vector<float>(samples.zs, i) - new Vector<float>(va.Z);
				var dot02 = v0.X * v2x + v0.Z * v2z;
				var dot12 = v1.X * v2x + v1.Z * v2z;
				var u = (dot11 * dot02 - dot01 * dot12) * invDenom;
				var v = (dot00 * dot12 - dot01 * dot02) * invDenom;

				// If point lies inside the triangle, return interpolated y-coord.
				var inside = Vector.GreaterThanOrEqual(u, new Vector<float>(-EPS))
					& Vector.GreaterThanOrEqual(v, new Vector<float>(-EPS))
					& Vector.LessThanOrEqual(u + v, new Vector<float>(1 + EPS));
				var y = new Vector<float>(va.Y) + v0.Y * u + v1.Y * v;
				var distance = Vector.Abs(y - new Vector<float>(samples.ys, i));
				var nearest = new Vector<float>(samples.distances, i);
				Vector.ConditionalSelect(inside & Vector.LessThan(distance, nearest), distance, nearest).CopyTo(samples.distances, i);
			}
		}

		private static float DistancePtSeg(float[] verts, int pt, int p, int q)
		{
			var pqx = verts[q + 0] - verts[p + 0];
			var pqy = verts[q + 1] - verts[p + 1];
			var pqz = verts[q + 2] - verts[p + 2];
			var dx = verts[pt + 0] - verts[p + 0];
			var dy = verts[pt + 1] - verts[p + 1];
			var dz = verts[pt + 2] - verts[p + 2];
			var d = pqx * pqx + pqy * pqy + pqz * pqz;
			var t = pqx * dx + pqy * dy + pqz * dz;
			if (d > 0)
			{
				t /= d;
			}

			if (t < 0)
			{
				t = 0;
			}
			else if (t > 1)
			{
				t = 1;
			}

			dx = verts[p + 0] + t * pqx - verts[pt + 0];
			dy = verts[p + 1] + t * pqy - verts[pt + 1];
			dz = verts[p + 2] + t * pqz - verts[pt + 2];

			return dx * dx + dy * dy + dz * dz;
		}

		private static float DistancePtSeg2d(RcVec3f verts, float[] poly, int p, int q)
		{
			var pqx = poly[q + 0] - poly[p + 0];
			var pqz = poly[q + 2] - poly[p + 2];
			var dx = verts.X - poly[p + 0];
			var dz = verts.Z - poly[p + 2];
			var d = pqx * pqx + pqz * pqz;
			var t = pqx * dx + pqz * dz;
			if (d > 0)
			{
				t /= d;
			}

			if (t < 0)
			{
				t = 0;
			}
			else if (t > 1)
			{
				t = 1;
			}

			dx = poly[p + 0] + t * pqx - verts.X;
			dz = poly[p + 2] + t * pqz - verts.Z;

			return dx * dx + dz * dz;
		}

		private static float DistancePtSeg2d(float[] verts, int pt, float[] poly, int p, int q)
		{
			var pqx = poly[q + 0] - poly[p + 0];
			var pqz = poly[q + 2] - poly[p + 2];
			var dx = verts[pt + 0] - poly[p + 0];
			var dz = verts[pt + 2] - poly[p + 2];
			var d = pqx * pqx + pqz * pqz;
			var t = pqx * dx + pqz * dz;
			if (d > 0)
			{
				t /= d;
			}

			if (t < 0)
			{
				t = 0;
			}
			else if (t > 1)
			{
				t = 1;
			}

			dx = poly[p + 0] + t * pqx - verts[pt + 0];
			dz = poly[p + 2] + t * pqz - verts[pt + 2];

			return dx * dx + dz * dz;
		}

		private static int FindWorstSample(DetailSamples samples, float[] verts, List<int> tris, out float worstDistance)
		{
			Array.Fill(samples.distances, float.MaxValue, 0, samples.count);
			for (var t = 0; t < tris.Count; t += 4)
			{
				AddTriangleDistances(samples, verts, tris[t + 0] * 3, tris[t + 1] * 3, tris[t + 2] * 3);
			}

			var worst = -1;
			worstDistance = 0;
			for (var i = 0; i < samples.count; ++i)
			{
				var distance = samples.distances[i];
				if (distance > worstDistance && distance != float.MaxValue && !samples.added[i])
				{
					worstDistance = distance;
					worst = i;
				}
			}
			return worst;
		}

		private static float DistToPoly(int nvert, float[] verts, RcVec3f p)
		{
			var dmin = float.MaxValue;
			int i, j;
			var c = false;
			for (i = 0, j = nvert - 1; i < nvert; j = i++)
			{
				var vi = i * 3;
				var vj = j * 3;
				if (((verts[vi + 2] > p.Z) != (verts[vj + 2] > p.Z)) && (p.X < (verts[vj + 0] - verts[vi + 0])
						* (p.Z - verts[vi + 2]) / (verts[vj + 2] - verts[vi + 2]) + verts[vi + 0]))
				{
					c = !c;
				}

				dmin = Math.Min(dmin, DistancePtSeg2d(p, verts, vj, vi));
			}

			return c ? -dmin : dmin;
		}

		private static int GetHeight(float fx, float fy, float fz, float cs, float ics, float ch, int radius,
			RcHeightPatch hp)
		{
			var ix = (int)MathF.Floor(fx * ics + 0.01f);
			var iz = (int)MathF.Floor(fz * ics + 0.01f);
			ix = Math.Clamp(ix - hp.xmin, 0, hp.width - 1);
			iz = Math.Clamp(iz - hp.ymin, 0, hp.height - 1);
			var h = hp.data[ix + iz * hp.width];
			if (h == RC_UNSET_HEIGHT)
			{
				// Special case when data might be bad.
				// Walk adjacent cells in a spiral up to 'radius', and look
				// for a pixel which has a valid height.
				int x = 1, z = 0, dx = 1, dz = 0;
				var maxSize = radius * 2 + 1;
				var maxIter = maxSize * maxSize - 1;

				var nextRingIterStart = 8;
				var nextRingIters = 16;

				var dmin = float.MaxValue;
				for (var i = 0; i < maxIter; ++i)
				{
					var nx = ix + x;
					var nz = iz + z;

					if (nx >= 0 && nz >= 0 && nx < hp.width && nz < hp.height)
					{
						var nh = hp.data[nx + nz * hp.width];
						if (nh != RC_UNSET_HEIGHT)
						{
							var d = MathF.Abs(nh * ch - fy);
							if (d < dmin)
							{
								h = nh;
								dmin = d;
							}
						}
					}

					// We are searching in a grid which looks approximately like this:
					// __________
					// |2 ______ 2|
					// | |1 __ 1| |
					// | | |__| | |
					// | |______| |
					// |__________|
					// We want to find the best height as close to the center cell as possible. This means that
					// if we find a height in one of the neighbor cells to the center, we don't want to
					// expand further out than the 8 neighbors - we want to limit our search to the closest
					// of these "rings", but the best height in the ring.
					// For example, the center is just 1 cell. We checked that at the entrance to the function.
					// The next "ring" contains 8 cells (marked 1 above). Those are all the neighbors to the center cell.
					// The next one again contains 16 cells (marked 2). In general each ring has 8 additional cells, which
					// can be thought of as adding 2 cells around the "center" of each side when we expand the ring.
					// Here we detect if we are about to enter the next ring, and if we are and we have found
					// a height, we abort the search.
					if (i + 1 == nextRingIterStart)
					{
						if (h != RC_UNSET_HEIGHT)
						{
							break;
						}

						nextRingIterStart += nextRingIters;
						nextRingIters += 8;
					}

					if ((x == z) || ((x < 0) && (x == -z)) || ((x > 0) && (x == 1 - z)))
					{
						var tmp = dx;
						dx = -dz;
						dz = tmp;
					}

					x += dx;
					z += dz;
				}
			}

			return h;
		}

		private static int FindEdge(List<int> edges, int s, int t)
		{
			var data = CollectionsMarshal.AsSpan(edges);
			for (var e = 0; e + 3 < data.Length; e += 4)
			{
				if ((data[e + 0] == s && data[e + 1] == t) || (data[e + 0] == t && data[e + 1] == s))
				{
					return e / 4;
				}
			}

			return EV_UNDEF;
		}

		private static void AddEdge(RcContext ctx, List<int> edges, int maxEdges, int s, int t, int l, int r)
		{
			if (edges.Count / 4 >= maxEdges)
			{
				throw new Exception("addEdge: Too many edges (" + edges.Count / 4 + "/" + maxEdges + ").");
			}

			// Add edge if not already in the triangulation.
			var e = FindEdge(edges, s, t);
			if (e == EV_UNDEF)
			{
				edges.Add(s);
				edges.Add(t);
				edges.Add(l);
				edges.Add(r);
			}
		}

		private static void UpdateLeftFace(List<int> edges, int e, int s, int t, int f)
		{
			if (edges[e + 0] == s && edges[e + 1] == t && edges[e + 2] == EV_UNDEF)
			{
				edges[e + 2] = f;
			}
			else if (edges[e + 1] == s && edges[e + 0] == t && edges[e + 3] == EV_UNDEF)
			{
				edges[e + 3] = f;
			}
		}

		private static bool OverlapSegSeg2d(float[] verts, int a, int b, int c, int d)
		{
			var a1 = Vcross2(verts, a, b, d);
			var a2 = Vcross2(verts, a, b, c);
			if (a1 * a2 < 0.0f)
			{
				var a3 = Vcross2(verts, c, d, a);
				var a4 = a3 + a2 - a1;
				if (a3 * a4 < 0.0f)
				{
					return true;
				}
			}

			return false;
		}

		private static bool OverlapEdges(float[] pts, List<int> edges, int s1, int t1)
		{
			var data = CollectionsMarshal.AsSpan(edges);
			for (var e = 0; e + 3 < data.Length; e += 4)
			{
				var s0 = data[e + 0];
				var t0 = data[e + 1];
				// Same or connected edges do not overlap.
				if (s0 == s1 || s0 == t1 || t0 == s1 || t0 == t1)
				{
					continue;
				}

				if (OverlapSegSeg2d(pts, s0 * 3, t0 * 3, s1 * 3, t1 * 3))
				{
					return true;
				}
			}

			return false;
		}

		static int CompleteFacet(RcContext ctx, float[] pts, int npts, List<int> edges, int maxEdges, int nfaces, int e)
		{
			const float EPS = 1e-5f;

			var edge = e * 4;

			// Cache s and t.
			int s, t;
			if (edges[edge + 2] == EV_UNDEF)
			{
				s = edges[edge + 0];
				t = edges[edge + 1];
			}
			else if (edges[edge + 3] == EV_UNDEF)
			{
				s = edges[edge + 1];
				t = edges[edge + 0];
			}
			else
			{
				// Edge already completed.
				return nfaces;
			}

			// Find best point on left of edge.
			var pt = npts;
			var c = new RcVec3f();
			var r = -1f;
			for (var u = 0; u < npts; ++u)
			{
				if (u == s || u == t)
				{
					continue;
				}

				if (Vcross2(pts, s * 3, t * 3, u * 3) > EPS)
				{
					if (r < 0)
					{
						// The circle is not updated yet, do it now.
						pt = u;
						CircumCircle(pts, s * 3, t * 3, u * 3, ref c, ref r);
						continue;
					}

					var d = Vdist2(c, pts, u * 3);
					var tol = 0.001f;
					if (d > r * (1 + tol))
					{
						// Outside current circumcircle, skip.
						continue;
					}
					else if (d < r * (1 - tol))
					{
						// Inside safe circumcircle, update circle.
						pt = u;
						CircumCircle(pts, s * 3, t * 3, u * 3, ref c, ref r);
					}
					else
					{
						// Inside epsilon circum circle, do extra tests to make sure the edge is valid.
						// s-u and t-u cannot overlap with s-pt nor t-pt if they exists.
						if (OverlapEdges(pts, edges, s, u))
						{
							continue;
						}

						if (OverlapEdges(pts, edges, t, u))
						{
							continue;
						}

						// Edge is valid.
						pt = u;
						CircumCircle(pts, s * 3, t * 3, u * 3, ref c, ref r);
					}
				}
			}

			// Add new triangle or update edge info if s-t is on hull.
			if (pt < npts)
			{
				// Update face information of edge being completed.
				UpdateLeftFace(edges, e * 4, s, t, nfaces);

				// Add new edge or update face info of old edge.
				e = FindEdge(edges, pt, s);
				if (e == EV_UNDEF)
				{
					AddEdge(ctx, edges, maxEdges, pt, s, nfaces, EV_UNDEF);
				}
				else
				{
					UpdateLeftFace(edges, e * 4, pt, s, nfaces);
				}

				// Add new edge or update face info of old edge.
				e = FindEdge(edges, t, pt);
				if (e == EV_UNDEF)
				{
					AddEdge(ctx, edges, maxEdges, t, pt, nfaces, EV_UNDEF);
				}
				else
				{
					UpdateLeftFace(edges, e * 4, t, pt, nfaces);
				}

				nfaces++;
			}
			else
			{
				UpdateLeftFace(edges, e * 4, s, t, EV_HULL);
			}

			return nfaces;
		}

		private static void DelaunayHull(RcContext ctx, int npts, float[] pts, int nhull, int[] hull, List<int> tris, List<int> edges)
		{
			var nfaces = 0;
			var maxEdges = npts * 10;
			edges.Clear();
			for (int i = 0, j = nhull - 1; i < nhull; j = i++)
			{
				AddEdge(ctx, edges, maxEdges, hull[j], hull[i], EV_HULL, EV_UNDEF);
			}

			var currentEdge = 0;
			while (currentEdge < edges.Count / 4)
			{
				if (edges[currentEdge * 4 + 2] == EV_UNDEF)
				{
					nfaces = CompleteFacet(ctx, pts, npts, edges, maxEdges, nfaces, currentEdge);
				}

				if (edges[currentEdge * 4 + 3] == EV_UNDEF)
				{
					nfaces = CompleteFacet(ctx, pts, npts, edges, maxEdges, nfaces, currentEdge);
				}

				currentEdge++;
			}

			// Create tris
			tris.Clear();
			for (var i = 0; i < nfaces * 4; ++i)
			{
				tris.Add(-1);
			}

			for (var i = 0; i < edges.Count / 4; ++i)
			{
				var e = i * 4;
				if (edges[e + 3] >= 0)
				{
					// Left face
					var t = edges[e + 3] * 4;
					if (tris[t + 0] == -1)
					{
						tris[t + 0] = edges[e + 0];
						tris[t + 1] = edges[e + 1];
					}
					else if (tris[t + 0] == edges[e + 1])
					{
						tris[t + 2] = edges[e + 0];
					}
					else if (tris[t + 1] == edges[e + 0])
					{
						tris[t + 2] = edges[e + 1];
					}
				}

				if (edges[e + 2] >= 0)
				{
					// Right
					var t = edges[e + 2] * 4;
					if (tris[t + 0] == -1)
					{
						tris[t + 0] = edges[e + 1];
						tris[t + 1] = edges[e + 0];
					}
					else if (tris[t + 0] == edges[e + 0])
					{
						tris[t + 2] = edges[e + 1];
					}
					else if (tris[t + 1] == edges[e + 1])
					{
						tris[t + 2] = edges[e + 0];
					}
				}
			}

			for (var i = 0; i < tris.Count / 4; ++i)
			{
				var t = i * 4;
				if (tris[t + 0] == -1 || tris[t + 1] == -1 || tris[t + 2] == -1)
				{
					// ctx.Log(RC_LOG_WARNING, "delaunayHull: Removing dangling face %d [%d,%d,%d].", i, t.x,t.y,t.z);
					tris[t + 0] = tris[tris.Count - 4];
					tris[t + 1] = tris[tris.Count - 3];
					tris[t + 2] = tris[tris.Count - 2];
					tris[t + 3] = tris[tris.Count - 1];
					tris.RemoveRange(tris.Count - 4, 4);
					--i;
				}
			}
		}

		// Calculate minimum extend of the polygon.
		private static float PolyMinExtent(float[] verts, int nverts)
		{
			var minDist = float.MaxValue;
			for (var i = 0; i < nverts; i++)
			{
				var ni = (i + 1) % nverts;
				var p1 = i * 3;
				var p2 = ni * 3;
				float maxEdgeDist = 0;
				for (var j = 0; j < nverts; j++)
				{
					if (j == i || j == ni)
					{
						continue;
					}

					var d = DistancePtSeg2d(verts, j * 3, verts, p1, p2);
					maxEdgeDist = Math.Max(maxEdgeDist, d);
				}

				minDist = Math.Min(minDist, maxEdgeDist);
			}

			return MathF.Sqrt(minDist);
		}

		private static void TriangulateHull(int nverts, float[] verts, int nhull, int[] hull, int nin, List<int> tris)
		{
			int start = 0, left = 1, right = nhull - 1;

			// Start from an ear with shortest perimeter.
			// This tends to favor well formed triangles as starting point.
			var dmin = float.MaxValue;
			for (var i = 0; i < nhull; i++)
			{
				if (hull[i] >= nin)
				{
					continue; // Ears are triangles with original vertices as middle vertex while others are actually line
				}

				// segments on edges
				var pi = RcMeshs.Prev(i, nhull);
				var ni = RcMeshs.Next(i, nhull);
				var pv = hull[pi] * 3;
				var cv = hull[i] * 3;
				var nv = hull[ni] * 3;
				var d = Vdist2(verts, pv, cv) + Vdist2(verts, cv, nv) + Vdist2(verts, nv, pv);
				if (d < dmin)
				{
					start = i;
					left = ni;
					right = pi;
					dmin = d;
				}
			}

			// Add first triangle
			tris.Add(hull[start]);
			tris.Add(hull[left]);
			tris.Add(hull[right]);
			tris.Add(0);

			// Triangulate the polygon by moving left or right,
			// depending on which triangle has shorter perimeter.
			// This heuristic was chose empirically, since it seems
			// handle tessellated straight edges well.
			while (RcMeshs.Next(left, nhull) != right)
			{
				// Check to see if se should advance left or right.
				var nleft = RcMeshs.Next(left, nhull);
				var nright = RcMeshs.Prev(right, nhull);

				var cvleft = hull[left] * 3;
				var nvleft = hull[nleft] * 3;
				var cvright = hull[right] * 3;
				var nvright = hull[nright] * 3;
				var dleft = Vdist2(verts, cvleft, nvleft) + Vdist2(verts, nvleft, cvright);
				var dright = Vdist2(verts, cvright, nvright) + Vdist2(verts, cvleft, nvright);

				if (dleft < dright)
				{
					tris.Add(hull[left]);
					tris.Add(hull[nleft]);
					tris.Add(hull[right]);
					tris.Add(0);
					left = nleft;
				}
				else
				{
					tris.Add(hull[left]);
					tris.Add(hull[nright]);
					tris.Add(hull[right]);
					tris.Add(0);
					right = nright;
				}
			}
		}

		private static float GetJitterX(int i)
		{
			return (((i * 0x8da6b343) & 0xffff) / 65535.0f * 2.0f) - 1.0f;
		}

		private static float GetJitterY(int i)
		{
			return (((i * 0xd8163841) & 0xffff) / 65535.0f * 2.0f) - 1.0f;
		}

		private sealed class DetailSamples
		{
			public int count;
			public float[] xs = [];
			public float[] ys = [];
			public float[] zs = [];
			public float[] distances = [];
			public bool[] added = [];

			public void Add(float x, float y, float z)
			{
				if (count == xs.Length)
				{
					var capacity = Math.Max(512, count * 2);
					Array.Resize(ref xs, capacity);
					Array.Resize(ref ys, capacity);
					Array.Resize(ref zs, capacity);
					Array.Resize(ref distances, capacity);
					Array.Resize(ref added, capacity);
				}

				xs[count] = x;
				ys[count] = y;
				zs[count] = z;
				added[count++] = false;
			}
		}

		private sealed class DetailBuffers
		{
			public readonly DetailSamples samples = new();
			public readonly List<int> edges = new(512);
			public readonly List<int> heightQueue = new(512);
			public readonly float[] edge = new float[(MAX_VERTS_PER_EDGE + 1) * 3];
			public readonly int[] edgeIndices = new int[MAX_VERTS_PER_EDGE];
			public readonly int[] hull = new int[MAX_VERTS];
		}

		static int BuildPolyDetail(RcContext ctx, float[] @in, int nin, float sampleDist, float sampleMaxError,
			int heightSearchRadius, RcCompactHeightfield chf, RcHeightPatch hp, float[] verts, List<int> tris, DetailBuffers buffers)
		{
			var samples = buffers.samples;
			var nverts = 0;
			var edge = buffers.edge;
			var hull = buffers.hull;
			var idx = buffers.edgeIndices;
			var nhull = 0;

			nverts = nin;

			for (var i = 0; i < nin; ++i)
			{
				RcVec.Copy(verts, i * 3, @in, i * 3);
			}

			tris.Clear();

			var cs = chf.cs;
			var ics = 1.0f / cs;

			// Calculate minimum extents of the polygon based on input data.
			var minExtent = PolyMinExtent(verts, nverts);

			// Tessellate outlines.
			// This is done in separate pass in order to ensure
			// seamless height values across the ply boundaries.
			if (sampleDist > 0)
			{
				for (int i = 0, j = nin - 1; i < nin; j = i++)
				{
					var vj = j * 3;
					var vi = i * 3;
					var swapped = false;
					// Make sure the segments are always handled in same order
					// using lexological sort or else there will be seams.
					if (MathF.Abs(@in[vj + 0] - @in[vi + 0]) < 1e-6f)
					{
						if (@in[vj + 2] > @in[vi + 2])
						{
							(vi, vj) = (vj, vi);
							swapped = true;
						}
					}
					else
					{
						if (@in[vj + 0] > @in[vi + 0])
						{
							(vi, vj) = (vj, vi);
							swapped = true;
						}
					}

					// Create samples along the edge.
					var dx = @in[vi + 0] - @in[vj + 0];
					var dy = @in[vi + 1] - @in[vj + 1];
					var dz = @in[vi + 2] - @in[vj + 2];
					var d = MathF.Sqrt(dx * dx + dz * dz);
					var nn = 1 + (int)MathF.Floor(d / sampleDist);
					if (nn >= MAX_VERTS_PER_EDGE)
					{
						nn = MAX_VERTS_PER_EDGE - 1;
					}

					if (nverts + nn >= MAX_VERTS)
					{
						nn = MAX_VERTS - 1 - nverts;
					}

					for (var k = 0; k <= nn; ++k)
					{
						var u = (float)k / (float)nn;
						var pos = k * 3;
						edge[pos + 0] = @in[vj + 0] + dx * u;
						edge[pos + 1] = @in[vj + 1] + dy * u;
						edge[pos + 2] = @in[vj + 2] + dz * u;
						edge[pos + 1] = GetHeight(edge[pos + 0], edge[pos + 1], edge[pos + 2], cs, ics, chf.ch,
							heightSearchRadius, hp) * chf.ch;
					}

					// Simplify samples.
					idx[0] = 0;
					idx[1] = nn;
					var nidx = 2;
					for (var k = 0; k < nidx - 1;)
					{
						var a = idx[k];
						var b = idx[k + 1];
						var va = a * 3;
						var vb = b * 3;
						// Find maximum deviation along the segment.
						float maxd = 0;
						var maxi = -1;
						for (var m = a + 1; m < b; ++m)
						{
							var dev = DistancePtSeg(edge, m * 3, va, vb);
							if (dev > maxd)
							{
								maxd = dev;
								maxi = m;
							}
						}

						// If the max deviation is larger than accepted error,
						// add new point, else continue to next segment.
						if (maxi != -1 && maxd > sampleMaxError * sampleMaxError)
						{
							for (var m = nidx; m > k; --m)
							{
								idx[m] = idx[m - 1];
							}

							idx[k + 1] = maxi;
							nidx++;
						}
						else
						{
							++k;
						}
					}

					hull[nhull++] = j;
					// Add new vertices.
					if (swapped)
					{
						for (var k = nidx - 2; k > 0; --k)
						{
							RcVec.Copy(verts, nverts * 3, edge, idx[k] * 3);
							hull[nhull++] = nverts;
							nverts++;
						}
					}
					else
					{
						for (var k = 1; k < nidx - 1; ++k)
						{
							RcVec.Copy(verts, nverts * 3, edge, idx[k] * 3);
							hull[nhull++] = nverts;
							nverts++;
						}
					}
				}
			}

			// If the polygon minimum extent is small (sliver or small triangle), do not try to add internal points.
			if (minExtent < sampleDist * 2)
			{
				TriangulateHull(nverts, verts, nhull, hull, nin, tris);
				SetTriFlags(tris, nhull, hull);
				return nverts;
			}

			// Tessellate the base mesh.
			// We're using the triangulateHull instead of delaunayHull as it tends to
			// create a bit better triangulation for long thin triangles when there
			// are no internal points.
			TriangulateHull(nverts, verts, nhull, hull, nin, tris);

			if (tris.Count == 0)
			{
				// Could not triangulate the poly, make sure there is some valid data there.
				throw new Exception("buildPolyDetail: Could not triangulate polygon (" + nverts + ") verts).");
			}

			if (sampleDist > 0)
			{
				// Create sample locations in a grid.
				var bmin = RcVec.ToVec3(@in);
				var bmax = bmin;
				for (var i = 1; i < nin; ++i)
				{
					var v = RcVec.ToVec3(@in, i * 3);
					bmin = RcVec3f.Min(bmin, v);
					bmax = RcVec3f.Max(bmax, v);
				}

				var x0 = (int)MathF.Floor(bmin.X / sampleDist);
				var x1 = (int)MathF.Ceiling(bmax.X / sampleDist);
				var z0 = (int)MathF.Floor(bmin.Z / sampleDist);
				var z1 = (int)MathF.Ceiling(bmax.Z / sampleDist);
				samples.count = 0;
				for (var z = z0; z < z1; ++z)
				{
					for (var x = x0; x < x1; ++x)
					{
						var pt = new RcVec3f
						{
							X = x * sampleDist,
							Y = (bmax.Y + bmin.Y) * 0.5f,
							Z = z * sampleDist
						};
						// Make sure the samples are not too close to the edges.
						if (DistToPoly(nin, @in, pt) > -sampleDist / 2)
						{
							continue;
						}

						// The sample location is jittered to get rid of some bad triangulations
						// which are cause by symmetrical data from the grid structure.
						samples.Add(
							x * sampleDist + GetJitterX(samples.count) * cs * 0.1f,
							GetHeight(pt.X, pt.Y, pt.Z, cs, ics, chf.ch, heightSearchRadius, hp) * chf.ch,
							z * sampleDist + GetJitterY(samples.count) * cs * 0.1f);
					}
				}

				// Add the samples starting from the one that has the most
				// error. The procedure stops when all samples are added
				// or when the max error is within treshold.
				for (var iter = 0; iter < samples.count; ++iter)
				{
					if (nverts >= MAX_VERTS)
					{
						break;
					}

					// Find sample with most error.
					var besti = FindWorstSample(samples, verts, tris, out var bestd);

					// If the max error is within accepted threshold, stop tesselating.
					if (bestd <= sampleMaxError || besti == -1)
					{
						break;
					}

					// Mark sample as added.
					samples.added[besti] = true;
					// Add the new sample point.
					verts[nverts * 3 + 0] = samples.xs[besti];
					verts[nverts * 3 + 1] = samples.ys[besti];
					verts[nverts * 3 + 2] = samples.zs[besti];
					nverts++;

					// Create new triangulation.
					// TODO: Incremental add instead of full rebuild.
					DelaunayHull(ctx, nverts, verts, nhull, hull, tris, buffers.edges);
				}
			}

			var ntris = tris.Count / 4;
			if (ntris > MAX_TRIS)
			{
				var subList = tris.GetRange(0, MAX_TRIS * 4);
				tris.Clear();
				tris.AddRange(subList);
				throw new Exception("rcBuildPolyMeshDetail: Shrinking triangle count from " + ntris + " to max " + MAX_TRIS);
			}

			SetTriFlags(tris, nhull, hull);
			return nverts;
		}

		static bool OnHull(int a, int b, int nhull, int[] hull)
		{
			// All internal sampled points come after the hull so we can early out for those.
			if (a >= nhull || b >= nhull)
			{
				return false;
			}

			for (int j = nhull - 1, i = 0; i < nhull; j = i++)
			{
				if (a == hull[j] && b == hull[i])
				{
					return true;
				}
			}

			return false;
		}

		// Find edges that lie on hull and mark them as such.
		static void SetTriFlags(List<int> tris, int nhull, int[] hull)
		{
			// Matches DT_DETAIL_EDGE_BOUNDARY
			const int DETAIL_EDGE_BOUNDARY = 0x1;

			for (var i = 0; i < tris.Count; i += 4)
			{
				var a = tris[i];
				var b = tris[i + 1];
				var c = tris[i + 2];
				var flags = 0;
				flags |= (OnHull(a, b, nhull, hull) ? DETAIL_EDGE_BOUNDARY : 0) << 0;
				flags |= (OnHull(b, c, nhull, hull) ? DETAIL_EDGE_BOUNDARY : 0) << 2;
				flags |= (OnHull(c, a, nhull, hull) ? DETAIL_EDGE_BOUNDARY : 0) << 4;
				tris[i + 3] = flags;
			}
		}


		static void SeedArrayWithPolyCenter(RcContext ctx, RcCompactHeightfield chf, int[] meshpoly, int poly, int npoly,
			int[] verts, int bs, RcHeightPatch hp, List<int> array)
		{
			// Note: Reads to the compact heightfield are offset by border size (bs)
			// since border size offset is already removed from the polymesh vertices.

			int[] offset = { 0, 0, -1, -1, 0, -1, 1, -1, 1, 0, 1, 1, 0, 1, -1, 1, -1, 0, };

			// Find cell closest to a poly vertex
			int startCellX = 0, startCellY = 0, startSpanIndex = -1;
			var dmin = RC_UNSET_HEIGHT;
			for (var j = 0; j < npoly && dmin > 0; ++j)
			{
				for (var k = 0; k < 9 && dmin > 0; ++k)
				{
					var ax = verts[meshpoly[poly + j] * 3 + 0] + offset[k * 2 + 0];
					var ay = verts[meshpoly[poly + j] * 3 + 1];
					var az = verts[meshpoly[poly + j] * 3 + 2] + offset[k * 2 + 1];
					if (ax < hp.xmin || ax >= hp.xmin + hp.width || az < hp.ymin || az >= hp.ymin + hp.height)
					{
						continue;
					}

					ref var c = ref chf.cells[(ax + bs) + (az + bs) * chf.width];
					for (int i = c.index, ni = c.index + c.count; i < ni && dmin > 0; ++i)
					{
						ref var s = ref chf.spans[i];
						var d = Math.Abs(ay - s.y);
						if (d < dmin)
						{
							startCellX = ax;
							startCellY = az;
							startSpanIndex = i;
							dmin = d;
						}
					}
				}
			}

			// Find center of the polygon
			int pcx = 0, pcy = 0;
			for (var j = 0; j < npoly; ++j)
			{
				pcx += verts[meshpoly[poly + j] * 3 + 0];
				pcy += verts[meshpoly[poly + j] * 3 + 2];
			}

			pcx /= npoly;
			pcy /= npoly;

			array.Clear();
			array.Add(startCellX);
			array.Add(startCellY);
			array.Add(startSpanIndex);
			int[] dirs = { 0, 1, 2, 3 };
			Array.Fill(hp.data, 0, 0, (hp.width * hp.height) - (0));
			// DFS to move to the center. Note that we need a DFS here and can not just move
			// directly towards the center without recording intermediate nodes, even though the polygons
			// are convex. In very rare we can get stuck due to contour simplification if we do not
			// record nodes.
			int cx = -1, cy = -1, ci = -1;
			while (true)
			{
				if (array.Count < 3)
				{
					ctx.Warn("Walk towards polygon center failed to reach center");
					break;
				}

				ci = array[array.Count - 1];
				array.RemoveAt(array.Count - 1);

				cy = array[array.Count - 1];
				array.RemoveAt(array.Count - 1);

				cx = array[array.Count - 1];
				array.RemoveAt(array.Count - 1);

				// Check if close to center of the polygon.
				if (cx == pcx && cy == pcy)
				{
					break;
				}

				// If we are already at the correct X-position, prefer direction
				// directly towards the center in the Y-axis; otherwise prefer
				// direction in the X-axis
				int directDir;
				if (cx == pcx)
				{
					directDir = GetDirForOffset(0, pcy > cy ? 1 : -1);
				}
				else
				{
					directDir = GetDirForOffset(pcx > cx ? 1 : -1, 0);
				}

				// Push the direct dir last so we start with this on next iteration
				(dirs[directDir], dirs[3]) = (dirs[3], dirs[directDir]);

				for (var i = 0; i < 4; ++i)
				{
					var dir = dirs[i];
					var ai = chf.links[ci * 4 + dir];
					if (ai < 0)
					{
						continue;
					}

					var newX = cx + GetDirOffsetX(dir);
					var newY = cy + GetDirOffsetY(dir);

					var hpx = newX - hp.xmin;
					var hpy = newY - hp.ymin;
					if (hpx < 0 || hpx >= hp.width || hpy < 0 || hpy >= hp.height)
					{
						continue;
					}

					if (hp.data[hpx + hpy * hp.width] != 0)
					{
						continue;
					}

					hp.data[hpx + hpy * hp.width] = 1;

					array.Add(newX);
					array.Add(newY);
					array.Add(ai);
				}

				(dirs[3], dirs[directDir]) = (dirs[directDir], dirs[3]);
			}

			array.Clear();
			// getHeightData seeds are given in coordinates with borders
			array.Add(cx + bs);
			array.Add(cy + bs);
			array.Add(ci);
			Array.Fill(hp.data, RC_UNSET_HEIGHT, 0, (hp.width * hp.height) - (0));
			ref var cs2 = ref chf.spans[ci];
			hp.data[cx - hp.xmin + (cy - hp.ymin) * hp.width] = cs2.y;
		}

		static void Push3(List<int> queue, int v1, int v2, int v3)
		{
			queue.Add(v1);
			queue.Add(v2);
			queue.Add(v3);
		}

		static void GetHeightData(RcContext ctx, RcCompactHeightfield chf, int[] meshpolys, int poly, int npoly, int[] verts,
			int bs, RcHeightPatch hp, int region, List<int> queue)
		{
			// Note: Reads to the compact heightfield are offset by border size (bs)
			// since border size offset is already removed from the polymesh vertices.

			var links = chf.links;
			var regs = chf.regs;
			queue.Clear();
			Array.Fill(hp.data, RC_UNSET_HEIGHT, 0, (hp.width * hp.height) - (0));

			var empty = true;

			// We cannot sample from this poly if it was created from polys
			// of different regions. If it was then it could potentially be overlapping
			// with polys of that region and the heights sampled here could be wrong.
			if (region != RC_MULTIPLE_REGS)
			{
				// Copy the height from the same region, and mark region borders
				// as seed points to fill the rest.
				for (var hy = 0; hy < hp.height; hy++)
				{
					var y = hp.ymin + hy + bs;
					for (var hx = 0; hx < hp.width; hx++)
					{
						var x = hp.xmin + hx + bs;
						ref var c = ref chf.cells[x + y * chf.width];
						for (int i = c.index, ni = c.index + c.count; i < ni; ++i)
						{
							if (regs[i] == region)
							{
								// Store height
								hp.data[hx + hy * hp.width] = chf.spans[i].y;
								empty = false;
								// If any of the neighbours is not in same region,
								// add the current location as flood fill start
								for (var dir = 0; dir < 4; ++dir)
								{
									var ai = links[i * 4 + dir];
									if (ai >= 0 && regs[ai] != region)
									{
										Push3(queue, x, y, i);
										break;
									}
								}

								break;
							}
						}
					}
				}
			}

			// if the polygon does not contain any points from the current region (rare, but happens)
			// or if it could potentially be overlapping polygons of the same region,
			// then use the center as the seed point.
			if (empty)
			{
				SeedArrayWithPolyCenter(ctx, chf, meshpolys, poly, npoly, verts, bs, hp, queue);
			}

			// We assume the seed is centered in the polygon, so a BFS to collect
			// height data will ensure we do not move onto overlapping polygons and
			// sample wrong heights.
			for (var head = 0; head < queue.Count; head += 3)
			{
				var cx = queue[head + 0];
				var cy = queue[head + 1];
				var ci = queue[head + 2];
				for (var dir = 0; dir < 4; ++dir)
				{
					var ai = links[ci * 4 + dir];
					if (ai < 0)
					{
						continue;
					}

					var ax = cx + GetDirOffsetX(dir);
					var ay = cy + GetDirOffsetY(dir);
					var hx = ax - hp.xmin - bs;
					var hy = ay - hp.ymin - bs;

					if (hx < 0 || hx >= hp.width || hy < 0 || hy >= hp.height)
					{
						continue;
					}

					if (hp.data[hx + hy * hp.width] != RC_UNSET_HEIGHT)
					{
						continue;
					}

					hp.data[hx + hy * hp.width] = chf.spans[ai].y;
					Push3(queue, ax, ay, ai);
				}
			}
		}

		/// @par
		///
		/// See the #rcConfig documentation for more information on the configuration parameters.
		///
		/// @see rcAllocPolyMeshDetail, rcPolyMesh, rcCompactHeightfield, rcPolyMeshDetail, rcConfig
		public static RcPolyMeshDetail BuildPolyMeshDetail(RcContext ctx, RcPolyMesh mesh, RcCompactHeightfield chf,
			float sampleDist, float sampleMaxError)
		{
			using var timer = ctx.ScopedTimer(RcTimerLabel.RC_TIMER_BUILD_POLYMESHDETAIL);
			if (mesh.nverts == 0 || mesh.npolys == 0)
			{
				return null;
			}

			var dmesh = new RcPolyMeshDetail();
			var nvp = mesh.nvp;
			var cs = mesh.cs;
			var ch = mesh.ch;
			var orig = mesh.bmin;
			var borderSize = mesh.borderSize;
			var heightSearchRadius = (int)Math.Max(1, MathF.Ceiling(mesh.maxEdgeError));

			var tris = new List<int>(512);
			var verts = new float[256 * 3];
			var hp = new RcHeightPatch();
			var buffers = new DetailBuffers();
			var nPolyVerts = 0;
			int maxhw = 0, maxhh = 0;

			var bounds = new int[mesh.npolys * 4];
			var poly = new float[nvp * 3];

			// Find max size for a polygon area.
			for (var i = 0; i < mesh.npolys; ++i)
			{
				var p = i * nvp * 2;
				bounds[i * 4 + 0] = chf.width;
				bounds[i * 4 + 1] = 0;
				bounds[i * 4 + 2] = chf.height;
				bounds[i * 4 + 3] = 0;
				for (var j = 0; j < nvp; ++j)
				{
					if (mesh.polys[p + j] == RC_MESH_NULL_IDX)
					{
						break;
					}

					var v = mesh.polys[p + j] * 3;
					bounds[i * 4 + 0] = Math.Min(bounds[i * 4 + 0], mesh.verts[v + 0]);
					bounds[i * 4 + 1] = Math.Max(bounds[i * 4 + 1], mesh.verts[v + 0]);
					bounds[i * 4 + 2] = Math.Min(bounds[i * 4 + 2], mesh.verts[v + 2]);
					bounds[i * 4 + 3] = Math.Max(bounds[i * 4 + 3], mesh.verts[v + 2]);
					nPolyVerts++;
				}

				bounds[i * 4 + 0] = Math.Max(0, bounds[i * 4 + 0] - 1);
				bounds[i * 4 + 1] = Math.Min(chf.width, bounds[i * 4 + 1] + 1);
				bounds[i * 4 + 2] = Math.Max(0, bounds[i * 4 + 2] - 1);
				bounds[i * 4 + 3] = Math.Min(chf.height, bounds[i * 4 + 3] + 1);
				if (bounds[i * 4 + 0] >= bounds[i * 4 + 1] || bounds[i * 4 + 2] >= bounds[i * 4 + 3])
				{
					continue;
				}

				maxhw = Math.Max(maxhw, bounds[i * 4 + 1] - bounds[i * 4 + 0]);
				maxhh = Math.Max(maxhh, bounds[i * 4 + 3] - bounds[i * 4 + 2]);
			}

			hp.data = RcBuildScratch.Rent(ref chf.scratch.heights, maxhw * maxhh);

			dmesh.nmeshes = mesh.npolys;
			dmesh.nverts = 0;
			dmesh.ntris = 0;
			dmesh.meshes = new int[dmesh.nmeshes * 4];

			var vcap = nPolyVerts + nPolyVerts / 2;
			var tcap = vcap * 2;

			dmesh.nverts = 0;
			dmesh.verts = new float[vcap * 3];
			dmesh.ntris = 0;
			dmesh.tris = new int[tcap * 4];

			for (var i = 0; i < mesh.npolys; ++i)
			{
				var p = i * nvp * 2;

				// Store polygon vertices for processing.
				var npoly = 0;
				for (var j = 0; j < nvp; ++j)
				{
					if (mesh.polys[p + j] == RC_MESH_NULL_IDX)
					{
						break;
					}

					var v = mesh.polys[p + j] * 3;
					poly[j * 3 + 0] = mesh.verts[v + 0] * cs;
					poly[j * 3 + 1] = mesh.verts[v + 1] * ch;
					poly[j * 3 + 2] = mesh.verts[v + 2] * cs;
					npoly++;
				}

				// Get the height data from the area of the polygon.
				hp.xmin = bounds[i * 4 + 0];
				hp.ymin = bounds[i * 4 + 2];
				hp.width = bounds[i * 4 + 1] - bounds[i * 4 + 0];
				hp.height = bounds[i * 4 + 3] - bounds[i * 4 + 2];
				GetHeightData(ctx, chf, mesh.polys, p, npoly, mesh.verts, borderSize, hp, mesh.regs[i], buffers.heightQueue);

				// Build detail mesh.
				var nverts = BuildPolyDetail(ctx, poly, npoly, sampleDist, sampleMaxError, heightSearchRadius, chf, hp,
					verts, tris, buffers);

				// Move detail verts to world space.
				for (var j = 0; j < nverts; ++j)
				{
					verts[j * 3 + 0] += orig.X;
					verts[j * 3 + 1] += orig.Y + chf.ch; // Is this offset necessary? See
														 // https://groups.google.com/d/msg/recastnavigation/UQFN6BGCcV0/-1Ny4koOBpkJ
					verts[j * 3 + 2] += orig.Z;
				}

				// Offset poly too, will be used to flag checking.
				for (var j = 0; j < npoly; ++j)
				{
					poly[j * 3 + 0] += orig.X;
					poly[j * 3 + 1] += orig.Y;
					poly[j * 3 + 2] += orig.Z;
				}

				// Store detail submesh.
				var ntris = tris.Count / 4;

				dmesh.meshes[i * 4 + 0] = dmesh.nverts;
				dmesh.meshes[i * 4 + 1] = nverts;
				dmesh.meshes[i * 4 + 2] = dmesh.ntris;
				dmesh.meshes[i * 4 + 3] = ntris;

				// Store vertices, allocate more memory if necessary.
				if (dmesh.nverts + nverts > vcap)
				{
					while (dmesh.nverts + nverts > vcap)
					{
						vcap += 256;
					}

					var newv = new float[vcap * 3];
					if (dmesh.nverts != 0)
					{
						RcArrays.Copy(dmesh.verts, 0, newv, 0, 3 * dmesh.nverts);
					}

					dmesh.verts = newv;
				}

				for (var j = 0; j < nverts; ++j)
				{
					dmesh.verts[dmesh.nverts * 3 + 0] = verts[j * 3 + 0];
					dmesh.verts[dmesh.nverts * 3 + 1] = verts[j * 3 + 1];
					dmesh.verts[dmesh.nverts * 3 + 2] = verts[j * 3 + 2];
					dmesh.nverts++;
				}

				// Store triangles, allocate more memory if necessary.
				if (dmesh.ntris + ntris > tcap)
				{
					while (dmesh.ntris + ntris > tcap)
					{
						tcap += 256;
					}

					var newt = new int[tcap * 4];
					if (dmesh.ntris != 0)
					{
						RcArrays.Copy(dmesh.tris, 0, newt, 0, 4 * dmesh.ntris);
					}

					dmesh.tris = newt;
				}

				for (var j = 0; j < ntris; ++j)
				{
					var t = j * 4;
					dmesh.tris[dmesh.ntris * 4 + 0] = tris[t + 0];
					dmesh.tris[dmesh.ntris * 4 + 1] = tris[t + 1];
					dmesh.tris[dmesh.ntris * 4 + 2] = tris[t + 2];
					dmesh.tris[dmesh.ntris * 4 + 3] = tris[t + 3];
					dmesh.ntris++;
				}
			}

			return dmesh;
		}

		/// @see rcAllocPolyMeshDetail, rcPolyMeshDetail
		private static RcPolyMeshDetail MergePolyMeshDetails(RcContext ctx, RcPolyMeshDetail[] meshes, int nmeshes)
		{
			using var timer = ctx.ScopedTimer(RcTimerLabel.RC_TIMER_MERGE_POLYMESHDETAIL);

			var mesh = new RcPolyMeshDetail();

			var maxVerts = 0;
			var maxTris = 0;
			var maxMeshes = 0;

			for (var i = 0; i < nmeshes; ++i)
			{
				if (meshes[i] == null)
				{
					continue;
				}

				maxVerts += meshes[i].nverts;
				maxTris += meshes[i].ntris;
				maxMeshes += meshes[i].nmeshes;
			}

			mesh.nmeshes = 0;
			mesh.meshes = new int[maxMeshes * 4];
			mesh.ntris = 0;
			mesh.tris = new int[maxTris * 4];
			mesh.nverts = 0;
			mesh.verts = new float[maxVerts * 3];

			// Merge datas.
			for (var i = 0; i < nmeshes; ++i)
			{
				var dm = meshes[i];
				if (dm == null)
				{
					continue;
				}

				for (var j = 0; j < dm.nmeshes; ++j)
				{
					var dst = mesh.nmeshes * 4;
					var src = j * 4;
					mesh.meshes[dst + 0] = mesh.nverts + dm.meshes[src + 0];
					mesh.meshes[dst + 1] = dm.meshes[src + 1];
					mesh.meshes[dst + 2] = mesh.ntris + dm.meshes[src + 2];
					mesh.meshes[dst + 3] = dm.meshes[src + 3];
					mesh.nmeshes++;
				}

				for (var k = 0; k < dm.nverts; ++k)
				{
					RcVec.Copy(mesh.verts, mesh.nverts * 3, dm.verts, k * 3);
					mesh.nverts++;
				}

				for (var k = 0; k < dm.ntris; ++k)
				{
					mesh.tris[mesh.ntris * 4 + 0] = dm.tris[k * 4 + 0];
					mesh.tris[mesh.ntris * 4 + 1] = dm.tris[k * 4 + 1];
					mesh.tris[mesh.ntris * 4 + 2] = dm.tris[k * 4 + 2];
					mesh.tris[mesh.ntris * 4 + 3] = dm.tris[k * 4 + 3];
					mesh.ntris++;
				}
			}

			return mesh;
		}
	}
}
