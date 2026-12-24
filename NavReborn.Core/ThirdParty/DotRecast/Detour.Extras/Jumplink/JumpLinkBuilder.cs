#nullable disable
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Recast;
using System;
using System.Collections.Generic;

namespace DotRecast.Detour.Extras.Jumplink
{
	public class JumpLinkBuilder
	{
		private readonly EdgeExtractor edgeExtractor = new();
		private readonly EdgeSamplerFactory edgeSamplerFactory = new();
		private readonly IGroundSampler groundSampler = new NavMeshGroundSampler();
		private readonly TrajectorySampler trajectorySampler = new();
		private readonly JumpSegmentBuilder jumpSegmentBuilder = new();

		private readonly List<JumpEdge[]> edges;
		private readonly IList<RcBuilderResult> results;

		public JumpLinkBuilder(IList<RcBuilderResult> results)
		{
			this.results = results;
			edges = new List<JumpEdge[]>(results.Count);
			for (var i = 0; i < results.Count; i++)
			{
				edges.Add(edgeExtractor.ExtractEdges(results[i].GetMesh()));
			}
		}

		public List<JumpLink> Build(JumpLinkBuilderConfig acfg, JumpLinkType type)
		{
			List<JumpLink> links = [];
			for (var tile = 0; tile < results.Count; tile++)
			{
				var edges = this.edges[tile];
				foreach (var edge in edges)
				{
					links.AddRange(ProcessEdge(acfg, results[tile], type, edge));
				}
			}

			return links;
		}

		private List<JumpLink> ProcessEdge(JumpLinkBuilderConfig acfg, RcBuilderResult result, JumpLinkType type, JumpEdge edge)
		{
			var es = edgeSamplerFactory.Get(acfg, type, edge);
			groundSampler.Sample(acfg, result, es);
			trajectorySampler.Sample(acfg, result.GetSolidHeightfield(), es);
			var jumpSegments = jumpSegmentBuilder.Build(acfg, es);
			return BuildJumpLinks(acfg, es, jumpSegments);
		}


		private List<JumpLink> BuildJumpLinks(JumpLinkBuilderConfig acfg, EdgeSampler es, JumpSegment[] jumpSegments)
		{
			List<JumpLink> links = [];
			foreach (var js in jumpSegments)
			{
				var sp = es.start.gsamples[js.startSample].p;
				var sq = es.start.gsamples[js.startSample + js.samples - 1].p;
				var end = es.end[js.groundSegment];
				var ep = end.gsamples[js.startSample].p;
				var eq = end.gsamples[js.startSample + js.samples - 1].p;
				var d = Math.Min(RcVec.Dist2DSqr(sp, sq), RcVec.Dist2DSqr(ep, eq));
				if (d >= 4 * acfg.agentRadius * acfg.agentRadius)
				{
					var link = new JumpLink();
					links.Add(link);
					link.startSamples = RcArrays.CopyOf(es.start.gsamples, js.startSample, js.samples);
					link.endSamples = RcArrays.CopyOf(end.gsamples, js.startSample, js.samples);
					link.start = es.start;
					link.end = end;
					link.trajectory = es.trajectory;
					for (var j = 0; j < link.nspine; ++j)
					{
						var u = ((float)j) / (link.nspine - 1);
						var p = es.trajectory.Apply(sp, ep, u);
						link.spine0[j * 3] = p.X;
						link.spine0[j * 3 + 1] = p.Y;
						link.spine0[j * 3 + 2] = p.Z;

						p = es.trajectory.Apply(sq, eq, u);
						link.spine1[j * 3] = p.X;
						link.spine1[j * 3 + 1] = p.Y;
						link.spine1[j * 3 + 2] = p.Z;
					}
				}
			}

			return links;
		}

		public List<JumpEdge[]> GetEdges()
		{
			return edges;
		}
	}
}