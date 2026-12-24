using DotRecast.Recast;
using NavReborn.Core;
using NavReborn.Core.Build;
using NavReborn.Core.Mesh;
using NavReborn.Core.Query;
using NavReborn.Core.Volume;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

static void Check(bool condition, string name)
{
	if (!condition)
	{
		throw new InvalidOperationException(name);
	}
	Console.WriteLine($"Passed {name}");
}

var mesh = new NavMesh(new() { MaxTiles = 1, MaxPolys = 3, TileWidth = 64, TileHeight = 64 }, 4);
var tile = new NavTileData
{
	Header = new() { BoundsMax = new(64), VertCount = 12, PolyCount = 3, OffMeshBase = 3 },
	PolyNeis = [0, 0, 2, 0, 1, 0, 0, 0, 0, 0, 0, 0],
	PolyVerts = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11],
	Polys = new NavPoly[3],
	Verts = new Vector3[12]
};
for (var i = 0; i < 3; ++i)
{
	var x = i == 2 ? 32 : i * 10;
	tile.Polys[i] = new() { DataOffset = 4 * i, VertCount = 4, Flags = 1, AreaAndType = 63 };
	tile.Verts[4 * i] = new(x, 0, 0);
	tile.Verts[4 * i + 1] = new(x, 0, 10);
	tile.Verts[4 * i + 2] = new(x + 10, 0, 10);
	tile.Verts[4 * i + 3] = new(x + 10, 0, 0);
}
mesh.AddTile(tile, 0, 0);
var volume = new VoxelMap(Vector3.Zero, new(16), [8, 2, 2]);
var query = new NavmeshQuery(new(0, mesh, volume));
var start = new Vector3(2, 0, 5);
var goal = new Vector3(28, 0, 5);
var outside = new Vector3(28, 0, 18);
var ledge = new Vector3(5, 0, 14);
Check(!query.HasLineOfSightOnMesh(start, ledge) && !query.HasLineOfSightOnMesh(ledge, start), "line of sight rejects off-mesh endpoints");
Check(query.HasLineOfSightOnMesh(start, new(8, 0, 5)) && query.HasLineOfSightOnMesh(start, new(14, 0, 5)), "line of sight across connected ground");
var local = query.BuildLocalBitmap(start, new(20, 5), 0.5f, 82, default)!;
Check(local.Width == 82 && local.Height == 82 && local.BytesPerRow == 12 && local.Pixels.Length == 984, "local bitmap row padding");
Check(!local[5, 41] && !local[29, 41] && local[51, 41] && local[71, 41], "local bitmap excludes gaps and disconnected islands");
Check(local[0, 41] && (local.Pixels[41 * 12] & 0xC0) == 0x80, "local bitmap blocked bits are most significant first");
var nearEdge = query.BuildLocalBitmap(new(19.99f, 0, 5), new(19.75f, 5), 1, 10, default)!;
Check(!nearEdge[5, 5] && nearEdge[6, 5], "local bitmap keeps verified seed cell at ledge");
var offsetMap = query.BuildLocalBitmap(start, new(2.125f, 5.375f), 1f, 12, default)!;
Check(offsetMap.MinBounds == new Vector3(-3.875f, -3, -0.625f) && offsetMap[3, 5] && !offsetMap[4, 5], "local bitmap preserves fractional grid origin");
Check(query.BuildLocalBitmap(ledge, new(5, 14), 0.5f, 40, default) == null
	&& query.BuildLocalBitmap(start + Vector3.UnitY * 5, new(2, 5), 0.5f, 40, default) == null, "local bitmap requires current floor");
Check(query.BuildLocalBitmap(start, new(2, 5), 0.5f, 10000, default) == null
	&& query.BuildLocalBitmap(start, new(2, 5), float.NaN, 40, default) == null
	&& query.BuildLocalBitmap(start, new(40, 40), 1, 20, default) == null, "local bitmap rejects invalid bounds");
try
{
	query.BuildLocalBitmap(start, new(2, 5), 0.5f, 40, new CancellationToken(true));
	throw new InvalidOperationException("Expected cancelled bitmap query");
}
catch (OperationCanceledException)
{
	Check(true, "local bitmap cancellation");
}
tile.Verts[1].Y = tile.Verts[2].Y = 8;
var slopeMap = query.BuildLocalBitmap(new(3, 0.8f, 1), new(5, 5), 0.5f, 20, default)!;
Check(!slopeMap[6, 2] && slopeMap[6, 16], "local bitmap clips slope to floor band");
var belowSlope = new Vector3(5, 0, 9);
Check(!query.IsPointOnMesh(belowSlope, 0.2f) && query.FindNearestPointOnMesh(belowSlope, 0, 0.2f) == null,
	"ramp projection outside vertical tolerance");
