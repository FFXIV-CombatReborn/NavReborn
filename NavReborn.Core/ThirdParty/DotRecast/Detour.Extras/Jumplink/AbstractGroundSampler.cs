#nullable disable
using DotRecast.Core.Numerics;
using DotRecast.Recast;
using System;

namespace DotRecast.Detour.Extras.Jumplink
{
	public abstract class AbstractGroundSampler : IGroundSampler
	{
		public delegate bool ComputeNavMeshHeight(RcVec3f pt, float cellSize, out float height);

		protected void SampleGround(JumpLinkBuilderConfig acfg, EdgeSampler es, ComputeNavMeshHeight heightFunc)
		{
			var cs = acfg.cellSize;
			var dist = MathF.Sqrt(RcVec.Dist2DSqr(es.start.p, es.start.q));
			var ngsamples = Math.Max(2, (int)MathF.Ceiling(dist / cs));

			SampleGroundSegment(heightFunc, es.start, ngsamples);
			foreach (var end in es.end)
			{
				SampleGroundSegment(heightFunc, end, ngsamples);
			}
		}

		public abstract void Sample(JumpLinkBuilderConfig acfg, RcBuilderResult result, EdgeSampler es);

		protected void SampleGroundSegment(ComputeNavMeshHeight heightFunc, GroundSegment seg, int nsamples)
		{
			seg.gsamples = new GroundSample[nsamples];

			for (var i = 0; i < nsamples; ++i)
			{
				var u = i / (float)(nsamples - 1);

				var s = new GroundSample();
				seg.gsamples[i] = s;
				var pt = RcVec3f.Lerp(seg.p, seg.q, u);
				var success = heightFunc.Invoke(pt, seg.height, out var height);
				s.p.X = pt.X;
				s.p.Y = height;
				s.p.Z = pt.Z;

				if (!success)
				{
					continue;
				}

				s.validHeight = true;
			}
		}
	}
}