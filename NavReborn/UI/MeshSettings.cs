using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using NavReborn.Management;
using NavReborn.Plugin;
using NavReborn.Scene;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using TerritoryUse = FFXIVClientStructs.FFXIV.Client.Enums.TerritoryIntendedUse;

namespace NavReborn.UI;

internal sealed class MeshSettings
{
	public const string PageId = "settings_meshes";

	private const long RefreshMs = 1000;
	private const double BytesPerMegabyte = 1024 * 1024;
	private const int ZonesTab = 0;
	private const int DutiesTab = 1;
	private const string DutyFilterSearch = "Preload duties instances expansion duty type";

	private static readonly M3Tab[] PageTabs =
	[
		new("Zones", FontAwesomeIcon.Map),
		new("Duties", FontAwesomeIcon.Dungeon),
	];

	private sealed class Zone(TerritoryType territory, string name, long estimatedBytes)
	{
		public readonly TerritoryType Territory = territory;
		public readonly string Name = name;
		public readonly long EstimatedBytes = estimatedBytes;
		public string CacheZone = "";
		public float RowHeight;
	}

	private sealed class DutyZone(Duty duty, long estimatedBytes)
	{
		public readonly Duty Duty = duty;
		public readonly Zone Zone = new(duty.Territory, duty.Name, estimatedBytes);
		public bool Selected;
	}

	private sealed class ZoneSet(string id, string description, Zone[] zones)
	{
		public readonly string ButtonId = $"##preload_{id}";
		public readonly string Description = description;
		public readonly Zone[] Zones = zones;
		public readonly uint[] Territories = Array.ConvertAll(zones, static zone => zone.Territory.RowId);
		public string Used = "";
		public string Needed = "";
	}

	private readonly NavmeshManager _manager;
	private readonly MeshPreloader _preloader;
	private readonly List<Zone> _zones = [];
	private readonly List<ZoneSet> _expansions = [];
	private readonly List<DutyZone> _duties = [];
	private readonly List<uint> _dutyExpansions = [];
	private readonly List<string> _dutyExpansionLabels = ["All expansions"];
	private readonly List<string> _dutyKindLabels = ["All duties"];
	private readonly Dictionary<string, long> _cachedZones = [];
	private ZoneSet _selectedDuties = null!;
	private Task? _resolveCacheZones;
	private int _tab;
	private int _dutyExpansion;
	private int _dutyKind;
	private long _nextRefresh;
	private int _revision;

	public MeshSettings(NavmeshManager manager, MeshPreloader preloader)
	{
		_manager = manager;
		_preloader = preloader;
		Page = new(PageId, "Meshes", FontAwesomeIcon.MapMarkedAlt, "Preload meshes for zones, cities and duties, and see which ones have been created",
			[.. BuildZoneGroups(), BuildDutyGroup()]);
	}

	public M3SettingsPage Page { get; }
	public bool Searching { get; set; }

	public void Draw()
	{
		var picked = M3Navigation.Tabs("##mesh_tabs", PageTabs, _tab, secondary: true);
		if (picked >= 0)
		{
			_tab = picked;
		}

		ImGui.Dummy(new Vector2(0f, M3.Space1));
		Page.Draw();
	}

	private List<M3SettingsGroup> BuildZoneGroups()
	{
		List<(uint Expansion, byte Order, bool SharesAetheryte, TerritoryType Territory)> rows = [];
		foreach (var territory in Service.DataManager.GetExcelSheet<TerritoryType>())
		{
			if (territory.Aetheryte.RowId == 0 || territory.Aetheryte.ValueNullable is not { } aetheryte)
			{
				continue;
			}

			var teleportable = aetheryte.IsAetheryte && aetheryte.Territory.RowId == territory.RowId;
			if (teleportable || territory.TerritoryIntendedUse.RowId == (uint)TerritoryUse.Overworld)
			{
				rows.Add((territory.ExVersion.RowId, aetheryte.Order, !teleportable, territory));
			}
		}

		rows.Sort(static (a, b) => (a.Expansion, a.Order, a.SharesAetheryte, a.Territory.RowId).CompareTo((b.Expansion, b.Order, b.SharesAetheryte, b.Territory.RowId)));

		List<M3SettingsGroup> groups = [];
		List<M3SettingsEntry> entries = [];
		List<Zone> zones = [];
		for (var i = 0; i < rows.Count; ++i)
		{
			var (expansion, _, _, territory) = rows[i];
			var zone = new Zone(territory, territory.PlaceName.ValueNullable?.Name.ExtractText() ?? "", MeshSizeEstimates.GetBytes(territory.RowId));
			entries.Add(new(zone.Name, () => DrawZone(zone), ShowZones));
			zones.Add(zone);
			if (i + 1 == rows.Count || rows[i + 1].Expansion != expansion)
			{
				var title = ExpansionName(territory);
				var zoneSet = new ZoneSet($"{expansion}", "Build the missing meshes for this expansion without visiting each zone.", [.. zones]);
				_expansions.Add(zoneSet);
				_zones.AddRange(zones);
				groups.Add(new($"expansion_{expansion}", title, FontAwesomeIcon.Map, null, [new($"Preload {title}", () => DrawPreload(zoneSet), ShowZones), .. entries]));
				entries.Clear();
				zones.Clear();
			}
		}

		return groups;
	}

