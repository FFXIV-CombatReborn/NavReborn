using Lumina.Excel.Sheets;
using NavReborn.Plugin;
using System.Collections.Generic;
using TerritoryUse = FFXIVClientStructs.FFXIV.Client.Enums.TerritoryIntendedUse;

namespace NavReborn.Management;

internal enum DutyKind
{
	Dungeons,
	Trials,
	Raids,
	AllianceRaids,
	UltimateRaids,
	VariantDungeons,
	DeepDungeons,
	FieldOperations,
	TreasureHunts,
	Guildhests,
	QuestBattles,
}

internal readonly record struct Duty(TerritoryType Territory, DutyKind Kind, string Name);

internal static class DutyCatalog
{
	private const uint CurrentDiadem = 939;

	public static string Label(DutyKind kind) => kind switch
	{
		DutyKind.AllianceRaids => "Alliance raids",
		DutyKind.UltimateRaids => "Ultimate raids",
		DutyKind.VariantDungeons => "Variant and criterion dungeons",
		DutyKind.DeepDungeons => "Deep dungeons",
		DutyKind.FieldOperations => "Field operations",
		DutyKind.TreasureHunts => "Treasure hunts",
		DutyKind.QuestBattles => "Quest battles",
		_ => kind.ToString(),
	};

	public static int EstimatedKilobytes(DutyKind kind) => kind switch
	{
		DutyKind.Dungeons => 390,
		DutyKind.Trials => 250,
		DutyKind.Raids or DutyKind.UltimateRaids => 40,
		DutyKind.AllianceRaids => 250,
		DutyKind.VariantDungeons => 1120,
		DutyKind.DeepDungeons => 470,
		DutyKind.FieldOperations => 4500,
		DutyKind.TreasureHunts => 110,
		DutyKind.QuestBattles => 2400,
		_ => 4800,
	};

	public static List<Duty> Load()
	{
		List<(uint Expansion, DutyKind Kind, ushort SortKey, uint Row, Duty Duty)> duties = [];
		HashSet<uint> territories = [];
		foreach (var condition in Service.DataManager.GetExcelSheet<ContentFinderCondition>())
		{
			var name = condition.Name.ExtractText();
			if (name.Length == 0 || condition.TerritoryType.RowId == 0 || condition.TerritoryType.ValueNullable is not { } territory
				|| territory.Bg.IsEmpty || FindKind(condition, territory) is not { } kind || !territories.Add(territory.RowId))
			{
				continue;
			}

			duties.Add((territory.ExVersion.RowId, kind, condition.SortKey, condition.RowId, new(territory, kind, $"{char.ToUpper(name[0])}{name[1..]}")));
		}

		duties.Sort(static (a, b) => (a.Expansion, a.Kind, a.SortKey, a.Row).CompareTo((b.Expansion, b.Kind, b.SortKey, b.Row)));
		return duties.ConvertAll(static entry => entry.Duty);
	}

	private static DutyKind? FindKind(ContentFinderCondition condition, TerritoryType territory) => condition.ContentType.RowId switch
	{
		2 => DutyKind.Dungeons,
		3 => DutyKind.Guildhests,
		4 => DutyKind.Trials,
		5 => territory.TerritoryIntendedUse.RowId == (uint)TerritoryUse.AllianceRaid ? DutyKind.AllianceRaids : DutyKind.Raids,
		7 => DutyKind.QuestBattles,
		9 => DutyKind.TreasureHunts,
		16 when territory.RowId == CurrentDiadem => DutyKind.FieldOperations,
		21 or 39 => DutyKind.DeepDungeons,
		26 or 29 or 38 => DutyKind.FieldOperations,
		28 => DutyKind.UltimateRaids,
		30 => DutyKind.VariantDungeons,
		37 => DutyKind.AllianceRaids,
		_ => null,
	};
}
