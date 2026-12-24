using NavReborn.Core.Utils;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NavReborn.Core.Volume;

public class VoxelMap
{
	public class Level
	{
		public Vector3 CellSize { get; init; }
		public Vector3 InvCellSize { get; init; }
		public int NumCellsX { get; init; }
		public int NumCellsY { get; init; }
		public int NumCellsZ { get; init; }
		public int ShiftYX { get; init; }
		public int ShiftXZ { get; init; }

		public int NumCellsTotal => NumCellsX * NumCellsY * NumCellsZ;
		public bool IsPacked { get; init; }

		public Level(Vector3 extent, int nx, int ny, int nz)
		{
			if (!BitOperations.IsPow2(nx) || !BitOperations.IsPow2(ny) || !BitOperations.IsPow2(nz))
			{
				throw new ArgumentException($"Non-power-of-2 cell size not supported: got {nx}*{ny}*{nz}");
			}

			CellSize = extent / new Vector3(nx, ny, nz);
			InvCellSize = new Vector3(1) / CellSize;
			NumCellsX = nx;
			NumCellsY = ny;
			NumCellsZ = nz;
			ShiftYX = BitOperations.Log2((uint)ny);
			ShiftXZ = BitOperations.Log2((uint)nx);
		}

		public Level(Vector3 extent, int ncells) : this(extent, ncells, ncells, ncells) { }

		public bool InBounds(int x, int y, int z)
		{
			return x >= 0 && x < NumCellsX && y >= 0 && y < NumCellsY && z >= 0 && z < NumCellsZ;
		}

		public bool InBounds((int x, int y, int z) v)
		{
			return InBounds(v.x, v.y, v.z);
		}

		public (int x, int y, int z) ClampMin(int x, int y, int z)
		{
			return (Math.Max(x, 0), Math.Max(y, 0), Math.Max(z, 0));
		}

		public (int x, int y, int z) ClampMin((int x, int y, int z) v)
		{
			return ClampMin(v.x, v.y, v.z);
		}

		public (int x, int y, int z) ClampMax(int x, int y, int z)
		{
			return (Math.Min(x, NumCellsX - 1), Math.Min(y, NumCellsY - 1), Math.Min(z, NumCellsZ - 1));
		}

		public (int x, int y, int z) ClampMax((int x, int y, int z) v)
		{
			return ClampMax(v.x, v.y, v.z);
		}

		public (int x, int y, int z) IndexToVoxel(ushort index)
		{
			var y = index & (NumCellsY - 1);
			var xz = index >> ShiftYX;
			var x = xz & (NumCellsX - 1);
			var z = xz >> ShiftXZ;
			return (x, y, z);
		}

		public ushort VoxelToIndex(int x, int y, int z)
		{
			return (ushort)((((z << ShiftXZ) + x) << ShiftYX) + y);
		}

		public ushort VoxelToIndex((int x, int y, int z) v)
		{
			return VoxelToIndex(v.x, v.y, v.z);
		}
	}

	public class Tile(VoxelMap owner, Vector3 boundsMin, Vector3 boundsMax, int level)
	{
		public VoxelMap Owner { get; init; } = owner;
		public Vector3 BoundsMin { get; init; } = boundsMin;
		public Vector3 BoundsMax { get; init; } = boundsMax;
		public int Level { get; init; } = level;
		public ushort[] Contents { get; init; } = owner.Levels[level].IsPacked ? [] : new ushort[owner.Levels[level].NumCellsTotal];
		public ulong[] SolidBits { get; init; } = owner.Levels[level].IsPacked ? new ulong[(owner.Levels[level].NumCellsTotal + 63) >> 6] : [];
		public List<Tile> Subdivision { get; init; } = owner.Levels[level].IsPacked ? NoTiles : [];

		private static readonly List<Tile> NoTiles = [];

		public Level LevelDesc => Owner.Levels[Level];

		public ushort Cell(int index)
		{
			return SolidBits.Length == 0 ? Contents[index] : (SolidBits[index >> 6] >> index & 1) != 0 ? ushort.MaxValue : (ushort)0;
		}