	private M3SettingsGroup BuildDutyGroup()
	{
		List<M3SettingsEntry> entries =
		[
			new(DutyFilterSearch, () => DrawDutyFilter("Expansion", ref _dutyExpansion, _dutyExpansionLabels), ShowDuties),
			new(DutyFilterSearch, () => DrawDutyFilter("Duty type", ref _dutyKind, _dutyKindLabels), ShowDuties),
			new(DutyFilterSearch, () => DrawPreload(_selectedDuties), ShowDuties),
		];

		foreach (var kind in Enum.GetValues<DutyKind>())
		{
			_dutyKindLabels.Add(DutyCatalog.Label(kind));
		}

		foreach (var duty in DutyCatalog.Load())
		{
			var expansion = duty.Territory.ExVersion.RowId;
			var expansionName = ExpansionName(duty.Territory);
			if (_dutyExpansions.Count == 0 || _dutyExpansions[^1] != expansion)
			{
				_dutyExpansions.Add(expansion);
				_dutyExpansionLabels.Add(expansionName);
			}

			var entry = new DutyZone(duty, DutyCatalog.EstimatedKilobytes(duty.Kind) * MeshSizeEstimates.BytesPerKilobyte);
			_duties.Add(entry);
			_zones.Add(entry.Zone);
			entries.Add(new($"{duty.Name} {DutyCatalog.Label(duty.Kind)} {expansionName}", () => DrawZone(entry.Zone), () => Searching || (_tab == DutiesTab && entry.Selected)));
		}

		_dutyExpansion = _dutyExpansions.Count;
		_dutyKind = (int)DutyKind.Dungeons + 1;
		SelectDuties();
		return new("duties", "Duties", FontAwesomeIcon.Dungeon, "Pick which duties to list, then preload the whole list. If the mesh doesn't match the duty once you're inside, rebuild it from the Overview page.", [.. entries]);
	}

	private static string ExpansionName(TerritoryType territory) => territory.ExVersion.ValueNullable?.Name.ExtractText() ?? "";

	private bool ShowZones() => Searching || _tab == ZonesTab;

	private bool ShowDuties() => Searching || _tab == DutiesTab;

	private void DrawDutyFilter(string label, ref int index, List<string> labels)
	{
		if (M3Widgets.RowCombo(label, ref index, labels))
		{
			SelectDuties();
		}
	}

	private void SelectDuties()
	{
		List<Zone> zones = [];
		foreach (var entry in _duties)
		{
			entry.Selected = (_dutyExpansion == 0 || entry.Duty.Territory.ExVersion.RowId == _dutyExpansions[_dutyExpansion - 1])
				&& (_dutyKind == 0 || (int)entry.Duty.Kind == _dutyKind - 1);
			if (entry.Selected)
			{
				zones.Add(entry.Zone);
			}
		}

		var description = zones.Count switch
		{
			0 => "This expansion has no duties of this type.",
			1 => "Build the mesh for the selected duty without entering it.",
			_ => $"Build the missing meshes for the {zones.Count} selected duties without entering them.",
		};
		_selectedDuties = new("duties", description, [.. zones]);
		_nextRefresh = 0;
	}

	private void DrawPreload(ZoneSet zoneSet)
	{
		Refresh();
		if (_preloader.IsActive(zoneSet.Territories))
		{
			if (PreloadRow(zoneSet, "Stop", "Building in the background. This pauses while the zone you're in loads its own mesh.", M3ButtonStyle.Outlined, FontAwesomeIcon.Stop, true))
			{
				_preloader.Stop(zoneSet.Territories);
			}

			return;
		}

		var unavailable = zoneSet.Zones.Length > 0 ? MeshPreloader.UnavailableReason : null;
		if (PreloadRow(zoneSet, "Preload", unavailable ?? zoneSet.Description, M3ButtonStyle.Tonal, FontAwesomeIcon.Hammer, unavailable == null && zoneSet.Zones.Length > 0))
		{
			_preloader.Queue(zoneSet.Territories);
		}
	}

