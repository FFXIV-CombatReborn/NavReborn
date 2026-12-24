using NavReborn.Core.Mesh;
using NavReborn.Core.Utils;
using System;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace NavReborn.Core.Query;

// this is all stolen from vbm - utility for working with 2d 1bpp bitmaps
// some notes:
// - supports only BITMAPINFOHEADER (could've been BITMAPCOREHEADER, but bottom-up bitmaps don't make sense with FF coordinate system)
// - supports only 1bpp bitmaps without compression; per bitmap spec, first pixel is highest bit, etc.
// - supports only top-down bitmaps (with negative height)
// - horizontal/vertical resolution is equal and is 'pixels per 1024 world units'
// - per bitmap spec, rows are padded to 4 byte alignment
public sealed class NavmeshBitmap
{
	[StructLayout(LayoutKind.Explicit, Size = 14)]
	public struct FileHeader
	{
		[FieldOffset(0)] public ushort Type; // 0x4D42 'BM'
		[FieldOffset(2)] public int Size; // size of the file in bytes
		[FieldOffset(6)] public uint Reserved;
		[FieldOffset(10)] public int OffBits; // offset from this to pixel data
	}

	[StructLayout(LayoutKind.Sequential, Pack = 1)]
	private struct BitmapInfoHeader
	{
		public uint biSize;
		public int biWidth;
		public int biHeight;
		public ushort biPlanes;
		public ushort biBitCount;
		public uint biCompression;
		public uint biSizeImage;
		public int biXPelsPerMeter;
		public int biYPelsPerMeter;
		public uint biClrUsed;
		public uint biClrImportant;
	}
	public const ushort Magic = 0x4D42;

	public readonly float PixelSize;
	public readonly float Resolution;
	public readonly Vector3 MinBounds;
	public readonly Vector3 MaxBounds;
	public readonly int Width;
	public readonly int Height;
	public readonly int BytesPerRow;
	public readonly byte[] Pixels; // 1 if unwalkable

	public int CoordToIndex(int x, int y)
	{
		return y * BytesPerRow + (x >> 3);
	}

	public byte CoordToMask(int x)
	{
		return (byte)(0x80u >> (x & 7));
	}

	public ref byte ByteAt(int x, int y)
	{
		return ref Pixels[CoordToIndex(x, y)];
	}

	public bool this[int x, int y]
	{
		get => (ByteAt(x, y) & CoordToMask(x)) != 0;
		set
		{
			if (value)
			{
				ByteAt(x, y) |= CoordToMask(x);
			}
			else
			{
				ByteAt(x, y) &= (byte)~CoordToMask(x);
			}
		}
	}

	// note: pixelSize should be power-of-2
	public NavmeshBitmap(Vector3 min, Vector3 max, float pixelSize)
	{
		if (!float.IsFinite(pixelSize) || pixelSize <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(pixelSize));
		}

		PixelSize = pixelSize;
		Resolution = 1.0f / pixelSize;
		var minCell = (min * Resolution).Floor();
		var maxCell = (max * Resolution).Ceiling();
		MinBounds = minCell * PixelSize;
		MaxBounds = maxCell * PixelSize;
		Width = checked((int)(maxCell.X - minCell.X));
		Height = checked((int)(maxCell.Z - minCell.Z));
		if (Width <= 0 || Height <= 0)
		{
			throw new ArgumentException("Bitmap bounds must enclose at least one pixel.");
		}

