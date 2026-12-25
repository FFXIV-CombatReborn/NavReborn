using DotRecast.Recast;
using NavReborn.Core.Volume;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace NavReborn.Core.Build;

public sealed class CoreNavmeshRasterizer
{
	[Flags]
	private enum OutFlags : byte
	{
		None = 0,
		NegX = 1 << 0,
		PosX = 1 << 1,
		NegY = 1 << 2,
		PosY = 1 << 3,
		NegZ = 1 << 4,
		PosZ = 1 << 5,
	}

	internal sealed class IntersectionSet
	{
		public const int PageShift = 12;
		public const int PageSize = 1 << PageShift;
		public const int ValueScale = 1 << 20;

		public struct Entry(int next, int voxelY, float preciseY, bool normalUp)
		{
			public int Next = next;
			public uint SortKey = ((uint)((preciseY + 1024) * ValueScale) << 1) | (normalUp ? 1u : 0);
			public int VoxelY = normalUp ? voxelY : -voxelY;
		}

		private readonly int _numCellsX;
		public readonly List<int> TouchedCells = [];
		private readonly int[] _firstIndices;
		private readonly List<Entry[]> _pages = [];
		private int _firstFree = 1;
		private uint[] _sortKeys = new uint[256];
		private int[] _voxelYs = new int[256];

		public IntersectionSet(int numCellsX, int numCellsZ)
		{
			_numCellsX = numCellsX;
			_firstIndices = new int[numCellsX * numCellsZ];
		}

		public void Add(int x, int y, int z, float value, bool normalUp)
		{
			if (value <= -1024 || value >= 1024)
			{
				return;
			}

			var pageIndex = _firstFree >> PageShift;
			if (pageIndex == _pages.Count)
			{
				_pages.Add(new Entry[PageSize]);
			}

			var indexInPage = _firstFree & (PageSize - 1);
			var cell = z * _numCellsX + x;
			ref var first = ref _firstIndices[cell];
			if (first == 0)
			{
				TouchedCells.Add(cell);
			}

			_pages[pageIndex][indexInPage] = new(first, y, value, normalUp);
			first = _firstFree++;
		}

		public ReadOnlySpan<int> FetchSorted(int cell)
		{
			var idx = _firstIndices[cell];

			var cnt = 0;
			do
			{
				var entry = _pages[idx >> PageShift][idx & (PageSize - 1)];
				if (cnt == _sortKeys.Length)
				{
					Array.Resize(ref _sortKeys, cnt * 2);
					Array.Resize(ref _voxelYs, cnt * 2);
				}
				_sortKeys[cnt] = entry.SortKey;
				_voxelYs[cnt] = entry.VoxelY;
				idx = entry.Next;
				++cnt;
			}
			while (idx != 0);
			var voxels = _voxelYs.AsSpan(0, cnt);
			_sortKeys.AsSpan(0, cnt).Sort(voxels);
			return voxels;
		}

		public void Clear()
		{
			foreach (var cell in TouchedCells)
			{
				_firstIndices[cell] = 0;
			}

			TouchedCells.Clear();
			_firstFree = 1;
		}
	}

	private const int MaxClippedVertices = 12;

	private readonly RcHeightfield _heightfield;
	private readonly Voxelizer? _voxelizer;
	private readonly IntersectionSet? _iset;
	private readonly float _invCellXZ;
	private readonly float _invCellY;
	private readonly int _maxY;
	private readonly int _minSpanGap;
	private readonly float _walkableNormalThreshold;
	private readonly float _walkableNormalThresholdSq;
	private readonly int _voxShiftX;
	private readonly int _voxShiftY;
	private readonly int _voxShiftZ;

	internal CoreNavmeshRasterizer(RcHeightfield heightfield, float walkableNormalThreshold, int minGap, bool fillInteriors, Voxelizer? voxelizer, IntersectionSet? reusableIset = null)
	{
		_heightfield = heightfield;
		_voxelizer = voxelizer;
		_iset = fillInteriors ? (reusableIset ?? new IntersectionSet(heightfield.width, heightfield.height)) : null;
		_invCellXZ = 1.0f / _heightfield.cs;
		_invCellY = 1.0f / _heightfield.ch;
		_maxY = (int)((_heightfield.bmax.Y - _heightfield.bmin.Y) * _invCellY);
		_minSpanGap = minGap;
		_walkableNormalThreshold = walkableNormalThreshold;
		_walkableNormalThresholdSq = walkableNormalThreshold * walkableNormalThreshold;
		if (_maxY > RcConstants.RC_SPAN_MAX_HEIGHT || heightfield.width > ushort.MaxValue)
		{
			throw new ArgumentOutOfRangeException(nameof(heightfield), $"Heightfield of {heightfield.width}x{_maxY}x{heightfield.height} cells is too large.");
		}
		if (voxelizer != null)
		{
			var dx = (heightfield.width - 2 * heightfield.borderSize) / voxelizer.NumX;
			var dy = _maxY / voxelizer.NumY;
			var dz = (heightfield.height - 2 * heightfield.borderSize) / voxelizer.NumZ;
			if (!BitOperations.IsPow2(dx) || !BitOperations.IsPow2(dy) || !BitOperations.IsPow2(dz))
			{
				throw new Exception($"Cell size mismatch: {dx}x{dy}x{dz}");
			}

			_voxShiftX = BitOperations.Log2((uint)dx);
			_voxShiftY = BitOperations.Log2((uint)dy);
			_voxShiftZ = BitOperations.Log2((uint)dz);
		}
	}

