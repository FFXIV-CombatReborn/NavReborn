using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using NavReborn.Core;
using NavReborn.Core.Mesh;
using NavReborn.Plugin;
using NavReborn.Scene;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;

namespace NavReborn.Customizations;

// base class for per-territory navmesh customizations
public class NavmeshCustomization
{
	// every time defaults change, we need to bump global navmesh version - this should be kept at zero
	// every time customization changes, we can bump the local version field, to avoid invalidating whole cache
	// each derived class should set it to non-zero value
	public virtual int Version => 0;

	public NavmeshSettings Settings = new();

	public virtual bool IsFlyingSupported(SceneDefinition definition)
	{
		return Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(definition.TerritoryID)?.TerritoryIntendedUse.RowId is 1 or 49 or 47; // 1 is normal outdoor, 49 is island, 47 is Diadem
	}

	// this is a customization point to add or remove colliders in the scene
	public virtual void CustomizeScene(SceneExtractor scene) { }

	public virtual void CustomizeSettings(NavTileCreateParams config) { }

	public virtual void CustomizeMesh(Navmesh mesh, List<uint> festivalLayers) { }

	protected static (long refStart, long refEnd) LinkPoints(Navmesh nmesh, Vector3 startPos, Vector3 endPos, Navmesh.AreaId areaId = Navmesh.AreaId.ClientPath)
	{
		var mesh = nmesh.Mesh;
		var refstart = mesh.InsertPointPoly(startPos, areaId);
		var refend = mesh.InsertPointPoly(endPos, areaId | Navmesh.AreaId.Endpoint);

		nmesh.Links.Add((mesh.GetPolyCenter(refstart), mesh.GetPolyCenter(refend)));
		mesh.LinkPointPolys(refstart, refend);

		return (refstart, refend);
	}
}

// attribute that defines which territories particular customization applies to
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public class CustomizationTerritoryAttribute(uint territoryID) : Attribute
{
	public uint TerritoryID = territoryID;
}

// registry containing all customizations
public static class NavmeshCustomizationRegistry
{
	private static readonly NavmeshCustomization Default = new();
	private static readonly Dictionary<uint, NavmeshCustomization> PerTerritory = [];

	// every per-territory customization has to be listed here; territory ids come from its CustomizationTerritory attributes
	private static readonly NavmeshCustomization[] All =
	[
		new global::NavReborn.Customizations.Z0128LimsaLominsaUpperDecks(),
		new global::NavReborn.Customizations.Z0129LimsaLominsaLowerDecks(),
		new global::NavReborn.Customizations.Z0130UldahStepsofNald(),
		new global::NavReborn.Customizations.Z0132NewGridania(),
		new global::NavReborn.Customizations.Z0134MiddleLaNoscea(),
		new global::NavReborn.Customizations.Z0140WesternThanalan(),
		new global::NavReborn.Customizations.Z0146SouthernThanalan(),
		new global::NavReborn.Customizations.Z0152EastShroud(),
		new global::NavReborn.Customizations.Z0153SouthShroud(),
		new global::NavReborn.Customizations.Z0155CoerthasCentralHighlands(),
		new global::NavReborn.Customizations.Z0171DzemaelDarkhold(),
		new global::NavReborn.Customizations.Z0250WolvesDenPier(),
		new global::NavReborn.Customizations.Z0363TheLostCityofAmdapor(),
		new global::NavReborn.Customizations.Z0365TheStoneVigilHard(),
		new global::NavReborn.Customizations.Z0387SastashaHard(),
		new global::NavReborn.Customizations.Z0519LostCityOfAmdaporHard(),
		new global::NavReborn.Customizations.Z0613RubySea(),
		new global::NavReborn.Customizations.Z0795EurekaPyros(),
		new global::NavReborn.Customizations.Z0822MtGulg(),
		new global::NavReborn.Customizations.Z0823TheQitanaRavel(),
		new global::NavReborn.Customizations.Z0827EurekaHydatos(),
		new global::NavReborn.Customizations.Z0959MareLamentorum(),
		new global::NavReborn.Customizations.Z1038CopperbellMines(),
		new global::NavReborn.Customizations.Z1041BrayfloxsLongstop(),
		new global::NavReborn.Customizations.Z1042TheStoneVigil(),
		new global::NavReborn.Customizations.Z1044ThePraetorium(),
		new global::NavReborn.Customizations.Z1055IslandSanctuary(),
		new global::NavReborn.Customizations.Z1110AetherochemicalResearchFacility(),
		new global::NavReborn.Customizations.Z1113Xelphatol(),
		new global::NavReborn.Customizations.Z1142TheSirensongSea(),
		new global::NavReborn.Customizations.Z1186SolutionNine(),
		new global::NavReborn.Customizations.Z1188Kozamauka(),
		new global::NavReborn.Customizations.Z1190Shaaloani(),
		new global::NavReborn.Customizations.Z1193WorqorZormor(),
		new global::NavReborn.Customizations.Z1237SinusArdorum(),
		new global::NavReborn.Customizations.Z1252OccultCrescentSouthHorn(),
		new global::NavReborn.Customizations.Z1291Phaenna(),
		new global::NavReborn.Customizations.Z1310Oizys(),
		new global::NavReborn.Customizations.Z1319Auxesia(),
		new global::NavReborn.Customizations.Z1346OccultCrescentNorthHorn(),
	];

