#nullable disable
namespace DotRecast.Recast
{
	public readonly struct RcPotentialDiagonal(int vert, int dist)
	{
		public readonly int vert = vert;
		public readonly int dist = dist;
	}
}