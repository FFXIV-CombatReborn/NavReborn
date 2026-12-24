using DotRecast.Recast;
using NavReborn.Core;
using NavReborn.Core.Build;
using NavReborn.Core.Mesh;
using NavReborn.Customizations;
using NavReborn.Plugin;
using NavReborn.Scene;
using System;
using System.Collections.Generic;
using System.Threading;
namespace NavReborn.Management;

public class NavmeshBuilder
{
	public record struct Intermediates(RcHeightfield SolidHeightfield, RcCompactHeightfield CompactHeightfield, RcContourSet ContourSet, RcPolyMesh PolyMesh, RcPolyMeshDetail? DetailMesh);

	public NavmeshSettings Settings;
	public SceneExtractor Scene;
	public int NumTilesX => _core.NumTilesX;
	public int NumTilesZ => _core.NumTilesZ;
	public Navmesh Navmesh => _core.Navmesh;

	private readonly CoreNavmeshBuilder _core;

	public NavmeshBuilder(SceneDefinition scene, NavmeshCustomization customization)
	{
		Settings = customization.Settings;
		var (extractor, job) = ExtractBuildJob(scene, customization);
		Scene = extractor;
		Service.Log.Debug($"starting building {Settings.NumTiles[0]}x{Settings.NumTiles[0]} navmesh, customization = {customization.GetType()} v{customization.Version}");
		_core = new CoreNavmeshBuilder(job, msg => Service.Log.Debug(msg));
	}

	public static (SceneExtractor Extractor, BuildJob Job) ExtractBuildJob(SceneDefinition scene, NavmeshCustomization customization)
	{
		var flyable = customization.IsFlyingSupported(scene);
		var extractor = new SceneExtractor(scene);
		customization.CustomizeScene(extractor);
		var links = CaptureOffMeshLinks(customization);
		var job = extractor.ToBuildJob(customization.Settings, customization.Version, flyable, links);
		return (extractor, job);
	}

	private static List<BuildOffMeshLink> CaptureOffMeshLinks(NavmeshCustomization customization)
	{
		var dummy = new NavTileCreateParams
		{
			BMin = new(-1024),
			BMax = new(1024),
		};
		customization.CustomizeSettings(dummy);
		var links = new List<BuildOffMeshLink>(dummy.OffMeshCons.Count);
		for (var i = 0; i < dummy.OffMeshCons.Count; ++i)
		{
			var c = dummy.OffMeshCons[i];
			links.Add(new(c.Start, c.End, c.Radius, c.Bidirectional, c.UserId));
		}
		return links;
	}

	public void BuildTiles(Action? onTileFinished = null, Action<RcBuilderResult>? onIntermediates = null, CancellationToken cancel = default)
	{
		_core.BuildTiles(onTileFinished, onIntermediates, cancel);
	}
}