	static NavmeshCustomizationRegistry()
	{
		foreach (var instance in All)
		{
			foreach (var attr in instance.GetType().GetCustomAttributes<CustomizationTerritoryAttribute>())
			{
				PerTerritory.Add(attr.TerritoryID, instance);
			}
		}

#if DEBUG
		foreach (var t in Assembly.GetExecutingAssembly().DefinedTypes)
		{
			if (t.IsDefined(typeof(CustomizationTerritoryAttribute)) && Array.FindIndex(All, c => c.GetType() == t) < 0)
			{
				Service.Log.Error($"Customization {t} has a territory attribute but is not listed in {nameof(NavmeshCustomizationRegistry)}.{nameof(All)}");
			}
		}
#endif
	}

	public static NavmeshCustomization ForTerritory(uint id)
	{
		return PerTerritory.GetValueOrDefault(id, Default);
	}
}

public static class SceneExtensions
{
	private static void InsertAxisAlignedCollider(this SceneExtractor scene, string meshKey, Vector3 scale, Vector3 worldTransform, SceneExtractor.PrimitiveFlags forceSetFlags = default, SceneExtractor.PrimitiveFlags forceClearFlags = default)
	{
		var transform = Matrix4x3.Identity;
		transform.M11 = scale.X;
		transform.M22 = scale.Y;
		transform.M33 = scale.Z;
		transform.Row3 = worldTransform;
		var absScale = Vector3.Abs(scale);
		var aabb = new AABB() { Min = transform.Row3 - absScale, Max = transform.Row3 + absScale };
		var existingMesh = scene.Meshes[meshKey];
		var id = 0xbaadf00d00000001ul + (uint)existingMesh.Instances.Count;
		existingMesh.Instances.Add(new(id, transform, aabb, 0, forceSetFlags, forceClearFlags));
	}

	public static void InsertAABoxCollider(this SceneExtractor scene, Vector3 scale, Vector3 worldTransform, SceneExtractor.PrimitiveFlags forceSetFlags = default, SceneExtractor.PrimitiveFlags forceClearFlags = default)
	{
		InsertAxisAlignedCollider(scene, "<box>", scale, worldTransform, forceSetFlags, forceClearFlags);
	}

	public static void InsertCylinderCollider(this SceneExtractor scene, Vector3 scale, Vector3 worldTransform, SceneExtractor.PrimitiveFlags forceSetFlags = default, SceneExtractor.PrimitiveFlags forceClearFlags = default)
	{
		InsertAxisAlignedCollider(scene, "<cylinder>", scale, worldTransform, forceSetFlags, forceClearFlags);
	}
}