	public void RasterizeList(List<(BuildMesh Mesh, BuildMeshInstance Instance)>? items, BuildMeshType types, bool perMeshInteriors, bool solidBelowNonManifold)
	{
		if (items != null)
		{
			for (var i = 0; i < items.Count; ++i)
			{
				var (mesh, instance) = items[i];
				if ((mesh.MeshType & types) == BuildMeshType.None)
				{
					continue;
				}

				if (RasterizeMesh(mesh, instance, out var minY) && perMeshInteriors)
				{
					var z0 = Math.Clamp((int)((instance.WorldBounds.Min.Z - _heightfield.bmin.Z) * _invCellXZ), 0, _heightfield.height - 1);
					var z1 = Math.Clamp((int)((instance.WorldBounds.Max.Z - _heightfield.bmin.Z) * _invCellXZ), 0, _heightfield.height - 1);
					var x0 = Math.Clamp((int)((instance.WorldBounds.Min.X - _heightfield.bmin.X) * _invCellXZ), 0, _heightfield.width - 1);
					var x1 = Math.Clamp((int)((instance.WorldBounds.Max.X - _heightfield.bmin.X) * _invCellXZ), 0, _heightfield.width - 1);
					FillInterior(z0, z1, x0, x1, solidBelowNonManifold ? minY : _maxY);
				}
			}
		}

		if (!perMeshInteriors)
		{
			FillInterior(0, _heightfield.height - 1, 0, _heightfield.width - 1, solidBelowNonManifold ? 0 : _maxY);
		}
	}

	public bool RasterizeMesh(BuildMesh mesh, BuildMeshInstance instance, out int minimalY)
	{
		minimalY = _maxY;
		if (instance.WorldBounds.Max.X <= _heightfield.bmin.X || instance.WorldBounds.Max.Z <= _heightfield.bmin.Z || instance.WorldBounds.Min.X >= _heightfield.bmax.X || instance.WorldBounds.Min.Z >= _heightfield.bmax.Z)
		{
			return false;
		}

		Span<Vector3> worldVertices = stackalloc Vector3[256];
		Span<OutFlags> outFlags = stackalloc OutFlags[256];
		for (var pi = 0; pi < mesh.Parts.Count; ++pi)
		{
			var part = mesh.Parts[pi];
			var vtxSpan = part.Vertices.Length <= worldVertices.Length ? worldVertices : new Vector3[part.Vertices.Length];
			var flagSpan = part.Vertices.Length <= outFlags.Length ? outFlags : new OutFlags[part.Vertices.Length];
			TransformVertices(instance, part, vtxSpan, flagSpan);

			var prims = part.Primitives;
			for (var pri = 0; pri < prims.Length; ++pri)
			{
				var p = prims[pri];
				if ((flagSpan[p.V1] & flagSpan[p.V2] & flagSpan[p.V3]) != OutFlags.None)
				{
					continue;
				}

				var v1 = vtxSpan[p.V1];
				var v2 = vtxSpan[p.V2];
				var v3 = vtxSpan[p.V3];
				var v12 = v2 - v1;
				var v13 = v3 - v1;
				var v12cross13 = Vector3.Cross(v12, v13);
				var crossLenSq = v12cross13.LengthSquared();
				if (crossLenSq < 1e-12f)
				{
					continue;
				}
				var flags = (p.Flags & ~instance.ForceClearPrimFlags) | instance.ForceSetPrimFlags;
				var realSolid = !flags.HasFlag(BuildPrimitiveFlags.FlyThrough);
				var slopeUnwalkable = _walkableNormalThreshold >= 0
					? v12cross13.Y < 0 || v12cross13.Y * v12cross13.Y < _walkableNormalThresholdSq * crossLenSq
					: v12cross13.Y < 0 && v12cross13.Y * v12cross13.Y > _walkableNormalThresholdSq * crossLenSq;
				var unwalkable = flags.HasFlag(BuildPrimitiveFlags.ForceUnwalkable)
					|| slopeUnwalkable
					|| _voxelizer != null && flags.HasFlag(BuildPrimitiveFlags.Unlandable) && !flags.HasFlag(BuildPrimitiveFlags.ForceWalkable);
				var areaId = unwalkable ? 0 : RcConstants.RC_WALKABLE_AREA;

				var minZ = MathF.Min(v1.Z, MathF.Min(v2.Z, v3.Z));
				var maxZ = MathF.Max(v1.Z, MathF.Max(v2.Z, v3.Z));
				var z0 = (int)MathF.Floor((minZ - _heightfield.bmin.Z) * _invCellXZ);
				var z1 = (int)MathF.Floor((maxZ - _heightfield.bmin.Z) * _invCellXZ);

				z0 = Math.Clamp(z0, -1, _heightfield.height - 1);
				z1 = Math.Clamp(z1, 0, _heightfield.height - 1);

				RasterizeTriangle(v1, v2, v3, z0, z1, new(v1, v12, v13, v12cross13.Y, areaId, realSolid), ref minimalY);
			}
		}
		return true;
	}

