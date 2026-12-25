using DotRecast.Recast;
using NavReborn.Core.Mesh;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace NavReborn.Core.Build;

public struct BuildMatrix4x3
{
	public Vector3 Row0;
	public Vector3 Row1;
	public Vector3 Row2;
	public Vector3 Row3;

	public readonly Vector3 TransformCoordinate(Vector3 v)
	{
		return new(
			v.X * Row0.X + v.Y * Row1.X + v.Z * Row2.X + Row3.X,
			v.X * Row0.Y + v.Y * Row1.Y + v.Z * Row2.Y + Row3.Y,
			v.X * Row0.Z + v.Y * Row1.Z + v.Z * Row2.Z + Row3.Z
		);
	}
}

public struct BuildAABB
{
	public Vector3 Min;
	public Vector3 Max;
}

[Flags]
public enum BuildMeshType
{
	None = 0,
	Terrain = 1 << 0,
	FileMesh = 1 << 1,
	CylinderMesh = 1 << 2,
	AnalyticShape = 1 << 3,
	AnalyticPlane = 1 << 4
}

[Flags]
public enum BuildPrimitiveFlags
{
	None = 0,
	ForceUnwalkable = 1 << 0,
	FlyThrough = 1 << 1,
	Unlandable = 1 << 2,
	ForceWalkable = 1 << 3,
	Fishable = 1 << 4,
}

[StructLayout(LayoutKind.Sequential)]
public record struct BuildPrimitive(int V1, int V2, int V3, BuildPrimitiveFlags Flags);

public record struct BuildOffMeshLink(Vector3 Start, Vector3 End, float Radius, bool Bidirectional, int UserId);

public static class CreateParamsExtensions
{
	public static void AddOffMeshConnection(this NavTileCreateParams config, Vector3 ptA, Vector3 ptB, float radius = 0.5f, bool bidirectional = false, int userID = 0)
	{
		bool insideTile(Vector3 p) => p.X >= config.BMin.X && p.Y >= config.BMin.Y && p.Z >= config.BMin.Z && p.X < config.BMax.X && p.Y <= config.BMax.Y && p.Z < config.BMax.Z;

		if (!insideTile(ptA))
		{
			return;
		}

		config.OffMeshCons.Add(new NavTileCreateParams.OffMeshInput
		{
			Start = ptA,
			End = ptB,
			Radius = radius,
			Bidirectional = bidirectional,
			Flags = 1,
			Area = (byte)RcConstants.RC_WALKABLE_AREA,
			UserId = userID
		});
	}
}

public sealed class BuildMeshPart
{
	public Vector3[] Vertices = [];
	public BuildPrimitive[] Primitives = [];
	public float[]? VertsX;
	public float[]? VertsY;
	public float[]? VertsZ;

	public void PrepareSoA()
	{
		var count = Vertices.Length;
		if (VertsX != null && VertsX.Length == count)
		{
			return;
		}

		var xs = new float[count];
		var ys = new float[count];
		var zs = new float[count];
		for (var i = 0; i < count; ++i)
		{
			xs[i] = Vertices[i].X;
			ys[i] = Vertices[i].Y;
			zs[i] = Vertices[i].Z;
		}
		VertsX = xs;
		VertsY = ys;
		VertsZ = zs;
	}
}

public sealed class BuildMeshInstance(BuildMatrix4x3 worldTransform, BuildAABB worldBounds, BuildPrimitiveFlags forceSetPrimFlags, BuildPrimitiveFlags forceClearPrimFlags)
{
	public BuildMatrix4x3 WorldTransform = worldTransform;
	public BuildAABB WorldBounds = worldBounds;
	public BuildPrimitiveFlags ForceSetPrimFlags = forceSetPrimFlags;
	public BuildPrimitiveFlags ForceClearPrimFlags = forceClearPrimFlags;
}

public sealed class BuildMesh
{
	public BuildMeshType MeshType;
	public List<BuildMeshPart> Parts = [];
	public List<BuildMeshInstance> Instances = [];
}

public sealed class BuildJob
{
	private const uint Magic = 0x4A42524E;
	private const uint FormatVersion = 1;

