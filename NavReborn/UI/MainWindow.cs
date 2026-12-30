using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using NavReborn.Debug;
#if DEBUG
using NavReborn.Debug.DevTools;
#endif
using NavReborn.Management;
using NavReborn.Movement;
using NavReborn.Plugin;
using RebornMaterial;
using System;
using System.Numerics;

namespace NavReborn.UI;

public sealed class MainWindow : M3ShellWindow, IDisposable
{
	private const string SectionNavigation = "Navigation";
	private const string SectionSettings = "Settings";
	private const string SectionTools = "Tools";

	public const string OverviewPageId = "overview";
	private const string AboutPageId = "about";

	private static readonly Vector2 DefaultSize = new(880f, 640f);
	private new static readonly WindowSizeConstraints DefaultConstraints = new()
	{
		MinimumSize = new Vector2(480f, 360f),
		MaximumSize = new Vector2(6000f, 6000f),
	};

	private static readonly M3WindowAction[] MainWindowActions =
	[
		M3Support.DiscordAction,
		M3Support.KofiAction,
	];

	private readonly NavmeshManager _manager;
	private readonly FollowPath _path;
	private readonly AsyncMoveRequest _move;
	private bool _drawingTool;
	private bool _drewCollisionTool;
	private bool _drewNavmeshTool;
	private readonly NavRebornSettings _settings;
	private readonly DebugDrawer _dd = new();
	private readonly DebugGameCollision _debugGameColl;
	private readonly DebugNavmeshManager _debugNavmeshManager;
#if DEBUG
	private readonly DebugNavmeshCustom _debugNavmeshCustom;
	private readonly DebugLayout _debugLayout;
#endif

	public MainWindow(NavmeshManager manager, FollowPath path, AsyncMoveRequest move, DTRProvider dtr, MeshPreloader preloader, string configDir)
		: base($"{MaterialUI.ProductName}###NavRebornMain", "nr", MaterialUI.ProductName, $"{MaterialUI.ShortName} - Settings", DefaultSize, DefaultConstraints)
	{
		BlocksGameInput = false;
		AllowPinning = true;
		AllowClickthrough = true;
		_settings = new(this, manager, preloader);
		Tutorial = new(this, _settings, manager);

		_manager = manager;
		_path = path;
		_move = move;
		try
		{
			_debugGameColl = new(_dd);
			_debugNavmeshManager = new(_dd, manager, path, move);
#if DEBUG
			_debugNavmeshCustom = new(_dd, _debugGameColl, manager, configDir);
			_debugLayout = new(_dd, _debugGameColl);
#endif
		}
		catch
		{
			Dispose();
			throw;
		}

		AddPage(new M3Page(OverviewPageId, "Overview", FontAwesomeIcon.Route, SectionNavigation,
			"The mesh for this zone and the path being followed", DrawOverview));

		foreach (var page in _settings.Pages)
		{
			AddPage(new M3Page(page.Id, page.Label, page.Icon, SectionSettings, page.Description, () => _settings.DrawPage(page)));
		}

		AddPage(new M3Page(AboutPageId, "About", FontAwesomeIcon.InfoCircle, SectionSettings,
			"Version, tutorial and support links", DrawAbout));

		AddPage(new M3Page("navmesh", "Navmesh", FontAwesomeIcon.ProjectDiagram, SectionTools,
			"Inspect the loaded navmesh and test pathfinding", () => { _drewNavmeshTool = true; DrawTool(_debugNavmeshManager.Draw); }, tool: true));
		AddPage(new M3Page("collision", "Collision", FontAwesomeIcon.Cubes, SectionTools,
			"Inspect and visualize the game's collision", () => { _drewCollisionTool = true; DrawTool(_debugGameColl.Draw); }, tool: true));
#if DEBUG
		AddPage(new M3Page("layout", "Layout", FontAwesomeIcon.LayerGroup, SectionTools,
			"Browse the active layout", () => DrawTool(_debugLayout.Draw), tool: true));
		AddPage(new M3Page("custom", "Custom build", FontAwesomeIcon.Wrench, SectionTools,
			"Build a navmesh with custom settings and inspect each step", () => DrawTool(_debugNavmeshCustom.Draw), tool: true));
#endif
	}

