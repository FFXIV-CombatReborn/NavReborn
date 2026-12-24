using System;
using System.Collections;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace NavReborn.Core.Volume;

// raw 1/2-bit-per-voxel container
// for downsampled mips, w is 0 for 'has solids', 1 for 'has non-solids'
public class Voxelizer
{
	public int NumX;
	public int NumY;
	public int NumZ;
	public int NumW; // 1 (if each voxel is solid or empty) or 2 (if it can be partially filled)
	public BitArray Contents; // order is (w,y,x,z), TODO swizzle?

	public Voxelizer(int nx, int ny, int nz, bool partial = false)
	{
		if (!BitOperations.IsPow2(nx) || !BitOperations.IsPow2(ny) || !BitOperations.IsPow2(nz))
		{
			throw new Exception($"Non-power-of-two size not supported: {nx}x{ny}x{nz}");
		}

		NumX = nx;
		NumY = ny;
		NumZ = nz;
		NumW = partial ? 2 : 1;
		Contents = new(checked(nx * ny * nz * NumW));
	}

	public int VoxelToIndex(int x, int y, int z)
	{
		return (((z * NumX) + x) * NumY + y) * NumW;
	}

	public void Clear()
	{
		CollectionsMarshal.AsBytes(Contents).Clear();
	}

	public (bool solid, bool empty) Get(int idx)
	{
		var solid = Contents[idx];
		var empty = NumW > 1 ? Contents[idx + 1] : !solid;
		return (solid, empty);
	}
	public (bool solid, bool empty) Get(int x, int y, int z)
	{
		return Get(VoxelToIndex(x, y, z));
	}

	public void AddSpan(int x, int z, int y0, int y1)
	{
		y0 = Math.Max(0, y0);
		y1 = Math.Min(NumY - 1, y1);
		if (y0 > y1)
		{
			return;
		}

		var idx = VoxelToIndex(x, y0, z);
		if (NumW == 1)
		{
			var endBit = idx + (y1 - y0);
			var startByte = idx >> 3;
			var endByte = endBit >> 3;
			var bytes = CollectionsMarshal.AsBytes(Contents);
			if (startByte == endByte)
			{
				bytes[startByte] |= (byte)(((1 << (endBit - idx + 1)) - 1) << (idx & 7));
			}
			else
			{
				bytes[startByte] |= (byte)(0xFF << (idx & 7));
				if (endByte > startByte + 1)
				{
					bytes.Slice(startByte + 1, endByte - startByte - 1).Fill(0xFF);
				}
				bytes[endByte] |= (byte)(0xFF >> (7 - (endBit & 7)));
			}
			return;
		}

		for (var y = y0; y <= y1; ++y, idx += NumW)
		{
			Contents[idx] = true;
		}
	}

	public void CopySolidBits(int x0, int y0, int z0, int size, Span<ulong> destination)
	{
		var index = 0;
		var copyBytes = NumW == 1 && (size & 7) == 0;
		var sourceBytes = CollectionsMarshal.AsBytes(Contents);
		var destinationBytes = MemoryMarshal.AsBytes(destination);
		for (var z = z0; z < z0 + size; ++z)
		{
			for (var x = x0; x < x0 + size; ++x)
			{
				var source = VoxelToIndex(x, y0, z);
				if (copyBytes)
				{
					sourceBytes.Slice(source >> 3, size >> 3).CopyTo(destinationBytes[(index >> 3)..]);
					index += size;
					continue;
				}

				for (var y = 0; y < size; ++y, ++index, source += NumW)
				{
					if (Contents[source])
					{
						destination[index >> 6] |= 1ul << index;
					}
				}
			}
		}
	}

