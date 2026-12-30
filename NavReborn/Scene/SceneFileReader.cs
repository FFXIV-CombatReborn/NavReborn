using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using Lumina.Excel.Sheets;
using Lumina.Misc;
using NavReborn.Plugin;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;

namespace NavReborn.Scene;

internal sealed unsafe class SceneFileReader
{
	private const uint SceneSection = 0x314E4353;
	private const uint LayerGroupSection = 0x3150474C;
	private const int InstanceKeyShift = 32;

	private readonly SceneDefinition _scene;
	private readonly GameMain.Festival[] _festivals;
	private readonly CancellationToken _cancel;
	private readonly Dictionary<string, byte[]?> _files = [];

	private SceneFileReader(SceneDefinition scene, GameMain.Festival[] festivals, CancellationToken cancel)
	{
		_scene = scene;
		_festivals = festivals;
		_cancel = cancel;
	}

	public static SceneDefinition Read(uint territoryId, GameMain.Festival[] festivals, uint[] zoneSharedGroups, CancellationToken cancel)
	{
		var path = GetScenePath(territoryId);
		var scene = new SceneDefinition { TerritoryID = territoryId };
		scene.ZoneSGs.AddRange(zoneSharedGroups);

		var reader = new SceneFileReader(scene, festivals, cancel);
		fixed (byte* data = reader.GetFile(path) ?? throw new FileNotFoundException($"Zone layout is missing: {path}"))
		{
			var header = LayoutUtils.FindSection<FileSceneHeader>((FileHeader*)data, SceneSection);
			if (header == null)
			{
				throw new InvalidDataException($"Zone layout has no scene: {path}");
			}

			(scene.FilterKey, scene.CFCID) = FindFilter(header, territoryId);
			if (header->General != null)
			{
				var terrain = LayoutUtils.ReadString(header->General->PathTerrain);
				if (terrain.Length > 0)
				{
					scene.Terrains.Add($"{terrain}/collision");
				}
			}

			reader.ReadScene(header, 0, InstanceKeyShift, null);
		}

		return scene;
	}

	public static uint ReadFilterKey(uint territoryId)
	{
		fixed (byte* data = Service.DataManager.GetFile(GetScenePath(territoryId))?.Data)
		{
			var header = data != null ? LayoutUtils.FindSection<FileSceneHeader>((FileHeader*)data, SceneSection) : null;
			return header != null ? FindFilter(header, territoryId).Key : 0;
		}
	}

	private static string GetScenePath(uint territoryId) => $"bg/{Service.LuminaRow<TerritoryType>(territoryId)?.Bg}.lvb";

	private byte[]? GetFile(string path)
	{
		if (!_files.TryGetValue(path, out var data))
		{
			_files[path] = data = Service.DataManager.GetFile(path)?.Data;
		}

		return data;
	}

	private static (uint Key, uint CfcId) FindFilter(FileSceneHeader* header, uint territoryId)
	{
		(uint Key, uint CfcId) result = default;
		if (header->Filters == null)
		{
			return result;
		}

		foreach (ref var filter in header->Filters->Entries)
		{
			if (filter.TerritoryTypeId == territoryId && (result.Key == 0 || filter.Key < result.Key))
			{
				result = (filter.Key, filter.CfcId);
			}
		}

		return result;
	}

	private void ReadScene(FileSceneHeader* header, ulong parentKey, int keyShift, Transform? parent)
	{
		_cancel.ThrowIfCancellationRequested();
		for (var i = 0; i < header->NumEmbeddedLayerGroups; ++i)
		{
			fixed (FileLayerGroupHeader* group = &header->EmbeddedLayerGroups[i])
			{
				ReadLayerGroup(group, parentKey, keyShift, parent);
			}
		}

		foreach (var offset in header->LayerGroupResourceOffsets)
		{
			fixed (byte* data = GetFile(LayoutUtils.ReadString(header->LayerGroupResource(offset))))
			{
				if (data != null)
				{
					ReadLayerGroup(LayoutUtils.FindSection<FileLayerGroupHeader>((FileHeader*)data, LayerGroupSection), parentKey, keyShift, parent);
				}
			}
		}
	}

	private void ReadLayerGroup(FileLayerGroupHeader* group, ulong parentKey, int keyShift, Transform? parent)
	{
		if (group == null)
		{
			return;
		}

		foreach (var layerOffset in group->LayerOffsets)
		{
			var layer = group->Layer(layerOffset);
			if (!LayoutUtils.LayerActiveFestival(layer, _festivals) || !LayoutUtils.LayerActiveFilter(layer, _scene.FilterKey))
			{
				continue;
			}

			if (layer->Festival.Id != 0)
			{
				var festival = ((uint)layer->Festival.Phase << 16) | layer->Festival.Id;
				_scene.FestivalLayers.Add(festival);
				if (HasCollisionInstances(layer))
				{
					_scene.CollisionFestivalLayers.Add(festival);
				}
			}

			foreach (var instanceOffset in layer->InstanceOffsets)
			{
				var instance = layer->Instance(instanceOffset);
				ReadInstance(instance, parentKey | ((ulong)instance->Key << keyShift), keyShift, parent);
			}
		}
	}

