using System;
using System.Collections.Generic;
using System.Numerics;

namespace NavReborn.Core.Volume;

public sealed class VoxelRegions
{
	private const int LeafCells = 8;
	private const ulong LowBits = 0x0101010101010101;

	private readonly record struct Component(int Region, int Mask);

	private readonly VoxelMap _volume;
	private readonly int[] _rootCells;
	private readonly int[][] _tileCells;
	private readonly List<int> _leafStarts = [];
	private readonly List<Component> _components = [];
	private readonly List<ulong> _masks = [];
	private List<int> _parents = [0];
	private List<int> _sizes = [0];

	private VoxelRegions(VoxelMap volume)
	{
		_volume = volume;
		var root = volume.RootTile;
		_rootCells = new int[root.Contents.Length];
		_tileCells = new int[root.Subdivision.Count][];
	}

	public static VoxelRegions? Build(VoxelMap volume)
	{
		if (volume.Levels.Length != 3 || !volume.Levels[2].IsPacked || volume.Levels[2].NumCellsX != LeafCells)
		{
			return null;
		}

		var regions = new VoxelRegions(volume);
		regions.LabelCells();
		regions.ConnectCells();
		regions.Flatten();
		return regions;
	}

	public int Size(int region) => _sizes[region];

	public int Find(ulong voxel)
	{
		if (voxel == VoxelMap.InvalidVoxel)
		{
			return 0;
		}

		var rootIndex = VoxelMap.DecodeIndex(ref voxel);
		var contents = _volume.RootTile.Contents[rootIndex];
		if ((contents & VoxelMap.VoxelOccupiedBit) == 0)
		{
			return _rootCells[rootIndex];
		}
		if (contents == ushort.MaxValue)
		{
			return 0;
		}

		var tile = contents & VoxelMap.VoxelIdMask;
		var cell = _tileCells[tile][VoxelMap.DecodeIndex(ref voxel)];
		if (cell >= 0)
		{
			return cell;
		}

		var leafIndex = VoxelMap.DecodeIndex(ref voxel);
		var leaf = ~cell;
		for (var i = _leafStarts[leaf]; i < _leafStarts[leaf + 1]; ++i)
		{
			var (region, mask) = _components[i];
			if (mask < 0 || (_masks[mask + (leafIndex >> 6)] >> leafIndex & 1) != 0)
			{
				return region;
			}
		}
		return 0;
	}

	public ulong FindClosest(Vector3 target, int region)
	{
		var root = _volume.RootTile;
		var order = new int[root.Contents.Length];
		var distances = new float[root.Contents.Length];
		for (var i = 0; i < order.Length; ++i)
		{
			order[i] = i;
			distances[i] = DistanceTo(VoxelMap.EncodeIndex((ushort)i), target);
		}
		Array.Sort(distances, order);

		var best = float.MaxValue;
		var closest = VoxelMap.InvalidVoxel;
		for (var i = 0; i < order.Length && distances[i] < best; ++i)
		{
			var voxel = VoxelMap.EncodeIndex((ushort)order[i]);
			var contents = root.Contents[order[i]];
			if (IsSubdivided(contents, out var tile))
			{
				FindClosestInTile(tile, voxel, target, region, ref best, ref closest);
			}
			else if (contents != ushort.MaxValue && _rootCells[order[i]] == region)
			{
				(best, closest) = (distances[i], voxel);
			}
		}
		return closest;
	}

	private void FindClosestInTile(int tile, ulong parent, Vector3 target, int region, ref float best, ref ulong closest)
	{
		var cells = _tileCells[tile];
		for (var i = 0; i < cells.Length; ++i)
		{
			if (cells[i] == 0 || cells[i] > 0 && cells[i] != region)
			{
				continue;
			}

			var voxel = VoxelMap.EncodeSubIndex(parent, (ushort)i, 1);
			if (cells[i] > 0)
			{
				Consider(voxel, target, ref best, ref closest);
			}
			else if (HasRegion(~cells[i], region) && DistanceTo(voxel, target) < best)
			{
				for (var j = 0; j < LeafCells * LeafCells * LeafCells; ++j)
				{
					var leaf = VoxelMap.EncodeSubIndex(voxel, (ushort)j, 2);
					if (_volume.IsEmpty(leaf) && Find(leaf) == region)
					{
						Consider(leaf, target, ref best, ref closest);
					}
				}
			}
		}
	}

