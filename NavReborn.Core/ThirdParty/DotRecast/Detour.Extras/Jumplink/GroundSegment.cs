#nullable disable
using DotRecast.Core.Numerics;

namespace DotRecast.Detour.Extras.Jumplink
{
	public class GroundSegment
	{
		public RcVec3f p = new();
		public RcVec3f q = new();
		public GroundSample[] gsamples;
		public float height;
	}
}