	private readonly struct Surface(Vector3 origin, Vector3 edge1, Vector3 edge2, float normalY, int area, bool solid)
	{
		private readonly Vector3 _origin = origin;
		private readonly Vector3 _edge1 = edge1;
		private readonly Vector3 _edge2 = edge2;
		public readonly float NormalY = normalY;
		public readonly int Area = area;
		public readonly bool Solid = solid;

		public bool TryIntersect(float x, float z, out float y)
		{
			var invDiv = -1.0f / NormalY;
			var apx = x - _origin.X;
			var apz = z - _origin.Z;
			var c = (apz * _edge1.X - apx * _edge1.Z) * invDiv;
			var b = (apx * _edge2.Z - apz * _edge2.X) * invDiv;
			y = _origin.Y + b * _edge1.Y + c * _edge2.Y;
			return c >= 0 && b >= 0 && c + b <= 1;
		}
	}

	private unsafe struct RowPolygon
	{
		private const int Capacity = 12;
		private fixed float _xs[Capacity];
		private fixed float _ys[Capacity];
		public int Count;

		public readonly float X(int i) => _xs[i];
		public readonly float Y(int i) => _ys[i];

		public void Add(Vector3 vertex)
		{
			_xs[Count] = vertex.X;
			_ys[Count++] = vertex.Y;
		}

		public bool FindCells(float origin, float cellSize, float invCellSize, out int x0, out int x1, out int first)
		{
			_xs[Count] = _xs[0];
			var all = (1u << Count) - 1;
			var used = Vector256.LessThan(Vector256<int>.Indices, Vector256.Create(Count)).AsSingle();
			fixed (float* xs = _xs)
			{
				var x = Vector256.ConditionalSelect(used, Vector256.Load(xs), Vector256.Create(xs[0]));
				var cells = Vector256.Floor((x - Vector256.Create(origin)) * Vector256.Create(invCellSize));
				x0 = (int)HorizontalMin(cells);
				x1 = -(int)HorizontalMin(-cells);

				var low = Vector256.Create(origin) + cells * Vector256.Create(cellSize);
				var high = Vector256.Create(origin) + (cells + Vector256<float>.One) * Vector256.Create(cellSize);
				var inside = Vector256.GreaterThan(x, low) & Vector256.LessThan(x, high);
				var rising = Vector256.GreaterThanOrEqual(Vector256.Load(xs + 1), x).ExtractMostSignificantBits() & all;
				var fallingBefore = ~((rising << 1) | (rising >> (Count - 1))) & all;
				var valleys = rising & fallingBefore;
				first = BitOperations.IsPow2(valleys) ? BitOperations.TrailingZeroCount(valleys) : -1;
				return inside.ExtractMostSignificantBits() == byte.MaxValue;
			}
		}

		public readonly (float Min, float Max) Heights()
		{
			var min = _ys[0];
			var max = min;
			for (var i = 1; i < Count; ++i)
			{
				min = float.MinNative(min, _ys[i]);
				max = float.MaxNative(max, _ys[i]);
			}
			return (min, max);
		}

		private static float HorizontalMin(Vector256<float> v)
		{
			var half = Vector128.MinNative(v.GetLower(), v.GetUpper());
			half = Vector128.MinNative(half, Vector128.Shuffle(half, Vector128.Create(2, 3, 0, 1)));
			return float.MinNative(half.ToScalar(), half.GetElement(1));
		}
	}

	private ref struct RowSpans(Span<RcRawSpan> spans, int z)
	{
		public readonly Span<RcRawSpan> Spans = spans;
		public readonly int Z = z;
		public int Count;
		public int LowestY = int.MaxValue;
		public (int X, int Y0, int Y1) LastVoxels = (-1, 0, 0);
	}

	private void RasterizeTriangle(Vector3 v1, Vector3 v2, Vector3 v3, int z0, int z1, in Surface surface, ref int minimalY)
	{
		var (low, ahead, behind) = v1.Z <= v2.Z && v1.Z <= v3.Z ? (v1, v2, v3) : v2.Z <= v3.Z ? (v2, v3, v1) : (v3, v1, v2);
		if (!IsInsideRow(low.Z) || !IsInsideRow(ahead.Z) || !IsInsideRow(behind.Z))
		{
			RasterizeSplitTriangle(v1, v2, v3, z0, z1, surface, ref minimalY);
			return;
		}

		var turnsAhead = ahead.Z <= behind.Z;
		var middle = turnsAhead ? ahead : behind;
		var top = turnsAhead ? behind : ahead;
		var turned = false;
		ahead = behind = low;
		for (var z = z0; z <= z1; ++z)
		{
			var cut = _heightfield.bmin.Z + (z + 1) * _heightfield.cs;
			var isStart = z == z0;
			var isEnd = top.Z < cut;
			var turnsHere = !turned && middle.Z < cut;
			var (previousAhead, previousBehind) = (ahead, behind);
			if (turnsHere)
			{
				turned = true;
				(ahead, behind) = turnsAhead ? (middle, behind) : (ahead, middle);
			}

			ahead = isEnd ? top : Cross(ahead, turned || !turnsAhead ? top : middle, cut);
			behind = isEnd ? top : Cross(turned || turnsAhead ? top : middle, behind, cut);
			if (z < 0)
			{
				continue;
			}

			var row = new RowPolygon();
			row.Add(behind);
			if (turnsHere && !turnsAhead)
			{
				row.Add(middle);
			}
			row.Add(previousBehind);
			if (!isStart)
			{
				row.Add(previousAhead);
			}
			if (turnsHere && turnsAhead)
			{
				row.Add(middle);
			}
			if (!isEnd)
			{
				row.Add(ahead);
			}
			RasterizeRow(ref row, z, surface, ref minimalY);
			if (isEnd)
			{
				return;
			}
		}
	}

