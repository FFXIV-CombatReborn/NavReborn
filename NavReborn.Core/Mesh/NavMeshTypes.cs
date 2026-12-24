using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NavReborn.Core.Mesh;

public struct NavMeshParams
{
	public Vector3 Origin;
	public float TileWidth;
	public float TileHeight;
	public int MaxTiles;
	public int MaxPolys;
}

public struct NavTileHeader
{
	public int X;
	public int Y;
	public int Layer;
	public int UserId;
	public float WalkableHeight;
	public float WalkableRadius;
	public float WalkableClimb;
	public Vector3 BoundsMin;
	public Vector3 BoundsMax;
	public float BvQuantFactor;
	public int VertCount;
	public int PolyCount;
	public int DetailMeshCount;
	public int DetailVertCount;
	public int DetailTriCount;
	public int BvNodeCount;
	public int OffMeshBase;
	public int OffMeshConCount;
}

public struct NavPoly
{
	public const byte PolyTypeGround = 0;
	public const byte PolyTypeOffMesh = 1;

	public int DataOffset; // offset into NavTileData.PolyVerts and NavTileData.PolyNeis
	public ushort Flags;
	public byte VertCount;
	public byte AreaAndType;

	public readonly int Area => AreaAndType & 0x3F;
	public readonly byte PolyType => (byte)(AreaAndType >> 6);
	public readonly bool IsOffMesh => (AreaAndType >> 6) == PolyTypeOffMesh;

	public void SetArea(int area) => AreaAndType = (byte)((AreaAndType & 0xC0) | (area & 0x3F));
	public void SetPolyType(byte type) => AreaAndType = (byte)((AreaAndType & 0x3F) | (type << 6));
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct NavPolyDetail
{
	public int VertBase;
	public int TriBase;
	public byte VertCount;
	public byte TriCount;

	public NavPolyDetail(int vertBase, int triBase, byte vertCount, byte triCount)
	{
		VertBase = vertBase;
		TriBase = triBase;
		VertCount = vertCount;
		TriCount = triCount;
	}
}

public struct NavDetailTri
{
	public const byte EdgeBoundary = 0x01;

	public byte V0;
	public byte V1;
	public byte V2;
	public byte Flags;

	public NavDetailTri(byte v0, byte v1, byte v2, byte flags)
	{
		V0 = v0;
		V1 = v1;
		V2 = v2;
		Flags = flags;
	}

	public readonly byte GetVertexIndex(int corner) => corner switch
	{
		0 => V0,
		1 => V1,
		_ => V2
	};

	public readonly int GetEdgeFlags(int edge) => (Flags >> (edge * 2)) & 0x3;
}

[InlineArray(3)]
public struct NavInt3
{
	private int _element0;
}

public struct NavBVNode
{
	public NavInt3 BMin;
	public NavInt3 BMax;
	public int Index;
}

public struct NavLink
{
	public long Ref;
	public int Next;
	public byte Edge;
	public byte Side;
	public byte BMin;
	public byte BMax;
}

public struct NavOffMeshConnection
{
	public Vector3 Start;
	public Vector3 End;
	public float Radius;
	public ushort Poly;
	public byte Flags;
	public byte Side;
	public int UserId;
}

public sealed class NavTileData
{
	public NavTileHeader Header;
	public Vector3[] Verts = [];
	public NavPoly[] Polys = [];
	public ushort[] PolyVerts = [];
	public ushort[] PolyNeis = [];
	public NavPolyDetail[] DetailMeshes = [];
	public Vector3[] DetailVerts = [];
	public NavDetailTri[] DetailTris = [];
	public NavBVNode[] BvTree = [];
	public NavOffMeshConnection[] OffMeshCons = [];
}

internal readonly record struct NavBorderEdge(int Poly, int Edge, int Side);

public sealed class NavTile(int index)
{
	public readonly int Index = index;
	public int Salt = 1;
	public int Flags;
	public NavTileData? Data;
	public int[] PolyLinks = [];
	public readonly List<NavLink> Links = [];
	internal readonly List<NavBorderEdge> BorderEdges = [];

	// invalidated if Links grows; re-acquire after AllocLink
	public ref NavLink Link(int idx) => ref CollectionsMarshal.AsSpan(Links)[idx];
}

public sealed class NavTileCreateParams
{
	public struct OffMeshInput
	{
		public Vector3 Start;
		public Vector3 End;
		public float Radius;
		public bool Bidirectional;
		public ushort Flags;
		public byte Area;
		public int UserId;
	}

	public int[]? Verts;
	public int VertCount;
	public int[]? Polys;
	public int[]? PolyFlags;
	public int[]? PolyAreas;
	public int PolyCount;
	public int Nvp;

	public int[]? DetailMeshes;
	public float[]? DetailVerts;
	public int DetailVertsCount;
	public int[]? DetailTris;
	public int DetailTriCount;

	public int TileX;
	public int TileZ;
	public int TileLayer;
	public int UserId;
	public Vector3 BMin;
	public Vector3 BMax;
	public float WalkableHeight;
	public float WalkableRadius;
	public float WalkableClimb;
	public float Cs;
	public float Ch;
	public bool BuildBvTree;

	public readonly List<OffMeshInput> OffMeshCons = [];
}

public readonly record struct StraightPathPoint(Vector3 Pos, long PolyRef, bool IsOffMesh);