	private void Consider(ulong voxel, Vector3 target, ref float best, ref ulong closest)
	{
		var distance = DistanceTo(voxel, target);
		if (distance < best)
		{
			(best, closest) = (distance, voxel);
		}
	}

	private bool HasRegion(int leaf, int region)
	{
		for (var i = _leafStarts[leaf]; i < _leafStarts[leaf + 1]; ++i)
		{
			if (_components[i].Region == region)
			{
				return true;
			}
		}
		return false;
	}

	private float DistanceTo(ulong voxel, Vector3 target)
	{
		var offset = VoxelSearch.FindClosestVoxelPoint(_volume, voxel, target, 0) - target;
		return offset.Length() + 0.2f * MathF.Abs(offset.Y);
	}

	private void LabelCells()
	{
		var root = _volume.RootTile;
		var rootSize = _volume.NumLeafCells / _volume.Levels[0].NumCellsX;
		for (var i = 0; i < root.Contents.Length; ++i)
		{
			var contents = root.Contents[i];
			if ((contents & VoxelMap.VoxelOccupiedBit) == 0)
			{
				_rootCells[i] = AddRegion(rootSize * rootSize * rootSize);
			}
			else if (contents != ushort.MaxValue)
			{
				var tile = contents & VoxelMap.VoxelIdMask;
				_tileCells[tile] = LabelTile(root.Subdivision[tile]);
			}
		}
		_leafStarts.Add(_components.Count);
	}

	private int[] LabelTile(VoxelMap.Tile tile)
	{
		var cells = new int[tile.Contents.Length];
		for (var i = 0; i < cells.Length; ++i)
		{
			var contents = tile.Contents[i];
			if ((contents & VoxelMap.VoxelOccupiedBit) == 0)
			{
				const int size = LeafCells * LeafCells * LeafCells;
				var isAboveEmpty = (i & (tile.LevelDesc.NumCellsY - 1)) != 0 && cells[i - 1] > 0;
				cells[i] = isAboveEmpty ? cells[i - 1] : AddRegion(0);
				_sizes[cells[i]] += size;
			}
			else if (contents != ushort.MaxValue)
			{
				cells[i] = ~_leafStarts.Count;
				_leafStarts.Add(_components.Count);
				LabelLeaf(tile.Subdivision[contents & VoxelMap.VoxelIdMask].SolidBits);
			}
		}
		return cells;
	}

	private void LabelLeaf(ReadOnlySpan<ulong> solid)
	{
		Span<ulong> empty = stackalloc ulong[LeafCells];
		Span<ulong> filled = stackalloc ulong[LeafCells];
		for (var z = 0; z < LeafCells; ++z)
		{
			empty[z] = ~solid[z];
		}

		for (var first = true; ; first = false)
		{
			var seed = empty.IndexOfAnyExcept(0ul);
			if (seed < 0)
			{
				return;
			}

			filled.Clear();
			filled[seed] = empty[seed] & (~empty[seed] + 1);
			Flood(filled, empty);

			var size = 0;
			var isWhole = first;
			for (var z = 0; z < LeafCells; ++z)
			{
				size += BitOperations.PopCount(filled[z]);
				empty[z] &= ~filled[z];
				isWhole &= empty[z] == 0;
			}

			_components.Add(new(AddRegion(size), isWhole ? -1 : _masks.Count));
			if (!isWhole)
			{
				foreach (var bits in filled)
				{
					_masks.Add(bits);
				}
			}
		}
	}

