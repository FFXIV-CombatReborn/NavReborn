using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace NavReborn.Core.Mesh;

public sealed class NavMesh
{
	public const int SaltBits = 16;
	public const int TileBits = 21;
	public const int PolyBits = 21;
	public const int NullLink = -1;
	public const ushort ExtLink = 0x8000;
	public const byte OffMeshConBidir = 1;

	private const long SaltMask = (1L << SaltBits) - 1;
	private const long TileMask = (1L << TileBits) - 1;
	private const long PolyMask = (1L << PolyBits) - 1;

	private readonly NavMeshParams _params;
	private readonly int _maxVertsPerPoly;
	private readonly int _maxTiles;
	private readonly NavTile[] _tiles;
	private readonly LinkedList<NavTile> _availableTiles = new();
	private readonly Dictionary<(int x, int y), List<NavTile>> _tileLookup = [];
	private int _tileCount;
	public int TopologyVersion { get; private set; }

	public NavMesh(NavMeshParams navParams, int maxVertsPerPoly)
	{
		_params = navParams;
		_maxVertsPerPoly = maxVertsPerPoly;
		_maxTiles = navParams.MaxTiles;
		_tiles = new NavTile[_maxTiles];
		for (var i = 0; i < _maxTiles; ++i)
		{
			var tile = new NavTile(i);
			_tiles[i] = tile;
			_availableTiles.AddLast(tile);
		}
	}

