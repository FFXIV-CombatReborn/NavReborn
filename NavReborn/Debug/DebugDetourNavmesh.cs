using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using NavReborn.Core.Mesh;
using NavReborn.Core.Utils;
using NavReborn.Plugin;
using NavReborn.Render;
using NavReborn.Utils;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NavReborn.Debug;

public class DebugDetourNavmesh(NavMesh navmesh, NavMeshQueryEngine? query, List<long> queryPath, UITree tree, DebugDrawer dd) : DebugRecast
{
	private struct PerTile
	{
		public EffectMesh.Data? VisuRough; // non-detail mesh
		public EffectMesh.Data? VisuDetail;
	}

	private readonly NavMesh _navmesh = navmesh;
	private readonly NavMeshQueryEngine? _query = query;
	private readonly UITree _tree = tree;
	private readonly DebugDrawer _dd = dd;
	private readonly PerTile[] _perTile = new PerTile[navmesh.GetParams().MaxTiles];
	private readonly List<long> _path = queryPath;
	private readonly HashSet<long> _pathSet = [];

	private static Vector4 _colAreaNull = new(0, 0, 0, 0.25f);
	private static Vector4 _colAreaWalkable = new(0, 0.75f, 1.0f, 0.5f);
	private static Vector4 _colClosedList = new(1.0f, 0.75f, 1.0f, 0.5f);
	private enum InstanceID { Tile, AreaNull, AreaWalkable, ClosedList, Count };

	public override void Dispose()
	{
		foreach (var perTile in _perTile)
		{
			perTile.VisuRough?.Dispose();
			perTile.VisuDetail?.Dispose();
		}
		GC.SuppressFinalize(this);
	}

	public void Draw()
	{
		DrawMesh();
		DrawQuery();
	}