	private static void Flood(Span<ulong> filled, ReadOnlySpan<ulong> empty)
	{
		for (var changed = true; changed;)
		{
			changed = false;
			for (var z = 0; z < LeafCells; ++z)
			{
				changed |= Spread(filled, empty, z, z - 1);
			}
			for (var z = LeafCells - 1; z >= 0; --z)
			{
				changed |= Spread(filled, empty, z, z + 1);
			}
		}
	}

	private static bool Spread(Span<ulong> filled, ReadOnlySpan<ulong> empty, int z, int from)
	{
		var open = empty[z];
		var before = filled[z];
		var bits = before | ((uint)from < LeafCells ? filled[from] & open : 0);
		if (bits == 0)
		{
			return false;
		}

		for (var previous = 0ul; previous != bits;)
		{
			previous = bits;
			bits |= (((bits & ~(LowBits << 7)) << 1) | ((bits & ~LowBits) >> 1) | (bits << 8) | (bits >> 8)) & open;
		}
		filled[z] = bits;
		return bits != before;
	}

	private void ConnectCells()
	{
		var root = _volume.RootTile;
		var desc = _volume.Levels[0];
		for (var i = 0; i < root.Contents.Length; ++i)
		{
			if (root.Contents[i] == ushort.MaxValue)
			{
				continue;
			}

			var (x, y, z) = desc.IndexToVoxel((ushort)i);
			for (var axis = 0; axis < 3; ++axis)
			{
				var neighbour = (x + (axis == 0 ? 1 : 0), y + (axis == 1 ? 1 : 0), z + (axis == 2 ? 1 : 0));
				if (desc.InBounds(neighbour))
				{
					ConnectRootCells(i, desc.VoxelToIndex(neighbour), axis);
				}
			}
			if (IsSubdivided(root.Contents[i], out var tile))
			{
				ConnectTile(tile);
			}
		}
	}

	private static bool IsSubdivided(ushort contents, out int tile)
	{
		tile = contents & VoxelMap.VoxelIdMask;
		return contents != ushort.MaxValue && (contents & VoxelMap.VoxelOccupiedBit) != 0;
	}

	private void ConnectRootCells(int a, int b, int axis)
	{
		var contents = _volume.RootTile.Contents;
		if (contents[b] == ushort.MaxValue)
		{
			return;
		}

		var hasTileA = IsSubdivided(contents[a], out var tileA);
		var hasTileB = IsSubdivided(contents[b], out var tileB);
		if (!hasTileA && !hasTileB)
		{
			Union(_rootCells[a], _rootCells[b]);
			return;
		}

		var desc = _volume.Levels[1];
		var last = desc.NumCellsX - 1;
		for (var u = 0; u <= last; ++u)
		{
			for (var v = 0; v <= last; ++v)
			{
				var far = axis == 0 ? desc.VoxelToIndex(last, u, v) : axis == 1 ? desc.VoxelToIndex(u, last, v) : desc.VoxelToIndex(u, v, last);
				var near = axis == 0 ? desc.VoxelToIndex(0, u, v) : axis == 1 ? desc.VoxelToIndex(u, 0, v) : desc.VoxelToIndex(u, v, 0);
				ConnectFaces(
					hasTileA ? new(this, tileA, far) : new(_rootCells[a]),
					hasTileB ? new(this, tileB, near) : new(_rootCells[b]),
					axis);
			}
		}
	}

	private void ConnectTile(int tile)
	{
		var desc = _volume.Levels[1];
		for (var i = 0; i < _tileCells[tile].Length; ++i)
		{
			var cell = new Cell(this, tile, i);
			if (cell.Value == 0)
			{
				continue;
			}

			var (x, y, z) = desc.IndexToVoxel((ushort)i);
			if (x + 1 < desc.NumCellsX)
			{
				ConnectFaces(cell, new(this, tile, desc.VoxelToIndex(x + 1, y, z)), 0);
			}
			if (y + 1 < desc.NumCellsY)
			{
				ConnectFaces(cell, new(this, tile, desc.VoxelToIndex(x, y + 1, z)), 1);
			}
			if (z + 1 < desc.NumCellsZ)
			{
				ConnectFaces(cell, new(this, tile, desc.VoxelToIndex(x, y, z + 1)), 2);
			}
		}
	}