		public (int x, int y, int z) WorldToVoxel(Vector3 v)
		{
			var size = LevelDesc.CellSize;
			var frac = (v - BoundsMin) * LevelDesc.InvCellSize;
			var cell = frac.Floor();
			var lower = BoundsMin + cell * size;
			return ((int)cell.X - (v.X < lower.X ? 1 : 0),
				(int)cell.Y - (v.Y < lower.Y ? 1 : 0),
				(int)cell.Z - (v.Z < lower.Z ? 1 : 0));
		}

		public (Vector3 min, Vector3 max) CalculateSubdivisionBounds(int x, int y, int z)
		{
			var ld = LevelDesc;
			var min = BoundsMin + new Vector3(x, y, z) * ld.CellSize;
			return (min, min + ld.CellSize);
		}
		public (Vector3 min, Vector3 max) CalculateSubdivisionBounds((int x, int y, int z) v)
		{
			return CalculateSubdivisionBounds(v.x, v.y, v.z);
		}

		public (ulong index, bool empty) FindLeafVoxel(Vector3 p)
		{
			var v = WorldToVoxel(p);
			if (!LevelDesc.InBounds(v))
			{
				return (InvalidVoxel, false); // out of bounds; consider everything outside to be occupied
			}

			var idx = LevelDesc.VoxelToIndex(v);
			var data = Cell(idx);
			if ((data & VoxelOccupiedBit) == 0)
			{
				return (EncodeIndex(idx), true); // empty at this level
			}
			data &= VoxelIdMask;
			if (data == VoxelIdMask)
			{
				return (EncodeIndex(idx), false); // occupied leaf
			}
			else
			{
				var (index, empty) = Subdivision[data].FindLeafVoxel(p);
				return index == InvalidVoxel ? (InvalidVoxel, false) : (EncodeIndex(idx, index), empty);
			}
		}
	}

	public readonly record struct Block(int X, int Y, int Z, int Size);

	public Level[] Levels { get; init; }
	public Tile RootTile { get; init; }
	public Vector3 LeafSize { get; init; }
	public Vector3 InvLeafSize { get; init; }
	public int NumLeafCells { get; init; } = 1;
	public VoxelRegions? Regions => _regions.Value;
	private readonly Lazy<VoxelRegions?> _regions;
	private readonly int[] _blockShifts;

	public const ushort VoxelOccupiedBit = 0x8000;
	public const ushort VoxelIdMask = 0x7fff;

	// voxel index is stored as (... L2 L1 L0)
	public const ushort IndexLevelMask = 0xffff;
	public const int IndexLevelShift = 16;

	public const ulong InvalidVoxel = ulong.MaxValue;

	public static ulong EncodeIndex(ushort tileIndex, ulong subIndex = InvalidVoxel)
	{
		return (subIndex << IndexLevelShift) + tileIndex;
	}

	public static ulong EncodeSubIndex(ulong voxel, ushort tileIndex, int level)
	{
		var shift = IndexLevelShift * level;
		voxel &= ~((ulong)IndexLevelMask << shift);
		voxel |= (ulong)tileIndex << shift;
		return voxel;
	}
	public static ushort DecodeIndex(ref ulong index)
	{
		var tileIndex = (ushort)(index & IndexLevelMask);
		index >>= IndexLevelShift;
		return tileIndex;
	}

	public VoxelMap(Vector3 boundsMin, Vector3 boundsMax, int[] tilesPerLevel)
	{
		Levels = new Level[tilesPerLevel.Length];
		var levelExtent = boundsMax - boundsMin;
		for (var i = 0; i < Levels.Length; ++i)
		{
			Levels[i] = new(levelExtent, tilesPerLevel[i]) { IsPacked = i > 0 && i == Levels.Length - 1 && tilesPerLevel[i] > 1 };
			levelExtent = Levels[i].CellSize;
		}

		RootTile = new(this, boundsMin, boundsMax, 0);
		_regions = new(() => VoxelRegions.Build(this));
		LeafSize = Levels[^1].CellSize;
		InvLeafSize = Levels[^1].InvCellSize;
		_blockShifts = new int[Levels.Length];
		for (var i = Levels.Length - 1; i >= 0; --i)
		{
			_blockShifts[i] = BitOperations.Log2((uint)NumLeafCells);
			NumLeafCells *= Levels[i].NumCellsX;
		}
	}

