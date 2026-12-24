using System;
using System.Numerics;

namespace NavReborn.Core.Volume;

internal sealed class VoxelNodeTable
{
	private const int MinCapacity = 4096;
	private const ulong HashMultiplier = 0x9E3779B97F4A7C15;

	private ulong[] _voxels = new ulong[MinCapacity];
	private int[] _nodes = new int[MinCapacity];
	private int _shift = 64 - BitOperations.Log2(MinCapacity);

	public int Count { get; private set; }
	public int Capacity => _nodes.Length;

	public bool TryGetValue(ulong voxel, out int node)
	{
		ref var slot = ref Find(voxel);
		node = slot - 1;
		return slot != 0;
	}

	public void Add(ulong voxel, int node)
	{
		if (Count >= Capacity / 2)
		{
			Resize(Capacity * 2);
		}

		Find(voxel) = node + 1;
		++Count;
	}

	public void Clear(int maxCapacity)
	{
		if (Capacity > maxCapacity)
		{
			_voxels = new ulong[MinCapacity];
			_nodes = new int[MinCapacity];
			_shift = 64 - BitOperations.Log2(MinCapacity);
		}
		else if (Count > 0)
		{
			Array.Clear(_nodes);
		}
		Count = 0;
	}

	private ref int Find(ulong voxel)
	{
		var mask = _nodes.Length - 1;
		var index = (int)((voxel * HashMultiplier) >> _shift);
		while (_nodes[index] != 0 && _voxels[index] != voxel)
		{
			index = (index + 1) & mask;
		}
		_voxels[index] = voxel;
		return ref _nodes[index];
	}

	private void Resize(int capacity)
	{
		var voxels = _voxels;
		var nodes = _nodes;
		_voxels = new ulong[capacity];
		_nodes = new int[capacity];
		_shift = 64 - BitOperations.Log2((uint)capacity);
		for (var i = 0; i < nodes.Length; ++i)
		{
			if (nodes[i] != 0)
			{
				Find(voxels[i]) = nodes[i];
			}
		}
	}
}