	private void DrawMesh()
	{
		using var nr = _tree.Node("NavMesh");
		if (!nr.Opened)
		{
			return;
		}

		ref readonly var param = ref _navmesh.GetParams();
		_tree.LeafNode($"Origin: {param.Origin}");
		_tree.LeafNode($"Tile size: {param.TileWidth:f3}x{param.TileHeight:f3} (max {param.MaxPolys} polys per tile)");

		using var nt = _tree.Node($"Tiles (max {param.MaxTiles})###tiles");
		if (nt.SelectedOrHovered)
		{
			VisualizeWithClosedList();
		}

		if (nt.Opened)
		{
			for (var i = 0; i < param.MaxTiles; ++i)
			{
				var tile = _navmesh.GetTile(i);
				var data = tile.Data;
				if (data == null)
				{
					continue;
				}

				ref readonly var h = ref data.Header;
				using var ntile = _tree.Node($"Tile {i} at {h.X}x{h.Y}x{h.Layer}: flags={tile.Flags:X}, salt={tile.Salt}, base poly ref={NavMesh.GetPolyRefBase(tile):X}###{i}");
				if (!ntile.Opened)
				{
					continue;
				}

				_tree.LeafNode($"Header: user-id={h.UserId}");
				_tree.LeafNode($"Bounds: [{h.BoundsMin}]-[{h.BoundsMax}] (quant={h.BvQuantFactor})");

				using (var np = _tree.Node($"Polygons ({h.PolyCount})"))
				{
					if (np.SelectedOrHovered)
					{
						VisualizeRoughPolygons(tile, true);
					}

					if (np.Opened)
					{
						for (var j = 0; j < h.PolyCount; ++j)
						{
							ref readonly var p = ref data.Polys[j];
							using var ntri = _tree.Node($"{j} (0x{j:X}): {p.VertCount} vertices, flags={p.Flags:X}, area={p.Area}, polytype={p.PolyType}");
							if (ntri.SelectedOrHovered)
							{
								VisualizeRoughPolygon(tile, j, true);
							}

							if (ntri.Opened)
							{
								for (var k = 0; k < p.VertCount; ++k)
								{
									var vIdx = data.PolyVerts[p.DataOffset + k];
									var nei = data.PolyNeis[p.DataOffset + k];
									if (_tree.LeafNode($"{vIdx} ({GetVertex(tile, vIdx)}), neighbours={nei:X}").SelectedOrHovered)
									{
										VisualizeVertex(GetVertex(tile, vIdx));
									}
								}

								for (var k = tile.PolyLinks[j]; k != NavMesh.NullLink; k = tile.Links[k].Next)
								{
									var link = tile.Links[k];
									if (_tree.LeafNode($"Link {k}: refs={link.Ref:X}, edge={link.Edge}, side={link.Side}, bmin={link.BMin}, bmax={link.BMax}").SelectedOrHovered)
									{
										VisualizeRoughPolygon(link.Ref, true);
									}
								}
							}
						}
					}
				}

				using (var nv = _tree.Node($"Vertices ({h.VertCount})"))
				{
					if (nv.Opened)
					{
						for (var j = 0; j < h.VertCount; ++j)
						{
							if (_tree.LeafNode($"{j}: {GetVertex(tile, j):f3}").SelectedOrHovered)
							{
								VisualizeVertex(GetVertex(tile, j));
							}
						}
					}
				}

				using (var nd = _tree.Node($"Detail ({h.DetailMeshCount} submeshes, {h.DetailVertCount} total verts, {h.DetailTriCount} total prims)"))
				{
					if (nd.SelectedOrHovered)
					{
						VisualizeDetailPolygons(tile, true);
					}

					if (nd.Opened)
					{
						for (var j = 0; j < h.DetailMeshCount; ++j)
						{
							ref readonly var poly = ref data.Polys[j];
							ref readonly var sub = ref data.DetailMeshes[j];
							using var nsub = _tree.Node($"{j}: base verts={poly.VertCount}");
							if (nsub.SelectedOrHovered)
							{
								VisualizeDetailSubmesh(tile, j, true);
							}

							if (!nsub.Opened)
							{
								continue;
							}

							using (var np = _tree.Node($"Triangles ({sub.TriCount} triangles starting from {sub.TriBase})"))
							{
								if (np.Opened)
								{
									for (var k = 0; k < sub.TriCount; ++k)
									{
										ref readonly var tri = ref data.DetailTris[sub.TriBase + k];
										var v1 = GetDetailVertex(tile, j, tri.V0);
										var v2 = GetDetailVertex(tile, j, tri.V1);
										var v3 = GetDetailVertex(tile, j, tri.V2);
										if (_tree.LeafNode($"{k}: {tri.V0}x{tri.V1}x{tri.V2} ({v1:f3}x{v2:f3}x{v3:f3}), flags={tri.Flags:X}").SelectedOrHovered)
										{
											VisualizeTriangle(v1, v2, v3, 0xff000000, 2);
										}
									}
								}
							}

							using var nv = _tree.Node($"Vertices ({sub.VertCount} starting from {sub.VertBase})");
							if (nv.Opened)
							{
								for (var k = 0; k < sub.VertCount; ++k)
								{
									var v = GetDetailVertex(tile, sub.VertBase + k);
									if (_tree.LeafNode($"{k}: {v:f3}").SelectedOrHovered)
									{
										VisualizeVertex(v);
									}
								}
							}
						}
					}
				}

				_tree.LeafNode($"Links ({tile.Links.Count})");
				_tree.LeafNode($"Bounding volumes ({h.BvNodeCount})");
				_tree.LeafNode($"Off-mesh connections ({h.OffMeshConCount} starting from primitive #{h.OffMeshBase})");
			}
		}
	}

	private void DrawQuery()
	{
		using var nr = _tree.Node("NavMesh query", _query == null || _query.SearchNodes.Length == 0);
		if (!nr.Opened)
		{
			return;
		}

		var nodes = _query!.SearchNodes;
		_pathSet.Clear();
		for (var i = 0; i < _path.Count; ++i)
		{
			_pathSet.Add(_path[i]);
		}
		for (var i = 0; i < nodes.Length; ++i)
		{
			ref readonly var n = ref nodes[i];
			var queried = _pathSet.Contains(n.Id);
			var node = _tree.LeafNode($"{i + 1}: {n.Id:X}, parent={n.ParentIdx}, enter={n.Pos}, cost={n.Cost}, total={n.Total}, flags={n.Flags}", queried ? 0xff808000 : 0xffffffff);
			if (node.SelectedOrHovered || queried)
			{
				VisualizeRoughPolygon(n.Id, true, node.SelectedOrHovered);
				VisualizeVertex(n.Pos);
			}
		}
	}

