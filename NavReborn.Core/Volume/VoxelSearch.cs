using System;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace NavReborn.Core.Volume;

public static class VoxelSearch
{
	public static Vector3 FindClosestVoxelPoint(VoxelMap volume, ulong index, Vector3 p, float eps = 0.1f)
	{
		var (min, max) = volume.VoxelBounds(index, eps);
		return Vector3.Clamp(p, min, max);
	}

	public static ulong FindNearestEmptyVoxel(VoxelMap volume, Vector3 center, Vector3 halfExtent, int region = 0)
	{
		var (voxel, empty) = volume.FindLeafVoxel(center);
		if (empty && IsInRegion(volume, voxel, region))
		{
			return voxel; // fast path: the cell is empty already
		}

		var minDist = float.MaxValue;
		var res = VoxelMap.InvalidVoxel;
		FindNearestEmptyInTile(volume, volume.RootTile, VoxelMap.InvalidVoxel, center, center - halfExtent, center + halfExtent, region, ref minDist, ref res);
		return res;
	}

	private static bool IsInRegion(VoxelMap volume, ulong voxel, int region)
	{
		return region == 0 || volume.Regions?.Find(voxel) == region;
	}

	private static void FindNearestEmptyInTile(VoxelMap volume, VoxelMap.Tile tile, ulong parentVoxel, Vector3 center, Vector3 bmin, Vector3 bmax, int region, ref float minDist, ref ulong bestVoxel)
	{
		var ld = tile.LevelDesc;
		var vmin = ld.ClampMin(tile.WorldToVoxel(bmin));
		var vmax = ld.ClampMax(tile.WorldToVoxel(bmax));
		var level = tile.Level;
		for (var z = vmin.z; z <= vmax.z; ++z)
		{
			for (var x = vmin.x; x <= vmax.x; ++x)
			{
				for (var y = vmin.y; y <= vmax.y; ++y)
				{
					var idx = ld.VoxelToIndex(x, y, z);
					var data = tile.Cell(idx);
					if ((data & VoxelMap.VoxelOccupiedBit) == 0)
					{
						var v = VoxelMap.EncodeSubIndex(parentVoxel, idx, level);
						var p = FindClosestVoxelPoint(volume, v, center, 0);
						var d = p - center;
						var dist = d.LengthSquared();
						if (d.X != 0 || d.Z != 0)
						{
							dist += 100; // penalty for moving sideways vs up - TODO reconsider...
						}

						if (d.Y < 0)
						{
							dist += 400; // penalty for lower voxels to reduce chance of it being underground - TODO reconsider...
						}

						if (dist < minDist && IsInRegion(volume, v, region))
						{
							minDist = dist;
							bestVoxel = v;
						}
						continue;
					}

					data &= VoxelMap.VoxelIdMask;
					if (data != VoxelMap.VoxelIdMask)
					{
						var v = VoxelMap.EncodeSubIndex(parentVoxel, idx, level);
						FindNearestEmptyInTile(volume, tile.Subdivision[data], v, center, bmin, bmax, region, ref minDist, ref bestVoxel);
					}
				}
			}
		}
	}

	public static bool LineOfSight(VoxelMap volume, ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos)
	{
		if (fromVoxel == toVoxel)
		{
			return true;
		}

		const int maxSteps = 4096;
		var origin = fromPos.AsVector128();
		var delta = (toPos - fromPos).AsVector128();
		var inverse = Vector128<float>.One / delta;
		var forward = Vector128.GreaterThan(delta, Vector128<float>.Zero).AsInt32();
		var still = Vector128.Equals(delta, Vector128<float>.Zero);
		var boundsMin = volume.RootTile.BoundsMin.AsVector128();
		var leafSize = volume.LeafSize.AsVector128();
		var invLeafSize = volume.InvLeafSize.AsVector128();
		var outside = -volume.NumLeafCells;

		var block = volume.GetBlock(fromVoxel);
		var target = volume.GetBlock(toVoxel);
		var targetLow = Vector128.Create(target.X, target.Y, target.Z, 0);
		var low = Vector128.Create(block.X, block.Y, block.Z, 0);
		var size = block.Size;
		for (var step = 0; step < maxSteps; ++step)
		{
			var high = low + Vector128.Create(size);
			var bound = boundsMin + Vector128.ConvertToSingle(Vector128.ConditionalSelect(forward, high, low)) * leafSize;
			var times = Vector128.ConditionalSelect(still, Vector128.Create(float.MaxValue), (bound - origin) * inverse);
			var t = MathF.Min(times.GetElement(0), MathF.Min(times.GetElement(1), times.GetElement(2)));
			if (t >= 1f)
			{
				return volume.FindLeafVoxel(toPos) == (toVoxel, true);
			}

			var crossed = Vector128.LessThanOrEqual(times, Vector128.Create(t + 1e-6f)).AsInt32();
			var cell = Vector128.ConvertToInt32(Vector128.Floor((origin + delta * t - boundsMin) * invLeafSize));
			cell = Vector128.Min(Vector128.Max(cell, low), high - Vector128<int>.One);
			cell = Vector128.ConditionalSelect(crossed, Vector128.ConditionalSelect(forward, high, low - Vector128<int>.One), cell);
			var (x, y, z) = (cell.GetElement(0), cell.GetElement(1), cell.GetElement(2));
			if (((x | y | z) & outside) != 0)
			{
				return false;
			}

			size = volume.EmptyBlockSize(x, y, z);
			if (size == 0)
			{
				return false;
			}

			low = Vector128.Create(x, y, z, 0) & Vector128.Create(-size);
			if (size == target.Size && low == targetLow)
			{
				return true;
			}
		}
		return false;
	}
}