	internal TutorialWindow Tutorial { get; }

	public void Dispose()
	{
#if DEBUG
		_debugNavmeshCustom?.Dispose();
#endif
		_debugNavmeshManager?.Dispose();
		_debugGameColl?.Dispose();
		_dd.Dispose();
	}

	public new void Toggle()
	{
		if (IsOpen && IsMinimized)
		{
			Restore();
			BringToFront();
			return;
		}

		IsOpen = !IsOpen;
	}

	public void Open(string pageId)
	{
		ShowPage(pageId);
		OpenAndRestore();
	}

	public void OpenSettings()
	{
		Open(NavRebornSettings.GeneralPageId);
	}

	private void DrawTool(Action draw)
	{
		if (!_drawingTool)
		{
			_dd.StartFrame(true);
		}

		_drawingTool = true;
		draw();
	}

	public void EndFrame()
	{
		try
		{
			var showWaypoints = Service.Config.ShowWaypoints && _path.WaypointCount > 0;
			var forceCollision = Service.Config.ForceShowGameCollision;
			var renderMeshes = _drawingTool || forceCollision;
			if (!_drewNavmeshTool)
			{
				_debugNavmeshManager.ReleaseVisualizers();
			}
			if (!_drewCollisionTool && !forceCollision)
			{
				_debugGameColl.ReleaseDynamicBuffers();
			}
			if (_drawingTool)
			{
				if (forceCollision)
				{
					_debugGameColl.DrawForcedCollision();
				}
				_debugGameColl.DrawVisualizers();
			}
			else if (forceCollision)
			{
				_dd.StartFrame(true);
				_debugGameColl.DrawForcedCollision();
				_debugGameColl.DrawVisualizers();
			}
			else if (showWaypoints)
			{
				_dd.ReleaseRenderTarget();
				_dd.StartFrame(false);
			}
			else
			{
				_dd.ReleaseRenderTarget();
				return;
			}

			if (showWaypoints)
			{
				var player = Service.ObjectTable.LocalPlayer;
				if (player != null)
				{
					var from = player.Position;
					var color = 0xff00ff00;
					foreach (var to in _path.CopyWaypoints())
					{
						_dd.DrawWorldLine(from, to, color);
						_dd.DrawWorldPointFilled(to, 3, 0xff0000ff);
						from = to;
						color = 0xff00ffff;
					}
				}
			}
			_dd.EndFrame(renderMeshes);
		}
		catch
		{
			_dd.DiscardFrame();
			throw;
		}
		finally
		{
			_drawingTool = false;
			_drewCollisionTool = false;
			_drewNavmeshTool = false;
		}
	}

	protected override M3WindowAction[] WindowActions => MainWindowActions;

	protected override void OnWindowAction(int index)
	{
		if ((uint)index >= (uint)MainWindowActions.Length)
		{
			return;
		}

		switch (MainWindowActions[index].Id)
		{
			case M3Support.DiscordActionId:
			MaterialUI.OpenLink(M3Support.DiscordInvite, "Discord");
			break;
			case M3Support.KofiActionId:
			MaterialUI.OpenLink(M3Support.KofiUrl, "Ko-fi");
			break;
		}
	}

	protected override bool SupportsSearch => true;
	protected override string SearchHint => "Search settings";

	protected override void OnSearchChanged(string text)
	{
		_settings.UpdateSearch(text);
	}

	protected override void DrawSearchResults(string text)
	{
		var page = _settings.DrawSearch(text);
		if (page != null)
		{
			ClearSearch();
			ShowPage(page.Id);
		}
	}