	private EffectMesh.Data GetOrInitVisualizerRough(int tileIndex)
	{
		ref var perTile = ref _perTile[tileIndex];
		if (perTile.VisuRough == null)
		{
			var primsPerPoly = _navmesh.GetMaxVertsPerPoly() - 2;
			var tile = _navmesh.GetTile(tileIndex);
			var data = tile.Data!;
			ref readonly var h = ref data.Header;
			perTile.VisuRough = new(_dd.RenderContext, h.VertCount, h.PolyCount * primsPerPoly, (int)InstanceID.Count, false);
			using var builder = perTile.VisuRough.Map(_dd.RenderContext);

			var timer = Timer.Create();

			builder.AddInstance(new(Matrix4x3.Identity, IntColor(tileIndex, 0.75f)));
			builder.AddInstance(new(Matrix4x3.Identity, _colAreaNull));
			builder.AddInstance(new(Matrix4x3.Identity, _colAreaWalkable));
			builder.AddInstance(new(Matrix4x3.Identity, _colClosedList));

			for (var i = 0; i < h.VertCount; ++i)
			{
				builder.AddVertex(GetVertex(tile, i));
			}

			var startingPrimitive = 0;
			for (var i = 0; i < h.PolyCount; ++i)
			{
				ref readonly var p = ref data.Polys[i];
				if (!p.IsOffMesh && p.VertCount >= 3)
				{
					var v0 = data.PolyVerts[p.DataOffset];
					for (var j = 2; j < p.VertCount; ++j)
					{
						builder.AddTriangle(v0, data.PolyVerts[p.DataOffset + j], data.PolyVerts[p.DataOffset + j - 1]); // flipped for dx order
					}

					builder.AddMesh(0, startingPrimitive, p.VertCount - 2, 0, 1);
					startingPrimitive += p.VertCount - 2;
				}
				else
				{
					builder.AddMesh(0, startingPrimitive, 0, 0, 0);
				}
			}
			Service.Log.Debug($"navmesh rough visualization tile #{tileIndex} build time: {timer.Value().TotalMilliseconds:f3}ms");
		}
		return perTile.VisuRough;
	}

	private EffectMesh.Data GetOrInitVisualizerDetail(int tileIndex)
	{
		ref var perTile = ref _perTile[tileIndex];
		if (perTile.VisuDetail == null)
		{
			var tile = _navmesh.GetTile(tileIndex);
			var data = tile.Data!;
			ref readonly var h = ref data.Header;
			perTile.VisuDetail = new(_dd.RenderContext, h.VertCount + h.DetailVertCount, h.DetailTriCount, (int)InstanceID.Count, false);
			using var builder = perTile.VisuDetail.Map(_dd.RenderContext);

			var timer = Timer.Create();

			builder.AddInstance(new(Matrix4x3.Identity, IntColor(tileIndex, 0.75f)));
			builder.AddInstance(new(Matrix4x3.Identity, _colAreaNull));
			builder.AddInstance(new(Matrix4x3.Identity, _colAreaWalkable));
			builder.AddInstance(new(Matrix4x3.Identity, _colClosedList));

			for (var i = 0; i < h.VertCount; ++i)
			{
				builder.AddVertex(GetVertex(tile, i));
			}

			for (var i = 0; i < h.DetailVertCount; ++i)
			{
				builder.AddVertex(GetDetailVertex(tile, i));
			}

			var startingPrimitive = 0;
			for (var i = 0; i < h.DetailMeshCount; ++i)
			{
				ref readonly var poly = ref data.Polys[i];
				ref readonly var sub = ref data.DetailMeshes[i];
				for (var j = 0; j < sub.TriCount; ++j)
				{
					ref readonly var tri = ref data.DetailTris[sub.TriBase + j];
					var v1 = tri.V0 < poly.VertCount ? data.PolyVerts[poly.DataOffset + tri.V0] : h.VertCount + sub.VertBase + tri.V0 - poly.VertCount;
					var v2 = tri.V1 < poly.VertCount ? data.PolyVerts[poly.DataOffset + tri.V1] : h.VertCount + sub.VertBase + tri.V1 - poly.VertCount;
					var v3 = tri.V2 < poly.VertCount ? data.PolyVerts[poly.DataOffset + tri.V2] : h.VertCount + sub.VertBase + tri.V2 - poly.VertCount;
					builder.AddTriangle(v1, v3, v2); // flipped for dx order
				}
				builder.AddMesh(0, startingPrimitive, sub.TriCount, 0, 1);
				startingPrimitive += sub.TriCount;
			}
			Service.Log.Debug($"navmesh detail visualization tile #{tileIndex} build time: {timer.Value().TotalMilliseconds:f3}ms");
		}
		return perTile.VisuDetail;
	}

