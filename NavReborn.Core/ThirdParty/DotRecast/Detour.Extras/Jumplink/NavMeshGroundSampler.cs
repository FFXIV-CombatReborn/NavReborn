#nullable disable
using DotRecast.Core.Numerics;
using DotRecast.Recast;
using NavReborn.Core.Mesh;
using NavReborn.Core.Utils;
using System.Collections.Generic;
using System.Numerics;

namespace DotRecast.Detour.Extras.Jumplink
{
	class NavMeshGroundSampler : AbstractGroundSampler
	{
		public override void Sample(JumpLinkBuilderConfig acfg, RcBuilderResult result, EdgeSampler es)
		{
			var navMeshQuery = CreateNavMesh(result, acfg.agentRadius, acfg.agentHeight, acfg.agentClimb);
			SampleGround(acfg, es, (RcVec3f pt, float heightRange, out float height) => GetNavMeshHeight(navMeshQuery, pt, acfg.cellSize, heightRange, out height));
		}

		private NavMeshQueryEngine CreateNavMesh(RcBuilderResult r, float agentRadius, float agentHeight, float agentClimb)
		{
			var mesh = r.GetMesh();
			var detail = r.GetMeshDetail();
			var bmin = mesh.bmin.RecastToSystem();
			var bmax = mesh.bmax.RecastToSystem();
			var option = new NavTileCreateParams
			{
				Verts = mesh.verts,
				VertCount = mesh.nverts,
				Polys = mesh.polys,
				PolyAreas = mesh.areas,
				PolyFlags = mesh.flags,
				PolyCount = mesh.npolys,
				Nvp = mesh.nvp,
				DetailMeshes = detail.meshes,
				DetailVerts = detail.verts,
				DetailVertsCount = detail.nverts,
				DetailTris = detail.tris,
				DetailTriCount = detail.ntris,
				WalkableRadius = agentRadius,
				WalkableHeight = agentHeight,
				WalkableClimb = agentClimb,
				BMin = bmin,
				BMax = bmax,
				Cs = mesh.cs,
				Ch = mesh.ch,
				BuildBvTree = true
			};

			var tileData = NavTileBuilder.CreateTileData(option);
			var navParams = new NavMeshParams
			{
				Origin = bmin,
				TileWidth = bmax.X - bmin.X,
				TileHeight = bmax.Z - bmin.Z,
				MaxTiles = 1,
				MaxPolys = 1 << NavMesh.PolyBits
			};
			var navMesh = new NavMesh(navParams, option.Nvp);
			if (tileData != null)
			{
				navMesh.AddTile(tileData, 0, 0);
			}
			return new NavMeshQueryEngine(navMesh);
		}

		private bool GetNavMeshHeight(NavMeshQueryEngine navMeshQuery, RcVec3f pt, float cs, float heightRange, out float height)
		{
			var pos = pt.RecastToSystem();
			var halfExtents = new Vector3(cs, heightRange, cs);
			var maxHeight = pos.Y + heightRange;
			var found = false;
			var minHeight = pos.Y;
			var polys = new List<long>();

			navMeshQuery.QueryPolygons(pos, halfExtents, DefaultNavQueryFilter.Default, polys);
			for (var i = 0; i < polys.Count; ++i)
			{
				if (navMeshQuery.GetPolyHeight(polys[i], pos, out var h) && h > minHeight && h < maxHeight)
				{
					minHeight = h;
					found = true;
				}
			}

			if (found)
			{
				height = minHeight;
				return true;
			}

			height = pos.Y;
			return false;
		}
	}
}
