using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using NavReborn.Management;
using NavReborn.Plugin;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Numerics;
using TerritoryUse = FFXIVClientStructs.FFXIV.Client.Enums.TerritoryIntendedUse;

namespace NavReborn.UI;

internal sealed class MeshSettings
{
	private const long RefreshMs = 1000;
	private const double BytesPerMegabyte = 1024 * 1024;

	private sealed class Expansion(uint id, uint[] territories, string[] cacheZones)
	{
		public readonly string ButtonId = $"##preload_{id}";
		public readonly uint[] Territories = territories;
		public readonly string[] CacheZones = cacheZones;
		public string Used = "";
		public string Needed = "";
	}

	private readonly NavmeshManager _manager;
	private readonly MeshPreloader _preloader;
	private readonly List<Expansion> _expansions = [];
	private readonly Dictionary<string, long> _cachedZones = [];
	private long _nextRefresh;
	private int _revision;

	private MeshSettings(NavmeshManager manager, MeshPreloader preloader)
	{
		_manager = manager;
		_preloader = preloader;
	}

	public static M3SettingsPage CreatePage(NavmeshManager manager, MeshPreloader preloader)
	{
		return new("settings_meshes", "Meshes", FontAwesomeIcon.MapMarkedAlt, "Overworld zones and cities, and whether a mesh has been created for them",
			new MeshSettings(manager, preloader).BuildGroups());
	}

	private M3SettingsGroup[] BuildGroups()
	{
		List<(uint Expansion, byte Order, bool SharesAetheryte, TerritoryType Territory)> zones = [];
		foreach (var territory in Service.DataManager.GetExcelSheet<TerritoryType>())
		{
			if (territory.Aetheryte.RowId == 0 || territory.Aetheryte.ValueNullable is not { } aetheryte)
			{
				continue;
			}

			var teleportable = aetheryte.IsAetheryte && aetheryte.Territory.RowId == territory.RowId;
			if (teleportable || territory.TerritoryIntendedUse.RowId == (uint)TerritoryUse.Overworld)
			{
				zones.Add((territory.ExVersion.RowId, aetheryte.Order, !teleportable, territory));
			}
		}

		zones.Sort(static (a, b) => (a.Expansion, a.Order, a.SharesAetheryte, a.Territory.RowId).CompareTo((b.Expansion, b.Order, b.SharesAetheryte, b.Territory.RowId)));

		List<M3SettingsGroup> groups = [];
		List<M3SettingsEntry> entries = [];
		List<uint> territories = [];
		List<string> cacheZones = [];
		for (var i = 0; i < zones.Count; ++i)
		{
			var (expansion, _, _, territory) = zones[i];
			entries.Add(ZoneEntry(territory));
			territories.Add(territory.RowId);
			cacheZones.Add(NavmeshManager.GetCacheZone(territory));
			if (i + 1 == zones.Count || zones[i + 1].Expansion != expansion)
			{
				var title = territory.ExVersion.ValueNullable?.Name.ExtractText() ?? "";
				var zoneSet = new Expansion(expansion, [.. territories], [.. cacheZones]);
				_expansions.Add(zoneSet);
				groups.Add(new($"expansion_{expansion}", title, FontAwesomeIcon.Map, null, [PreloadEntry(zoneSet, title), .. entries]));
				entries.Clear();
				territories.Clear();
				cacheZones.Clear();
			}
		}

		return [.. groups];
	}

	private M3SettingsEntry PreloadEntry(Expansion expansion, string title)
	{
		return new($"Preload {title}", () =>
		{
			Refresh();
			if (_preloader.IsActive(expansion.Territories))
			{
				if (PreloadRow(expansion, "Stop", "Building in the background. This pauses while the zone you're in loads.", M3ButtonStyle.Outlined, FontAwesomeIcon.Stop, true))
				{
					_preloader.Stop(expansion.Territories);
				}

				return;
			}

			var unavailable = MeshPreloader.UnavailableReason;
			if (PreloadRow(expansion, "Preload", unavailable ?? "Build the missing meshes for this expansion without visiting each zone.", M3ButtonStyle.Tonal, FontAwesomeIcon.Hammer, unavailable == null))
			{
				_preloader.Queue(expansion.Territories);
			}
		});
	}