		BytesPerRow = checked(Width + 31) >> 5 << 2;
		Pixels = new byte[checked(Height * BytesPerRow)];
		Array.Fill(Pixels, (byte)0xFF);
	}

	internal NavmeshBitmap(Vector3 center, int size, float pixelSize, float halfHeight)
		: this(Vector3.Zero, new Vector3(size * pixelSize), pixelSize)
	{
		var extent = new Vector3(size * pixelSize * 0.5f, halfHeight, size * pixelSize * 0.5f);
		MinBounds = center - extent;
		MaxBounds = center + extent;
	}

	public void Save(string filename)
	{
		var intRes = (int)(1024 * Resolution);
		using var fstream = new FileStream(filename, FileMode.Create, FileAccess.Write, FileShare.Read);
		var headerSize = Marshal.SizeOf<FileHeader>() + Marshal.SizeOf<BitmapInfoHeader>() + 2 * Marshal.SizeOf<uint>();
		WriteStruct(fstream, new FileHeader() { Type = Magic, Size = headerSize + Pixels.Length, OffBits = headerSize });
		WriteStruct(fstream, new BitmapInfoHeader() { biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(), biWidth = Width, biHeight = -Height, biPlanes = 1, biBitCount = 1, biXPelsPerMeter = intRes, biYPelsPerMeter = intRes });
		WriteStruct(fstream, 0u);
		WriteStruct(fstream, 0xffff7f00u);
		fstream.Write(Pixels);
	}

	public void RasterizePolygon(NavMesh mesh, long poly)
	{
		mesh.GetTileAndPolyByRefUnsafe(poly, out var t, out var polyIdx);
		RasterizePolygon(t, polyIdx);
	}

	public void RasterizePolygon(NavTile tile, int polyIdx)
	{
		var data = tile.Data!;
		ref readonly var poly = ref data.Polys[polyIdx];
		if (poly.VertCount < 3)
		{
			return;
		}
		Vector3 min = new(float.MaxValue), max = new(float.MinValue);
		Span<Vector2> verts = stackalloc Vector2[poly.VertCount];
		for (var i = 0; i < poly.VertCount; ++i)
		{
			var v = GetVertex(tile, data.PolyVerts[poly.DataOffset + i]);
			min = Vector3.Min(min, v);
			max = Vector3.Max(max, v);
			verts[i] = new(v.X, v.Z);
		}
		Rasterize(verts, min, max);
	}

	public void RasterizeBounded(NavMesh mesh, long poly, Vector3 min, Vector3 max)
	{
		mesh.GetTileAndPolyByRefUnsafe(poly, out var tile, out var index);
		RasterizeBounded(tile, index, min, max);
	}

	internal bool RasterizeBounded(NavTile tile, int index, Vector3 min, Vector3 max)
	{
		var intersects = false;
		var surface = new NavSurface(tile.Data!, index);
		Span<Vector3> points = stackalloc Vector3[9];
		Span<Vector2> verts = stackalloc Vector2[9];
		for (var i = 0; i < surface.Count; ++i)
		{
			var count = surface.Clip(i, min, max, points);
			if (count < 3)
			{
				continue;
			}
			var low = points[0];
			var high = points[0];
			for (var j = 0; j < count; ++j)
			{
				low = Vector3.Min(low, points[j]);
				high = Vector3.Max(high, points[j]);
				verts[j] = new(points[j].X, points[j].Z);
			}
			if (high.X > low.X && high.Z > low.Z)
			{
				intersects = true;
				Rasterize(verts[..count], low, high);
			}
		}
		return intersects;
	}

	private void Rasterize(ReadOnlySpan<Vector2> verts, Vector3 min, Vector3 max)
	{
		if (min.Y > MaxBounds.Y || max.Y < MinBounds.Y || min.X > MaxBounds.X || max.X < MinBounds.X || min.Z > MaxBounds.Z || max.Z < MinBounds.Z)
		{
			return; // polygon fully outside vertical or horizontal bounds
		}

		Span<Vector2> edges = stackalloc Vector2[verts.Length];
		edges[0] = verts[^1] - verts[0];
		for (var i = 1; i < verts.Length; ++i)
		{
			edges[i] = verts[i - 1] - verts[i];
		}

		var x0 = Math.Clamp((int)MathF.Floor((min.X - MinBounds.X) * Resolution), 0, Width - 1);
		var z0 = Math.Clamp((int)MathF.Floor((min.Z - MinBounds.Z) * Resolution), 0, Height - 1);
		var x1 = Math.Clamp((int)MathF.Ceiling((max.X - MinBounds.X) * Resolution), 0, Width - 1);
		var z1 = Math.Clamp((int)MathF.Ceiling((max.Z - MinBounds.Z) * Resolution), 0, Height - 1);
		Vector2 cz = new(MinBounds.X + (x0 + 0.5f) * PixelSize, MinBounds.Z + (z0 + 0.5f) * PixelSize);
		for (var z = z0; z <= z1; ++z)
		{
			var cx = cz;
			for (var x = x0; x <= x1; ++x)
			{
				var inside = PointInPolygon(verts, edges, cx);
				if (inside)
				{
					this[x, z] = false;
				}

				cx.X += PixelSize;
			}
			cz.Y += PixelSize;
		}
	}

	public static Vector3 GetVertex(NavTile tile, int i)
	{
		return tile.Data!.Verts[i];
	}

	private static float Cross(Vector2 a, Vector2 b)
	{
		return a.X * b.Y - a.Y * b.X;
	}

	private static bool PointInPolygon(ReadOnlySpan<Vector2> verts, ReadOnlySpan<Vector2> edges, Vector2 p)
	{
		float orient = 0;
		for (var i = 0; i < verts.Length; ++i)
		{
			var cur = Cross(p - verts[i], edges[i]);
			if (orient == 0)
			{
				orient = cur;
			}
			else if ((cur > 0 && orient < 0) || (cur < 0 && orient > 0))
			{
				return false;
			}
		}
		return true;
	}

	public static unsafe void WriteStruct<T>(Stream stream, in T value) where T : unmanaged
	{
		fixed (T* ptr = &value)
		{
			stream.Write(new(ptr, sizeof(T)));
		}
	}
}
