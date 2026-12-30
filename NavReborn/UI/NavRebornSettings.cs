using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using NavReborn.Configuration;
using NavReborn.Debug;
using NavReborn.Management;
using NavReborn.Plugin;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace NavReborn.UI;

internal sealed class NavRebornSettings
{
	public const string GeneralPageId = "settings_general";

	private static string _builderMessage = string.Empty;
	private static string _builderUnavailable = string.Empty;

	private readonly MeshSettings _meshes;
	private readonly List<M3SettingsSearchResult> _results = [];

	public NavRebornSettings(MainWindow window, NavmeshManager manager, MeshPreloader preloader)
	{
		_meshes = new(manager, preloader);
		Pages = [BuildGeneralPage(), _meshes.Page, BuildInterfacePage(window)];
	}

	public IReadOnlyList<M3SettingsPage> Pages { get; }

	public M3SettingsGroup FindGroup(string pageId, string groupId)
	{
		foreach (var page in Pages)
		{
			if (page.Id != pageId)
			{
				continue;
			}

			foreach (var group in page.Groups)
			{
				if (group.Id == groupId)
				{
					return group;
				}
			}
		}

		throw new ArgumentException($"There is no {groupId} group on the {pageId} page.");
	}

	public void DrawPage(M3SettingsPage page)
	{
		if (page == _meshes.Page)
		{
			_meshes.Draw();
		}
		else
		{
			page.Draw();
		}
	}

	public void UpdateSearch(string text)
	{
		_meshes.Searching = text.Length > 0;
		_results.Clear();
		if (text.Length > 0)
		{
			M3SettingsSearch.Find(Pages, text, _results);
		}
	}

	public M3SettingsPage? DrawSearch(string text)
	{
		return M3SettingsSearch.Draw(_results, text);
	}

	private static M3SettingsPage BuildGeneralPage()
	{
		var builder = ConfigSchema.Get<bool>(nameof(Config.UseOutOfProcessBuilder));
		var pathLog = ConfigSchema.Get<bool>(nameof(Config.LogRecentPaths));
		var pathLogDescription = $"Save the last {PathLog.KeepEntries} paths to {PathLog.FileName} in the plugin config folder. Each entry has the planned path, where your character went and how it ended.";
		return new(GeneralPageId, "General settings", FontAwesomeIcon.Cog, "Loading, movement and overlays",
			new("loading", "Loading", FontAwesomeIcon.Map, "How meshes are loaded and built.",
				SettingRows.SwitchEntry(nameof(Config.AutoLoadNavmesh)),
				SettingRows.Entry(builder, () => DrawOutOfProcessBuilder(builder))),
			new("movement", "Movement", FontAwesomeIcon.Running, "How the character follows a path.",
				SettingRows.SwitchEntry(nameof(Config.AlignCameraToMovement)),
				SettingRows.SliderEntry(nameof(Config.AlignCameraHeight)),
				SettingRows.SwitchEntry(nameof(Config.CancelMoveOnUserInput)),
				SettingRows.SliderEntry(nameof(Config.RandomnessMultiplier)),
				SettingRows.SwitchEntry(nameof(Config.SmoothPath)),
				SettingRows.SliderEntry(nameof(Config.SmoothCornerRadius))),
			new("stuck", "Stuck detection", FontAwesomeIcon.ExclamationTriangle, "Stop or retry a path when the character stops making progress.",
				SettingRows.SwitchEntry(nameof(Config.StopOnStuck)),
				SettingRows.SliderEntry(nameof(Config.StuckTolerance)),
				SettingRows.IntSliderEntry(nameof(Config.StuckTimeoutMs)),
				SettingRows.SwitchEntry(nameof(Config.RetryOnStuck))),
			new("dtr", "Server info bar", FontAwesomeIcon.Server, "The NavReborn entry in the server info bar.",
				SettingRows.SwitchEntry(nameof(Config.EnableDTR)),
				SettingRows.SwitchEntry(nameof(Config.ShowQueryStatusInDTR))),
			new("overlays", "Overlays", FontAwesomeIcon.Eye, "Drawings in the game world.",
				SettingRows.SwitchEntry(nameof(Config.ShowWaypoints)),
				SettingRows.SwitchEntry(nameof(Config.ForceShowGameCollision))),
			new("diagnostics", "Diagnostics", FontAwesomeIcon.Bug, "Path logs for reporting pathing problems.",
				SettingRows.Entry(pathLog, () => SettingRows.Switch(pathLog, description: pathLogDescription)),
				new("Path log open folder clear debug", DrawPathLogButtons)));
	}