	private void VisualizeWithClosedList()
	{
		for (var i = 0; i < _perTile.Length; ++i)
		{
			var tile = _navmesh.GetTile(i);
			if (tile.Data != null)
			{
				VisualizeDetailPolygons(tile, false);
			}
		}
	}

	private void VisualizeRoughPolygons(NavTile tile, bool colorByArea)
	{
		if (_dd.EffectMesh == null)
		{
			return;
		}

		var visu = GetOrInitVisualizerRough(tile.Index);
		_dd.EffectMesh.Bind(_dd.RenderContext, false, false);
		visu.Bind(_dd.RenderContext);
		for (var i = 0; i < tile.Data!.Header.PolyCount; ++i)
		{
			VisualizeRoughPolygon(tile, visu, i, colorByArea, false);
		}
	}

	private void VisualizeRoughPolygon(NavTile tile, int polyIdx, bool colorByArea, bool highlight = false)
	{
		if (_dd.EffectMesh == null)
		{
			return;
		}

		var visu = GetOrInitVisualizerRough(tile.Index);
		_dd.EffectMesh.Bind(_dd.RenderContext, false, false);
		visu.Bind(_dd.RenderContext);
		VisualizeRoughPolygon(tile, visu, polyIdx, colorByArea, highlight);
	}

	private void VisualizeRoughPolygon(long refs, bool colorByArea, bool highlight = false)
	{
		if (_navmesh.GetTileAndPolyByRef(refs, out var tile, out var polyIdx))
		{
			VisualizeRoughPolygon(tile, polyIdx, colorByArea, highlight);
		}
	}

	// effect + data are expected to be already bound
	private void VisualizeRoughPolygon(NavTile tile, EffectMesh.Data visu, int polyIdx, bool colorByArea, bool highlight)
	{
		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[polyIdx];
		if (!poly.IsOffMesh)
		{
			if (poly.VertCount < 3)
			{
				return;
			}

			var instance = _query != null && _query.IsInClosedList(NavMesh.EncodePolyId(tile.Salt, tile.Index, polyIdx))
				? InstanceID.ClosedList
				: !colorByArea ? InstanceID.Tile : poly.Area == 0 ? InstanceID.AreaNull : InstanceID.AreaWalkable;
			var mesh = visu.Meshes[polyIdx] with { FirstInstance = (int)instance };
			visu.DrawManual(_dd.RenderContext, mesh);

			var from = GetVertex(tile, data.PolyVerts[poly.DataOffset]);
			for (var i = 0; i < poly.VertCount; ++i)
			{
				var to = GetVertex(tile, data.PolyVerts[poly.DataOffset + (i == poly.VertCount - 1 ? 0 : i + 1)]);
				var nei = data.PolyNeis[poly.DataOffset + i];
				var inner = nei != 0;
				var color = 0xd8403000;
				if (inner)
				{
					color = 0x20403000;
					if ((nei & NavMesh.ExtLink) != 0)
					{
						var con = false;
						for (var k = tile.PolyLinks[polyIdx]; k != NavMesh.NullLink; k = tile.Links[k].Next)
						{
							if (tile.Links[k].Edge == i)
							{
								con = true;
								break;
							}
						}
						color = con ? 0x30ffffffu : 0x30000000u;
					}
				}
				if (highlight)
				{
					color |= 0xff000000;
				}

				_dd.DrawWorldLine(from, to, color, highlight ? 3 : inner ? 1 : 2);
				from = to;
			}

			for (var i = 0; i < poly.VertCount; ++i)
			{
				_dd.DrawWorldPoint(GetVertex(tile, data.PolyVerts[poly.DataOffset + i]), 3, 0xff000000);
			}
		}
	}