Check(query.IsPointOnMesh(new(5, 7.2f, 9), 0.2f) && !query.HasLineOfSightOnMesh(belowSlope, start), "line of sight checks actual ramp height");
var rampTarget = new Vector3(3, 0, 8);
var rampStart = new Vector3(3, 0.8f, 1);
foreach (var detail in new[] { false, true })
{
	if (detail)
	{
		tile.DetailMeshes = [new(0, 0, 1, 4)];
		tile.DetailVerts = [new(5, 4, 5)];
		tile.DetailTris = [new(0, 1, 4, 1), new(1, 2, 4, 1), new(2, 3, 4, 1), new(3, 0, 4, 1)];
	}
	var rampPath = query.PathfindMesh(rampStart, rampTarget, true, true, 5.1f, default, smooth: true);
	Check(rampPath.Count > 0 && Vector3.Distance(rampPath[^1].Position, rampTarget) < 5.1f
		&& query.IsPointOnMesh(rampPath[^1].Position, 0.001f), $"ranged ramp approach, detail={detail}");
	Check(query.FindNearestPointOnMesh(rampTarget, 5, 5) is { } incline && Vector3.Distance(incline, rampTarget) < 5,
		$"nearest point on incline, detail={detail}");
	Check(query.FindNearestPointOnMesh(rampTarget, 4, 3.3f) is { } clipped && clipped.Y <= 3.3001f && clipped.Z >= 4,
		$"incline clipped to query bounds, detail={detail}");
}
var crop = new NavmeshBitmap(new(2, 2, 2), new(8, 4, 8), 0.5f);
crop.RasterizeBounded(mesh, query.FindNearestMeshPoly(rampStart), crop.MinBounds, crop.MaxBounds);
Check(crop[5, 0] && !crop[5, 3] && crop[5, 10], "bounded bitmap clips slope vertically");
tile.Verts[1].Y = tile.Verts[2].Y = 0;
tile.DetailMeshes = [new(0, 0, 1, 3)];
tile.DetailVerts = [new(5, 1.5f, 10)];
tile.DetailTris = [new(0, 1, 4, 5), new(0, 4, 3, 16), new(4, 2, 3, 5)];
var ridgeTarget = new Vector3(5, 1.5f, 11.5f);
var ridgeRoute = query.PathfindMesh(start, ridgeTarget, true, true, 1.6f, default, smooth: true);
Check(ridgeRoute.Count > 0 && Vector3.Distance(ridgeRoute[^1].Position, ridgeTarget) <= 1.6f, "string pulling keeps detail height at polygon edge");
tile.DetailMeshes = [];
tile.DetailVerts = [];
tile.DetailTris = [];
var inset = new NavmeshBitmap(new(2, -1, 2), new(8, 1, 8), 0.5f);
inset.RasterizeBounded(mesh, query.FindNearestMeshPoly(start), inset.MinBounds, inset.MaxBounds);
var walkable = 0;
for (var x = 0; x < inset.Width; ++x)
{
	for (var z = 0; z < inset.Height; ++z)
	{
		if (!inset[x, z])
		{
			++walkable;
		}
	}
}
Check(walkable == 144, "bounded bitmap inside a larger polygon");
var emptyPoint = new Vector3(4.01f);
Check(query.FindNearestPointInVolume(emptyPoint, 0, 0) == emptyPoint, "empty point beside voxel boundary stays unchanged");
foreach (var smooth in new[] { false, true })
{
	foreach (var pull in new[] { false, true })
	{
		var path = query.PathfindMesh(start, outside, true, pull, 12, default, smooth: smooth);
		Check(path.Count > 0 && Vector3.Distance(path[^1].Position, outside) <= 12, $"off-mesh range, smooth={smooth}, pull={pull}");
	}
}
Check(query.PathfindMesh(start, outside, true, true, 6, default).Count == 0, "unreachable range");
var approach = query.PathfindMesh(start, goal, true, true, 10, default);
Check(approach.Count > 0 && Vector3.Distance(approach[^1].Position, goal) <= 10, "reachable approach beside disconnected island");
var partial = query.PathfindMesh(start, new(35, 0, 5), true, true, 0, default);
Check(partial.Count > 0 && partial[^1].Position.X <= 20, "partial path stays on connected ground");
var center = new Vector3(5, 0, 5);
var detour = query.PathfindMesh(start, new(8, 0, 5), true, true, 0, default, new NavmeshQuery.AvoidRadiusFilter(center, 1));
Check(detour.Count > 2 && NavmeshQuery.PathClearsAvoid(start, detour, center, 1), "ground avoidance");
foreach (var obstacleX in new[] { 5, 10, 14 })
{
	var obstacle = new Vector3(obstacleX, 0, 5);
	var target = new Vector3(18, 0, 5);
	foreach (var range in new[] { 0f, 1f })
	{
		var path = query.PathfindMesh(start, target, true, true, range, default, new NavmeshQuery.AvoidRadiusFilter(obstacle, 1), true, 2.5f);
		var prev = start;
		var clear = true;
		foreach (var wp in path)
		{
			clear &= query.HasLineOfSightOnMesh(prev, wp.Position);
			prev = wp.Position;
		}
		Check(clear && Vector3.Distance(prev, target) <= range && NavmeshQuery.PathClearsAvoid(start, path, obstacle, 1),
			$"multi-polygon avoidance x={obstacleX} range={range}");
	}
}
foreach (var radius in new[] { 1f, 0.1f, 0.03f })
{
	var fromEdge = new Vector3(2, 0, 5 + radius - 0.0002f);
	var toEdge = new Vector3(8, 0, fromEdge.Z);
	var path = query.PathfindMesh(fromEdge, toEdge, true, true, 0, default, new NavmeshQuery.AvoidRadiusFilter(center, radius), true, 2.5f);
	Check(path.Count > 2 && path[^1].Position == toEdge && NavmeshQuery.PathClearsAvoid(fromEdge, path, center, radius),
		$"planner rejects shallow avoidance incursions for radius {radius}");
}
Check(NavmeshQuery.SegmentEntersAvoid(new(3, 0, 5.9998f), new(7, 0, 5.9998f), center, 1, toleranceSq: 0)
	&& !NavmeshQuery.SegmentEntersAvoid(new(3, 0, 6), new(7, 0, 6), center, 1, toleranceSq: 0), "steering distinguishes shallow incursions from tangents");
