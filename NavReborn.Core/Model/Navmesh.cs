using NavReborn.Core.Mesh;
using NavReborn.Core.Volume;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace NavReborn.Core;

// full set of data needed for navigation in the zone
public record class Navmesh(int CustomizationVersion, NavMesh Mesh, VoxelMap? Volume)
{
	public static readonly uint Magic = 0x444D564E; // 'NVMD'
	public static readonly uint Version = 27;
	public const int FLAG_UNREACHABLE = 0x10;
	public readonly List<(Vector3 Start, Vector3 End)> Links = []; // not serialized! actual links are added directly to the NavMesh, this field exists for visualization purposes

	[Flags]
	public enum AreaId
	{
		None = 0,
		Warp = 0x01, // direct teleportation, i.e. aetheryte (not implemented)
		ClientPath = 0x02, // predefined path activated by walking into a triggerbox (e.g. cosmoliner, some transitions in dungeons, etc)
		Shortcut = 0x04, // regular shortcut followed at normal movement speed, faster due to a shorter overall path (e.g. dropping down from a ledge or walking through a gap that recast thinks is too narrow)

		Endpoint = 0x10, // these need to be marked for FollowPath logic and heuristic purposes
		ClientPathEnd = ClientPath | Endpoint,

		Default = 0x3F
	}

	// throws an exception on failure
	public static Navmesh Deserialize(BinaryReader reader, int expectedCustomizationVersion)
	{
		using var cache = new CacheReader(reader, expectedCustomizationVersion);
		return cache.ReadRemaining();
	}

	public static bool ReadHeader(BinaryReader reader, int expectedCustomizationVersion) =>
		reader.ReadUInt32() == Magic && reader.ReadUInt32() == Version && reader.ReadInt32() == expectedCustomizationVersion;

	public sealed class CacheReader : IDisposable
	{
		private readonly BinaryReader _reader;
		private readonly int _levels;
		public Navmesh Ground { get; }
		public bool HasVolume => _levels != 0;

		public CacheReader(BinaryReader reader, int expectedCustomizationVersion)
		{
			if (!ReadHeader(reader, expectedCustomizationVersion))
			{
				throw new InvalidDataException("Outdated navmesh cache");
			}

			_reader = new(new BufferedStream(new BrotliStream(reader.BaseStream, CompressionMode.Decompress, true), 65536));
			try
			{
				Ground = new(expectedCustomizationVersion, DeserializeMesh(_reader), null);
				_levels = _reader.ReadInt32();
				if (_levels is not (0 or 3))
				{
					throw new InvalidDataException("Invalid voxel hierarchy");
				}
			}
			catch
			{
				_reader.Dispose();
				throw;
			}
		}

		public Navmesh ReadRemaining(CancellationToken cancel = default)
		{
			if (!HasVolume)
			{
				return Ground;
			}

			var volume = DeserializeVolume(_reader, _levels, cancel);
			_ = volume.Regions;
			return Ground with { Volume = volume };
		}

		public void Dispose() => _reader.Dispose();
	}

	public void Serialize(BinaryWriter writer)
	{
		writer.Write(Magic);
		writer.Write(Version);
		writer.Write(CustomizationVersion);

		using var compressedWriter = new BinaryWriter(new BufferedStream(new BrotliStream(writer.BaseStream, CompressionLevel.Fastest, true), 65536));
		SerializeMesh(compressedWriter, Mesh);
		SerializeVolume(compressedWriter, Volume);
	}

	private static int ReadCount(BinaryReader reader, int maximum, string field, int minimum = 0)
	{
		var count = reader.ReadInt32();
		if (count < minimum || count > maximum)
		{
			throw new InvalidDataException($"Invalid {field} count {count}.");
		}
		return count;
	}