	public Block GetBlock(ulong voxel)
	{
		var (x, y, z, size) = (0, 0, 0, NumLeafCells);
		for (var level = 0; level < _blockShifts.Length; ++level)
		{
			var index = DecodeIndex(ref voxel);
			if (index == IndexLevelMask)
			{
				break;
			}

			var cell = Levels[level].IndexToVoxel(index);
			var shift = _blockShifts[level];
			x += cell.x << shift;
			y += cell.y << shift;
			z += cell.z << shift;
			size = 1 << shift;
		}
		return new(x, y, z, size);
	}

	public int EmptyBlockSize(int x, int y, int z)
	{
		var tile = RootTile;
		for (var level = 0; ; ++level)
		{
			var shift = _blockShifts[level];
			var data = tile.Cell(CellIndex(level, x, y, z));
			if ((data & VoxelOccupiedBit) == 0)
			{
				return 1 << shift;
			}

			data &= VoxelIdMask;
			if (data == VoxelIdMask)
			{
				return 0;
			}
			tile = tile.Subdivision[data];
		}
	}

	private ushort CellIndex(int level, int x, int y, int z)
	{
		var shift = _blockShifts[level];
		var desc = Levels[level];
		var mask = desc.NumCellsX - 1;
		return desc.VoxelToIndex((x >> shift) & mask, (y >> shift) & mask, (z >> shift) & mask);
	}

	public void CollectNeighbours(ulong voxel, int dx, int dy, int dz, List<ulong> result)
	{
		var block = GetBlock(voxel);
		var x = dx > 0 ? block.X + block.Size : block.X + dx;
		var y = dy > 0 ? block.Y + block.Size : block.Y + dy;
		var z = dz > 0 ? block.Z + block.Size : block.Z + dz;
		if (((x | y | z) & -NumLeafCells) != 0)
		{
			return;
		}

		var tile = RootTile;
		var neighbour = InvalidVoxel;
		for (var level = 0; ; ++level)
		{
			var index = CellIndex(level, x, y, z);
			var data = tile.Cell(index);
			neighbour = EncodeSubIndex(neighbour, index, level);
			if ((data & VoxelOccupiedBit) == 0)
			{
				result.Add(neighbour);
				return;
			}

			data &= VoxelIdMask;
			if (data == VoxelIdMask)
			{
				return;
			}

			tile = tile.Subdivision[data];
			if (1 << _blockShifts[level] == block.Size)
			{
				AddEmptyBorder(neighbour, tile, dx, dy, dz, result);
				return;
			}
		}
	}

	private static void AddEmptyBorder(ulong voxel, Tile tile, int dx, int dy, int dz, List<ulong> result)
	{
		var ld = tile.LevelDesc;
		var (xmin, xmax) = dx == 0 ? (0, ld.NumCellsX - 1) : dx > 0 ? (0, 0) : (ld.NumCellsX - 1, ld.NumCellsX - 1);
		var (ymin, ymax) = dy == 0 ? (0, ld.NumCellsY - 1) : dy > 0 ? (0, 0) : (ld.NumCellsY - 1, ld.NumCellsY - 1);
		var (zmin, zmax) = dz == 0 ? (0, ld.NumCellsZ - 1) : dz > 0 ? (0, 0) : (ld.NumCellsZ - 1, ld.NumCellsZ - 1);
		for (var z = zmin; z <= zmax; ++z)
		{
			for (var x = xmin; x <= xmax; ++x)
			{
				for (var y = ymin; y <= ymax; ++y)
				{
					var index = ld.VoxelToIndex(x, y, z);
					var contents = tile.Cell(index);
					var v = EncodeSubIndex(voxel, index, tile.Level);
					if ((contents & VoxelOccupiedBit) == 0)
					{
						result.Add(v);
					}
					else if (contents != ushort.MaxValue)
					{
						AddEmptyBorder(v, tile.Subdivision[contents & VoxelIdMask], dx, dy, dz, result);
					}
				}
			}
		}
	}

	public bool IsEmpty(ulong voxel) => IsEmpty(voxel, out _);

	public bool IsEmpty(ulong voxel, out Tile? subdivision)
	{
		subdivision = null;
		var tile = RootTile;
		while (true)
		{
			var tileIndex = DecodeIndex(ref voxel);
			if (tileIndex == IndexLevelMask)
			{
				subdivision = tile;
				return false; // asking for non-leaf => consider non-empty
			}

			var data = tile.Cell(tileIndex);
			if ((data & VoxelOccupiedBit) == 0)
			{
				return true; // found empty voxel
			}

			data &= VoxelIdMask;
			if (data == VoxelIdMask)
			{
				return false; // found non-empty leaf
			}

			tile = tile.Subdivision[data];
		}
	}