	private readonly struct Cell(int value, ulong[]? solid = null)
	{
		public readonly int Value = value;
		public readonly ulong[]? Solid = solid;

		public Cell(VoxelRegions regions, int tile, int index)
			: this(regions._tileCells[tile][index], regions._tileCells[tile][index] < 0 ? regions.LeafBits(tile, index) : null) { }
	}

	private ulong[] LeafBits(int tile, int index)
	{
		var parent = _volume.RootTile.Subdivision[tile];
		return parent.Subdivision[parent.Contents[index] & VoxelMap.VoxelIdMask].SolidBits;
	}

	private void ConnectFaces(Cell a, Cell b, int axis)
	{
		if (a.Value == 0 || b.Value == 0)
		{
			return;
		}
		if (a.Value > 0 && b.Value > 0)
		{
			Union(a.Value, b.Value);
			return;
		}

		var (startA, endA) = a.Value > 0 ? (0, 1) : (_leafStarts[~a.Value], _leafStarts[~a.Value + 1]);
		var (startB, endB) = b.Value > 0 ? (0, 1) : (_leafStarts[~b.Value], _leafStarts[~b.Value + 1]);
		for (var i = startA; i < endA; ++i)
		{
			var faceA = a.Value > 0 ? ulong.MaxValue : Face(_components[i], a.Solid!, axis, LeafCells - 1);
			for (var j = startB; j < endB && faceA != 0; ++j)
			{
				if (((b.Value > 0 ? ulong.MaxValue : Face(_components[j], b.Solid!, axis, 0)) & faceA) != 0)
				{
					Union(a.Value > 0 ? a.Value : _components[i].Region, b.Value > 0 ? b.Value : _components[j].Region);
				}
			}
		}
	}

	private ulong Face(Component component, ulong[] solid, int axis, int layer)
	{
		if (axis == 2)
		{
			return Bits(component, solid, layer);
		}

		var face = 0ul;
		for (var z = 0; z < LeafCells; ++z)
		{
			var bits = Bits(component, solid, z);
			face |= axis == 0 ? (bits >> (layer * 8) & 0xFF) << (z * 8) : (bits >> layer & LowBits) << z;
		}
		return face;
	}

	private ulong Bits(Component component, ulong[] solid, int z)
	{
		return component.Mask < 0 ? ~solid[z] : _masks[component.Mask + z];
	}

	private int AddRegion(int size)
	{
		_parents.Add(_parents.Count);
		_sizes.Add(size);
		return _parents.Count - 1;
	}

	private int Root(int region)
	{
		while (_parents[region] != region)
		{
			region = _parents[region] = _parents[_parents[region]];
		}
		return region;
	}

	private void Union(int a, int b)
	{
		a = Root(a);
		b = Root(b);
		if (a == b)
		{
			return;
		}

		var (parent, child) = _sizes[a] >= _sizes[b] ? (a, b) : (b, a);
		_parents[child] = parent;
		_sizes[parent] += _sizes[child];
	}

	private void Flatten()
	{
		var ids = new int[_parents.Count];
		var sizes = new List<int> { 0 };
		int Compact(int region)
		{
			region = Root(region);
			if (region != 0 && ids[region] == 0)
			{
				ids[region] = sizes.Count;
				sizes.Add(_sizes[region]);
			}
			return ids[region];
		}

		for (var i = 0; i < _rootCells.Length; ++i)
		{
			_rootCells[i] = Compact(_rootCells[i]);
		}
		foreach (var cells in _tileCells)
		{
			for (var i = 0; i < cells.Length; ++i)
			{
				if (cells[i] > 0)
				{
					cells[i] = Compact(cells[i]);
				}
			}
		}
		for (var i = 0; i < _components.Count; ++i)
		{
			_components[i] = _components[i] with { Region = Compact(_components[i].Region) };
		}
		_sizes = sizes;
		_parents = [];
		_components.TrimExcess();
		_masks.TrimExcess();
	}
}
