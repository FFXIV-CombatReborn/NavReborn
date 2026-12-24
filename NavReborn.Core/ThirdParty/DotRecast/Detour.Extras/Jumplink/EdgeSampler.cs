#nullable disable
using DotRecast.Core.Numerics;
using System.Collections.Generic;

namespace DotRecast.Detour.Extras.Jumplink
{
	public class EdgeSampler
	{
		public readonly GroundSegment start = new();
		public readonly List<GroundSegment> end = [];
		public readonly Trajectory trajectory;

		public readonly RcVec3f ax = new();
		public readonly RcVec3f ay = new();
		public readonly RcVec3f az = new();

		public EdgeSampler(JumpEdge edge, Trajectory trajectory)
		{
			this.trajectory = trajectory;
			ax = RcVec3f.Subtract(edge.sq, edge.sp);
			ax = RcVec3f.Normalize(ax);

			az = new RcVec3f(ax.Z, 0, -ax.X);
			az = RcVec3f.Normalize(az);

			ay = new RcVec3f(0, 1, 0);
		}
	}
}