using System;
using System.Collections.Generic;
using System.Numerics;

namespace NavReborn.Core.Mesh;

public static class NavTileBuilder
{
	private const int MeshNullIdx = 0xffff;

	private struct BVItem
	{
		public NavInt3 BMin;
		public NavInt3 BMax;
		public int Index;
	}

	private sealed class BVComparer(int axis) : IComparer<BVItem>
	{
		public static readonly BVComparer X = new(0);
		public static readonly BVComparer Y = new(1);
		public static readonly BVComparer Z = new(2);

		public int Compare(BVItem a, BVItem b) => a.BMin[axis].CompareTo(b.BMin[axis]);
	}

	private static int Subdivide(BVItem[] items, int imin, int imax, int curNode, NavBVNode[] nodes)
	{
		var inum = imax - imin;
		var icur = curNode;
		ref var node = ref nodes[curNode++];
		node = default;

		if (inum == 1)
		{
			node.BMin = items[imin].BMin;
			node.BMax = items[imin].BMax;
			node.Index = items[imin].Index;
			return curNode;
		}

		var bmin = items[imin].BMin;
		var bmax = items[imin].BMax;
		for (var i = imin + 1; i < imax; ++i)
		{
			var it = items[i];
			if (it.BMin[0] < bmin[0])
			{
				bmin[0] = it.BMin[0];
			}

			if (it.BMin[1] < bmin[1])
			{
				bmin[1] = it.BMin[1];
			}

			if (it.BMin[2] < bmin[2])
			{
				bmin[2] = it.BMin[2];
			}

			if (it.BMax[0] > bmax[0])
			{
				bmax[0] = it.BMax[0];
			}

			if (it.BMax[1] > bmax[1])
			{
				bmax[1] = it.BMax[1];
			}

			if (it.BMax[2] > bmax[2])
			{
				bmax[2] = it.BMax[2];
			}
		}
		node.BMin = bmin;
		node.BMax = bmax;

		var dx = bmax[0] - bmin[0];
		var dy = bmax[1] - bmin[1];
		var dz = bmax[2] - bmin[2];
		var axis = 0;
		var maxSpan = dx;
		if (dy > maxSpan)
		{
			axis = 1;
			maxSpan = dy;
		}
		if (dz > maxSpan)
		{
			axis = 2;
		}

		Array.Sort(items, imin, inum, axis == 0 ? BVComparer.X : axis == 1 ? BVComparer.Y : BVComparer.Z);
		var isplit = imin + inum / 2;
		curNode = Subdivide(items, imin, isplit, curNode, nodes);
		curNode = Subdivide(items, isplit, imax, curNode, nodes);
		node.Index = -(curNode - icur);
		return curNode;
	}

	private static int CreateBVTree(NavTileCreateParams opt, NavBVNode[] nodes)
	{
		var quantFactor = 1f / opt.Cs;
		var items = new BVItem[opt.PolyCount];
		var polys = opt.Polys!;
		var verts = opt.Verts!;

		for (var i = 0; i < opt.PolyCount; ++i)
		{
			var it = new BVItem { Index = i };
			var hasDetail = opt.DetailMeshes != null && opt.DetailVerts != null && opt.DetailTris != null;
			if (hasDetail)
			{
				var vb = opt.DetailMeshes![i * 4];
				var ndv = opt.DetailMeshes[i * 4 + 1];
				var dv = vb * 3;
				var min = new Vector3(opt.DetailVerts![dv], opt.DetailVerts[dv + 1], opt.DetailVerts[dv + 2]);
				var max = min;
				for (var j = 1; j < ndv; ++j)
				{
					var idx = dv + j * 3;
					var p = new Vector3(opt.DetailVerts[idx], opt.DetailVerts[idx + 1], opt.DetailVerts[idx + 2]);
					min = Vector3.Min(min, p);
					max = Vector3.Max(max, p);
				}

				it.BMin[0] = Math.Max(0, (int)((min.X - opt.BMin.X) * quantFactor));
				it.BMin[1] = Math.Max(0, (int)((min.Y - opt.BMin.Y) * quantFactor));
				it.BMin[2] = Math.Max(0, (int)((min.Z - opt.BMin.Z) * quantFactor));
				it.BMax[0] = Math.Max(0, (int)((max.X - opt.BMin.X) * quantFactor));
				it.BMax[1] = Math.Max(0, (int)((max.Y - opt.BMin.Y) * quantFactor));
				it.BMax[2] = Math.Max(0, (int)((max.Z - opt.BMin.Z) * quantFactor));
			}
			else
			{
				var p = i * opt.Nvp * 2;
				it.BMin[0] = it.BMax[0] = verts[polys[p] * 3];
				it.BMin[1] = it.BMax[1] = verts[polys[p] * 3 + 1];
				it.BMin[2] = it.BMax[2] = verts[polys[p] * 3 + 2];

				for (var j = 1; j < opt.Nvp; ++j)
				{
					if (polys[p + j] == MeshNullIdx)
					{
						break;
					}

					var vi = polys[p + j] * 3;
					var x = verts[vi];
					var y = verts[vi + 1];
					var z = verts[vi + 2];
					if (x < it.BMin[0])
					{
						it.BMin[0] = x;
					}

					if (y < it.BMin[1])
					{
						it.BMin[1] = y;
					}

					if (z < it.BMin[2])
					{
						it.BMin[2] = z;
					}

					if (x > it.BMax[0])
					{
						it.BMax[0] = x;
					}

					if (y > it.BMax[1])
					{
						it.BMax[1] = y;
					}

					if (z > it.BMax[2])
					{
						it.BMax[2] = z;
					}
				}

				it.BMin[1] = (int)MathF.Floor(it.BMin[1] * opt.Ch * quantFactor);
				it.BMax[1] = (int)MathF.Ceiling(it.BMax[1] * opt.Ch * quantFactor);
			}

			items[i] = it;
		}

		return Subdivide(items, 0, opt.PolyCount, 0, nodes);
	}