	private static bool HasCollisionInstances(FileLayerGroupLayer* layer)
	{
		foreach (var instanceOffset in layer->InstanceOffsets)
		{
			if (LayoutUtils.AffectsCollision(layer->Instance(instanceOffset)->Type))
			{
				return true;
			}
		}

		return false;
	}

	private void ReadInstance(FileLayerGroupInstance* instance, ulong key, int keyShift, Transform? parent)
	{
		switch (instance->Type)
		{
			case InstanceType.SharedGroup:
			case InstanceType.HelperObject:
			ReadSharedGroup((FileLayerGroupInstanceSharedGroup*)instance, key, keyShift - 8, WorldTransform(instance, parent));
			break;
			case InstanceType.BgPart:
			ReadBgPart((FileLayerGroupInstanceBgPart*)instance, key, WorldTransform(instance, parent));
			break;
			case InstanceType.CollisionBox:
			ReadCollisionBox((FileLayerGroupInstanceCollisionBox*)instance, key, WorldTransform(instance, parent));
			break;
			case InstanceType.ExitRange:
			_scene.ExitRanges.Add((key, WorldTransform(instance, parent)));
			break;
		}
	}

	private void ReadSharedGroup(FileLayerGroupInstanceSharedGroup* instance, ulong key, int childShift, Transform transform)
	{
		var path = LayoutUtils.ReadString(instance->Path);
		if (childShift < 0 || path.Length == 0)
		{
			return;
		}

		fixed (byte* data = GetFile(path))
		{
			var header = data != null ? LayoutUtils.FindSection<FileSceneHeader>((FileHeader*)data, SceneSection) : null;
			if (header != null)
			{
				ReadScene(header, key, childShift, transform);
			}
		}
	}

	private void ReadBgPart(FileLayerGroupInstanceBgPart* part, ulong key, Transform transform)
	{
		uint crc;
		var analytic = part->ColliderType == FileLayerGroupInstanceBgPart.Collider.Analytic;
		if (analytic)
		{
			if (part->OffsetColliderAnalyticData == 0)
			{
				return;
			}

			var data = (FileLayerGroupAnalyticCollider*)((byte*)part + part->OffsetColliderAnalyticData);
			var shape = LocalTransform(data->Transform);
			shape.Type = (int)data->ColliderType;
			crc = ~Crc32.Get(new ReadOnlySpan<byte>(data, sizeof(FileLayerGroupAnalyticCollider)));
			_scene.AnalyticShapes[crc] = (shape, data->Bounds.Min, data->Bounds.Max);
		}
		else if (part->ColliderType == FileLayerGroupInstanceBgPart.Collider.Mesh && part->OffsetPathPcb != 0)
		{
			crc = AddMeshPath(LayoutUtils.ReadString(part->PathPcb));
		}
		else
		{
			return;
		}

		if (crc != 0)
		{
			_scene.BgParts.Add((key, transform, crc, ((ulong)part->MaterialIdHigh << 32) | part->MaterialIdLow, ((ulong)part->MaterialMaskHigh << 32) | part->MaterialMaskLow, analytic));
		}
	}

	private void ReadCollisionBox(FileLayerGroupInstanceCollisionBox* box, ulong key, Transform transform)
	{
		if (!box->ActiveByDefault)
		{
			return;
		}

		var crc = box->OffsetPath != 0 ? AddMeshPath(LayoutUtils.ReadString(box->Path)) : 0;
		if (box->ColliderType != ColliderType.Mesh || crc != 0)
		{
			_scene.Colliders.Add((key, transform, crc, ((ulong)box->MaterialIdHigh << 32) | box->MaterialIdLow, ((ulong)box->MaterialMaskHigh << 32) | box->MaterialMaskLow, box->ColliderType));
		}
	}

	private uint AddMeshPath(string path)
	{
		if (path.Length == 0)
		{
			return 0;
		}

		var crc = ~Crc32.Get(Encoding.UTF8.GetBytes(path));
		_scene.MeshPaths[crc] = path;
		return crc;
	}

	private static Transform LocalTransform(FileLayerGroupTransform transform) => new()
	{
		Translation = transform.Translation,
		Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, transform.Rotation.Z)
			* Quaternion.CreateFromAxisAngle(Vector3.UnitY, transform.Rotation.Y)
			* Quaternion.CreateFromAxisAngle(Vector3.UnitX, transform.Rotation.X),
		Scale = transform.Scale,
	};

	private static Transform WorldTransform(FileLayerGroupInstance* instance, Transform? parent)
	{
		var local = LocalTransform(instance->Transform);
		if (parent is not { } outer)
		{
			return local;
		}

		var world = local.Compose() * outer.Compose();
		return Matrix4x4.Decompose(world, out var scale, out var rotation, out var translation)
			? new() { Translation = translation, Rotation = rotation, Scale = scale }
			: new() { Translation = world.Translation, Rotation = outer.Rotation * local.Rotation, Scale = local.Scale * outer.Scale };
	}
}
