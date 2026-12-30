using NavReborn.Configuration;
using NavReborn.UI;
using RebornMaterial;
using System.Collections.Generic;
using System.Numerics;

namespace NavReborn.Plugin;

[ConfigNode("loading")]
[ConfigNode("movement")]
[ConfigNode("stuck")]
[ConfigNode("dtr")]
[ConfigNode("overlays")]
[ConfigNode("diagnostics")]
[ConfigNode("interface")]
public class Config : IM3Settings
{
	[Node("loading")]
	[Setting("Automatic loading", "Load the zone's mesh when you change zones, or build it if there is none.", Keywords = "auto load build navmesh navigation data zone")]
	public bool AutoLoadNavmesh { get; set; } = true;

	[Node("loading")]
	[Setting("Build in separate process", "Build meshes in a separate process, which can use idle CPU cores that the game isn't set to run on.", Keywords = "navmesh generation companion out of process builder affinity ccd verify")]
	public bool UseOutOfProcessBuilder { get; set; } = true;

	[Node("movement")]
	[Setting("Align camera", "Turn the camera to face the direction you're moving.", Keywords = "camera direction")]
	public bool AlignCameraToMovement { get; set; }

	[Node("movement")]
	[DependsOn(nameof(AlignCameraToMovement))]
	[SettingRange(-75, 75, 1, Format = "%.0f°")]
	[Setting("Camera height", "The vertical camera angle used while the camera is aligned.", Keywords = "camera angle degrees")]
	public float AlignCameraHeight { get; set; } = -15;

	[Node("movement")]
	[Setting("Cancel on input", "Stop the current path when you move the character yourself.", Keywords = "player movement input")]
	public bool CancelMoveOnUserInput { get; set; }

	[Node("movement")]
	[SettingRange(0, 1, 0.05, Format = "%.2f")]
	[Setting("Randomness", "How much flight paths vary at random. 0 gives the same path every time.", Keywords = "random multiplier")]
	public float RandomnessMultiplier { get; set; } = 1f;

	[Node("movement")]
	[Setting("Smooth paths", "Remove redundant waypoints and round sharp corners along the path.", Keywords = "smooth path simplify corners")]
	public bool SmoothPath { get; set; } = true;

	[Node("movement")]
	[DependsOn(nameof(SmoothPath))]
	[SettingRange(0, float.MaxValue, 0.25, SliderMax = 10, Format = "%.2f y")]
	[Setting("Corner radius", "How wide corners are rounded, in yalms. 0 keeps corners sharp and only removes redundant waypoints.", Keywords = "smooth curve")]
	public float SmoothCornerRadius { get; set; } = 2.5f;

	[Node("stuck")]
	[Setting("Stop when stuck", "Stop following the path when the character stops making progress.")]
	public bool StopOnStuck { get; set; }

	[Node("stuck")]
	[DependsOn(nameof(StopOnStuck))]
	[SettingRange(0, float.MaxValue, 0.05, SliderMin = 0.05, SliderMax = 3, Format = "%.2f y/s")]
	[Setting("Stuck tolerance", "Below this speed the character counts as stuck.", Keywords = "yalms")]
	public float StuckTolerance { get; set; } = 0.05f;

	[Node("stuck")]
	[DependsOn(nameof(StopOnStuck))]
	[SettingRange(0, int.MaxValue, 50, SliderMin = 100, SliderMax = 10_000, Format = "%.0f ms")]
	[Setting("Stuck timeout", "How long, in milliseconds, the character can stay below the tolerance before the path stops.")]
	public int StuckTimeoutMs { get; set; } = 500;

	[Node("stuck")]
	[DependsOn(nameof(StopOnStuck))]
	[Setting("Retry after stopping", "When stuck, try to reach the same destination again, up to three times.", Keywords = "repath")]
	public bool RetryOnStuck { get; set; } = true;

	[Node("dtr")]
	[Setting("Show status", "Show the mesh status in the server info bar.", Keywords = "dtr navmesh")]
	public bool EnableDTR { get; set; } = true;

	[Node("dtr")]
	[DependsOn(nameof(EnableDTR))]
	[Setting("Detailed status", "Include running and queued pathfinding queries.", Keywords = "dtr")]
	public bool ShowQueryStatusInDTR { get; set; } = true;