	private void DrawOverview()
	{
		var progress = _manager.LoadTaskProgress;
		var building = progress >= 0;
		var ready = _manager.Navmesh != null;
		var hasZone = _manager.HasActiveZone;

		if (!hasZone && !building)
		{
			M3Widgets.Banner("##overview_nozone",
				"Waiting for the zone to finish loading.",
				M3Severity.Info, FontAwesomeIcon.InfoCircle);
		}

		using (M3Card.Begin("overview_mesh", "Mesh", FontAwesomeIcon.Map, subtitle: _manager.CurrentKey.Length > 0 ? _manager.CurrentKey : (hasZone ? "Zone loaded, automatic loading is off" : "No zone loaded")))
		{
			if (building)
			{
				M3Widgets.RowValue("Status", $"Building, {progress * 100:f0}%", color: M3.Scheme.Info);
				M3Widgets.LinearProgress(new Vector2(ImGui.GetContentRegionAvail().X, 4 * M3.Scale), progress);
			}
			else
			{
				M3Widgets.RowValue("Status", ready ? "Ready" : "Not loaded", color: ready ? M3.Scheme.Success : M3.Scheme.OnSurfaceVariant);
			}

			M3Widgets.RowValue("Flying", _manager.IsVolumeLoading ? "Loading" : _manager.HasVolume ? "Supported" : "Not available in this zone");

			if (M3Widgets.RowButton("Reload", "Reload", "Load this zone's saved mesh, or build one if there is none.", M3ButtonStyle.Tonal, FontAwesomeIcon.Redo, enabled: hasZone && !building))
			{
				if (_manager.Reload(true))
				{
					M3Snackbar.Show("Reloading the mesh.");
				}
			}

			if (M3Widgets.RowHoldButton("Rebuild", "Hold to rebuild", "Build this zone's mesh again and replace the saved one. This can take a while in large zones.", 1, M3ButtonStyle.Danger, FontAwesomeIcon.Hammer, enabled: hasZone && !building))
			{
				if (_manager.Reload(false))
				{
					M3Snackbar.Show("Rebuilding the mesh.");
				}
			}
		}

		using (M3Card.Begin("overview_path", "Pathfinding", FontAwesomeIcon.Route))
		{
			var queued = _manager.NumQueuedPathfindRequests;
			var running = _manager.NumRunningPathfindRequests;
			M3Widgets.RowValue("Queries", _manager.PathfindInProgress ? (queued > 0 ? $"{running} running, {queued} queued" : $"{running} running") : "Idle");

			var remaining = _path.WaypointCount;
			M3Widgets.RowValue("Active path", remaining > 0 ? $"{remaining} waypoint{(remaining == 1 ? "" : "s")} left" : "None", color: remaining > 0 ? M3.Scheme.Primary : null);

			M3Widgets.RowSwitch("Allow movement", ref _path.MovementAllowed, "When this is off, the path stays active but your character doesn't move along it.");

			if (M3Widgets.RowButton("Stop", "Stop", "Stop following the current path.", M3ButtonStyle.Outlined, FontAwesomeIcon.Stop, enabled: remaining > 0 || _move.TaskInProgress))
			{
				_move.Stop();
			}
		}
	}

	private void DrawAbout()
	{
		var scheme = M3.Scheme;
		var manifest = Service.PluginInterface.Manifest;

		using (M3Card.Begin("about_hero", null, style: M3CardStyle.Elevated))
		{
			using (ImRaii.PushFont(M3.TitleLarge))
			using (ImRaii.PushColor(ImGuiCol.Text, M3.TextColor(scheme.Primary)))
			{
				ImGui.TextWrapped(manifest.Punchline ?? MaterialUI.ProductName);
			}

			ImGui.Dummy(new Vector2(0f, M3.Space2));

			using (ImRaii.PushColor(ImGuiCol.Text, M3.TextColor(scheme.OnSurfaceVariant)))
			{
				ImGui.TextWrapped(manifest.Description ?? "");
			}

			ImGui.Dummy(new Vector2(0f, M3.Space3));

			if (M3Support.DiscordButton("##about_discord"))
			{
				MaterialUI.OpenLink(M3Support.DiscordInvite, "Discord");
			}

			ImGui.SameLine(0f, M3.Space2);
			if (M3Support.KofiButton("##about_kofi"))
			{
				MaterialUI.OpenLink(M3Support.KofiUrl, "Ko-fi");
			}

			ImGui.Dummy(new Vector2(0f, M3.Space2));
			if (M3Widgets.Button("##about_tutorial", "Open first start tutorial", M3ButtonStyle.Tonal, FontAwesomeIcon.GraduationCap))
			{
				Tutorial.Show();
			}

			ImGui.Dummy(new Vector2(0f, M3.Space3));
			M3Widgets.Pill("##about_version", $"Version {manifest.AssemblyVersion}", scheme.Tertiary, FontAwesomeIcon.InfoCircle);
		}
	}
}