	private bool IsInsideRow(float z)
	{
		var row = MathF.Floor((z - _heightfield.bmin.Z) * _invCellXZ);
		return z > _heightfield.bmin.Z + row * _heightfield.cs && z < _heightfield.bmin.Z + (row + 1) * _heightfield.cs;
	}

	private static Vector3 Cross(Vector3 from, Vector3 to, float cut)
	{
		var fromDelta = cut - from.Z;
		return from + (to - from) * (fromDelta / (fromDelta - (cut - to.Z)));
	}

	private void RasterizeRow(ref RowPolygon row, int z, in Surface surface, ref int minimalY)
	{
		var originX = _heightfield.bmin.X;
		var cellSize = _heightfield.cs;
		var isInside = row.FindCells(originX, cellSize, _invCellXZ, out var x0, out var x1, out var first);
		if (x1 < 0 || x0 >= _heightfield.width)
		{
			return;
		}

		var isSingleCell = x0 == x1;
		x0 = Math.Clamp(x0, -1, _heightfield.width - 1);
		x1 = Math.Clamp(x1, 0, _heightfield.width - 1);
		var output = new RowSpans(_heightfield.raw.Reserve(z, x1 - x0 + 1), z);
		if (isInside && isSingleCell)
		{
			var (min, max) = row.Heights();
			AddCell(ref output, x0, min, max, surface);
		}
		else if (isInside && first >= 0)
		{
			WalkChains(row, first, x0, x1, ref output, surface);
		}
		else
		{
			RasterizeSplitRow(row, x0, x1, ref output, surface);
		}
		_heightfield.raw.Commit(z, output.Count);
		minimalY = Math.Min(minimalY, output.LowestY);
	}

	private void WalkChains(in RowPolygon row, int first, int x0, int x1, ref RowSpans output, in Surface surface)
	{
		var originX = _heightfield.bmin.X;
		var cellSize = _heightfield.cs;
		var count = row.Count;
		var ahead = first;
		var behind = first;
		var remaining = count;
		var (aheadX, aheadY, aheadEndX, aheadEndY) = (0f, 0f, row.X(first), row.Y(first));
		var (behindX, behindY, behindEndX, behindEndY) = (0f, 0f, aheadEndX, aheadEndY);
		var nearest = aheadEndX;
		var minY = aheadEndY;
		var maxY = aheadEndY;
		for (var x = x0; x <= x1; ++x)
		{
			var cut = originX + (x + 1) * cellSize;
			if (cut > nearest)
			{
				while (remaining > 0 && row.X(ahead) < cut)
				{
					aheadX = row.X(ahead);
					aheadY = row.Y(ahead);
					if (remaining == count)
					{
						behindX = aheadX;
						behindY = aheadY;
						behind = behind > 0 ? behind - 1 : count - 1;
					}
					minY = float.MinNative(minY, aheadY);
					maxY = float.MaxNative(maxY, aheadY);
					ahead = ahead + 1 < count ? ahead + 1 : 0;
					--remaining;
				}
				while (remaining > 0 && row.X(behind) < cut)
				{
					behindX = row.X(behind);
					behindY = row.Y(behind);
					minY = float.MinNative(minY, behindY);
					maxY = float.MaxNative(maxY, behindY);
					behind = behind > 0 ? behind - 1 : count - 1;
					--remaining;
				}
				if (remaining == 0)
				{
					if (x >= 0)
					{
						AddCell(ref output, x, minY, maxY, surface);
					}
					return;
				}
				(aheadEndX, aheadEndY) = (row.X(ahead), row.Y(ahead));
				(behindEndX, behindEndY) = (row.X(behind), row.Y(behind));
				nearest = float.MinNative(aheadEndX, behindEndX);
			}

			var aheadDelta = cut - aheadX;
			var behindDelta = cut - behindEndX;
			var aheadScale = aheadDelta / (aheadDelta - (cut - aheadEndX));
			var behindScale = behindDelta / (behindDelta - (cut - behindX));
			aheadX += (aheadEndX - aheadX) * aheadScale;
			aheadY += (aheadEndY - aheadY) * aheadScale;
			behindX = behindEndX + (behindX - behindEndX) * behindScale;
			behindY = behindEndY + (behindY - behindEndY) * behindScale;
			var crossMinY = float.MinNative(aheadY, behindY);
			var crossMaxY = float.MaxNative(aheadY, behindY);
			if (x >= 0)
			{
				AddCell(ref output, x, float.MinNative(minY, crossMinY), float.MaxNative(maxY, crossMaxY), surface);
			}
			minY = crossMinY;
			maxY = crossMaxY;
		}
	}

	private void RasterizeSplitTriangle(Vector3 v1, Vector3 v2, Vector3 v3, int z0, int z1, in Surface surface, ref int minimalY)
	{
		Span<Vector3> remaining = stackalloc Vector3[MaxClippedVertices];
		Span<Vector3> clipped = stackalloc Vector3[MaxClippedVertices];
		Span<Vector3> scratch = stackalloc Vector3[MaxClippedVertices];
		var count = 3;
		remaining[0] = v1;
		remaining[1] = v2;
		remaining[2] = v3;
		for (var z = z0; z <= z1 && count >= 3; ++z)
		{
			var clippedCount = SplitConvexPolyZ(remaining, clipped, scratch, ref count, _heightfield.bmin.Z + (z + 1) * _heightfield.cs);
			var swap = remaining;
			remaining = scratch;
			scratch = swap;
			if (clippedCount < 3 || z < 0)
			{
				continue;
			}

			var row = new RowPolygon();
			foreach (var vertex in clipped[..clippedCount])
			{
				row.Add(vertex);
			}
			RasterizeRow(ref row, z, surface, ref minimalY);
		}
	}