	private static NavMesh DeserializeMesh(BinaryReader reader)
	{
		const int tileLimit = 32 * 32;
		var numTiles = ReadCount(reader, tileLimit, "tile");
		var opts = DeserializeMeshParams(reader);
		if (opts.MaxTiles < numTiles || opts.MaxTiles is < 1 or > tileLimit
			|| opts.MaxPolys < 1 || opts.MaxPolys > 1 << NavMesh.PolyBits
			|| !float.IsFinite(opts.TileWidth) || opts.TileWidth <= 0 || !float.IsFinite(opts.TileHeight) || opts.TileHeight <= 0)
		{
			throw new InvalidDataException("Invalid mesh dimensions.");
		}
		var maxVerts = ReadCount(reader, byte.MaxValue, "vertices per polygon", 3);
		var result = new NavMesh(opts, maxVerts);
		for (var i = 0; i < numTiles; ++i)
		{
			var tileRef = reader.ReadInt64();
			var tile = DeserializeMeshTile(reader, maxVerts);
			result.AddTile(tile, 0, tileRef);
		}
		return result;
	}

	private static void SerializeMesh(BinaryWriter writer, NavMesh mesh)
	{
		writer.Write(mesh.GetTileCount());
		SerializeMeshParams(writer, mesh.GetParams());
		writer.Write(mesh.GetMaxVertsPerPoly());

		for (var i = 0; i < mesh.GetMaxTiles(); ++i)
		{
			var tile = mesh.GetTile(i);
			if (tile.Data == null)
			{
				continue;
			}

			writer.Write(NavMesh.GetTileRef(tile));
			SerializeMeshTile(writer, tile.Data);
		}
	}

	private static NavMeshParams DeserializeMeshParams(BinaryReader reader)
	{
		return new()
		{
			Origin = DeserializeVector3(reader),
			TileWidth = reader.ReadSingle(),
			TileHeight = reader.ReadSingle(),
			MaxTiles = reader.ReadInt32(),
			MaxPolys = reader.ReadInt32()
		};
	}

	private static void SerializeMeshParams(BinaryWriter writer, in NavMeshParams opt)
	{
		SerializeVector3(writer, opt.Origin);
		writer.Write(opt.TileWidth);
		writer.Write(opt.TileHeight);
		writer.Write(opt.MaxTiles);
		writer.Write(opt.MaxPolys);
	}

	private static NavTileData DeserializeMeshTile(BinaryReader reader, int maxVerts)
	{
		var header = new NavTileHeader
		{
			X = reader.ReadInt32(),
			Y = reader.ReadInt32(),
			Layer = reader.ReadInt32(),
			UserId = reader.ReadInt32(),
			WalkableHeight = reader.ReadSingle(),
			WalkableRadius = reader.ReadSingle(),
			WalkableClimb = reader.ReadSingle(),
			BoundsMin = DeserializeVector3(reader),
			BoundsMax = DeserializeVector3(reader),
			VertCount = ReadCount(reader, ushort.MaxValue, "vertex")
		};

		var verts = new Vector3[header.VertCount];
		ReadArray<Vector3>(reader, verts);

		header.PolyCount = ReadCount(reader, ushort.MaxValue, "polygon");
		var polys = new NavPoly[header.PolyCount];
		ReadArray<NavPoly>(reader, polys);

		var polyStoreLen = ReadCount(reader, header.PolyCount * maxVerts, "polygon index");
		foreach (ref readonly var poly in polys.AsSpan())
		{
			if (poly.VertCount > maxVerts || poly.VertCount < (poly.IsOffMesh ? 1 : 3)
				|| poly.DataOffset < 0 || poly.DataOffset > polyStoreLen - poly.VertCount)
			{
				throw new InvalidDataException("Invalid polygon layout.");
			}
		}
		var polyVerts = new ushort[polyStoreLen];
		var polyNeis = new ushort[polyStoreLen];
		ReadArray<ushort>(reader, polyVerts);
		ReadArray<ushort>(reader, polyNeis);
		for (var i = 0; i < polyStoreLen; ++i)
		{
			if (polyVerts[i] >= header.VertCount || ((polyNeis[i] & NavMesh.ExtLink) == 0 && polyNeis[i] > header.PolyCount))
			{
				throw new InvalidDataException("Invalid polygon index.");
			}
		}

		header.DetailMeshCount = ReadCount(reader, header.PolyCount, "detail mesh");
		var detailMeshes = new NavPolyDetail[header.DetailMeshCount];
		ReadArray<NavPolyDetail>(reader, detailMeshes);

		var vertexCount = 0;
		var triangleCount = 0;
		foreach (ref readonly var detail in detailMeshes.AsSpan())
		{
			if (detail.VertBase != vertexCount || detail.TriBase != triangleCount)
			{
				throw new InvalidDataException("Invalid detail mesh layout.");
			}
			vertexCount += detail.VertCount;
			triangleCount += detail.TriCount;
		}
		header.DetailVertCount = ReadCount(reader, vertexCount, "detail vertex", vertexCount);
		var detailVerts = new Vector3[header.DetailVertCount];
		ReadArray<Vector3>(reader, detailVerts);

		header.DetailTriCount = ReadCount(reader, triangleCount, "detail triangle", triangleCount);
		var detailTris = new NavDetailTri[header.DetailTriCount];
		ReadArray<NavDetailTri>(reader, detailTris);

		header.BvQuantFactor = reader.ReadSingle();
		header.BvNodeCount = ReadCount(reader, header.PolyCount * 2, "bounding volume node");
		var bvTree = new NavBVNode[header.BvNodeCount];
		ReadArray<NavBVNode>(reader, bvTree);
		for (var i = 0; i < bvTree.Length; ++i)
		{
			if (bvTree[i].Index >= header.PolyCount || bvTree[i].Index < i - bvTree.Length)
			{
				throw new InvalidDataException("Invalid bounding volume node.");
			}
		}

		header.OffMeshBase = ReadCount(reader, header.PolyCount, "off-mesh base");
		header.OffMeshConCount = ReadCount(reader, header.PolyCount - header.OffMeshBase, "off-mesh connection");
		var offMeshCons = new NavOffMeshConnection[header.OffMeshConCount];
		ReadArray<NavOffMeshConnection>(reader, offMeshCons);
		foreach (ref readonly var connection in offMeshCons.AsSpan())
		{
			if (connection.Poly >= polys.Length || !polys[connection.Poly].IsOffMesh || polys[connection.Poly].VertCount != 2)
			{
				throw new InvalidDataException("Invalid off-mesh connection.");
			}
		}

		return new NavTileData
		{
			Header = header,
			Verts = verts,
			Polys = polys,
			PolyVerts = polyVerts,
			PolyNeis = polyNeis,
			DetailMeshes = detailMeshes,
			DetailVerts = detailVerts,
			DetailTris = detailTris,
			BvTree = bvTree,
			OffMeshCons = offMeshCons
		};
	}