	public NavmeshSettings Settings = new();
	public int CustomizationVersion;
	public bool Flyable;
	public List<BuildOffMeshLink> OffMeshLinks = [];
	public List<BuildMesh> Meshes = [];

	public void Serialize(BinaryWriter w)
	{
		w.Write(Magic);
		w.Write(FormatVersion);
		w.Write(CustomizationVersion);
		w.Write(Flyable);

		w.Write(Settings.CellSize);
		w.Write(Settings.CellHeight);
		w.Write(Settings.AgentHeight);
		w.Write(Settings.AgentRadius);
		w.Write(Settings.AgentMaxClimb);
		w.Write(Settings.AgentMaxSlopeDeg);
		w.Write((int)Settings.Filtering);
		w.Write(Settings.RegionMinSize);
		w.Write(Settings.RegionMergeSize);
		w.Write((int)Settings.Partitioning);
		w.Write(Settings.PolyMaxEdgeLen);
		w.Write(Settings.PolyMaxSimplificationError);
		w.Write(Settings.PolyMaxVerts);
		w.Write(Settings.DetailSampleDist);
		w.Write(Settings.DetailMaxSampleError);
		w.Write(Settings.GenerateEdgeClimbLinks);
		w.Write(Settings.GenerateEdgeJumpLinks);
		w.Write(Settings.GroundTolerance);
		w.Write(Settings.ClimbDownDistance);
		w.Write(Settings.ClimbDownMaxHeight);
		w.Write(Settings.ClimbDownMinHeight);
		w.Write(Settings.EdgeJumpEndDistance);
		w.Write(Settings.EdgeJumpHeight);
		w.Write(Settings.EdgeJumpMaxDrop);
		w.Write(Settings.EdgeJumpMinDrop);
		w.Write(Settings.NumTiles.Length);
		for (var i = 0; i < Settings.NumTiles.Length; ++i)
		{
			w.Write(Settings.NumTiles[i]);
		}

		w.Write(OffMeshLinks.Count);
		for (var i = 0; i < OffMeshLinks.Count; ++i)
		{
			var l = OffMeshLinks[i];
			WriteVec3(w, l.Start);
			WriteVec3(w, l.End);
			w.Write(l.Radius);
			w.Write(l.Bidirectional);
			w.Write(l.UserId);
		}

		w.Write(Meshes.Count);
		for (var i = 0; i < Meshes.Count; ++i)
		{
			var m = Meshes[i];
			w.Write((int)m.MeshType);
			w.Write(m.Parts.Count);
			for (var p = 0; p < m.Parts.Count; ++p)
			{
				var part = m.Parts[p];
				w.Write(part.Vertices.Length);
				if (part.Vertices.Length > 0)
				{
					w.Write(MemoryMarshal.AsBytes(part.Vertices.AsSpan()));
				}
				w.Write(part.Primitives.Length);
				if (part.Primitives.Length > 0)
				{
					w.Write(MemoryMarshal.AsBytes(part.Primitives.AsSpan()));
				}
			}

			w.Write(m.Instances.Count);
			for (var k = 0; k < m.Instances.Count; ++k)
			{
				var inst = m.Instances[k];
				WriteVec3(w, inst.WorldTransform.Row0);
				WriteVec3(w, inst.WorldTransform.Row1);
				WriteVec3(w, inst.WorldTransform.Row2);
				WriteVec3(w, inst.WorldTransform.Row3);
				WriteVec3(w, inst.WorldBounds.Min);
				WriteVec3(w, inst.WorldBounds.Max);
				w.Write((int)inst.ForceSetPrimFlags);
				w.Write((int)inst.ForceClearPrimFlags);
			}
		}
	}

