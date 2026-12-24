#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DotRecast.Recast
{
	internal readonly struct RcRawSpan
	{
		private const int HeightBits = RcConstants.RC_SPAN_HEIGHT_BITS;
		private const int HeightMask = RcConstants.RC_SPAN_MAX_HEIGHT;
		private const int AreaMask = 0x3f;
		private const int XBits = 16;

		private readonly ulong _bits;

		public RcRawSpan(int x, int smin, int smax, int area, bool mergeBelow = true)
		{
			_bits = (ulong)(uint)x
				| (ulong)(uint)smin << XBits
				| (ulong)(uint)smax << (XBits + HeightBits)
				| (ulong)(uint)area << (XBits + 2 * HeightBits)
				| (mergeBelow ? 1ul << 63 : 0);
		}

		public int X => (ushort)_bits;
		public int SMin => (int)(_bits >> XBits) & HeightMask;
		public int SMax => (int)(_bits >> (XBits + HeightBits)) & HeightMask;
		public int Area => (int)(_bits >> (XBits + 2 * HeightBits)) & AreaMask;
		public bool MergeBelow => (long)_bits < 0;
	}

	internal sealed class RcRawSpans
	{
		private const int MinChunkSize = 1024;
		private const int ChunksPerSlab = 64;

		private readonly int _chunkSize;
		private readonly int[] _firstChunks;
		private readonly int[] _lastChunks;
		private readonly List<RcRawSpan[]> _slabs = [];
		private readonly List<(int Count, int Next)> _chunks = [];

		public RcRawSpans(int width, int height)
		{
			_chunkSize = Math.Max(MinChunkSize, width);
			_firstChunks = new int[height];
			_lastChunks = new int[height];
			Clear();
		}

		public int FirstChunk(int z) => _firstChunks[z];
		public int NextChunk(int chunk) => _chunks[chunk].Next;
		public ReadOnlySpan<RcRawSpan> Chunk(int chunk) => Storage(chunk)[.._chunks[chunk].Count];

		public Span<RcRawSpan> Reserve(int z, int count)
		{
			var chunk = _lastChunks[z];
			if (chunk < 0 || _chunks[chunk].Count + count > _chunkSize)
			{
				chunk = _chunks.Count;
				_chunks.Add((0, -1));
				if (chunk == _slabs.Count * ChunksPerSlab)
				{
					_slabs.Add(GC.AllocateUninitializedArray<RcRawSpan>(_chunkSize * ChunksPerSlab));
				}

				if (_firstChunks[z] < 0)
				{
					_firstChunks[z] = chunk;
				}
				else
				{
					CollectionsMarshal.AsSpan(_chunks)[_lastChunks[z]].Next = chunk;
				}
				_lastChunks[z] = chunk;
			}
			return Storage(chunk)[_chunks[chunk].Count..];
		}

		public void Commit(int z, int count)
		{
			CollectionsMarshal.AsSpan(_chunks)[_lastChunks[z]].Count += count;
		}

		public void Add(int z, RcRawSpan span)
		{
			Reserve(z, 1)[0] = span;
			Commit(z, 1);
		}

		public void Clear()
		{
			_chunks.Clear();
			Array.Fill(_firstChunks, -1);
			Array.Fill(_lastChunks, -1);
		}

		private Span<RcRawSpan> Storage(int chunk)
		{
			return _slabs[chunk / ChunksPerSlab].AsSpan(chunk % ChunksPerSlab * _chunkSize, _chunkSize);
		}
	}

	internal sealed class RcSpanRow
	{
		public int[] starts = [];
		public RcSpan[] spans = [];
		private RcRawSpan[] _sorted = [];
		private int[] _ends = [];

		public unsafe void Load(RcHeightfield heightfield, int z, int walkableHeight, int walkableClimb, bool keepLowObstacles)
		{
			var xSize = heightfield.width;
			RcBuildScratch.Rent(ref starts, xSize + 1);
			var rawCount = SortByColumn(heightfield.raw, z, xSize);
			RcBuildScratch.Grow(ref spans, 0, Math.Max(1, rawCount));

			fixed (RcSpan* columns = spans)
			{
				var count = 0;
				var next = 0;
				for (var x = 0; x < xSize; ++x)
				{
					starts[x] = count;
					var column = columns + count;
					var size = 0;
					for (var end = _ends[x]; next < end; ++next)
					{
						size = Merge(column, size, _sorted[next], walkableHeight, walkableClimb);
					}

					if (keepLowObstacles)
					{
						KeepLowObstacles(column, size, walkableClimb);
					}
					count += size;
				}
				starts[xSize] = count;
			}
		}

		private int SortByColumn(RcRawSpans raw, int z, int xSize)
		{
			var ends = RcBuildScratch.Rent(ref _ends, xSize + 1).AsSpan(0, xSize + 1);
			ends.Clear();
			for (var chunk = raw.FirstChunk(z); chunk >= 0; chunk = raw.NextChunk(chunk))
			{
				foreach (var span in raw.Chunk(chunk))
				{
					++ends[span.X + 1];
				}
			}
			for (var x = 1; x < ends.Length; ++x)
			{
				ends[x] += ends[x - 1];
			}

			var count = ends[xSize];
			var sorted = RcBuildScratch.Grow(ref _sorted, 0, count);
			for (var chunk = raw.FirstChunk(z); chunk >= 0; chunk = raw.NextChunk(chunk))
			{
				foreach (var span in raw.Chunk(chunk))
				{
					sorted[ends[span.X]++] = span;
				}
			}
			return count;
		}

		private static unsafe int Merge(RcSpan* column, int size, RcRawSpan raw, int walkableHeight, int walkableClimb)
		{
			var smin = raw.SMin;
			var smax = raw.SMax;
			var area = raw.Area;
			var mergeBelow = raw.MergeBelow;
			var lowestMax = mergeBelow ? smin - walkableHeight + 1 : smax;
			var highestMin = smax + walkableHeight - 1;

			var index = 0;
			while (index < size && column[index].smin <= highestMin && column[index].smax < lowestMax)
			{
				++index;
			}

			var end = index;
			for (; end < size && column[end].smin <= highestMin; ++end)
			{
				var span = column + end;
				var heightDiff = span->smax - smax;
				if (heightDiff > walkableClimb || heightDiff >= -walkableClimb && span->area > area)
				{
					area = span->area;
				}

				smin = mergeBelow ? Math.Min(smin, span->smin) : Math.Max(smin, span->smax);
				smax = Math.Max(smax, span->smax);
			}

			if (end == index)
			{
				for (var i = size; i > index; --i)
				{
					column[i] = column[i - 1];
				}
				++size;
			}
			else if (end > index + 1)
			{
				for (var i = end; i < size; ++i)
				{
					column[index + 1 + i - end] = column[i];
				}
				size -= end - index - 1;
			}

			column[index].smin = smin;
			column[index].smax = smax;
			column[index].area = area;
			return size;
		}

		private static unsafe void KeepLowObstacles(RcSpan* column, int size, int walkableClimb)
		{
			var previousWalkable = false;
			for (var i = 0; i < size; ++i)
			{
				var walkable = column[i].area != RcConstants.RC_NULL_AREA;
				if (!walkable && previousWalkable && column[i].smax - column[i - 1].smax <= walkableClimb)
				{
					column[i].area = column[i - 1].area;
				}
				previousWalkable = walkable;
			}
		}
	}
}