	private static void SerializeMeshTile(BinaryWriter writer, NavTileData tile)
	{
		ref readonly var h = ref tile.Header;
		writer.Write(h.X);
		writer.Write(h.Y);
		writer.Write(h.Layer);
		writer.Write(h.UserId);
		writer.Write(h.WalkableHeight);
		writer.Write(h.WalkableRadius);
		writer.Write(h.WalkableClimb);
		SerializeBounds(writer, h.BoundsMin, h.BoundsMax);

		writer.Write(h.VertCount);
		WriteArray<Vector3>(writer, tile.Verts.AsSpan(0, h.VertCount));

		writer.Write(h.PolyCount);
		WriteArray<NavPoly>(writer, tile.Polys.AsSpan(0, h.PolyCount));

		writer.Write(tile.PolyVerts.Length);
		WriteArray<ushort>(writer, tile.PolyVerts);
		WriteArray<ushort>(writer, tile.PolyNeis);

		writer.Write(h.DetailMeshCount);
		WriteArray<NavPolyDetail>(writer, tile.DetailMeshes.AsSpan(0, h.DetailMeshCount));

		writer.Write(h.DetailVertCount);
		WriteArray<Vector3>(writer, tile.DetailVerts.AsSpan(0, h.DetailVertCount));

		writer.Write(h.DetailTriCount);
		WriteArray<NavDetailTri>(writer, tile.DetailTris.AsSpan(0, h.DetailTriCount));

		writer.Write(h.BvQuantFactor);
		writer.Write(h.BvNodeCount);
		WriteArray<NavBVNode>(writer, tile.BvTree.AsSpan(0, h.BvNodeCount));

		writer.Write(h.OffMeshBase);
		writer.Write(h.OffMeshConCount);
		WriteArray<NavOffMeshConnection>(writer, tile.OffMeshCons.AsSpan(0, h.OffMeshConCount));
	}