	public static BuildJob Deserialize(BinaryReader r)
	{
		if (r.ReadUInt32() != Magic || r.ReadUInt32() != FormatVersion)
		{
			throw new InvalidDataException("Invalid BuildJob header");
		}

		var job = new BuildJob
		{
			CustomizationVersion = r.ReadInt32(),
			Flyable = r.ReadBoolean(),
		};

		var s = job.Settings;
		s.CellSize = r.ReadSingle();
		s.CellHeight = r.ReadSingle();
		s.AgentHeight = r.ReadSingle();
		s.AgentRadius = r.ReadSingle();
		s.AgentMaxClimb = r.ReadSingle();
		s.AgentMaxSlopeDeg = r.ReadSingle();
		s.Filtering = (NavmeshSettings.Filter)r.ReadInt32();
		s.RegionMinSize = r.ReadSingle();
		s.RegionMergeSize = r.ReadSingle();
		s.Partitioning = (RcPartition)r.ReadInt32();
		s.PolyMaxEdgeLen = r.ReadSingle();
		s.PolyMaxSimplificationError = r.ReadSingle();
		s.PolyMaxVerts = r.ReadInt32();
		s.DetailSampleDist = r.ReadSingle();
		s.DetailMaxSampleError = r.ReadSingle();
		s.GenerateEdgeClimbLinks = r.ReadBoolean();
		s.GenerateEdgeJumpLinks = r.ReadBoolean();
		s.GroundTolerance = r.ReadSingle();
		s.ClimbDownDistance = r.ReadSingle();
		s.ClimbDownMaxHeight = r.ReadSingle();
		s.ClimbDownMinHeight = r.ReadSingle();
		s.EdgeJumpEndDistance = r.ReadSingle();
		s.EdgeJumpHeight = r.ReadSingle();
		s.EdgeJumpMaxDrop = r.ReadSingle();
		s.EdgeJumpMinDrop = r.ReadSingle();
		var numTilesLen = r.ReadInt32();
		s.NumTiles = new int[numTilesLen];
		for (var i = 0; i < numTilesLen; ++i)
		{
			s.NumTiles[i] = r.ReadInt32();
		}

		var linkCount = r.ReadInt32();
		job.OffMeshLinks = new List<BuildOffMeshLink>(linkCount);
		for (var i = 0; i < linkCount; ++i)
		{
			var start = ReadVec3(r);
			var end = ReadVec3(r);
			var radius = r.ReadSingle();
			var bidir = r.ReadBoolean();
			var userId = r.ReadInt32();
			job.OffMeshLinks.Add(new(start, end, radius, bidir, userId));
		}

		var meshCount = r.ReadInt32();
		job.Meshes = new List<BuildMesh>(meshCount);
		for (var i = 0; i < meshCount; ++i)
		{
			var m = new BuildMesh { MeshType = (BuildMeshType)r.ReadInt32() };
			var partCount = r.ReadInt32();
			m.Parts = new List<BuildMeshPart>(partCount);
			for (var p = 0; p < partCount; ++p)
			{
				var vCount = r.ReadInt32();
				var verts = new Vector3[vCount];
				if (vCount > 0)
				{
					r.BaseStream.ReadExactly(MemoryMarshal.AsBytes(verts.AsSpan()));
				}
				var pCount = r.ReadInt32();
				var prims = new BuildPrimitive[pCount];
				if (pCount > 0)
				{
					r.BaseStream.ReadExactly(MemoryMarshal.AsBytes(prims.AsSpan()));
				}
				m.Parts.Add(new BuildMeshPart { Vertices = verts, Primitives = prims });
			}

			var instCount = r.ReadInt32();
			m.Instances = new List<BuildMeshInstance>(instCount);
			for (var k = 0; k < instCount; ++k)
			{
				var tf = new BuildMatrix4x3
				{
					Row0 = ReadVec3(r),
					Row1 = ReadVec3(r),
					Row2 = ReadVec3(r),
					Row3 = ReadVec3(r),
				};
				var bounds = new BuildAABB
				{
					Min = ReadVec3(r),
					Max = ReadVec3(r),
				};
				var forceSet = (BuildPrimitiveFlags)r.ReadInt32();
				var forceClear = (BuildPrimitiveFlags)r.ReadInt32();
				m.Instances.Add(new(tf, bounds, forceSet, forceClear));
			}
			job.Meshes.Add(m);
		}
		return job;
	}

	private static void WriteVec3(BinaryWriter w, Vector3 v)
	{
		w.Write(v.X);
		w.Write(v.Y);
		w.Write(v.Z);
	}

	private static Vector3 ReadVec3(BinaryReader r)
	{
		return new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
	}
}