	private void VisualizeDetailPolygons(NavTile tile, bool colorByArea)
	{
		if (_dd.EffectMesh == null)
		{
			return;
		}

		var visu = GetOrInitVisualizerDetail(tile.Index);
		_dd.EffectMesh.Bind(_dd.RenderContext, false, false);
		visu.Bind(_dd.RenderContext);
		for (var i = 0; i < tile.Data!.Header.DetailMeshCount; ++i)
		{
			VisualizeDetailSubmeshWithEdges(tile, visu, i, colorByArea, false);
		}

		for (var i = 0; i < tile.Data.Header.VertCount; ++i)
		{
			_dd.DrawWorldPointFilled(GetVertex(tile, i), 3, 0xff00ff00);
		}

		for (var i = 0; i < tile.Data.Header.DetailVertCount; ++i)
		{
			_dd.DrawWorldPointFilled(GetDetailVertex(tile, i), 2, 0xff0000ff);
		}
	}

	private void VisualizeDetailSubmesh(NavTile tile, int index, bool colorByArea)
	{
		if (_dd.EffectMesh == null)
		{
			return;
		}

		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[index];
		ref readonly var sub = ref data.DetailMeshes[index];

		var visu = GetOrInitVisualizerDetail(tile.Index);
		_dd.EffectMesh.Bind(_dd.RenderContext, false, false);
		visu.Bind(_dd.RenderContext);
		VisualizeDetailSubmeshWithEdges(tile, visu, index, colorByArea, true);

		for (var i = 0; i < poly.VertCount; ++i)
		{
			_dd.DrawWorldPointFilled(GetVertex(tile, data.PolyVerts[poly.DataOffset + i]), 3, 0xff00ff00);
		}

		for (var i = 0; i < sub.VertCount; ++i)
		{
			_dd.DrawWorldPointFilled(GetDetailVertex(tile, sub.VertBase + i), 2, 0xff0000ff);
		}
	}

	private void VisualizeDetailSubmeshWithEdges(NavTile tile, EffectMesh.Data visu, int polyIdx, bool colorByArea, bool highlight)
	{
		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[polyIdx];
		var instance = _query != null && _query.IsInClosedList(NavMesh.EncodePolyId(tile.Salt, tile.Index, polyIdx))
			? InstanceID.ClosedList
			: !colorByArea ? InstanceID.Tile : poly.Area == 0 ? InstanceID.AreaNull : InstanceID.AreaWalkable;
		var mesh = visu.Meshes[polyIdx] with { FirstInstance = (int)instance };
		visu.DrawManual(_dd.RenderContext, mesh);

		ref readonly var sub = ref data.DetailMeshes[polyIdx];
		var color = highlight ? 0xff000000 : 0x80000000;
		for (var i = 0; i < sub.TriCount; ++i)
		{
			ref readonly var tri = ref data.DetailTris[sub.TriBase + i];
			var v1 = GetDetailVertex(tile, polyIdx, tri.V0);
			var v2 = GetDetailVertex(tile, polyIdx, tri.V1);
			var v3 = GetDetailVertex(tile, polyIdx, tri.V2);
			_dd.DrawWorldLine(v1, v2, color, (tri.GetEdgeFlags(0) & NavDetailTri.EdgeBoundary) != 0 ? 2 : 1);
			_dd.DrawWorldLine(v2, v3, color, (tri.GetEdgeFlags(1) & NavDetailTri.EdgeBoundary) != 0 ? 2 : 1);
			_dd.DrawWorldLine(v3, v1, color, (tri.GetEdgeFlags(2) & NavDetailTri.EdgeBoundary) != 0 ? 2 : 1);
		}
	}

	private void VisualizeTriangle(Vector3 v1, Vector3 v2, Vector3 v3, uint color, int thickness)
	{
		_dd.DrawWorldLine(v1, v2, color, thickness);
		_dd.DrawWorldLine(v2, v3, color, thickness);
		_dd.DrawWorldLine(v3, v1, color, thickness);
	}

	private void VisualizeVertex(Vector3 v)
	{
		_dd.DrawWorldPoint(v, 5, 0xff0000ff, 2);
	}

	private static Vector3 GetVertex(NavTile tile, int i) => tile.Data!.Verts[i];
	private static Vector3 GetDetailVertex(NavTile tile, int i) => tile.Data!.DetailVerts[i];

	private static Vector3 GetDetailVertex(NavTile tile, int polyIdx, int localIndex)
	{
		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[polyIdx];
		return localIndex < poly.VertCount
			? GetVertex(tile, data.PolyVerts[poly.DataOffset + localIndex])
			: GetDetailVertex(tile, data.DetailMeshes[polyIdx].VertBase + localIndex - poly.VertCount);
	}
}