	// raw little-endian element data, identical to writing the elements one by one with BinaryWriter
	private static void ReadArray<T>(BinaryReader reader, Span<T> dest) where T : unmanaged
	{
		reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(dest));
	}

	private static void WriteArray<T>(BinaryWriter writer, ReadOnlySpan<T> src) where T : unmanaged
	{
		writer.Write(MemoryMarshal.AsBytes(src));
	}

	private static VoxelMap DeserializeVolume(BinaryReader reader, int numLevels, CancellationToken cancel)
	{
		var tilesPerLevel = new int[numLevels];
		foreach (ref var l in tilesPerLevel.AsSpan())
		{
			l = reader.ReadInt32();
			if (!BitOperations.IsPow2(l) || l > 32)
			{
				throw new InvalidDataException("Invalid voxel dimensions");
			}
		}

		var (min, max) = DeserializeBounds(reader);
		var volume = new VoxelMap(min, max, tilesPerLevel);
		DeserializeVolumeTile(reader, volume.RootTile, cancel);
		return volume;
	}

	private static void SerializeVolume(BinaryWriter writer, VoxelMap? volume)
	{
		if (volume == null)
		{
			writer.Write(0); // 0 levels;
			return;
		}

		writer.Write(volume.Levels.Length);
		foreach (ref var l in volume.Levels.AsSpan())
		{
			writer.Write(l.NumCellsX); // note: current assumption is that all dimensions are identical
		}

		SerializeBounds(writer, volume.RootTile.BoundsMin, volume.RootTile.BoundsMax);
		SerializeVolumeTile(writer, volume.RootTile);
	}

	private static void DeserializeVolumeTile(BinaryReader reader, VoxelMap.Tile tile, CancellationToken cancel)
	{
		cancel.ThrowIfCancellationRequested();
		if (tile.LevelDesc.IsPacked)
		{
			reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(tile.SolidBits.AsSpan())[..(tile.LevelDesc.NumCellsTotal / 8)]);
			return;
		}

		var cells = tile.Contents.AsSpan();
		ReadArray<ushort>(reader, cells);
		var numSubtiles = ReadCount(reader, Math.Min(cells.Length, VoxelMap.VoxelIdMask), "voxel subdivision");
		if (numSubtiles > 0 && tile.Level + 1 >= tile.Owner.Levels.Length)
		{
			throw new InvalidDataException("Invalid voxel subdivision depth.");
		}
		foreach (var cell in cells)
		{
			if ((cell & VoxelMap.VoxelOccupiedBit) != 0 && cell != ushort.MaxValue && (cell & VoxelMap.VoxelIdMask) >= numSubtiles)
			{
				throw new InvalidDataException("Invalid voxel subdivision index.");
			}
		}
		if (numSubtiles > 0)
		{
			tile.Subdivision.Capacity = numSubtiles;
		}
		for (var i = 0; i < numSubtiles; ++i)
		{
			var (min, max) = DeserializeBounds(reader);
			var subTile = new VoxelMap.Tile(tile.Owner, min, max, tile.Level + 1);
			DeserializeVolumeTile(reader, subTile, cancel);
			tile.Subdivision.Add(subTile);
		}
	}

	private static void SerializeVolumeTile(BinaryWriter writer, VoxelMap.Tile tile)
	{
		if (tile.LevelDesc.IsPacked)
		{
			writer.Write(MemoryMarshal.AsBytes(tile.SolidBits.AsSpan())[..(tile.LevelDesc.NumCellsTotal / 8)]);
			return;
		}

		var cells = tile.Contents.AsSpan();
		WriteArray<ushort>(writer, cells);
		writer.Write(tile.Subdivision.Count);
		foreach (var sub in tile.Subdivision)
		{
			SerializeBounds(writer, sub.BoundsMin, sub.BoundsMax);
			SerializeVolumeTile(writer, sub);
		}
	}

	private static (Vector3 min, Vector3 max) DeserializeBounds(BinaryReader reader)
	{
		return (DeserializeVector3(reader), DeserializeVector3(reader));
	}

	private static void SerializeBounds(BinaryWriter writer, Vector3 min, Vector3 max)
	{
		SerializeVector3(writer, min);
		SerializeVector3(writer, max);
	}

	private static Vector3 DeserializeVector3(BinaryReader reader)
	{
		return new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
	}

	private static void SerializeVector3(BinaryWriter writer, Vector3 v)
	{
		writer.Write(v.X);
		writer.Write(v.Y);
		writer.Write(v.Z);
	}
}