	private static void DrawPathLogButtons()
	{
		if (M3Widgets.Button("##pathlog_open", "Open folder", M3ButtonStyle.Tonal, FontAwesomeIcon.FolderOpen))
		{
			try
			{
				Process.Start(new ProcessStartInfo
				{
					FileName = "explorer.exe",
					Arguments = File.Exists(PathLog.FilePath) ? $"/select,\"{PathLog.FilePath}\"" : $"\"{Service.PluginInterface.GetPluginConfigDirectory()}\"",
					UseShellExecute = true,
				});
			}
			catch (Exception ex)
			{
				Service.Log.Warning($"Failed to open path log folder: {ex.Message}");
			}
		}
		ImGui.SameLine(0f, M3.Space2);
		if (M3Widgets.Button("##pathlog_clear", "Clear log", M3ButtonStyle.Text, FontAwesomeIcon.Trash))
		{
			PathLog.Clear();
		}
	}

	private static M3SettingsPage BuildInterfacePage(MainWindow window)
	{
		return AppearanceSettings.CreatePage(M3Appearance.PageId, "Gold", MaterialUI.DefaultAccent,
			new M3SettingsGroup("window", "Window", FontAwesomeIcon.WindowMaximize, "Also available from the window options menu in the top-right bar.",
				WindowToggle("Pin window", "Locks the window in place and keeps Escape from closing it.",
					() => window.IsPinned, v => window.IsPinned = v, () => window.AllowPinning),
				WindowToggle("Clickthrough", "Lets clicks pass through the window. Use the top-right toggle to turn it back off.",
					() => window.IsClickthrough, v => window.IsClickthrough = v, () => window.AllowClickthrough),
				WindowSlider("Window opacity", "Fades the window and its controls. Text stays solid so it remains readable.", M3Appearance.MinWindowOpacity * 100f,
					() => window.WindowOpacity ?? 1f, v => window.WindowOpacity = M3Appearance.NormalizeOpacity(v)),
				WindowSlider("Background blur", "Blurs the game world behind the window.", 0f,
					() => window.BackgroundBlur ?? 0f, v => window.BackgroundBlur = M3Appearance.NormalizeBlur(v), () => window.AllowBackgroundBlur),
				new("Reset window", () => DrawResetWindow(window))));
	}

	private static M3SettingsEntry WindowToggle(string label, string supporting, Func<bool> get, Action<bool> set, Func<bool> visible)
	{
		return new($"{label} {supporting}", () =>
		{
			var value = get();
			if (M3Widgets.RowSwitch(label, ref value, supporting))
			{
				set(value);
			}
		}, visible);
	}

	private static M3SettingsEntry WindowSlider(string label, string supporting, float min, Func<float> get, Action<float> set, Func<bool>? visible = null)
	{
		return new($"{label} {supporting}", () =>
		{
			var value = get() * 100f;
			if (M3Widgets.RowDragFloat(label, ref value, min, 100f, "%.0f%%", supporting, step: M3Appearance.WindowStepPercent))
			{
				set(MathF.Round(value) / 100f);
			}
		}, visible);
	}

	private static void DrawResetWindow(MainWindow window)
	{
		var hasOverrides = window.IsPinned || window.IsClickthrough || window.IsTopMost || window.BgAlpha.HasValue
			|| window.WindowOpacity.HasValue || window.BackgroundBlur.HasValue;
		if (!M3Widgets.Button("##appearance_reset_window", "Reset window", M3ButtonStyle.Text, FontAwesomeIcon.Undo, enabled: hasOverrides))
		{
			return;
		}

		window.IsPinned = false;
		window.IsClickthrough = false;
		window.IsTopMost = false;
		window.BgAlpha = null;
		window.WindowOpacity = null;
		window.BackgroundBlur = null;
	}

	private static string BuilderUnavailableText(string message)
	{
		if (!ReferenceEquals(_builderMessage, message))
		{
			_builderMessage = message;
			_builderUnavailable = $"Unavailable: {message}";
		}

		return _builderUnavailable;
	}

	private static void DrawOutOfProcessBuilder(ConfigSetting<bool> setting)
	{
		OutOfProcessBuilder.EnsureCheckedAsync();
		var status = OutOfProcessBuilder.Status;
		var available = status == OutOfProcessBuilder.AvailabilityState.Available;
		var checking = status == OutOfProcessBuilder.AvailabilityState.Checking;

		var supporting = status switch
		{
			OutOfProcessBuilder.AvailabilityState.Available => "Build meshes in a separate process, which can use idle CPU cores that the game isn't set to run on. The builder has been verified.",
			OutOfProcessBuilder.AvailabilityState.Checking => "Verifying the builder (NavReborn.Builder.exe)...",
			_ => BuilderUnavailableText(OutOfProcessBuilder.StatusMessage),
		};

		SettingRows.Switch(setting, available, supporting);
		if (!available)
		{
			if (M3Widgets.Button("##verify_oop_builder", checking ? "Verifying..." : "Verify builder", M3ButtonStyle.Tonal, FontAwesomeIcon.Sync, enabled: !checking))
			{
				OutOfProcessBuilder.RecheckAsync();
			}
		}
	}
}