	public Voxelizer Downsample(int dx, int dy, int dz)
	{
		var result = new Voxelizer(NumX / dx, NumY / dy, NumZ / dz, true);
		if (NumW == 1 && dy == 8)
		{
			var bytes = CollectionsMarshal.AsBytes(Contents);
			var numYBytes = result.NumY;
			var anyOne = numYBytes <= 1024 ? stackalloc byte[numYBytes] : new byte[numYBytes];
			var allOne = numYBytes <= 1024 ? stackalloc byte[numYBytes] : new byte[numYBytes];
			for (var z = 0; z < result.NumZ; ++z)
			{
				for (var x = 0; x < result.NumX; ++x)
				{
					anyOne.Clear();
					allOne.Fill(byte.MaxValue);
					for (var sz = z * dz; sz < (z + 1) * dz; ++sz)
					{
						for (var sx = x * dx; sx < (x + 1) * dx; ++sx)
						{
							var offset = VoxelToIndex(sx, 0, sz) >> 3;
							AccumulateOrAnd(anyOne, allOne, bytes.Slice(offset, numYBytes));
						}
					}

					var dest = result.VoxelToIndex(x, 0, z);
					for (var y = 0; y < numYBytes; ++y, dest += 2)
					{
						result.Contents[dest] = anyOne[y] != 0;
						result.Contents[dest + 1] = allOne[y] != byte.MaxValue;
					}
				}
			}
			return result;
		}

		if (NumW == 1 && dy > 8 && BitOperations.IsPow2(dy))
		{
			var bytes = CollectionsMarshal.AsBytes(Contents);
			var bytesPerRun = dy >> 3;
			for (var z = 0; z < result.NumZ; ++z)
			{
				for (var x = 0; x < result.NumX; ++x)
				{
					for (var y = 0; y < result.NumY; ++y)
					{
						bool solid = false, empty = false;
						for (var sz = z * dz; sz < (z + 1) * dz && !(solid && empty); ++sz)
						{
							for (var sx = x * dx; sx < (x + 1) * dx && !(solid && empty); ++sx)
							{
								var offset = VoxelToIndex(sx, y * dy, sz) >> 3;
								ScanRunOrAnd(bytes.Slice(offset, bytesPerRun), ref solid, ref empty);
							}
						}
						var dest = result.VoxelToIndex(x, y, z);
						result.Contents[dest] = solid;
						result.Contents[dest + 1] = empty;
					}
				}
			}
			return result;
		}

		var shiftX = BitOperations.Log2((uint)dx);
		var shiftY = BitOperations.Log2((uint)dy);
		var shiftZ = BitOperations.Log2((uint)dz);
		var idx = 0;
		for (var z = 0; z < NumZ; ++z)
		{
			for (var x = 0; x < NumX; ++x)
			{
				for (var y = 0; y < NumY; ++y, idx += NumW)
				{
					var (solid, empty) = Get(idx);
					var resIndex = result.VoxelToIndex(x >> shiftX, y >> shiftY, z >> shiftZ);
					result.Contents[resIndex] |= solid;
					result.Contents[resIndex + 1] |= empty;
				}
			}
		}
		return result;
	}