	private static byte ClassifyOffMeshPoint(Vector3 pt, Vector3 bmin, Vector3 bmax)
	{
		const int xp = 1 << 0;
		const int zp = 1 << 1;
		const int xm = 1 << 2;
		const int zm = 1 << 3;

		var outcode = 0;
		if (pt.X >= bmax.X)
		{
			outcode |= xp;
		}

		if (pt.Z >= bmax.Z)
		{
			outcode |= zp;
		}

		if (pt.X < bmin.X)
		{
			outcode |= xm;
		}

		if (pt.Z < bmin.Z)
		{
			outcode |= zm;
		}

		return outcode switch
		{
			xp => 0,
			xp | zp => 1,
			zp => 2,
			xm | zp => 3,
			xm => 4,
			xm | zm => 5,
			zm => 6,
			xp | zm => 7,
			_ => 0xff
		};
	}

	public static NavTileData? CreateTileData(NavTileCreateParams opt)
	{
		if (opt.VertCount >= 0xffff || opt.VertCount == 0 || opt.Verts == null || opt.PolyCount == 0 || opt.PolyCount >= 0x7fff || opt.Polys == null)
		{
			return null;
		}

		var hasDetail = opt.DetailMeshes != null && opt.DetailVerts != null && opt.DetailTris != null;
		var nvp = opt.Nvp;
		var offMeshCount = opt.OffMeshCons.Count;
		var offMeshClass = offMeshCount == 0 ? [] : offMeshCount <= 512 ? stackalloc byte[offMeshCount * 2] : new byte[offMeshCount * 2];
		var storedOffMeshCount = 0;

		if (offMeshCount > 0)
		{
			var hmin = float.MaxValue;
			var hmax = -float.MaxValue;
			if (opt.DetailVerts != null && opt.DetailVertsCount != 0)
			{
				for (var i = 0; i < opt.DetailVertsCount; ++i)
				{
					var h = opt.DetailVerts[i * 3 + 1];
					if (h < hmin)
					{
						hmin = h;
					}

					if (h > hmax)
					{
						hmax = h;
					}
				}
			}
			else
			{
				for (var i = 0; i < opt.VertCount; ++i)
				{
					var h = opt.BMin.Y + opt.Verts[i * 3 + 1] * opt.Ch;
					if (h < hmin)
					{
						hmin = h;
					}

					if (h > hmax)
					{
						hmax = h;
					}
				}
			}

			var bmin = new Vector3(opt.BMin.X, hmin - opt.WalkableClimb, opt.BMin.Z);
			var bmax = new Vector3(opt.BMax.X, hmax + opt.WalkableClimb, opt.BMax.Z);

			for (var i = 0; i < offMeshCount; ++i)
			{
				var con = opt.OffMeshCons[i];
				var c0 = ClassifyOffMeshPoint(con.Start, bmin, bmax);
				var c1 = ClassifyOffMeshPoint(con.End, bmin, bmax);
				if (c0 == 0xff && (con.Start.Y < bmin.Y || con.Start.Y > bmax.Y))
				{
					c0 = 0;
				}

				offMeshClass[i * 2] = c0;
				offMeshClass[i * 2 + 1] = c1;
				if (c0 == 0xff)
				{
					storedOffMeshCount++;
				}
			}
		}

		var totPolyCount = opt.PolyCount + storedOffMeshCount;
		var totVertCount = opt.VertCount + storedOffMeshCount * 2;
		if (totPolyCount > 0xffff || totVertCount > 0xffff)
		{
			return null;
		}

		// count unique detail vertices and total poly-vert/nei storage
		var totalPolyStoreCount = 0;
		var uniqueDetailVertCount = 0;
		var detailTriCount = 0;
		for (var i = 0; i < opt.PolyCount; ++i)
		{
			var p = i * nvp * 2;
			var nv = 0;
			for (var j = 0; j < nvp; ++j)
			{
				if (opt.Polys[p + j] == MeshNullIdx)
				{
					break;
				}
				nv++;
			}

			totalPolyStoreCount += nv;
			if (hasDetail)
			{
				uniqueDetailVertCount += opt.DetailMeshes![i * 4 + 1] - nv;
			}
			else
			{
				detailTriCount += nv - 2;
			}
		}

		if (hasDetail)
		{
			detailTriCount = opt.DetailTriCount;
		}

		totalPolyStoreCount += storedOffMeshCount * 2;

		var bvTreeSize = opt.BuildBvTree ? opt.PolyCount * 2 : 0;
		var navVerts = new Vector3[totVertCount];
		var navPolys = new NavPoly[totPolyCount];
		var polyVerts = new ushort[totalPolyStoreCount];
		var polyNeis = new ushort[totalPolyStoreCount];
		var navDMeshes = new NavPolyDetail[opt.PolyCount];
		var navDVerts = new Vector3[uniqueDetailVertCount];
		var navDTris = new NavDetailTri[detailTriCount];
		var navBvtree = new NavBVNode[bvTreeSize];
		var offMeshCons = new NavOffMeshConnection[storedOffMeshCount];

		// convert mesh vertices
		for (var i = 0; i < opt.VertCount; ++i)
		{
			var iv = i * 3;
			navVerts[i] = new(
				opt.BMin.X + opt.Verts[iv] * opt.Cs,
				opt.BMin.Y + opt.Verts[iv + 1] * opt.Ch,
				opt.BMin.Z + opt.Verts[iv + 2] * opt.Cs);
		}

		// append off-mesh vertices
		var offVertBase = opt.VertCount;
		var n = 0;
		for (var i = 0; i < offMeshCount; ++i)
		{
			if (offMeshClass[i * 2] == 0xff)
			{
				var con = opt.OffMeshCons[i];
				navVerts[offVertBase + n * 2] = con.Start;
				navVerts[offVertBase + n * 2 + 1] = con.End;
				n++;
			}
		}

		// store ground polygons
		var storeCursor = 0;
		var src = 0;
		for (var i = 0; i < opt.PolyCount; ++i)
		{
			byte nv = 0;
			for (var j = 0; j < nvp; ++j)
			{
				if (opt.Polys[src + j] == MeshNullIdx)
				{
					break;
				}
				nv++;
			}

			var p = new NavPoly
			{
				DataOffset = storeCursor,
				VertCount = nv,
				Flags = (ushort)(opt.PolyFlags?[i] ?? 0)
			};
			p.SetArea(opt.PolyAreas?[i] ?? 0);
			p.SetPolyType(NavPoly.PolyTypeGround);

			for (var j = 0; j < nv; ++j)
			{
				polyVerts[storeCursor + j] = (ushort)opt.Polys[src + j];
				var rawNei = opt.Polys[src + nvp + j];
				if ((rawNei & 0x8000) != 0)
				{
					var dir = rawNei & 0xf;
					polyNeis[storeCursor + j] = dir switch
					{
						0 => (ushort)(NavMesh.ExtLink | 4),
						1 => (ushort)(NavMesh.ExtLink | 2),
						2 => (ushort)(NavMesh.ExtLink | 0),
						3 => (ushort)(NavMesh.ExtLink | 6),
						_ => 0
					};
				}
				else
				{
					polyNeis[storeCursor + j] = (ushort)(rawNei + 1);
				}
			}

			navPolys[i] = p;
			storeCursor += nv;
			src += nvp * 2;
		}

		// store off-mesh polygons & records
		var offPolyBase = opt.PolyCount;
		n = 0;
		for (var i = 0; i < offMeshCount; ++i)
		{
			if (offMeshClass[i * 2] != 0xff)
			{
				continue;
			}

			var con = opt.OffMeshCons[i];
			var p = new NavPoly
			{
				DataOffset = storeCursor,
				VertCount = 2,
				Flags = con.Flags
			};
			p.SetArea(con.Area);
			p.SetPolyType(NavPoly.PolyTypeOffMesh);
			polyVerts[storeCursor] = (ushort)(offVertBase + n * 2);
			polyVerts[storeCursor + 1] = (ushort)(offVertBase + n * 2 + 1);
			navPolys[offPolyBase + n] = p;
			storeCursor += 2;

			offMeshCons[n] = new NavOffMeshConnection
			{
				Start = con.Start,
				End = con.End,
				Radius = con.Radius,
				Poly = (ushort)(offPolyBase + n),
				Flags = con.Bidirectional ? NavMesh.OffMeshConBidir : (byte)0,
				Side = offMeshClass[i * 2 + 1],
				UserId = con.UserId
			};
			n++;
		}

		// store detail mesh
		if (hasDetail)
		{
			var vbase = 0;
			for (var i = 0; i < opt.PolyCount; ++i)
			{
				var vb = opt.DetailMeshes![i * 4];
				var ndv = opt.DetailMeshes[i * 4 + 1];
				var nv = navPolys[i].VertCount;
				var vertCount = ndv - nv;
				var triBase = opt.DetailMeshes[i * 4 + 2];
				var triCount = opt.DetailMeshes[i * 4 + 3];
				navDMeshes[i] = new NavPolyDetail(vbase, triBase, (byte)vertCount, (byte)triCount);
				for (var j = 0; j < vertCount; ++j)
				{
					var dv = (vb + nv + j) * 3;
					navDVerts[vbase + j] = new(opt.DetailVerts![dv], opt.DetailVerts[dv + 1], opt.DetailVerts[dv + 2]);
				}
				vbase += vertCount;
			}

			for (var i = 0; i < detailTriCount; ++i)
			{
				var t = i * 4;
				navDTris[i] = new NavDetailTri(
					(byte)opt.DetailTris![t],
					(byte)opt.DetailTris[t + 1],
					(byte)opt.DetailTris[t + 2],
					(byte)opt.DetailTris[t + 3]);
			}
		}
		else
		{
			var tbase = 0;
			for (var i = 0; i < opt.PolyCount; ++i)
			{
				var nv = navPolys[i].VertCount;
				var triCount = nv - 2;
				navDMeshes[i] = new NavPolyDetail(0, tbase, 0, (byte)triCount);
				for (var j = 2; j < nv; ++j)
				{
					byte flags = 1 << 2;
					if (j == 2)
					{
						flags |= 1 << 0;
					}

					if (j == nv - 1)
					{
						flags |= 1 << 4;
					}

					navDTris[tbase++] = new NavDetailTri(0, (byte)(j - 1), (byte)j, flags);
				}
			}
		}

		var bvNodeCount = opt.BuildBvTree ? CreateBVTree(opt, navBvtree) : 0;

		return new NavTileData
		{
			Header = new NavTileHeader
			{
				X = opt.TileX,
				Y = opt.TileZ,
				Layer = opt.TileLayer,
				UserId = opt.UserId,
				WalkableHeight = opt.WalkableHeight,
				WalkableRadius = opt.WalkableRadius,
				WalkableClimb = opt.WalkableClimb,
				BoundsMin = opt.BMin,
				BoundsMax = opt.BMax,
				BvQuantFactor = 1f / opt.Cs,
				VertCount = totVertCount,
				PolyCount = totPolyCount,
				DetailMeshCount = opt.PolyCount,
				DetailVertCount = uniqueDetailVertCount,
				DetailTriCount = detailTriCount,
				BvNodeCount = bvNodeCount,
				OffMeshBase = opt.PolyCount,
				OffMeshConCount = storedOffMeshCount
			},
			Verts = navVerts,
			Polys = navPolys,
			PolyVerts = polyVerts,
			PolyNeis = polyNeis,
			DetailMeshes = navDMeshes,
			DetailVerts = navDVerts,
			DetailTris = navDTris,
			BvTree = navBvtree,
			OffMeshCons = offMeshCons
		};
	}
}