	private static bool PreloadRow(ZoneSet zoneSet, string buttonLabel, string supporting, M3ButtonStyle style, FontAwesomeIcon icon, bool enabled)
	{
		Vector2 usedSize;
		Vector2 neededSize;
		using (ImRaii.PushFont(M3.SupportingFont))
		{
			usedSize = ImGui.CalcTextSize(zoneSet.Used);
			neededSize = ImGui.CalcTextSize(zoneSet.Needed);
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
			drawList.AddText(new Vector2(textRight - usedSize.X, textTop), color, zoneSet.Used);
			drawList.AddText(new Vector2(textRight - neededSize.X, textTop + usedSize.Y), color, zoneSet.Needed);
		}

		ImGui.SetCursorScreenPos(buttonPosition);
		var pressed = M3Widgets.Button(zoneSet.ButtonId, buttonLabel, style, icon, buttonSize.X, enabled);
		M3SettingRow.End(row);
		return pressed;
	}

	private void DrawZone(Zone zone)
	{
		var spacing = ImGui.GetStyle().ItemSpacing.Y;
		if (zone.RowHeight > spacing && !ImGui.IsRectVisible(new Vector2(1f, zone.RowHeight)))
		{
			ImGui.Dummy(new Vector2(1f, zone.RowHeight - spacing));
			return;
		}

		var top = ImGui.GetCursorPosY();
		var (status, color, supporting) = ZoneStatus(zone);
		M3Widgets.RowValue(zone.Name, status, supporting, color);
		zone.RowHeight = ImGui.GetCursorPosY() - top;
	}

	private (string Status, Vector4 Color, string? Supporting) ZoneStatus(Zone zone)
	{
		var state = _preloader.GetState(zone.Territory.RowId);
		if (state == MeshPreloader.ZoneState.Building)
		{
			return ($"Building, {_preloader.Progress * 100:f0}%", M3.Scheme.Info, null);
		}

		if (state == MeshPreloader.ZoneState.Queued)
		{
			return ("Queued", M3.Scheme.Info, null);
		}

		if (!Refresh())
		{
			return ("Checking", M3.Scheme.OnSurfaceVariant, null);
		}

		if (_cachedZones.ContainsKey(zone.CacheZone))
		{
			return ("Created", M3.Scheme.Success, null);
		}

		return state switch
		{
			MeshPreloader.ZoneState.Skipped => ("Skipped", M3.Scheme.Warning, "Quests you haven't finished will change this zone's layout, so its mesh is built when you visit."),
			MeshPreloader.ZoneState.Failed => ("Failed", M3.Scheme.Error, "The mesh couldn't be built. See /xllog for details."),
			_ => ("Not created", M3.Scheme.OnSurfaceVariant, null),
		};
	}

	private bool Refresh()
	{
		_resolveCacheZones ??= Task.Run(ResolveCacheZones);
		if (!_resolveCacheZones.IsCompleted)
		{
			return false;
		}

		var now = Environment.TickCount64;
		if (now < _nextRefresh && _revision == _preloader.Revision)
		{
			return true;
		}

		_nextRefresh = now + RefreshMs;
		_revision = _preloader.Revision;
		_manager.FindCachedZones(_cachedZones);
		foreach (var expansion in _expansions)
		{
			UpdateStorage(expansion);
		}

		UpdateStorage(_selectedDuties);
		return true;
	}

	private void ResolveCacheZones()
	{
		foreach (var zone in _zones)
		{
			try
			{
				zone.CacheZone = NavmeshManager.GetCacheZone(zone.Territory, SceneFileReader.ReadFilterKey(zone.Territory.RowId));
			}
			catch (Exception ex)
			{
				Service.Log.Warning(ex, $"Unable to read the layout of territory {zone.Territory.RowId}.");
			}
		}
	}

	private void UpdateStorage(ZoneSet zoneSet)
	{
		var used = 0L;
		var needed = 0L;
		foreach (var zone in zoneSet.Zones)
		{
			if (_cachedZones.TryGetValue(zone.CacheZone, out var size))
			{
				used += size;
			}
			else if (_preloader.GetState(zone.Territory.RowId) != MeshPreloader.ZoneState.Skipped)
			{
				needed += zone.EstimatedBytes;
			}
		}

		zoneSet.Used = $"{used / BytesPerMegabyte:0.#} MB used";
		zoneSet.Needed = needed > 0 ? $"~{needed / BytesPerMegabyte:0.#} MB more needed" : "0 MB more needed";
	}
}