	public (ulong voxel, bool empty) FindLeafVoxel(Vector3 p)
	{
		return RootTile.FindLeafVoxel(p);
	}

	public (Vector3 min, Vector3 max) VoxelBounds(ulong voxel, float eps)
	{
		var block = GetBlock(voxel);
		var min = RootTile.BoundsMin + new Vector3(block.X, block.Y, block.Z) * LeafSize;
		var eps3 = new Vector3(eps);
		return (min + eps3, min + block.Size * LeafSize - eps3);
	}

	// root-level column of a single navmesh tile; subtile ids in Contents are local to Subtiles until merged
	public sealed class Column(ushort[] contents, List<Tile> subtiles)
	{
		public readonly ushort[] Contents = contents;
		public readonly List<Tile> Subtiles = subtiles;
	}

	// thread-safe: only reads shared state; the result has to be merged with MergeColumn
	public Column BuildColumn(Voxelizer vox, int tx, int tz)
	{
		// downsample
		var voxelizers = new Voxelizer[Levels.Length];
		voxelizers[Levels.Length - 1] = vox;
		for (var i = Levels.Length - 1; i > 0; --i)
		{
			ref var l = ref Levels[i];
			voxelizers[i - 1] = voxelizers[i].Downsample(l.NumCellsX, l.NumCellsY, l.NumCellsZ);
		}

		// subdivide L0
		var ny = Levels[0].NumCellsY;
		var contents = new ushort[ny];
		var subtiles = new List<Tile>();
		var idx = Levels[0].VoxelToIndex(tx, 0, tz);
		for (var ty = 0; ty < ny; ++ty, ++idx)
		{
			contents[ty] = BuildCell(RootTile, subtiles, idx, 0, ty, 0, voxelizers);
		}
		return new(contents, subtiles);
	}

	// not thread-safe: has to be called by one thread at a time, in a deterministic order
	public void MergeColumn(Column column, int tx, int tz)
	{
		var shift = RootTile.Subdivision.Count;
		var idx = Levels[0].VoxelToIndex(tx, 0, tz);
		for (var ty = 0; ty < column.Contents.Length; ++ty, ++idx)
		{
			var contents = column.Contents[ty];
			if ((contents & VoxelOccupiedBit) == 0)
			{
				continue; // empty
			}

			if ((contents & VoxelIdMask) != VoxelIdMask)
			{
				contents += (ushort)shift;
			}

			RootTile.Contents[idx] = contents;
		}
		RootTile.Subdivision.AddRange(column.Subtiles);
	}

	private ushort BuildCell(Tile parent, List<Tile> siblings, ushort index, int x0, int y0, int z0, Span<Voxelizer> source)
	{
		var (solid, empty) = source[0].Get(x0, y0, z0);
		if (!solid)
		{
			return 0; // fully empty
		}

		if (!empty)
		{
			return VoxelOccupiedBit | VoxelIdMask; // fully solid
		}

		var result = (ushort)(VoxelOccupiedBit | siblings.Count);
		var (min, max) = parent.CalculateSubdivisionBounds(parent.LevelDesc.IndexToVoxel(index));
		var tile = new Tile(this, min, max, parent.Level + 1);
		siblings.Add(tile);

		// subdivide
		ref var l = ref Levels[tile.Level];
		var xOff = x0 * l.NumCellsX;
		var yOff = y0 * l.NumCellsY;
		var zOff = z0 * l.NumCellsZ;
		if (l.IsPacked)
		{
			source[1].CopySolidBits(xOff, yOff, zOff, l.NumCellsX, tile.SolidBits);
			return result;
		}

		ushort i = 0;
		for (var z = 0; z < l.NumCellsZ; ++z)
		{
			for (var x = 0; x < l.NumCellsX; ++x)
			{
				for (var y = 0; y < l.NumCellsY; ++y, ++i)
				{
					tile.Contents[i] = BuildCell(tile, tile.Subdivision, i, xOff + x, yOff + y, zOff + z, source.Slice(1));
				}
			}
		}
		return result;
	}
}