	private static bool PreloadRow(Expansion expansion, string buttonLabel, string supporting, M3ButtonStyle style, FontAwesomeIcon icon, bool enabled)
	{
		Vector2 usedSize;
		Vector2 neededSize;
		using (ImRaii.PushFont(M3.SupportingFont))
		{
			usedSize = ImGui.CalcTextSize(expansion.Used);
			neededSize = ImGui.CalcTextSize(expansion.Needed);
		}

		var buttonSize = new Vector2(M3Widgets.ButtonWidth(icon, buttonLabel), M3Widgets.ButtonHeight);
		var textHeight = usedSize.Y + neededSize.Y;
		var controlSize = new Vector2(
			MathF.Min(MathF.Max(usedSize.X, neededSize.X) + M3.Space3 + buttonSize.X, M3SettingRow.MaxControlWidth()),
			MathF.Max(textHeight, buttonSize.Y));

		var row = M3SettingRow.Begin("Preload", supporting, controlSize, disabled: !enabled);
		var buttonPosition = row.ControlPosition + new Vector2(controlSize.X - buttonSize.X, (controlSize.Y - buttonSize.Y) * 0.5f);
		var textRight = buttonPosition.X - M3.Space3;
		var textTop = row.ControlPosition.Y + ((controlSize.Y - textHeight) * 0.5f);
		using (ImRaii.PushFont(M3.SupportingFont))
		{
			var drawList = ImGui.GetWindowDrawList();
			var color = M3.TextU32(M3.Scheme.OnSurfaceVariant);
			drawList.AddText(new Vector2(textRight - usedSize.X, textTop), color, expansion.Used);
			drawList.AddText(new Vector2(textRight - neededSize.X, textTop + usedSize.Y), color, expansion.Needed);
		}

		ImGui.SetCursorScreenPos(buttonPosition);
		var pressed = M3Widgets.Button(expansion.ButtonId, buttonLabel, style, icon, buttonSize.X, enabled);
		M3SettingRow.End(row);
		return pressed;
	}

	private M3SettingsEntry ZoneEntry(TerritoryType territory)
	{
		var id = territory.RowId;
		var name = territory.PlaceName.ValueNullable?.Name.ExtractText() ?? "";
		var cacheZone = NavmeshManager.GetCacheZone(territory);
		return new(name, () =>
		{
			var (status, color, supporting) = ZoneStatus(id, cacheZone);
			M3Widgets.RowValue(name, status, supporting, color);
		});
	}

	private (string Status, Vector4 Color, string? Supporting) ZoneStatus(uint territory, string cacheZone)
	{
		var state = _preloader.GetState(territory);
		if (state == MeshPreloader.ZoneState.Building)
		{
			return ($"Building, {_preloader.Progress * 100:f0}%", M3.Scheme.Info, null);
		}

		if (state == MeshPreloader.ZoneState.Queued)
		{
			return ("Queued", M3.Scheme.Info, null);
		}

		Refresh();
		if (_cachedZones.ContainsKey(cacheZone))
		{
			return ("Created", M3.Scheme.Success, null);
		}

		return state switch
		{
			MeshPreloader.ZoneState.Skipped => ("Skipped", M3.Scheme.Warning, "Unfinished quests still change this zone, so its mesh is built when you visit."),
			MeshPreloader.ZoneState.Failed => ("Failed", M3.Scheme.Error, "The mesh couldn't be built. The Dalamud log has the details."),
			_ => ("Not created", M3.Scheme.OnSurfaceVariant, null),
		};
	}

	private void Refresh()
	{
		var now = Environment.TickCount64;
		if (now < _nextRefresh && _revision == _preloader.Revision)
		{
			return;
		}

		_nextRefresh = now + RefreshMs;
		_revision = _preloader.Revision;
		_manager.FindCachedZones(_cachedZones);
		foreach (var expansion in _expansions)
		{
			UpdateStorage(expansion);
		}
	}

	private void UpdateStorage(Expansion expansion)
	{
		var used = 0L;
		var needed = 0L;
		for (var i = 0; i < expansion.Territories.Length; ++i)
		{
			var territory = expansion.Territories[i];
			if (_cachedZones.TryGetValue(expansion.CacheZones[i], out var size))
			{
				used += size;
			}
			else if (_preloader.GetState(territory) != MeshPreloader.ZoneState.Skipped)
			{
				needed += MeshSizeEstimates.GetBytes(territory);
			}
		}

		expansion.Used = $"{used / BytesPerMegabyte:0.#} MB used";
		expansion.Needed = needed > 0 ? $"~{needed / BytesPerMegabyte:0.#} MB more needed" : "0 MB more needed";
	}
}