	[Node("overlays")]
	[Setting("Show waypoints", "Draw the active path in the world.", Keywords = "path overlay")]
	public bool ShowWaypoints { get; set; }

	[Node("overlays")]
	[Setting("Show game collision", "Always draw the game's collision geometry.", Keywords = "collider")]
	public bool ForceShowGameCollision { get; set; }

	[Node("diagnostics")]
	[Setting("Log recent paths", "Save the most recent paths to a file in the plugin config folder. Each entry has the planned path, where your character went and how it ended.", Keywords = "debug path log stuck dev")]
	public bool LogRecentPaths { get; set; }

	[Node("interface")]
	[Setting("Accent color", "The whole color scheme is built from this one color. Pick a preset, or the last swatch for your own color.", Keywords = "theme colour")]
	public Vector4 UiAccentColor { get; set; } = MaterialUI.DefaultAccent;

	[Node("interface")]
	[SettingRange(M3Appearance.MinTextScale, M3Appearance.MaxTextScale, 0.05, Format = "%.2fx")]
	[Setting("Text size", "Scales the text, on top of Dalamud's own font size.", Keywords = "font scale")]
	public float UiTextScale { get; set; } = 1f;

	[Node("interface")]
	[SettingRange(M3.MinTextContrast, M3.MaxTextContrast, 0.05, Format = "%.0f%%", DisplayFactor = 100f)]
	[Setting("Text contrast", "Brightens text and descriptions against the background. 0% is the standard look.")]
	public float UiTextContrast { get; set; }

	[Node("interface")]
	[SettingRange(M3Appearance.MinElementScale, M3Appearance.MaxElementScale, 0.05, Format = "%.2fx")]
	[Setting("Control size", "Scales buttons, switches, fields and the other controls.")]
	public float UiElementScale { get; set; } = 1f;

	[Node("interface")]
	[SettingRange(M3Appearance.MinPaddingScale, M3Appearance.MaxPaddingScale, 0.05, Format = "%.2fx")]
	[Setting("Spacing", "Scales the space around and between things, without resizing them.", Keywords = "padding")]
	public float UiPaddingScale { get; set; } = 1f;

	[Node("interface")]
	[SettingRange(M3Appearance.MinMotionScale, M3Appearance.MaxMotionScale, 0.05, Format = "%.0f%%", DisplayFactor = 100f)]
	[Setting("Animation length", "How long animations take, such as folding a window or opening a card. 0% turns them off.", Keywords = "motion")]
	public float UiMotionScale { get; set; } = 1f;

	[Node("interface")]
	[Setting("Compact layout", "Tighter padding and shorter rows, so more fits on screen.")]
	public bool UiCompactLayout { get; set; }

	[Node("interface")]
	[Setting("Inline descriptions", "Show each setting's description under its name. Turn it off to show descriptions on hover instead.")]
	public bool UiInlineDescriptions { get; set; } = true;

	[Node("interface")]
	[Setting("Icons-only sidebar", "Turn the sidebar into a narrow strip of icons. Hover an icon to see its name.")]
	public bool UiIconSidebar { get; set; }

	[Node("interface")]
	public bool TutorialDone { get; set; }

	[Node("interface")]
	public Dictionary<string, float> WindowOpacities
	{
		get;
		set => field = M3WindowAppearanceStore.NormalizeOpacities(value);
	} = [];

	[Node("interface")]
	public Dictionary<string, float> WindowBlurs
	{
		get;
		set => field = M3WindowAppearanceStore.NormalizeBlurs(value);
	} = [];

	bool IM3Settings.UiDescriptionTooltips => !UiInlineDescriptions;

	public static void Set<T>(string key, T value)
	{
		Set(ConfigSchema.Get<T>(key), value);
	}

	internal static void Set<T>(ConfigSetting<T> setting, T value)
	{
		if (!Service.Framework.IsInFrameworkUpdateThread)
		{
			_ = Service.Framework.RunOnFrameworkThread(() => Set(setting, value));
			return;
		}

		var store = ConfigStore.Instance;
		if (!store.IsStored(setting) || store.OverrideOwner(setting) != null || !EqualityComparer<T>.Default.Equals(setting.Get(store.Config), value))
		{
			store.Set(setting, value);
		}
	}
}