	private static void AccumulateOrAnd(Span<byte> anyOne, Span<byte> allOne, ReadOnlySpan<byte> src)
	{
		var n = (nuint)src.Length;
		ref var orRef = ref MemoryMarshal.GetReference(anyOne);
		ref var andRef = ref MemoryMarshal.GetReference(allOne);
		ref var srcRef = ref MemoryMarshal.GetReference(src);
		nuint i = 0;

		if (Vector512.IsHardwareAccelerated)
		{
			for (; i + 64 <= n; i += 64)
			{
				var v = Vector512.LoadUnsafe(ref srcRef, i);
				Vector512.StoreUnsafe(Vector512.LoadUnsafe(ref orRef, i) | v, ref orRef, i);
				Vector512.StoreUnsafe(Vector512.LoadUnsafe(ref andRef, i) & v, ref andRef, i);
			}
		}

		if (Vector256.IsHardwareAccelerated)
		{
			for (; i + 32 <= n; i += 32)
			{
				var v = Vector256.LoadUnsafe(ref srcRef, i);
				Vector256.StoreUnsafe(Vector256.LoadUnsafe(ref orRef, i) | v, ref orRef, i);
				Vector256.StoreUnsafe(Vector256.LoadUnsafe(ref andRef, i) & v, ref andRef, i);
			}
		}

		if (Vector128.IsHardwareAccelerated)
		{
			for (; i + 16 <= n; i += 16)
			{
				var v = Vector128.LoadUnsafe(ref srcRef, i);
				Vector128.StoreUnsafe(Vector128.LoadUnsafe(ref orRef, i) | v, ref orRef, i);
				Vector128.StoreUnsafe(Vector128.LoadUnsafe(ref andRef, i) & v, ref andRef, i);
			}
		}

		for (; i + 8 <= n; i += 8)
		{
			var v = Unsafe.As<byte, ulong>(ref Unsafe.Add(ref srcRef, i));
			Unsafe.As<byte, ulong>(ref Unsafe.Add(ref orRef, i)) |= v;
			Unsafe.As<byte, ulong>(ref Unsafe.Add(ref andRef, i)) &= v;
		}

		for (; i < n; ++i)
		{
			var v = Unsafe.Add(ref srcRef, i);
			Unsafe.Add(ref orRef, i) |= v;
			Unsafe.Add(ref andRef, i) &= v;
		}
	}

	private static void ScanRunOrAnd(ReadOnlySpan<byte> src, ref bool solid, ref bool empty)
	{
		var n = (nuint)src.Length;
		ref var srcRef = ref MemoryMarshal.GetReference(src);
		nuint i = 0;

		if (Vector512.IsHardwareAccelerated && n >= 64)
		{
			var anyOne = Vector512<byte>.Zero;
			var allOne = Vector512.Create(byte.MaxValue);
			for (; i + 64 <= n; i += 64)
			{
				var v = Vector512.LoadUnsafe(ref srcRef, i);
				anyOne |= v;
				allOne &= v;
			}
			if (anyOne != Vector512<byte>.Zero)
			{
				solid = true;
			}

			if (allOne != Vector512.Create(byte.MaxValue))
			{
				empty = true;
			}

			if (solid && empty)
			{
				return;
			}
		}

		if (Vector256.IsHardwareAccelerated && n - i >= 32)
		{
			var anyOne = Vector256<byte>.Zero;
			var allOne = Vector256.Create(byte.MaxValue);
			for (; i + 32 <= n; i += 32)
			{
				var v = Vector256.LoadUnsafe(ref srcRef, i);
				anyOne |= v;
				allOne &= v;
			}
			if (anyOne != Vector256<byte>.Zero)
			{
				solid = true;
			}

			if (allOne != Vector256.Create(byte.MaxValue))
			{
				empty = true;
			}

			if (solid && empty)
			{
				return;
			}
		}

		if (Vector128.IsHardwareAccelerated && n - i >= 16)
		{
			var anyOne = Vector128<byte>.Zero;
			var allOne = Vector128.Create(byte.MaxValue);
			for (; i + 16 <= n; i += 16)
			{
				var v = Vector128.LoadUnsafe(ref srcRef, i);
				anyOne |= v;
				allOne &= v;
			}
			if (anyOne != Vector128<byte>.Zero)
			{
				solid = true;
			}

			if (allOne != Vector128.Create(byte.MaxValue))
			{
				empty = true;
			}

			if (solid && empty)
			{
				return;
			}
		}

		for (; i + 8 <= n; i += 8)
		{
			var v = Unsafe.As<byte, ulong>(ref Unsafe.Add(ref srcRef, i));
			if (v != 0)
			{
				solid = true;
			}

			if (v != ulong.MaxValue)
			{
				empty = true;
			}

			if (solid && empty)
			{
				return;
			}
		}

		for (; i < n; ++i)
		{
			var v = Unsafe.Add(ref srcRef, i);
			if (v != 0)
			{
				solid = true;
			}

			if (v != byte.MaxValue)
			{
				empty = true;
			}
		}
	}
}
