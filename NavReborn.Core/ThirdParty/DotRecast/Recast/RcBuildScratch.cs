#nullable disable
using System;

namespace DotRecast.Recast
{
	public sealed class RcBuildScratch
	{
		internal readonly RcSpanRow[] rows = [new(), new(), new()];
		internal RcCompactCell[] cells = [];
		internal RcCompactSpan[] spans = [];
		internal int[] areas = [];
		internal int[] links = [];
		internal int[] regions = [];
		internal int[] regionDistances = [];
		internal int[] order = [];
		internal int[] pending = [];
		internal int[] stack = [];
		internal int[] frontier = [];
		internal ushort[] distances = [];
		internal ushort[] blurredDistances = [];
		internal byte[] flags = [];
		internal int[] heights = [];

		internal static T[] Rent<T>(ref T[] buffer, int count)
		{
			if (buffer.Length < count)
			{
				var grown = buffer.Length == 0 ? count : Math.Max(count, buffer.Length + buffer.Length / 4);
				buffer = [];
				buffer = GC.AllocateUninitializedArray<T>(grown);
			}
			return buffer;
		}

		internal static T[] Grow<T>(ref T[] buffer, int used, int count)
		{
			if (buffer.Length < count)
			{
				var grown = GC.AllocateUninitializedArray<T>(Math.Max(count, buffer.Length + buffer.Length / 2));
				Array.Copy(buffer, grown, used);
				buffer = grown;
			}
			return buffer;
		}
	}
}