var offsetGoal = new Vector3(8, 0, 5);
var offsetCenter = new Vector3(7.5f, 0, 5);
var farSide = query.PathfindMesh(start, offsetGoal, true, true, 1, default, new NavmeshQuery.AvoidRadiusFilter(offsetCenter, 1));
Check(farSide.Count > 0 && Vector3.Distance(farSide[^1].Position, offsetGoal) <= 1
	&& NavmeshQuery.PathClearsAvoid(start, farSide, offsetCenter, 1), "approach opposite side of offset avoidance disc");

foreach (var smooth in new[] { false, true })
{
	foreach (var x in new[] { 8f, 15f })
	{
		var target = new Vector3(x, 0, 5);
		foreach (var pull in new[] { false, true })
		{
			var path = query.PathfindMesh(start, target, true, pull, 2, default, new NavmeshQuery.AvoidRadiusFilter(target, 1), smooth, 2.5f);
			Check(path.Count > 0 && Vector3.Distance(path[^1].Position, target) <= 2 && NavmeshQuery.PathClearsAvoid(start, path, target, 1),
				$"ground ranged avoidance x={x}, smooth={smooth}, pull={pull}");
		}
	}

	var edge = new Vector3(2.01f, 3, 3);
	var destination = new Vector3(1, 3, 3);
	var obstacle = new Vector3(3.05f, 3, 3);
	var escape = query.PathfindVolume(edge, destination, true, default, obstacle, 1, smooth, 2.5f, randomnessMultiplier: 0);
	Check(escape.Count > 0 && escape[0].Position == edge && escape[^1].Position == destination
		&& NavmeshQuery.PathClearsAvoid(edge, escape, obstacle, 1), $"flight along voxel boundary, smooth={smooth}");
	var inside = new Vector3(7, 7, 7);
	var boundary = new Vector3(2, 7, 7);
	var disc = new Vector3(6, 7, 7);
	var around = query.PathfindVolume(inside, boundary, true, default, disc, 4, smooth, 2.5f, randomnessMultiplier: 0);
	Check(around.Count > 0 && around[^1].Position == boundary && NavmeshQuery.PathClearsAvoid(inside, around, disc, 4),
		$"escape and approach avoidance boundary, smooth={smooth}");
}

Check(MovementTolerance.Arrived(2.005f, 2, 0.25f) && !MovementTolerance.Arrived(2.02f, 2, 0.25f), "ranged arrival precision");
Check(MovementTolerance.Waypoint(0) == MovementTolerance.Precision && MovementTolerance.Arrived(0.005f, 0, 0)
	&& !MovementTolerance.Arrived(0.02f, 0, 0), "waypoint tolerance respects movement precision");

tile.Polys[2].VertCount = 3;
Check(query.FindPointOnFloor(new(41, 4, 1), 0) == null && query.FindPointOnFloor(new(41, 4, 1), 3) == null
	&& query.FindPointOnFloor(new(41, 4, 1), 4) == new Vector3(37, 0, 5), "floor projection respects horizontal bounds");
tile.Polys[2].VertCount = 4;

