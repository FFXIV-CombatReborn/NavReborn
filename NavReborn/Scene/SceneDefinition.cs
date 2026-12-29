using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using Lumina.Excel.Sheets;
using NavReborn.Plugin;
using System.Collections.Generic;
using System.Numerics;

namespace NavReborn.Scene;

public class SceneDefinition
{
	public uint TerritoryID;
	public uint FilterKey;
	public uint CFCID;
	public SortedSet<uint> FestivalLayers = [];
	public SortedSet<uint> CollisionFestivalLayers = [];
	public List<uint> ZoneSGs = [];
	public List<string> Terrains = [];
	public Dictionary<uint, (Transform transform, Vector3 bbMin, Vector3 bbMax)> AnalyticShapes = [];
	public Dictionary<uint, string> MeshPaths = [];
	public List<(ulong key, Transform transform, uint crc, ulong matId, ulong matMask, bool analytic)> BgParts = [];
	public List<(ulong key, Transform transform, uint crc, ulong matId, ulong matMask, ColliderType type)> Colliders = [];
	public List<(ulong key, Transform transform)> ExitRanges = [];

	public unsafe void FillFromActiveLayout(bool metadataOnly = false)
	{
		var lw = LayoutWorld.Instance();
		if (lw == null)
		{
			return;
		}
		FillFromLayout(lw->GlobalLayout, metadataOnly);
		FillFromLayout(lw->ActiveLayout, metadataOnly);
	}

	public unsafe void FillFromLayout(LayoutManager* layout, bool metadataOnly = false)
	{
		if (layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
		{
			return;
		}

		var filter = LayoutUtils.FindFilter(layout);
		FilterKey = filter != null ? filter->Key : 0;
		TerritoryID = filter != null ? filter->TerritoryTypeId : layout->TerritoryTypeId;
		CFCID = filter != null ? filter->CfcId : layout->CfcId;
		ZoneSGs.Clear();
		ZoneSGs.AddRange(LayoutUtils.GetZoneSharedGroupsEnabled(TerritoryID));

		var isDeepDungeon = Service.LuminaRow<TerritoryType>(TerritoryID)?.TerritoryIntendedUse.RowId == 31;

		foreach (var (k, v) in layout->Layers)
		{
			if (v.Value->FestivalId != 0)
			{
				var festival = ((uint)v.Value->FestivalSubId << 16) | v.Value->FestivalId;
				FestivalLayers.Add(festival);
				if (HasCollisionInstances(v.Value))
				{
					CollisionFestivalLayers.Add(festival);
				}
			}
		}

		if (metadataOnly)
		{
			return;
		}

		foreach (var (k, v) in layout->CrcToAnalyticShapeData)
		{
			AnalyticShapes[k.Key] = (v.Transform, v.BoundsMin, v.BoundsMax);
		}

		foreach (var (k, v) in layout->Terrains)
		{
			Terrains.Add($"{v.Value->PathString}/collision");
		}

		var bgParts = LayoutUtils.FindPtr(ref layout->InstancesByType, InstanceType.BgPart);
		if (bgParts != null)
		{
			foreach (var (k, v) in *bgParts)
			{
				var cast = (BgPartsLayoutInstance*)v.Value;
				if ((cast->Flags3 & 0x10) == 0)
				{
					if (!isDeepDungeon)
					{
						continue;
					}
				}

				if (cast->AnalyticShapeDataCrc != 0)
				{
					BgParts.Add((k, *v.Value->GetTransformImpl(), cast->AnalyticShapeDataCrc, ((ulong)cast->CollisionMaterialIdHigh << 32) | cast->CollisionMaterialIdLow, ((ulong)cast->CollisionMaterialMaskHigh << 32) | cast->CollisionMaterialMaskLow, true));
				}
				else if (cast->CollisionMeshPathCrc != 0)
				{
					if (!MeshPaths.TryGetValue(cast->CollisionMeshPathCrc, out var existing) || existing.Length == 0)
					{
						MeshPaths[cast->CollisionMeshPathCrc] = LayoutUtils.ReadString(LayoutUtils.FindPtr(ref layout->CrcToPath, cast->CollisionMeshPathCrc));
					}

					BgParts.Add((k, *v.Value->GetTransformImpl(), cast->CollisionMeshPathCrc, ((ulong)cast->CollisionMaterialIdHigh << 32) | cast->CollisionMaterialIdLow, ((ulong)cast->CollisionMaterialMaskHigh << 32) | cast->CollisionMaterialMaskLow, false));
				}
			}
		}

		var colliders = LayoutUtils.FindPtr(ref layout->InstancesByType, InstanceType.CollisionBox);
		if (colliders != null)
		{
			foreach (var (k, v) in *colliders)
			{
				var cast = (CollisionBoxLayoutInstance*)v.Value;
				if ((cast->Flags3 & 0x10) == 0)
				{
					continue;
				}

				if (cast->TriggerBoxLayoutInstance.Type == ColliderType.Mesh && cast->PcbPathCrc == 0)
				{
					continue;
				}

				if (cast->PcbPathCrc != 0 && (!MeshPaths.TryGetValue(cast->PcbPathCrc, out var existing) || existing.Length == 0))
				{
					MeshPaths[cast->PcbPathCrc] = LayoutUtils.ReadString(LayoutUtils.FindPtr(ref layout->CrcToPath, cast->PcbPathCrc));
				}

				Colliders.Add((k, cast->Transform, cast->PcbPathCrc, ((ulong)cast->MaterialIdHigh << 32) | cast->MaterialIdLow, ((ulong)cast->MaterialMaskHigh << 32) | cast->MaterialMaskLow, cast->TriggerBoxLayoutInstance.Type));
			}
		}

		var exitRanges = LayoutUtils.FindPtr(ref layout->InstancesByType, InstanceType.ExitRange);
		if (exitRanges != null)
		{
			foreach (var (k, v) in *exitRanges)
			{
				ExitRanges.Add((k, *v.Value->GetTransformImpl()));
			}
		}
	}

	private static unsafe bool HasCollisionInstances(LayerManager* layer)
	{
		foreach (var (_, instance) in layer->Instances)
		{
			if (instance.Value != null && LayoutUtils.AffectsCollision(instance.Value->Id.Type))
			{
				return true;
			}
		}

		return false;
	}
}