	private void RasterizeSplitRow(in RowPolygon row, int x0, int x1, ref RowSpans output, in Surface surface)
	{
		Span<Vector3> remaining = stackalloc Vector3[MaxClippedVertices];
		Span<Vector3> clipped = stackalloc Vector3[MaxClippedVertices];
		Span<Vector3> scratch = stackalloc Vector3[MaxClippedVertices];
		var count = row.Count;
		for (var i = 0; i < count; ++i)
		{
			remaining[i] = new(row.X(i), row.Y(i), 0);
		}
		for (var x = x0; x <= x1 && count >= 3; ++x)
		{
			var clippedCount = SplitConvexPolyX(remaining, clipped, scratch, ref count, _heightfield.bmin.X + (x + 1) * _heightfield.cs);
			var swap = remaining;
			remaining = scratch;
			scratch = swap;
			if (clippedCount >= 3 && x >= 0)
			{
				var (min, max) = AxisMinMaxY(clipped, clippedCount);
				AddCell(ref output, x, min, max, surface);
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void AddCell(ref RowSpans row, int x, float minY, float maxY, in Surface surface)
	{
		var y0 = (int)MathF.Floor((minY - _heightfield.bmin.Y) * _invCellY);
		var y1 = (int)MathF.Ceiling((maxY - _heightfield.bmin.Y) * _invCellY);
		if (y1 < 0 || y0 >= _maxY)
		{
			return;
		}

		y0 = Math.Clamp(y0, 0, _maxY - 1);
		y1 = Math.Clamp(y1, y0, _maxY - 1);
		row.Spans[row.Count++] = new(x, y0, y1, surface.Area);
		if (!surface.Solid)
		{
			return;
		}

		FillVoxels(x, row.Z, y0, y1, ref row.LastVoxels);
		if (_iset != null && surface.NormalY != 0)
		{
			row.LowestY = Math.Min(row.LowestY, y0);
			AddIntersection(x, row.Z, y0, y1, surface);
		}
	}

	private void AddIntersection(int x, int z, int y0, int y1, in Surface surface)
	{
		var cellXMid = _heightfield.bmin.X + (x + 0.5f) * _heightfield.cs;
		var cellZMid = _heightfield.bmin.Z + (z + 0.5f) * _heightfield.cs;
		if (!surface.TryIntersect(cellXMid, cellZMid, out var intersectY))
		{
			return;
		}

		if (surface.NormalY > 0 && y0 > 0)
		{
			_iset!.Add(x, y0 - 1, z, intersectY, true);
		}
		else if (surface.NormalY < 0 && y1 < _maxY - 1)
		{
			_iset!.Add(x, y1 + 1, z, intersectY, false);
		}
	}

	private void FillVoxels(int x, int z, int y0, int y1, ref (int X, int Y0, int Y1) last)
	{
		if (_voxelizer == null)
		{
			return;
		}

		x -= _heightfield.borderSize;
		z -= _heightfield.borderSize;
		if (x < 0 || z < 0)
		{
			return;
		}

		var voxels = (X: x >> _voxShiftX, Y0: (y0 - _minSpanGap) >> _voxShiftY, Y1: y1 >> _voxShiftY);
		z >>= _voxShiftZ;
		if (voxels != last && voxels.X < _voxelizer.NumX && z < _voxelizer.NumZ)
		{
			_voxelizer.AddSpan(voxels.X, z, voxels.Y0, voxels.Y1);
			last = voxels;
		}
	}

	private void AddInteriorSpan(int x, int z, int y0, int y1, bool mergeBelow)
	{
		var voxels = (-1, 0, 0);
		_heightfield.raw.Add(z, new(x, y0, y1, RcConstants.RC_NULL_AREA, mergeBelow));
		FillVoxels(x, z, y0, y1, ref voxels);
	}

	private void FillInterior(int z0, int z1, int x0, int x1, int yBelowNonManifold)
	{
		if (_iset == null)
		{
			return;
		}

		foreach (var cell in _iset.TouchedCells)
		{
			var z = Math.DivRem(cell, _heightfield.width, out var x);
			if (x < x0 || x > x1 || z < z0 || z > z1)
			{
				continue;
			}

			var solidVoxel = _iset.FetchSorted(cell);
			var cnt = solidVoxel.Length;

			var idx = 0;
			if (solidVoxel[idx] > yBelowNonManifold)
			{
				while (idx + 1 < cnt && solidVoxel[idx + 1] > yBelowNonManifold)
				{
					++idx;
				}

				AddInteriorSpan(x, z, yBelowNonManifold, solidVoxel[idx], false);
				++idx;
			}

			while (true)
			{
				while (idx < cnt && solidVoxel[idx] > 0)
				{
					++idx;
				}

				if (idx == cnt)
				{
					break;
				}

				var minY = -solidVoxel[idx];
				while (idx < cnt && solidVoxel[idx] <= 0)
				{
					++idx;
				}

				if (idx == cnt)
				{
					break;
				}

				var maxY = solidVoxel[idx];
				if (maxY >= minY)
				{
					AddInteriorSpan(x, z, minY, maxY, true);
				}
			}
		}
		_iset.Clear();
	}

	private void TransformVertices(BuildMeshInstance instance, BuildMeshPart part, Span<Vector3> outWorld, Span<OutFlags> outFlags)
	{
		var localVertices = part.Vertices;
		var count = localVertices.Length;
		var i = 0;

		var r0 = instance.WorldTransform.Row0;
		var r1 = instance.WorldTransform.Row1;
		var r2 = instance.WorldTransform.Row2;
		var r3 = instance.WorldTransform.Row3;
		var bmin = _heightfield.bmin;
		var bmax = _heightfield.bmax;

		if (part.VertsX is { } xs && part.VertsY is { } ys && part.VertsZ is { } zs && xs.Length == count)
		{
			ref var xRef = ref MemoryMarshal.GetArrayDataReference(xs);
			ref var yRef = ref MemoryMarshal.GetArrayDataReference(ys);
			ref var zRef = ref MemoryMarshal.GetArrayDataReference(zs);

			if (Vector512.IsHardwareAccelerated && count >= 16)
			{
				var m00 = Vector512.Create(r0.X);
				var m01 = Vector512.Create(r0.Y);
				var m02 = Vector512.Create(r0.Z);
				var m10 = Vector512.Create(r1.X);
				var m11 = Vector512.Create(r1.Y);
				var m12 = Vector512.Create(r1.Z);
				var m20 = Vector512.Create(r2.X);
				var m21 = Vector512.Create(r2.Y);
				var m22 = Vector512.Create(r2.Z);
				var m30 = Vector512.Create(r3.X);
				var m31 = Vector512.Create(r3.Y);
				var m32 = Vector512.Create(r3.Z);
				var minX = Vector512.Create(bmin.X);
				var minY = Vector512.Create(bmin.Y);
				var minZ = Vector512.Create(bmin.Z);
				var maxX = Vector512.Create(bmax.X);
				var maxY = Vector512.Create(bmax.Y);
				var maxZ = Vector512.Create(bmax.Z);
				var cNegX = Vector512.Create((int)OutFlags.NegX);
				var cPosX = Vector512.Create((int)OutFlags.PosX);
				var cNegY = Vector512.Create((int)OutFlags.NegY);
				var cPosY = Vector512.Create((int)OutFlags.PosY);
				var cNegZ = Vector512.Create((int)OutFlags.NegZ);
				var cPosZ = Vector512.Create((int)OutFlags.PosZ);

				Span<float> tmpX = stackalloc float[16];
				Span<float> tmpY = stackalloc float[16];
				Span<float> tmpZ = stackalloc float[16];
				Span<int> tmpF = stackalloc int[16];
				ref var txRef = ref MemoryMarshal.GetReference(tmpX);
				ref var tyRef = ref MemoryMarshal.GetReference(tmpY);
				ref var tzRef = ref MemoryMarshal.GetReference(tmpZ);
				ref var tfRef = ref MemoryMarshal.GetReference(tmpF);

				for (; i <= count - 16; i += 16)
				{
					var vx = Vector512.LoadUnsafe(ref xRef, (nuint)i);
					var vy = Vector512.LoadUnsafe(ref yRef, (nuint)i);
					var vz = Vector512.LoadUnsafe(ref zRef, (nuint)i);

					var wx = vx * m00 + vy * m10 + vz * m20 + m30;
					var wy = vx * m01 + vy * m11 + vz * m21 + m31;
					var wz = vx * m02 + vy * m12 + vz * m22 + m32;

					var f = (Vector512.LessThanOrEqual(wx, minX).AsInt32() & cNegX)
						| (Vector512.GreaterThanOrEqual(wx, maxX).AsInt32() & cPosX)
						| (Vector512.LessThanOrEqual(wy, minY).AsInt32() & cNegY)
						| (Vector512.GreaterThanOrEqual(wy, maxY).AsInt32() & cPosY)
						| (Vector512.LessThanOrEqual(wz, minZ).AsInt32() & cNegZ)
						| (Vector512.GreaterThanOrEqual(wz, maxZ).AsInt32() & cPosZ);

					Vector512.StoreUnsafe(wx, ref txRef);
					Vector512.StoreUnsafe(wy, ref tyRef);
					Vector512.StoreUnsafe(wz, ref tzRef);
					Vector512.StoreUnsafe(f, ref tfRef);

					for (var k = 0; k < 16; ++k)
					{
						outWorld[i + k] = new(tmpX[k], tmpY[k], tmpZ[k]);
						outFlags[i + k] = (OutFlags)tmpF[k];
					}
				}
			}

			if (Vector256.IsHardwareAccelerated && count - i >= 8)
			{
				var m00 = Vector256.Create(r0.X);
				var m01 = Vector256.Create(r0.Y);
				var m02 = Vector256.Create(r0.Z);
				var m10 = Vector256.Create(r1.X);
				var m11 = Vector256.Create(r1.Y);
				var m12 = Vector256.Create(r1.Z);
				var m20 = Vector256.Create(r2.X);
				var m21 = Vector256.Create(r2.Y);
				var m22 = Vector256.Create(r2.Z);
				var m30 = Vector256.Create(r3.X);
				var m31 = Vector256.Create(r3.Y);
				var m32 = Vector256.Create(r3.Z);
				var minX = Vector256.Create(bmin.X);
				var minY = Vector256.Create(bmin.Y);
				var minZ = Vector256.Create(bmin.Z);
				var maxX = Vector256.Create(bmax.X);
				var maxY = Vector256.Create(bmax.Y);
				var maxZ = Vector256.Create(bmax.Z);
				var cNegX = Vector256.Create((int)OutFlags.NegX);
				var cPosX = Vector256.Create((int)OutFlags.PosX);
				var cNegY = Vector256.Create((int)OutFlags.NegY);
				var cPosY = Vector256.Create((int)OutFlags.PosY);
				var cNegZ = Vector256.Create((int)OutFlags.NegZ);
				var cPosZ = Vector256.Create((int)OutFlags.PosZ);

				Span<float> tmpX = stackalloc float[8];
				Span<float> tmpY = stackalloc float[8];
				Span<float> tmpZ = stackalloc float[8];
				Span<int> tmpF = stackalloc int[8];
				ref var txRef = ref MemoryMarshal.GetReference(tmpX);
				ref var tyRef = ref MemoryMarshal.GetReference(tmpY);
				ref var tzRef = ref MemoryMarshal.GetReference(tmpZ);
				ref var tfRef = ref MemoryMarshal.GetReference(tmpF);

				for (; i <= count - 8; i += 8)
				{
					var vx = Vector256.LoadUnsafe(ref xRef, (nuint)i);
					var vy = Vector256.LoadUnsafe(ref yRef, (nuint)i);
					var vz = Vector256.LoadUnsafe(ref zRef, (nuint)i);

					var wx = vx * m00 + vy * m10 + vz * m20 + m30;
					var wy = vx * m01 + vy * m11 + vz * m21 + m31;
					var wz = vx * m02 + vy * m12 + vz * m22 + m32;

					var f = (Vector256.LessThanOrEqual(wx, minX).AsInt32() & cNegX)
						| (Vector256.GreaterThanOrEqual(wx, maxX).AsInt32() & cPosX)
						| (Vector256.LessThanOrEqual(wy, minY).AsInt32() & cNegY)
						| (Vector256.GreaterThanOrEqual(wy, maxY).AsInt32() & cPosY)
						| (Vector256.LessThanOrEqual(wz, minZ).AsInt32() & cNegZ)
						| (Vector256.GreaterThanOrEqual(wz, maxZ).AsInt32() & cPosZ);

					Vector256.StoreUnsafe(wx, ref txRef);
					Vector256.StoreUnsafe(wy, ref tyRef);
					Vector256.StoreUnsafe(wz, ref tzRef);
					Vector256.StoreUnsafe(f, ref tfRef);

					for (var k = 0; k < 8; ++k)
					{
						outWorld[i + k] = new(tmpX[k], tmpY[k], tmpZ[k]);
						outFlags[i + k] = (OutFlags)tmpF[k];
					}
				}
			}

			if (Vector128.IsHardwareAccelerated && count - i >= 4)
			{
				var m00 = Vector128.Create(r0.X);
				var m01 = Vector128.Create(r0.Y);
				var m02 = Vector128.Create(r0.Z);
				var m10 = Vector128.Create(r1.X);
				var m11 = Vector128.Create(r1.Y);
				var m12 = Vector128.Create(r1.Z);
				var m20 = Vector128.Create(r2.X);
				var m21 = Vector128.Create(r2.Y);
				var m22 = Vector128.Create(r2.Z);
				var m30 = Vector128.Create(r3.X);
				var m31 = Vector128.Create(r3.Y);
				var m32 = Vector128.Create(r3.Z);
				var minX = Vector128.Create(bmin.X);
				var minY = Vector128.Create(bmin.Y);
				var minZ = Vector128.Create(bmin.Z);
				var maxX = Vector128.Create(bmax.X);
				var maxY = Vector128.Create(bmax.Y);
				var maxZ = Vector128.Create(bmax.Z);
				var cNegX = Vector128.Create((int)OutFlags.NegX);
				var cPosX = Vector128.Create((int)OutFlags.PosX);
				var cNegY = Vector128.Create((int)OutFlags.NegY);
				var cPosY = Vector128.Create((int)OutFlags.PosY);
				var cNegZ = Vector128.Create((int)OutFlags.NegZ);
				var cPosZ = Vector128.Create((int)OutFlags.PosZ);

				Span<float> tmpX = stackalloc float[4];
				Span<float> tmpY = stackalloc float[4];
				Span<float> tmpZ = stackalloc float[4];
				Span<int> tmpF = stackalloc int[4];
				ref var txRef = ref MemoryMarshal.GetReference(tmpX);
				ref var tyRef = ref MemoryMarshal.GetReference(tmpY);
				ref var tzRef = ref MemoryMarshal.GetReference(tmpZ);
				ref var tfRef = ref MemoryMarshal.GetReference(tmpF);

				for (; i <= count - 4; i += 4)
				{
					var vx = Vector128.LoadUnsafe(ref xRef, (nuint)i);
					var vy = Vector128.LoadUnsafe(ref yRef, (nuint)i);
					var vz = Vector128.LoadUnsafe(ref zRef, (nuint)i);

					var wx = vx * m00 + vy * m10 + vz * m20 + m30;
					var wy = vx * m01 + vy * m11 + vz * m21 + m31;
					var wz = vx * m02 + vy * m12 + vz * m22 + m32;

					var f = (Vector128.LessThanOrEqual(wx, minX).AsInt32() & cNegX)
						| (Vector128.GreaterThanOrEqual(wx, maxX).AsInt32() & cPosX)
						| (Vector128.LessThanOrEqual(wy, minY).AsInt32() & cNegY)
						| (Vector128.GreaterThanOrEqual(wy, maxY).AsInt32() & cPosY)
						| (Vector128.LessThanOrEqual(wz, minZ).AsInt32() & cNegZ)
						| (Vector128.GreaterThanOrEqual(wz, maxZ).AsInt32() & cPosZ);

					Vector128.StoreUnsafe(wx, ref txRef);
					Vector128.StoreUnsafe(wy, ref tyRef);
					Vector128.StoreUnsafe(wz, ref tzRef);
					Vector128.StoreUnsafe(f, ref tfRef);

					for (var k = 0; k < 4; ++k)
					{
						outWorld[i + k] = new(tmpX[k], tmpY[k], tmpZ[k]);
						outFlags[i + k] = (OutFlags)tmpF[k];
					}
				}
			}
		}

		if (Vector128.IsHardwareAccelerated)
		{
			var bminVec = Vector128.Create(bmin.X, bmin.Y, bmin.Z, float.NegativeInfinity);
			var bmaxVec = Vector128.Create(bmax.X, bmax.Y, bmax.Z, float.PositiveInfinity);
			for (; i < count; ++i)
			{
				var w = instance.WorldTransform.TransformCoordinate(localVertices[i]);
				var wv = Vector128.Create(w.X, w.Y, w.Z, 0f);
				var neg = Vector128.ExtractMostSignificantBits(Vector128.LessThanOrEqual(wv, bminVec));
				var pos = Vector128.ExtractMostSignificantBits(Vector128.GreaterThanOrEqual(wv, bmaxVec));
				outWorld[i] = w;
				outFlags[i] = (OutFlags)((neg & 1) | ((pos & 1) << 1) | ((neg & 2) << 1) | ((pos & 2) << 2) | ((neg & 4) << 2) | ((pos & 4) << 3));
			}
		}
		else
		{
			for (; i < count; ++i)
			{
				var w = instance.WorldTransform.TransformCoordinate(localVertices[i]);
				var f = OutFlags.None;
				if (w.X <= bmin.X)
				{
					f |= OutFlags.NegX;
				}

				if (w.X >= bmax.X)
				{
					f |= OutFlags.PosX;
				}

				if (w.Y <= bmin.Y)
				{
					f |= OutFlags.NegY;
				}

				if (w.Y >= bmax.Y)
				{
					f |= OutFlags.PosY;
				}

				if (w.Z <= bmin.Z)
				{
					f |= OutFlags.NegZ;
				}

				if (w.Z >= bmax.Z)
				{
					f |= OutFlags.PosZ;
				}

				outWorld[i] = w;
				outFlags[i] = f;
			}
		}
	}

	private static (float min, float max) AxisMinMaxY(Span<Vector3> vertices, int count)
	{
		var min = vertices[0].Y;
		var max = min;
		for (var i = 1; i < count; ++i)
		{
			var v = vertices[i].Y;
			if (v < min)
			{
				min = v;
			}

			if (v > max)
			{
				max = v;
			}
		}
		return (min, max);
	}

	private static int SplitConvexPolyX(Span<Vector3> src, Span<Vector3> dest, Span<Vector3> remaining, ref int count, float axisOffset)
	{
		Span<float> axisDelta = stackalloc float[count];
		for (var i = 0; i < count; ++i)
		{
			axisDelta[i] = axisOffset - src[i].X;
		}
		return SplitConvexPolyCore(src, axisDelta, dest, remaining, ref count);
	}

	private static int SplitConvexPolyZ(Span<Vector3> src, Span<Vector3> dest, Span<Vector3> remaining, ref int count, float axisOffset)
	{
		Span<float> axisDelta = stackalloc float[count];
		for (var i = 0; i < count; ++i)
		{
			axisDelta[i] = axisOffset - src[i].Z;
		}
		return SplitConvexPolyCore(src, axisDelta, dest, remaining, ref count);
	}

	private static int SplitConvexPolyCore(Span<Vector3> src, Span<float> axisDelta, Span<Vector3> dest, Span<Vector3> remaining, ref int count)
	{
		int cDest = 0, cRem = 0;
		var dPrev = axisDelta[count - 1];
		var vPrev = src[count - 1];
		for (var i = 0; i < count; ++i)
		{
			var dCurr = axisDelta[i];
			var vCurr = src[i];
			if ((dCurr >= 0) != (dPrev >= 0))
			{
				var s = dPrev / (dPrev - dCurr);
				dest[cDest++] = remaining[cRem++] = vPrev + (vCurr - vPrev) * s;

				if (dCurr > 0)
				{
					dest[cDest++] = vCurr;
				}
				else if (dCurr < 0)
				{
					remaining[cRem++] = vCurr;
				}
			}
			else
			{
				if (dCurr > 0)
				{
					dest[cDest++] = vCurr;
				}
				else if (dCurr < 0)
				{
					remaining[cRem++] = vCurr;
				}
				else
				{
					dest[cDest++] = vCurr;
					remaining[cRem++] = vCurr;
				}
			}
			dPrev = dCurr;
			vPrev = vCurr;
		}
		count = cRem;
		return cDest;
	}
}