volume.RootTile.Contents[volume.Levels[0].VoxelToIndex(3, 3, 3)] = ushort.MaxValue;
Check(query.FindNearestPointInVolume(new(7), 0, 0) == null, "occupied point with zero search extent");
var openFlight = new NavmeshQuery(new(0, mesh, new(new(-1024), new(1024), [16, 8, 8])));
var skimStart = new Vector3(2, 50, 5.0298f);
var skimEnd = new Vector3(18, 50, 5.0298f);
var skimCenter = new Vector3(10, 50, 5);
var skim = openFlight.PathfindVolume(skimStart, skimEnd, true, default, skimCenter, 0.03f, true, 2.5f, randomnessMultiplier: 0);
Check(skim.Count > 2 && skim[^1].Position == skimEnd && NavmeshQuery.PathClearsAvoid(skimStart, skim, skimCenter, 0.03f), "flight avoids small grazing obstacle");
var flightStart = new Vector3(10, 50, 30);
var flightCenter = new Vector3(30, 50, 30);
foreach (var (targetX, range) in new[] { (50, 1), (50, 5), (32, 3), (32, 4) })
{
	var target = new Vector3(targetX, 50, 30);
	var path = openFlight.PathfindVolume(flightStart, target, true, default, flightCenter, 5, true, 2.5f, range, 0);
	Check(path.Count > 2 && Vector3.Distance(path[^1].Position, target) <= range
		&& NavmeshQuery.PathClearsAvoid(flightStart, path, flightCenter, 5) && openFlight.VolumeQuery!.NodeSpan.Length == 0,
		$"single-voxel flight detour to x={targetX} range={range} skips A*");
}
var from = new Vector3(1, 7, 7);
var to = new Vector3(15, 7, 7);
var avoid = new Vector3(7, 7, 13);
List<Waypoint> Fly() => query.PathfindVolume(from, to, true, default, avoid, 1, randomnessMultiplier: 0);
var flight = Fly();
Check(flight.Count > 2 && flight[^1].Position == to && NavmeshQuery.PathClearsAvoid(from, flight, avoid, 1), "flight detour");
var deterministic = true;
for (var i = 0; i < 20; ++i)
{
	deterministic &= CollectionsMarshal.AsSpan(Fly()).SequenceEqual(CollectionsMarshal.AsSpan(flight));
}
Check(deterministic, "zero randomness on flight detours");
var ranged = query.PathfindVolume(from, to, true, default, range: 2, randomnessMultiplier: 0);
Check(ranged.Count > 0 && Vector3.Distance(ranged[^1].Position, to) <= 2, "flight range around obstacle");

var fresh = new NavmeshQuery(new(0, mesh, volume));
Check(fresh.PathfindMesh(start, outside, false, true, 6, default).Count == 0 && fresh.MeshQuery.SearchNodes.Length == 0, "empty ground goal set skips A*");
Check(fresh.PathfindMesh(start, goal, false, true, 2, default, new NavmeshQuery.AvoidRadiusFilter(goal, 10)).Count == 0
	&& fresh.MeshQuery.SearchNodes.Length == 0, "ground goal inside avoidance skips A*");
Check(fresh.PathfindVolume(from, to, true, default, to, 10, range: 2).Count == 0 && fresh.VolumeQuery!.NodeSpan.Length == 0, "impossible flight skips search");
Check(fresh.PathfindVolume(from, new(1, 7, 15), true, default, from, 10, range: 1).Count > 0, "escape from inside avoidance");
Check(fresh.PathfindVolume(from, to, true, default, to, 2, range: 4).Count > 0, "approach outside avoidance");
fresh.TrimScratchBuffers();
Check(fresh.PathfindMesh(start, goal, false, true, 10, default).Count > 0, "pooled query reuse");

var departure = new Vector3(8, 0, 5);
var arrival = new Vector3(33, 0, 5);
mesh.LinkPointPolys(mesh.InsertPointPoly(departure, Navmesh.AreaId.ClientPath), mesh.InsertPointPoly(arrival, Navmesh.AreaId.ClientPathEnd));
var linked = new NavmeshQuery(new(0, mesh, null));
foreach (var smooth in new[] { false, true })
{
	var route = linked.PathfindMesh(departure, new(39, 0, 5), true, true, 0, default, smooth: smooth, cornerRadius: 2.5f);
	Check(route.Count >= 3 && route[0] == new Waypoint(departure, Navmesh.AreaId.ClientPath)
		&& route[1] == new Waypoint(arrival, Navmesh.AreaId.ClientPathEnd), $"start at traversal departure, smooth={smooth}");
}

var heapMap = new VoxelMap(Vector3.Zero, new(32), [16, 2, 2]);
var random = new Random(117);
for (var i = 1; i < heapMap.RootTile.Contents.Length - 1; ++i)
{
	if (random.Next(4) == 0)
	{
		heapMap.RootTile.Contents[i] = ushort.MaxValue;
	}
}
var search = new VoxelPathfind(heapMap);
var index = new int[heapMap.RootTile.Contents.Length];
search.Start(heapMap.FindLeafVoxel(Vector3.One).voxel, VoxelMap.InvalidVoxel, Vector3.One, new(40), 1, 0);
var expansions = 0;
while (expansions < 1000 && search.ExecuteStep())
{
	++expansions;
	var nodes = search.NodeSpan;
	var count = 0;
	for (var i = 0; i < nodes.Length; ++i)
	{
		if (nodes[i].OpenHeapIndex >= 0)
		{
			index[nodes[i].OpenHeapIndex] = i;
			++count;
		}
	}
	for (var i = 1; i < count; ++i)
	{
		var child = nodes[index[i]];
		var parent = nodes[index[(i - 1) / 2]];
		if (child.OpenHeapIndex != i || child.GScore + child.HScore < parent.GScore + parent.HScore)
		{
			throw new InvalidOperationException("Unordered flight heap");
		}
	}
}
Check(expansions == 1000, "flight heap ordering");