	public ref readonly NavMeshParams GetParams() => ref _params;
	public int GetMaxVertsPerPoly() => _maxVertsPerPoly;
	public int GetMaxTiles() => _maxTiles;
	public int GetTileCount() => _tileCount;
	public NavTile GetTile(int index) => _tiles[index];

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static long EncodePolyId(int salt, int tileIndex, int polyIndex)
	{
		return ((long)salt << (PolyBits + TileBits)) | ((long)tileIndex << PolyBits) | (long)polyIndex;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int DecodePolyIdSalt(long r) => (int)((r >> (PolyBits + TileBits)) & SaltMask);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int DecodePolyIdTile(long r) => (int)((r >> PolyBits) & TileMask);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static int DecodePolyIdPoly(long r) => (int)(r & PolyMask);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static long GetPolyRefBase(NavTile tile) => EncodePolyId(tile.Salt, tile.Index, 0);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static long GetTileRef(NavTile tile) => EncodePolyId(tile.Salt, tile.Index, 0);

	public void CalcTileLoc(Vector3 pos, out int tx, out int ty)
	{
		tx = (int)MathF.Floor((pos.X - _params.Origin.X) / _params.TileWidth);
		ty = (int)MathF.Floor((pos.Z - _params.Origin.Z) / _params.TileHeight);
	}

	public NavTile? GetTileAt(int x, int y, int layer)
	{
		if (!_tileLookup.TryGetValue((x, y), out var list))
		{
			return null;
		}

		for (var i = 0; i < list.Count; ++i)
		{
			var t = list[i];
			if (t.Data != null && t.Data.Header.Layer == layer)
			{
				return t;
			}
		}
		return null;
	}

	public List<NavTile>? GetTilesAt(int x, int y)
	{
		return _tileLookup.TryGetValue((x, y), out var list) ? list : null;
	}

	public bool IsValidPolyRef(long r)
	{
		if (r == 0)
		{
			return false;
		}

		var tileIdx = DecodePolyIdTile(r);
		var polyIdx = DecodePolyIdPoly(r);
		if (tileIdx >= _maxTiles)
		{
			return false;
		}

		var tile = _tiles[tileIdx];
		return tile.Salt == DecodePolyIdSalt(r) && tile.Data != null && polyIdx < tile.Data.Header.PolyCount;
	}

	public bool GetTileAndPolyByRef(long r, out NavTile tile, out int polyIdx)
	{
		if (r == 0)
		{
			tile = null!;
			polyIdx = 0;
			return false;
		}

		var tileIdx = DecodePolyIdTile(r);
		polyIdx = DecodePolyIdPoly(r);
		if (tileIdx >= _maxTiles)
		{
			tile = null!;
			return false;
		}

		tile = _tiles[tileIdx];
		if (tile.Salt != DecodePolyIdSalt(r) || tile.Data == null || polyIdx >= tile.Data.Header.PolyCount)
		{
			tile = null!;
			return false;
		}

		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void GetTileAndPolyByRefUnsafe(long r, out NavTile tile, out int polyIdx)
	{
		tile = _tiles[DecodePolyIdTile(r)];
		polyIdx = DecodePolyIdPoly(r);
	}

	public bool GetPolyArea(long r, out int area)
	{
		if (!GetTileAndPolyByRef(r, out var tile, out var polyIdx))
		{
			area = 0;
			return false;
		}

		area = tile.Data!.Polys[polyIdx].Area;
		return true;
	}

	public Vector3 GetPolyCenter(long r)
	{
		if (!GetTileAndPolyByRef(r, out var tile, out var polyIdx))
		{
			return default;
		}

		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[polyIdx];
		if (poly.VertCount == 0)
		{
			return default;
		}

		var sum = Vector3.Zero;
		for (var i = 0; i < poly.VertCount; ++i)
		{
			sum += data.Verts[data.PolyVerts[poly.DataOffset + i]];
		}
		return sum / poly.VertCount;
	}

	public static int AllocLink(NavTile tile)
	{
		var idx = tile.Links.Count;
		tile.Links.Add(new NavLink { Next = NullLink });
		return idx;
	}

	public long AddTile(NavTileData data, int flags, long lastRef)
	{
		var header = data.Header;
		if (GetTileAt(header.X, header.Y, header.Layer) != null)
		{
			throw new Exception("Tile already exists");
		}

		NavTile tile;
		if (lastRef == 0)
		{
			if (_availableTiles.Count == 0)
			{
				throw new Exception("Could not allocate a tile");
			}

			tile = _availableTiles.First!.Value;
			_availableTiles.RemoveFirst();
		}
		else
		{
			var tileIdx = DecodePolyIdTile(lastRef);
			if (tileIdx >= _maxTiles)
			{
				throw new Exception("Tile index too high");
			}

			tile = _tiles[tileIdx];
			if (!_availableTiles.Remove(tile))
			{
				throw new Exception("Could not find tile");
			}

			tile.Salt = DecodePolyIdSalt(lastRef);
		}

		_tileCount++;
		tile.Data = data;
		tile.Flags = flags;
		tile.Links.Clear();
		tile.PolyLinks = new int[data.Polys.Length];
		Array.Fill(tile.PolyLinks, NullLink);

		if (!_tileLookup.TryGetValue((header.X, header.Y), out var tileList))
		{
			tileList = [];
			_tileLookup[(header.X, header.Y)] = tileList;
		}
		tileList.Add(tile);

		FindBorderEdges(tile);
		ConnectIntLinks(tile);
		BaseOffMeshLinks(tile);
		ConnectExtOffMeshLinks(tile, tile, -1);

		for (var j = 0; j < tileList.Count; ++j)
		{
			var nei = tileList[j];
			if (nei == tile)
			{
				continue;
			}

			ConnectExtLinks(tile, nei, -1);
			ConnectExtLinks(nei, tile, -1);
			ConnectExtOffMeshLinks(tile, nei, -1);
			ConnectExtOffMeshLinks(nei, tile, -1);
		}

		for (var side = 0; side < 8; ++side)
		{
			GetNeighbourCoords(header.X, header.Y, side, out var nx, out var ny);
			if (!_tileLookup.TryGetValue((nx, ny), out var neis))
			{
				continue;
			}

			var opp = NavGeom.OppositeTile(side);
			for (var j = 0; j < neis.Count; ++j)
			{
				var nei = neis[j];
				ConnectExtLinks(tile, nei, side);
				ConnectExtLinks(nei, tile, opp);
				ConnectExtOffMeshLinks(tile, nei, side);
				ConnectExtOffMeshLinks(nei, tile, opp);
			}
		}

		TopologyVersion++;
		return GetTileRef(tile);
	}

	private static void GetNeighbourCoords(int x, int y, int side, out int nx, out int ny)
	{
		nx = x;
		ny = y;
		switch (side)
		{
			case 0:
			nx++;
			break;
			case 1:
			nx++;
			ny++;
			break;
			case 2:
			ny++;
			break;
			case 3:
			nx--;
			ny++;
			break;
			case 4:
			nx--;
			break;
			case 5:
			nx--;
			ny--;
			break;
			case 6:
			ny--;
			break;
			case 7:
			nx++;
			ny--;
			break;
		}
	}

	private static void FindBorderEdges(NavTile tile)
	{
		var data = tile.Data!;
		tile.BorderEdges.Clear();
		for (var i = 0; i < data.Header.PolyCount; ++i)
		{
			ref readonly var poly = ref data.Polys[i];
			for (var j = 0; j < poly.VertCount; ++j)
			{
				var nei = data.PolyNeis[poly.DataOffset + j];
				if ((nei & ExtLink) != 0)
				{
					tile.BorderEdges.Add(new(i, j, nei & 0xff));
				}
			}
		}
	}

	private static void ConnectIntLinks(NavTile tile)
	{
		var data = tile.Data!;
		var baseRef = GetPolyRefBase(tile);
		for (var i = 0; i < data.Header.PolyCount; ++i)
		{
			ref readonly var poly = ref data.Polys[i];
			tile.PolyLinks[i] = NullLink;
			if (poly.IsOffMesh)
			{
				continue;
			}

			for (var j = poly.VertCount - 1; j >= 0; --j)
			{
				var nei = data.PolyNeis[poly.DataOffset + j];
				if (nei == 0 || (nei & ExtLink) != 0)
				{
					continue;
				}

				var idx = AllocLink(tile);
				ref var link = ref tile.Link(idx);
				link.Ref = baseRef | (long)(nei - 1);
				link.Edge = (byte)j;
				link.Side = 0xff;
				link.BMin = link.BMax = 0;
				link.Next = tile.PolyLinks[i];
				tile.PolyLinks[i] = idx;
			}
		}
	}

	private readonly struct ConnectPoly(long refs, float tmin, float tmax)
	{
		public readonly long Ref = refs;
		public readonly float TMin = tmin;
		public readonly float TMax = tmax;
	}

	private static void ConnectExtLinks(NavTile tile, NavTile target, int side)
	{
		var data = tile.Data;
		var targetData = target.Data;
		if (data == null || targetData == null)
		{
			return;
		}

		var connectPolys = new List<ConnectPoly>();
		foreach (var (i, j, dir) in tile.BorderEdges)
		{
			if (side != -1 && dir != side)
			{
				continue;
			}

			ref readonly var poly = ref data.Polys[i];
			var va = data.Verts[data.PolyVerts[poly.DataOffset + j]];
			var vb = data.Verts[data.PolyVerts[poly.DataOffset + (j + 1) % poly.VertCount]];
			FindConnectingPolys(va, vb, target, NavGeom.OppositeTile(dir), connectPolys);
			for (var c = 0; c < connectPolys.Count; ++c)
			{
				var cp = connectPolys[c];
				var idx = AllocLink(tile);
				ref var link = ref tile.Link(idx);
				link.Ref = cp.Ref;
				link.Edge = (byte)j;
				link.Side = (byte)dir;
				link.Next = tile.PolyLinks[i];
				tile.PolyLinks[i] = idx;

				if (dir == 0 || dir == 4)
				{
					var tmin = (cp.TMin - va.Z) / (vb.Z - va.Z);
					var tmax = (cp.TMax - va.Z) / (vb.Z - va.Z);
					if (tmin > tmax)
					{
						(tmax, tmin) = (tmin, tmax);
					}

					link.BMin = (byte)MathF.Round(Math.Clamp(tmin, 0f, 1f) * 255f);
					link.BMax = (byte)MathF.Round(Math.Clamp(tmax, 0f, 1f) * 255f);
				}
				else if (dir == 2 || dir == 6)
				{
					var tmin = (cp.TMin - va.X) / (vb.X - va.X);
					var tmax = (cp.TMax - va.X) / (vb.X - va.X);
					if (tmin > tmax)
					{
						(tmax, tmin) = (tmin, tmax);
					}

					link.BMin = (byte)MathF.Round(Math.Clamp(tmin, 0f, 1f) * 255f);
					link.BMax = (byte)MathF.Round(Math.Clamp(tmax, 0f, 1f) * 255f);
				}
			}
		}
	}

	private static void FindConnectingPolys(Vector3 va, Vector3 vb, NavTile target, int side, List<ConnectPoly> cons)
	{
		cons.Clear();
		var data = target.Data;
		if (data == null)
		{
			return;
		}

		CalcSlabEndPoints(va, vb, out var amin, out var amax, side);
		var apos = GetSlabCoord(va, side);
		var baseRef = GetPolyRefBase(target);
		var connected = -1;
		foreach (var (i, j, targetSide) in target.BorderEdges)
		{
			if (targetSide != side || i == connected)
			{
				continue;
			}

			ref readonly var poly = ref data.Polys[i];
			var vc = data.Verts[data.PolyVerts[poly.DataOffset + j]];
			if (MathF.Abs(apos - GetSlabCoord(vc, side)) > 0.01f)
			{
				continue;
			}

			var vd = data.Verts[data.PolyVerts[poly.DataOffset + (j + 1) % poly.VertCount]];
			CalcSlabEndPoints(vc, vd, out var bmin, out var bmax, side);
			if (!OverlapSlabs(amin, amax, bmin, bmax, 0.01f, data.Header.WalkableClimb))
			{
				continue;
			}

			cons.Add(new(baseRef | (long)i, Math.Max(amin.X, bmin.X), Math.Min(amax.X, bmax.X)));
			connected = i;
		}
	}

	private static float GetSlabCoord(Vector3 v, int side) => side switch
	{
		0 or 4 => v.X,
		2 or 6 => v.Z,
		_ => 0f
	};

	private static void CalcSlabEndPoints(Vector3 va, Vector3 vb, out Vector2 bmin, out Vector2 bmax, int side)
	{
		if (side == 0 || side == 4)
		{
			if (va.Z < vb.Z)
			{
				bmin = new(va.Z, va.Y);
				bmax = new(vb.Z, vb.Y);
			}
			else
			{
				bmin = new(vb.Z, vb.Y);
				bmax = new(va.Z, va.Y);
			}
		}
		else if (side == 2 || side == 6)
		{
			if (va.X < vb.X)
			{
				bmin = new(va.X, va.Y);
				bmax = new(vb.X, vb.Y);
			}
			else
			{
				bmin = new(vb.X, vb.Y);
				bmax = new(va.X, va.Y);
			}
		}
		else
		{
			bmin = bmax = default;
		}
	}

	private static bool OverlapSlabs(Vector2 amin, Vector2 amax, Vector2 bmin, Vector2 bmax, float px, float py)
	{
		var minx = Math.Max(amin.X + px, bmin.X + px);
		var maxx = Math.Min(amax.X - px, bmax.X - px);
		if (minx > maxx)
		{
			return false;
		}

		var ad = (amax.Y - amin.Y) / (amax.X - amin.X);
		var ak = amin.Y - ad * amin.X;
		var bd = (bmax.Y - bmin.Y) / (bmax.X - bmin.X);
		var bk = bmin.Y - bd * bmin.X;
		var aminy = ad * minx + ak;
		var amaxy = ad * maxx + ak;
		var bminy = bd * minx + bk;
		var bmaxy = bd * maxx + bk;
		var dmin = bminy - aminy;
		var dmax = bmaxy - amaxy;
		if (dmin * dmax < 0)
		{
			return true;
		}

		var thr = py * 2f * (py * 2f);
		return dmin * dmin <= thr || dmax * dmax <= thr;
	}

	private void BaseOffMeshLinks(NavTile tile)
	{
		var data = tile.Data;
		if (data == null)
		{
			return;
		}

		var baseRef = GetPolyRefBase(tile);
		for (var i = 0; i < data.Header.OffMeshConCount; ++i)
		{
			ref readonly var con = ref data.OffMeshCons[i];
			ref readonly var poly = ref data.Polys[con.Poly];
			var ext = new Vector3(con.Radius, data.Header.WalkableClimb, con.Radius);
			var refs = FindNearestPolyInTile(tile, con.Start, ext, out var nearestPt);
			if (refs == 0)
			{
				continue;
			}

			var dx = nearestPt.X - con.Start.X;
			var dz = nearestPt.Z - con.Start.Z;
			if (dx * dx + dz * dz > con.Radius * con.Radius)
			{
				continue;
			}

			data.Verts[data.PolyVerts[poly.DataOffset]] = nearestPt;

			var idx = AllocLink(tile);
			ref var link = ref tile.Link(idx);
			link.Ref = refs;
			link.Edge = 0;
			link.Side = 0xff;
			link.BMin = link.BMax = 0;
			link.Next = tile.PolyLinks[con.Poly];
			tile.PolyLinks[con.Poly] = idx;

			var tidx = AllocLink(tile);
			var landPolyIdx = DecodePolyIdPoly(refs);
			link = ref tile.Link(tidx);
			link.Ref = baseRef | (long)con.Poly;
			link.Edge = 0xff;
			link.Side = 0xff;
			link.BMin = link.BMax = 0;
			link.Next = tile.PolyLinks[landPolyIdx];
			tile.PolyLinks[landPolyIdx] = tidx;
		}
	}

	private void ConnectExtOffMeshLinks(NavTile tile, NavTile target, int side)
	{
		var data = tile.Data;
		var targetData = target.Data;
		if (data == null || targetData == null)
		{
			return;
		}

		var oppositeSide = side == -1 ? 0xff : NavGeom.OppositeTile(side);
		for (var i = 0; i < targetData.Header.OffMeshConCount; ++i)
		{
			ref readonly var con = ref targetData.OffMeshCons[i];
			if (con.Side != oppositeSide)
			{
				continue;
			}

			if (target.PolyLinks[con.Poly] == NullLink)
			{
				continue;
			}

			var ext = new Vector3(con.Radius, targetData.Header.WalkableClimb, con.Radius);
			var refs = FindNearestPolyInTile(tile, con.End, ext, out var nearestPt);
			if (refs == 0)
			{
				continue;
			}

			var dx = nearestPt.X - con.End.X;
			var dz = nearestPt.Z - con.End.Z;
			if (dx * dx + dz * dz > con.Radius * con.Radius)
			{
				continue;
			}

			ref readonly var targetPoly = ref targetData.Polys[con.Poly];
			targetData.Verts[targetData.PolyVerts[targetPoly.DataOffset + 1]] = nearestPt;

			var idx = AllocLink(target);
			ref var link = ref target.Link(idx);
			link.Ref = refs;
			link.Edge = 1;
			link.Side = (byte)oppositeSide;
			link.BMin = link.BMax = 0;
			link.Next = target.PolyLinks[con.Poly];
			target.PolyLinks[con.Poly] = idx;

			if ((con.Flags & OffMeshConBidir) != 0)
			{
				var tidx = AllocLink(tile);
				var landPolyIdx = DecodePolyIdPoly(refs);
				link = ref tile.Link(tidx);
				link.Ref = GetPolyRefBase(target) | (long)con.Poly;
				link.Edge = 0xff;
				link.Side = (byte)(side == -1 ? 0xff : side);
				link.BMin = link.BMax = 0;
				link.Next = tile.PolyLinks[landPolyIdx];
				tile.PolyLinks[landPolyIdx] = tidx;
			}
		}
	}

	public void QueryPolygonsInTile(NavTile tile, Vector3 qmin, Vector3 qmax, List<long> results)
		=> QueryPolygonsInTile(tile, qmin, qmax, DefaultNavQueryFilter.Default, results);

	public void QueryPolygonsInTile(NavTile tile, Vector3 qmin, Vector3 qmax, INavQueryFilter filter, List<long> results)
	{
		var data = tile.Data;
		if (data == null)
		{
			return;
		}

		var tbmin = data.Header.BoundsMin;
		var tbmax = data.Header.BoundsMax;
		if (!NavGeom.OverlapBounds(qmin, qmax, tbmin, tbmax))
		{
			return;
		}

		var baseRef = GetPolyRefBase(tile);
		if (data.BvTree.Length > 0)
		{
			var qfac = data.Header.BvQuantFactor;

			var cmin = Vector3.Clamp(qmin, tbmin, tbmax) - tbmin;
			var cmax = Vector3.Clamp(qmax, tbmin, tbmax) - tbmin;

			Span<int> bmin = stackalloc int[3];
			Span<int> bmax = stackalloc int[3];
			bmin[0] = (int)(qfac * cmin.X) & 0x7ffffffe;
			bmin[1] = (int)(qfac * cmin.Y) & 0x7ffffffe;
			bmin[2] = (int)(qfac * cmin.Z) & 0x7ffffffe;
			bmax[0] = (int)(qfac * cmax.X + 1) | 1;
			bmax[1] = (int)(qfac * cmax.Y + 1) | 1;
			bmax[2] = (int)(qfac * cmax.Z + 1) | 1;

			var nodeIndex = 0;
			var end = data.Header.BvNodeCount;
			while (nodeIndex < end)
			{
				ref readonly var node = ref data.BvTree[nodeIndex];
				var overlap = NavGeom.OverlapQuantBounds(bmin, bmax, node.BMin, node.BMax);
				var isLeaf = node.Index >= 0;

				if (isLeaf && overlap)
				{
					var r = baseRef | (long)node.Index;
					if (filter.PassFilter(r, tile, node.Index))
					{
						results.Add(r);
					}
				}

				if (overlap || isLeaf)
				{
					nodeIndex++;
				}
				else
				{
					nodeIndex += -node.Index;
				}
			}
		}
		else
		{
			for (var i = 0; i < data.Header.PolyCount; ++i)
			{
				ref readonly var p = ref data.Polys[i];
				if (p.IsOffMesh || p.VertCount == 0)
				{
					continue;
				}

				var bmin = data.Verts[data.PolyVerts[p.DataOffset]];
				var bmax = bmin;
				for (var j = 1; j < p.VertCount; ++j)
				{
					var v = data.Verts[data.PolyVerts[p.DataOffset + j]];
					bmin = Vector3.Min(bmin, v);
					bmax = Vector3.Max(bmax, v);
				}

				if (NavGeom.OverlapBounds(qmin, qmax, bmin, bmax))
				{
					var r = baseRef | (long)i;
					if (filter.PassFilter(r, tile, i))
					{
						results.Add(r);
					}
				}
			}
		}
	}

	private long FindNearestPolyInTile(NavTile tile, Vector3 center, Vector3 halfExtents, out Vector3 nearestPt)
	{
		nearestPt = Vector3.Zero;
		var polys = new List<long>();
		QueryPolygonsInTile(tile, center - halfExtents, center + halfExtents, polys);

		long nearest = 0;
		var nearestDistSq = float.MaxValue;
		var climb = tile.Data!.Header.WalkableClimb;

		for (var i = 0; i < polys.Count; ++i)
		{
			var r = polys[i];
			ClosestPointOnPoly(r, center, out var closestPt, out var posOverPoly);
			var diff = center - closestPt;
			float d;
			if (posOverPoly)
			{
				var dy = MathF.Abs(diff.Y) - climb;
				d = dy > 0 ? dy * dy : 0;
			}
			else
			{
				d = diff.LengthSquared();
			}

			if (d < nearestDistSq)
			{
				nearestPt = closestPt;
				nearestDistSq = d;
				nearest = r;
			}
		}

		return nearest;
	}

	public bool GetPolyHeight(NavTile tile, int polyIdx, Vector3 pos, out float height)
	{
		height = 0;
		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[polyIdx];
		if (poly.IsOffMesh)
		{
			return false;
		}

		var nv = poly.VertCount;
		var verts = nv <= 32 ? stackalloc Vector3[nv] : new Vector3[nv];
		for (var i = 0; i < nv; ++i)
		{
			verts[i] = data.Verts[data.PolyVerts[poly.DataOffset + i]];
		}

		if (!NavGeom.PointInPolygon(pos, verts))
		{
			return false;
		}

		if (polyIdx < data.DetailMeshes.Length)
		{
			ref readonly var pd = ref data.DetailMeshes[polyIdx];
			for (var j = 0; j < pd.TriCount; ++j)
			{
				ref readonly var tri = ref data.DetailTris[pd.TriBase + j];
				var v0 = tri.V0 < nv ? verts[tri.V0] : data.DetailVerts[pd.VertBase + tri.V0 - nv];
				var v1 = tri.V1 < nv ? verts[tri.V1] : data.DetailVerts[pd.VertBase + tri.V1 - nv];
				var v2 = tri.V2 < nv ? verts[tri.V2] : data.DetailVerts[pd.VertBase + tri.V2 - nv];
				if (NavGeom.ClosestHeightPointTriangle(pos, v0, v1, v2, out var h))
				{
					height = h;
					return true;
				}
			}
		}
		else
		{
			for (var j = 1; j < nv - 1; ++j)
			{
				if (NavGeom.ClosestHeightPointTriangle(pos, verts[0], verts[j], verts[j + 1], out var h))
				{
					height = h;
					return true;
				}
			}
		}

		height = ClosestPointOnDetailEdges(data, polyIdx, pos, false).Y;
		return true;
	}

	public void ClosestPointOnPoly(long polyRef, Vector3 pos, out Vector3 closest, out bool posOverPoly)
	{
		GetTileAndPolyByRefUnsafe(polyRef, out var tile, out var polyIdx);
		closest = pos;
		if (GetPolyHeight(tile, polyIdx, pos, out var h))
		{
			closest.Y = h;
			posOverPoly = true;
			return;
		}

		posOverPoly = false;
		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[polyIdx];
		if (poly.IsOffMesh)
		{
			var v0 = data.Verts[data.PolyVerts[poly.DataOffset]];
			var v1 = poly.VertCount > 1 ? data.Verts[data.PolyVerts[poly.DataOffset + 1]] : v0;
			NavGeom.DistancePtSegSqr2D(pos, v0, v1, out var t);
			closest = Vector3.Lerp(v0, v1, t);
			return;
		}

		closest = ClosestPointOnDetailEdges(data, polyIdx, pos, true);
	}

	public bool ClosestPointOnPolyBoundary(long polyRef, Vector3 pos, out Vector3 closest)
	{
		if (!GetTileAndPolyByRef(polyRef, out var tile, out var polyIdx))
		{
			closest = Vector3.Zero;
			return false;
		}

		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[polyIdx];
		var nv = poly.VertCount;
		var verts = nv <= 32 ? stackalloc Vector3[nv] : new Vector3[nv];
		for (var i = 0; i < nv; ++i)
		{
			verts[i] = data.Verts[data.PolyVerts[poly.DataOffset + i]];
		}

		if (NavGeom.PointInPolygon(pos, verts))
		{
			closest = pos;
			return true;
		}

		var dmin = float.MaxValue;
		var tmin = 0f;
		var imin = 0;
		var jmin = 0;
		for (int i = 0, j = nv - 1; i < nv; j = i++)
		{
			var d = NavGeom.DistancePtSegSqr2D(pos, verts[j], verts[i], out var t);
			if (d < dmin)
			{
				dmin = d;
				tmin = t;
				imin = i;
				jmin = j;
			}
		}

		closest = Vector3.Lerp(verts[jmin], verts[imin], tmin);
		return true;
	}

	private static Vector3 ClosestPointOnDetailEdges(NavTileData data, int polyIdx, Vector3 pos, bool onlyBoundary)
	{
		const byte anyBoundaryEdge =
			(NavDetailTri.EdgeBoundary << 0) |
			(NavDetailTri.EdgeBoundary << 2) |
			(NavDetailTri.EdgeBoundary << 4);

		ref readonly var poly = ref data.Polys[polyIdx];
		var nv = poly.VertCount;
		var dmin = float.MaxValue;
		var tmin = 0f;
		var pmin = Vector3.Zero;
		var pmax = Vector3.Zero;

		if (polyIdx < data.DetailMeshes.Length)
		{
			ref readonly var pd = ref data.DetailMeshes[polyIdx];
			Span<Vector3> triVerts = stackalloc Vector3[3];
			for (var i = 0; i < pd.TriCount; ++i)
			{
				ref readonly var tri = ref data.DetailTris[pd.TriBase + i];
				if (onlyBoundary && (tri.Flags & anyBoundaryEdge) == 0)
				{
					continue;
				}

				for (var j = 0; j < 3; ++j)
				{
					var vi = tri.GetVertexIndex(j);
					triVerts[j] = vi < nv
						? data.Verts[data.PolyVerts[poly.DataOffset + vi]]
						: data.DetailVerts[pd.VertBase + vi - nv];
				}

				for (int k = 0, j = 2; k < 3; j = k++)
				{
					if ((tri.GetEdgeFlags(j) & NavDetailTri.EdgeBoundary) == 0
						&& (onlyBoundary || tri.GetVertexIndex(j) < tri.GetVertexIndex(k)))
					{
						continue;
					}

					var d = NavGeom.DistancePtSegSqr2D(pos, triVerts[j], triVerts[k], out var t);
					if (d < dmin)
					{
						dmin = d;
						tmin = t;
						pmin = triVerts[j];
						pmax = triVerts[k];
					}
				}
			}
		}
		else
		{
			for (var j = 0; j < nv; ++j)
			{
				var k = (j + 1) % nv;
				var v0 = data.Verts[data.PolyVerts[poly.DataOffset + j]];
				var v1 = data.Verts[data.PolyVerts[poly.DataOffset + k]];
				var d = NavGeom.DistancePtSegSqr2D(pos, v0, v1, out var t);
				if (d < dmin)
				{
					dmin = d;
					tmin = t;
					pmin = v0;
					pmax = v1;
				}
			}
		}

		return Vector3.Lerp(pmin, pmax, tmin);
	}

	public long InsertPointPoly(Vector3 pos, Navmesh.AreaId areaId)
	{
		var query = new NavMeshQueryEngine(this);
		if (!query.FindNearestPoly(pos, new(5, 5, 5), DefaultNavQueryFilter.Default, out var startRef, out var startPolyPoint, out _) || startRef == 0)
		{
			throw new ArgumentException($"Unable to find a polygon corresponding with input point {pos}");
		}

		GetTileAndPolyByRefUnsafe(startRef, out var startTile, out var startPolyIdx);
		var data = startTile.Data!;

		var newPolyIdx = data.Header.PolyCount;
		var newVertIdx = data.Header.VertCount;
		var newDataOffset = data.PolyVerts.Length;

		var p = new NavPoly
		{
			DataOffset = newDataOffset,
			VertCount = 1,
			Flags = 1
		};
		p.SetArea((int)areaId);
		p.SetPolyType(NavPoly.PolyTypeOffMesh);

		data.Header.PolyCount += 1;
		data.Header.VertCount += 1;
		Array.Resize(ref data.Polys, data.Header.PolyCount);
		Array.Resize(ref data.Verts, data.Header.VertCount);
		Array.Resize(ref data.PolyVerts, newDataOffset + 1);
		Array.Resize(ref data.PolyNeis, newDataOffset + 1);
		Array.Resize(ref startTile.PolyLinks, startTile.PolyLinks.Length + 1);

		data.Polys[^1] = p;
		data.Verts[^1] = startPolyPoint;
		data.PolyVerts[^1] = (ushort)newVertIdx;
		data.PolyNeis[^1] = 0;
		startTile.PolyLinks[^1] = NullLink;

		var salt = DecodePolyIdSalt(startRef);
		var pointRef = EncodePolyId(salt, startTile.Index, newPolyIdx);

		var idx = AllocLink(startTile);
		ref var link = ref startTile.Link(idx);
		link.Ref = startRef;
		link.Edge = 0;
		link.Side = 0xff;
		link.BMin = link.BMax = 0;
		link.Next = NullLink;
		startTile.PolyLinks[newPolyIdx] = idx;

		idx = AllocLink(startTile);
		link = ref startTile.Link(idx);
		link.Ref = pointRef;
		link.Edge = 0xff;
		link.Side = 0xff;
		link.BMin = link.BMax = 0;
		link.Next = startTile.PolyLinks[startPolyIdx];
		startTile.PolyLinks[startPolyIdx] = idx;

		TopologyVersion++;
		return pointRef;
	}

	public void LinkPointPolys(long startRef, long endRef)
	{
		GetTileAndPolyByRefUnsafe(startRef, out var startTile, out var startPolyIdx);
		var idx = AllocLink(startTile);
		ref var link = ref startTile.Link(idx);
		link.Ref = endRef;
		link.Edge = 0;
		link.Side = 0;
		link.BMin = link.BMax = 0;
		link.Next = startTile.PolyLinks[startPolyIdx];
		startTile.PolyLinks[startPolyIdx] = idx;
	}
}