var points = new List<PathSmoother.PathPoint>();
for (var i = 0; i < 500; ++i)
{
	points.Add(new(new(1 + i * 0.02f, 1, 1), Navmesh.AreaId.Default, 0, i is 0 or 250 or 499));
}
var simplified = PathSmoother.SmoothVolume(volume, points, 0);
Check(simplified.Count == 3 && simplified[1].Position == points[250].Position, "smoothing retains anchors");
try
{
	PathSmoother.SmoothVolume(volume, points, 2, cancel: new(true));
	throw new InvalidOperationException("Smoothing ignored cancellation");
}
catch (OperationCanceledException)
{
	Check(true, "smoothing cancellation");
}

static BuildJob MakeJob(float height)
{
	var part = new BuildMeshPart
	{
		Vertices = [new(-10, 0, -10), new(-10, 0, 10), new(10, 0, 10), new(10, 0, -10),
			new(-10, height, -10), new(-10, height, 10), new(10, height, 10), new(10, height, -10)],
		Primitives = [new(0, 1, 2, 0), new(2, 3, 0, 0), new(6, 5, 4, 0), new(4, 7, 6, 0)]
	};
	var transform = new BuildMatrix4x3 { Row0 = Vector3.UnitX, Row1 = Vector3.UnitY, Row2 = Vector3.UnitZ };
	var instance = new BuildMeshInstance(transform, new() { Min = new(-10, 0, -10), Max = new(10, height, 10) }, 0, 0);
	return new()
	{
		Flyable = true,
		Meshes = [new() { MeshType = BuildMeshType.FileMesh, Parts = [part], Instances = [instance] }]
	};
}

static byte[] Encode(Navmesh navmesh)
{
	using var bytes = new MemoryStream();
	using var writer = new BinaryWriter(bytes);
	navmesh.Serialize(writer);
	return bytes.ToArray();
}

static void CompareTiles(VoxelMap.Tile expected, VoxelMap.Tile actual)
{
	if (!expected.Contents.AsSpan().SequenceEqual(actual.Contents) || !expected.SolidBits.AsSpan().SequenceEqual(actual.SolidBits) || expected.Subdivision.Count != actual.Subdivision.Count
		|| expected.BoundsMin != actual.BoundsMin || expected.BoundsMax != actual.BoundsMax)
	{
		throw new InvalidDataException("Voxel round trip");
	}
	for (var i = 0; i < expected.Subdivision.Count; ++i)
	{
		CompareTiles(expected.Subdivision[i], actual.Subdivision[i]);
	}
}

foreach (var height in new[] { 1.75f, 2f, 2.25f })
{
	var b = new CoreNavmeshBuilder(MakeJob(height));
	var (ground, _, _) = b.BuildTile(8, 8, keepIntermediates: false);
	Check((ground != null) == (height >= 2), $"ground clearance {height}");
}

foreach (var vertical in new[] { false, true })
{
	var job = MakeJob(2.25f);
	if (vertical)
	{
		job.Settings.CellHeight = 0.24f;
	}
	else
	{
		job.Settings.CellSize = 0.24f;
	}
	try
	{
		_ = new CoreNavmeshBuilder(job);
		throw new InvalidOperationException("Misaligned flight resolution accepted");
	}
	catch (ArgumentOutOfRangeException ex) when (ex.ParamName == (vertical ? "CellHeight" : "CellSize"))
	{
		Check(true, $"reject misaligned flight {ex.ParamName}");
	}
	job.Flyable = false;
	Check(new CoreNavmeshBuilder(job).Navmesh.Volume == null, "ground-only build allows independent cell resolution");
}

var crossing = MakeJob(2.25f);
crossing.OffMeshLinks.Add(new(new(-2, 0, 2), new(6, 0, 2), 0.5f, true, 42));
var crossingBuilder = new CoreNavmeshBuilder(crossing);
crossingBuilder.BuildTiles();
var crossingMesh = crossingBuilder.Navmesh.Mesh;
var owner = crossingMesh.GetTileAt(7, 8, 0)!;
var neighbor = crossingMesh.GetTileAt(8, 8, 0)!;
var connection = owner.Data!.OffMeshCons[0];
var connectionRef = NavMesh.GetPolyRefBase(owner) | (long)connection.Poly;
var landing = owner.Link(owner.PolyLinks[connection.Poly]);
Check(owner.Data.OffMeshCons.Length == 1 && connection.UserId == 42 && neighbor.Data!.OffMeshCons.Length == 0 && landing.Edge == 1
	&& NavMesh.DecodePolyIdTile(landing.Ref) == neighbor.Index && neighbor.Links.Exists(l => l.Ref == connectionRef),
	"bidirectional off-mesh link crosses tile boundary once");

var builder = new CoreNavmeshBuilder(MakeJob(2.25f));
var finished = 0;
builder.BuildTiles(() => ++finished);
Check(finished == 256 && builder.Navmesh.Mesh.GetTileCount() == 4, "parallel tile assembly");
var builtVolume = builder.Navmesh.Volume!;
foreach (var axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
{
	var origin = Vector3.One - axis;
	var below = builtVolume.FindLeafVoxel(origin - axis * 0.00001f);
	Check(below.voxel != VoxelMap.InvalidVoxel && below == builtVolume.FindLeafVoxel(origin - axis * 0.001f)
		&& below.voxel != builtVolume.FindLeafVoxel(origin).voxel, $"subdivision boundary along {axis}");
}
Check(builtVolume.FindLeafVoxel(new(1024, 0, 0)) == (VoxelMap.InvalidVoxel, false), "volume upper edge stays outside");
var encoded = Encode(builder.Navmesh);
var repeat = new CoreNavmeshBuilder(MakeJob(2.25f));
repeat.BuildTiles();
Check(encoded.AsSpan().SequenceEqual(Encode(repeat.Navmesh)), "deterministic tile assembly");
using var input = new BinaryReader(new MemoryStream(encoded));
using var cache = new Navmesh.CacheReader(input, 0);
Check(cache.HasVolume && cache.Ground.Volume == null && cache.Ground.Mesh.GetTileCount() == 4, "ground ready before flight");
var full = cache.ReadRemaining();
CompareTiles(builder.Navmesh.Volume!.RootTile, full.Volume!.RootTile);
Check(ReferenceEquals(cache.Ground.Mesh, full.Mesh) && full.Volume.RootTile.Subdivision.Count > 0, "packed volume round trip");
using var groundOnly = new BinaryReader(new MemoryStream(Encode(cache.Ground)));
Check(Navmesh.Deserialize(groundOnly, 0).Volume == null, "ground only cache");
foreach (var offset in new[] { 0, 24, 32, 96 })
{
	using var source = new BrotliStream(new MemoryStream(encoded, 12, encoded.Length - 12), CompressionMode.Decompress);
	using var payload = new MemoryStream();
	source.CopyTo(payload);
	payload.Position = offset;
	payload.Write(BitConverter.GetBytes(int.MaxValue));
	using var corrupt = new MemoryStream();
	corrupt.Write(encoded, 0, 12);
	using (var compressed = new BrotliStream(corrupt, CompressionLevel.Fastest, true))
	{
		payload.WriteTo(compressed);
	}
	corrupt.Position = 0;
	using var reader = new BinaryReader(corrupt);
	try
	{
		Navmesh.Deserialize(reader, 0);
		throw new InvalidOperationException("Corrupt mesh count was accepted");
	}
	catch (InvalidDataException)
	{
		Check(true, $"reject oversized mesh count at offset {offset}");
	}
}
using var aborted = new CancellationTokenSource();
try
{
	new CoreNavmeshBuilder(MakeJob(2)).BuildTiles(aborted.Cancel, cancel: aborted.Token);
	throw new InvalidOperationException("Assembly ignored cancellation");
}
catch (OperationCanceledException) when (aborted.IsCancellationRequested)
{
	Check(true, "cancel parallel tile assembly");
}

static BuildJob MakeScatteredJob()
{
	var random = new Random(42);
	float Next(float min, float max) => min + random.NextSingle() * (max - min);
	List<Vector3> vertices = [new(-70, 0, -70), new(-70, 3, 70), new(70, 6, 70), new(70, 0, -70)];
	List<BuildPrimitive> primitives = [new(0, 1, 2, 0), new(2, 3, 0, 0)];
	for (var i = 0; i < 600; ++i)
	{
		var center = new Vector3(Next(-60, 60), Next(-2, 24), Next(-60, 60));
		var size = i % 3 == 0 ? 20 : 5;
		for (var j = 0; j < 3; ++j)
		{
			var vertex = center + new Vector3(Next(-size, size), Next(-size, size) * 0.3f, Next(-size, size));
			vertices.Add(i % 5 == 0 ? new(MathF.Round(vertex.X), vertex.Y, MathF.Round(vertex.Z)) : vertex);
		}
		primitives.Add(new(vertices.Count - 3, vertices.Count - 2, vertices.Count - 1, i % 11 == 0 ? BuildPrimitiveFlags.FlyThrough : i % 13 == 0 ? BuildPrimitiveFlags.ForceUnwalkable : BuildPrimitiveFlags.None));
	}
	var transform = new BuildMatrix4x3 { Row0 = Vector3.UnitX, Row1 = Vector3.UnitY, Row2 = Vector3.UnitZ };
	var part = new BuildMeshPart { Vertices = [.. vertices], Primitives = [.. primitives] };
	return new()
	{
		Flyable = true,
		Meshes = [new() { MeshType = BuildMeshType.FileMesh, Parts = [part], Instances = [new(transform, new() { Min = new(-85, -20, -85), Max = new(85, 40, 85) }, 0, 0)] }]
	};
}

foreach (var (partition, interiors, expected) in new[]
{
	(RcPartition.WATERSHED, false, "C861D5447742CFF0E1D0B23CD35EE530F083812DBD667B702A50EF03A04449E2"),
	(RcPartition.WATERSHED, true, "450F55770A15C46181C6D26344F57F6E7B1B29B8CB45F1107251A291B91BD103"),
	(RcPartition.MONOTONE, false, "B6A0FE2B0794D44452154CC9C99EB3BF37D6B99B457E4D8278CC46B5222DE05B"),
	(RcPartition.LAYERS, true, "296C54E356F8F50BBCF6A8BBCE0F10EC0CE7F08E2E0E0F1E8B249C4A41D15B02")
})
{
	var job = MakeScatteredJob();
	job.Settings.Partitioning = partition;
	if (interiors)
	{
		job.Settings.Filtering |= NavmeshSettings.Filter.Interiors;
	}
	var scattered = new CoreNavmeshBuilder(job);
	scattered.BuildTiles();
	var bytes = Encode(scattered.Navmesh);
	using var payload = new BrotliStream(new MemoryStream(bytes, 12, bytes.Length - 12), CompressionMode.Decompress);
	Check(Convert.ToHexString(SHA256.HashData(payload)) == expected, $"unchanged build output, {partition}, interiors={interiors}");
}

static VoxelMap MakeVolume(Func<int, int, int, bool> isSolid)
{
	var map = new VoxelMap(new(-1024), new(1024), [16, 8, 8]);
	var voxels = new Voxelizer(64, 1024, 64);
	for (var z = 0; z < 64; ++z)
	{
		for (var x = 0; x < 64; ++x)
		{
			for (var y = 500; y < 550; ++y)
			{
				if (isSolid(x, y, z))
				{
					voxels.AddSpan(x, z, y, y);
				}
			}
		}
	}
	map.MergeColumn(map.BuildColumn(voxels, 8, 8), 8, 8);
	return map;
}

static bool InBox(int x, int y, int z, int min, int max, int low, int high)
	=> x >= min && x < max && z >= min && z < max && y >= low && y < high;

var sealedVolume = MakeVolume((x, y, z) => InBox(x, y, z, 10, 30, 512, 532) && !InBox(x, y, z, 12, 28, 514, 530)
	|| InBox(x, y, z, 40, 47, 512, 519) && (x, y, z) != (43, 515, 43)
	|| InBox(x, y, z, 50, 64, 512, 526));
var sealedRegions = sealedVolume.Regions!;
var openAir = new Vector3(5, 20, 5);
var insideRoom = new Vector3(27, 20, 41);
var pocket = new Vector3(87, 7, 87);
int RegionAt(Vector3 p) => sealedRegions.Find(sealedVolume.FindLeafVoxel(p).voxel);
Check(RegionAt(openAir) != 0 && RegionAt(openAir) == RegionAt(new(-900, 500, 900)) && RegionAt(insideRoom) != RegionAt(openAir)
	&& sealedRegions.Size(RegionAt(insideRoom)) == 4096 && sealedRegions.Size(RegionAt(pocket)) == 1
	&& RegionAt(new(114, 14, 114)) == 0, "voxel regions separate sealed spaces");
var sealedFlight = new NavmeshQuery(new(0, mesh, sealedVolume));
List<Waypoint> SealedFlight(Vector3 from, Vector3 to, float range = 0) => sealedFlight.PathfindVolume(from, to, true, default, range: range, randomnessMultiplier: 0);
var towardsRoom = SealedFlight(openAir, insideRoom);
Check(towardsRoom.Count > 0 && towardsRoom[^1].Position.X is > 19 and < 20 && sealedFlight.VolumeQuery!.NodeSpan.Length < 1000, "sealed destination ends at the closest reachable point");
var leavingRoom = SealedFlight(insideRoom, openAir);
Check(leavingRoom.Count > 0 && leavingRoom.TrueForAll(w => RegionAt(w.Position) == RegionAt(insideRoom)) && leavingRoom[^1].Position.X < 25, "sealed start stays inside its room");
var leavingPocket = SealedFlight(new(84.5f, 7, 87), openAir);
Check(leavingPocket.Count > 0 && leavingPocket[^1].Position == openAir, "start beside a tiny voxel pocket escapes it");
Check(SealedFlight(openAir, new(114, 14, 114)).Count == 0, "destination buried in solid voxels has no path");
Check(SealedFlight(openAir, insideRoom, 8) is { Count: > 0 } besideRoom && Vector3.Distance(besideRoom[^1].Position, insideRoom) <= 8, "range reaches through a sealed wall");

var clutter = new Random(9);
var solidCells = new bool[64 * 64 * 64];
for (var i = 0; i < solidCells.Length; ++i)
{
	solidCells[i] = clutter.Next(8) == 0;
}
var cluttered = MakeVolume((x, y, z) => solidCells[(z * 64 + x) * 64 + (y & 63)]);
var rays = 0;
var visible = 0;
var clearRays = true;
while (rays < 4000)
{
	Vector3 RandomPoint() => new(clutter.NextSingle() * 128, clutter.NextSingle() * 90 - 20, clutter.NextSingle() * 128);
	var a = RandomPoint();
	var b = Vector3.Lerp(a, RandomPoint(), 0.25f);
	var (aVoxel, aEmpty) = cluttered.FindLeafVoxel(a);
	var (bVoxel, bEmpty) = cluttered.FindLeafVoxel(b);
	if (!aEmpty || !bEmpty)
	{
		continue;
	}
	++rays;
	var sees = VoxelSearch.LineOfSight(cluttered, aVoxel, bVoxel, a, b);
	visible += sees ? 1 : 0;
	var steps = (int)(Vector3.Distance(a, b) / 0.05f) + 1;
	var isClear = true;
	for (var i = 0; i <= steps && isClear; ++i)
	{
		isClear = cluttered.FindLeafVoxel(Vector3.Lerp(a, b, (float)i / steps)).empty;
	}
	clearRays &= isClear || !sees;
}
Check(clearRays && visible > 400 && visible < rays, "voxel line of sight never crosses solid cells");

var shortestCrossings = true;
for (var i = 0; i < 2000; ++i)
{
	Vector3 RandomPoint() => new(clutter.NextSingle() * 40 - 20, 0, clutter.NextSingle() * 40 - 20);
	var (a, b, left, right) = (RandomPoint(), RandomPoint(), RandomPoint(), RandomPoint());
	float Detour(float t) => Vector3.Distance(a, Vector3.Lerp(left, right, t)) + Vector3.Distance(Vector3.Lerp(left, right, t), b);
	var chosen = Detour(NavGeom.ShortestCrossing(a, b, left, right));
	for (var step = 0; step <= 20; ++step)
	{
		shortestCrossings &= chosen <= Detour(step / 20f) + 0.001f;
	}
}
Check(shortestCrossings, "portal crossings minimize the detour in either direction");

var obstacleJob = MakeJob(2.25f);
obstacleJob.Flyable = false;
var obstaclePart = obstacleJob.Meshes[0].Parts[0];
obstaclePart.Vertices = [new(-40, 0, -40), new(-40, 0, 40), new(40, 0, 40), new(40, 0, -40),
	new(-10, 0, -1), new(-10, 0, 1), new(12, 0, 1), new(12, 0, -1), new(-10, 5, -1), new(-10, 5, 1), new(12, 5, 1), new(12, 5, -1)];
obstaclePart.Primitives = [new(0, 1, 2, 0), new(2, 3, 0, 0), new(4, 5, 9, 0), new(9, 8, 4, 0), new(5, 6, 10, 0), new(10, 9, 5, 0),
	new(6, 7, 11, 0), new(11, 10, 6, 0), new(7, 4, 8, 0), new(8, 11, 7, 0), new(8, 9, 10, 0), new(10, 11, 8, 0)];
obstacleJob.Meshes[0].Instances[0].WorldBounds = new() { Min = new(-40, 0, -40), Max = new(40, 5, 40) };
var obstacleBuilder = new CoreNavmeshBuilder(obstacleJob);
obstacleBuilder.BuildTiles();
var obstacleQuery = new NavmeshQuery(obstacleBuilder.Navmesh);
foreach (var cornerRadius in new[] { 0.5f, 2.5f, 6f })
{
	var beforeWall = new Vector3(-1, 0.25f, -14);
	var behindWall = new Vector3(-1, 0.25f, 14);
	var sharp = obstacleQuery.PathfindMesh(beforeWall, behindWall, true, true, 0, default, smooth: true);
	var round = obstacleQuery.PathfindMesh(beforeWall, behindWall, true, true, 0, default, smooth: true, cornerRadius: cornerRadius);
	float Length(List<Waypoint> path)
	{
		var length = 0f;
		for (var i = 1; i < path.Count; ++i)
		{
			length += Vector3.Distance(path[i - 1].Position, path[i].Position);
		}
		return length;
	}
	var isValid = round.Count > sharp.Count && Vector3.Distance(round[^1].Position, sharp[^1].Position) < 0.001f;
	var sharpest = 1f;
	for (var i = 1; i < round.Count; ++i)
	{
		var direction = round[i].Position - round[i - 1].Position;
		isValid &= obstacleQuery.HasLineOfSightOnMesh(round[i - 1].Position, round[i].Position) && direction.Length() > 0.1f;
		if (i + 1 < round.Count)
		{
			sharpest = MathF.Min(sharpest, Vector3.Dot(Vector3.Normalize(direction), Vector3.Normalize(round[i + 1].Position - round[i].Position)));
		}
	}
	Check(isValid && sharpest > MathF.Cos(MathF.PI / 6) && Length(round) < Length(sharp) + 2.5f, $"rounded corners stay on the mesh, radius={cornerRadius}");
}
