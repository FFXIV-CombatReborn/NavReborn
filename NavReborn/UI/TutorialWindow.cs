using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using NavReborn.Debug;
using NavReborn.Management;
using NavReborn.Plugin;
using RebornMaterial;
using System;
using System.Numerics;

namespace NavReborn.UI;

internal sealed class TutorialWindow : M3Window
{
	private const ImGuiWindowFlags BaseFlags = ImGuiWindowFlags.NoTitleBar
		| ImGuiWindowFlags.NoCollapse
		| ImGuiWindowFlags.NoScrollbar
		| ImGuiWindowFlags.NoScrollWithMouse
		| ImGuiWindowFlags.NoSavedSettings;

	private const string BannerResource = "NavReborn.Banner.jpg";
	private const float StepperLabelBreakpoint = 720f;
	private const float PageTransitionDuration = 0.18f;

	private static readonly Vector2 PreferredSize = new(900f, 720f);

	private enum Chapter : byte
	{
		GettingStarted,
		Configure,
		WrapUp,
	}

	private readonly record struct PageLink(string Label, string PageId);

	private sealed record Step(string Title, FontAwesomeIcon Icon, Chapter Chapter, string Summary, Action Draw, params PageLink[] Pages);

	private readonly record struct Tile(FontAwesomeIcon Icon, string Title, string Text, Vector4 Accent);

	private readonly record struct CommandHelp(string Command, string Description);

	private static readonly CommandHelp[] Commands =
	[
		new("/navreborn", "Open or close the NavReborn window."),
		new("/navreborn moveflag", "Walk to the flag on your map."),
		new("/navreborn flyflag", "Fly to the flag on your map, in zones where you can fly."),
		new("/navreborn movetarget", "Walk to your current target."),
		new("/navreborn stop", "Stop all movement. Put this one in a macro so it's quick to reach."),
		new("/navreborn rebuild", "Build the current zone's mesh again from scratch."),
		new("/navreborn dtr", "Show or hide the server info bar entry."),
		new("/navreborn cfg", "List, read and change settings from chat."),
		new("/navreborn tutorial", "Open this tutorial."),
	];

	private readonly MainWindow _window;
	private readonly NavRebornSettings _settings;
	private readonly NavmeshManager _manager;
	private readonly Step[] _steps;
	private readonly bool[] _seen;

	private readonly M3HeroHeader _hero = new()
	{
		Height = 200f,
		MaxImageHeight = 200f,
		ImageFocus = new Vector2(0.5f, 0.25f),
		ImageBlend = 0.14f,
	};

	private int _stepIndex;
	private double _stepShownAt;
	private bool _scrollToTop;
	private bool _revealStep;

	public TutorialWindow(MainWindow window, NavRebornSettings settings, NavmeshManager manager)
		: base($"{MaterialUI.ProductName} Tutorial###NavRebornTutorial", BaseFlags)
	{
		_window = window;
		_settings = settings;
		_manager = manager;
		SizeConstraints = new WindowSizeConstraints
		{
			MinimumSize = new Vector2(560f, 540f),
			MaximumSize = new Vector2(1600f, 1400f),
		};
		RespectCloseHotkey = true;
		AllowPinning = false;
		AllowClickthrough = false;
		IsOpen = !Service.Config.TutorialDone;

		_steps =
		[
			new("Welcome", FontAwesomeIcon.Rocket, Chapter.GettingStarted,
				"NavReborn works out where your character can walk and fly, finds a path, and moves your character along it. This tutorial covers the main settings and takes a few minutes.",
				DrawWelcome),

			new("Appearance", FontAwesomeIcon.Palette, Chapter.GettingStarted,
				"Every NavReborn window takes its colors from a single accent color. Pick one you like and set the text and control sizes. This window updates as you change them.",
				() => DrawGroup(M3Appearance.PageId, "theme"),
				new PageLink("Open the Appearance page", M3Appearance.PageId)),

			new("The NavReborn window", FontAwesomeIcon.Compass, Chapter.GettingStarted,
				"Type /navreborn in chat to open the NavReborn window. It has these pages and controls.",
				DrawWindowTour,
				new PageLink("Open the Overview page", MainWindow.OverviewPageId)),

			new("Loading meshes", FontAwesomeIcon.Map, Chapter.Configure,
				"A mesh is a map of where your character can walk and fly in a zone. NavReborn builds it the first time you visit, saves it, and loads the saved copy after that.",
				DrawLoading,
				new PageLink("Open General settings", NavRebornSettings.GeneralPageId),
				new PageLink("Open the Overview page", MainWindow.OverviewPageId)),

			new("Preloading", FontAwesomeIcon.Hammer, Chapter.Configure,
				"The Meshes page can build meshes ahead of time, so you don't have to wait the first time you enter a zone or duty.",
				DrawPreloading,
				new PageLink("Open the Meshes page", MeshSettings.PageId)),

			new("Movement", FontAwesomeIcon.Running, Chapter.Configure,
				"These settings control how your character follows a path, and whether moving it yourself stops the path.",
				DrawMovement,
				new PageLink("Open General settings", NavRebornSettings.GeneralPageId)),

			new("Stuck detection", FontAwesomeIcon.ExclamationTriangle, Chapter.Configure,
				"NavReborn can stop a path when your character stops making progress, and then try again.",
				DrawStuck,
				new PageLink("Open General settings", NavRebornSettings.GeneralPageId)),

			new("Status and overlays", FontAwesomeIcon.Eye, Chapter.Configure,
				"The server info bar and the overlays show what NavReborn is doing, even while its window is closed.",
				DrawStatus,
				new PageLink("Open General settings", NavRebornSettings.GeneralPageId)),

			new("Commands", FontAwesomeIcon.Terminal, Chapter.WrapUp,
				"These work in chat and in macros. Click one to copy it.",
				DrawCommands),

			new("Fixing problems", FontAwesomeIcon.Wrench, Chapter.WrapUp,
				"If a path looks wrong, rebuild the mesh. If that doesn't fix it, report the problem with a path log.",
				DrawTroubleshooting,
				new PageLink("Open the Overview page", MainWindow.OverviewPageId)),

			new("Try it out", FontAwesomeIcon.FlagCheckered, Chapter.WrapUp,
				"This is the last step. NavReborn only moves your character when you or another plugin asks it to.",
				DrawFinish),
		];

		_seen = new bool[_steps.Length];
	}

	public void Show()
	{
		if (IsOpen)
		{
			BringToFront();
			return;
		}

		IsOpen = true;
	}

	public override bool DrawConditions()
	{
		return Service.ClientState.IsLoggedIn && Service.ObjectTable.LocalPlayer != null;
	}

	public override void OnOpen()
	{
		Array.Clear(_seen);
		ShowStep(0);
		base.OnOpen();
	}

	public override void OnClose()
	{
		Config.Set(nameof(Config.TutorialDone), true);
		_hero.Reset();
		base.OnClose();
	}

	protected override void PreDrawThemed()
	{
		var viewport = ImGui.GetMainViewport();
		ImGui.SetNextWindowSize(Vector2.Min(PreferredSize * M3.Scale, viewport.Size * 0.9f), ImGuiCond.FirstUseEver);
		ImGui.SetNextWindowPos(viewport.Pos + (viewport.Size * 0.5f), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
	}

	public override void Draw()
	{
		var scale = M3.Scale;
		var style = ImGui.GetStyle();

		DrawHeader();

		var origin = ImGui.GetCursorScreenPos();
		var available = ImGui.GetContentRegionAvail();
		var footerHeight = style.ItemSpacing.Y + M3.Space2 + M3Widgets.ButtonHeight;
		var bodyHeight = MathF.Max(80f * scale, available.Y - footerHeight);
		var compact = ImGui.GetWindowWidth() < StepperLabelBreakpoint * scale;
		var stepperWidth = compact ? 52f * scale : MathF.Min(220f * scale, available.X * 0.34f);
		var gap = style.ItemSpacing.X;

		DrawStepper(stepperWidth, bodyHeight, compact);

		var dividerX = origin.X + stepperWidth + (gap * 0.5f);
		ImGui.GetWindowDrawList().AddLine(new Vector2(dividerX, origin.Y), new Vector2(dividerX, origin.Y + bodyHeight),
			M3.U32(M3.Scheme.OutlineVariant, 0.45f), 1f * scale);

		ImGui.SameLine(0f, gap);
		var pageMin = ImGui.GetCursorScreenPos();
		DrawPage(bodyHeight);

		DrawFooter();

		M3Snackbar.Draw(pageMin, new Vector2(origin.X + available.X, origin.Y + bodyHeight));
	}

	private void ShowStep(int index)
	{
		_stepIndex = Math.Clamp(index, 0, _steps.Length - 1);
		_seen[_stepIndex] = true;
		_stepShownAt = ImGui.GetTime();
		_scrollToTop = true;
		_revealStep = true;
	}

	private bool Reached(int index)
	{
		return index == _stepIndex || _seen[index];
	}

	private static string ChapterName(Chapter chapter)
	{
		return chapter switch
		{
			Chapter.GettingStarted => "GETTING STARTED",
			Chapter.Configure => "CONFIGURE",
			_ => "WRAP UP",
		};
	}

	private static IDalamudTextureWrap? GetBanner()
	{
		return Service.TextureProvider.GetFromManifestResource(typeof(TutorialWindow).Assembly, BannerResource)
			.TryGetWrap(out var banner, out _) ? banner : null;
	}

	private void DrawHeader()
	{
		var (min, max) = _hero.Draw(GetBanner());
		DrawCloseButton(max.X, min.Y);

		ImGui.SetCursorScreenPos(new Vector2(ImGui.GetWindowPos().X + ImGui.GetStyle().WindowPadding.X, max.Y + (4f * M3.Scale)));
		DrawIdentity();
		ImGui.Dummy(new Vector2(0f, M3.Space1));
	}

	private static void DrawIdentity()
	{
		const string title = $"Welcome to {MaterialUI.ProductName}";
		const string subtitle = "First start tutorial";

		var s = M3.Scheme;
		var scale = M3.Scale;
		var origin = ImGui.GetCursorScreenPos();
		var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);

		float titleHeight;
		float subtitleHeight;
		using (ImRaii.PushFont(M3.HeadlineSmall))
		{
			titleHeight = ImGui.GetTextLineHeight();
		}

		using (ImRaii.PushFont(M3.TitleMedium))
		{
			subtitleHeight = ImGui.GetTextLineHeight();
		}

		var textHeight = titleHeight + (2f * scale) + subtitleHeight;
		var height = MathF.Max(40f * scale, textHeight);
		ImGui.Dummy(new Vector2(width, height));
		var drawList = ImGui.GetWindowDrawList();

		var logoMin = origin + new Vector2(2f * scale, 0f);
		M3Brand.DrawLogo(drawList, logoMin, height);

		var textX = logoMin.X + height + (14f * scale);
		var textWidth = MathF.Max(24f * scale, origin.X + width - textX);
		var textY = origin.Y + ((height - textHeight) * 0.5f);
		using (ImRaii.PushFont(M3.HeadlineSmall))
		{
			drawList.AddText(new Vector2(textX, textY), M3.TextU32(s.OnSurface), M3Navigation.Truncate(title, textWidth));
		}

		using (ImRaii.PushFont(M3.TitleMedium))
		{
			drawList.AddText(new Vector2(textX, textY + titleHeight + (2f * scale)), M3.TextU32(s.Primary), M3Navigation.Truncate(subtitle, textWidth));
		}
	}

	private void DrawCloseButton(float right, float top)
	{
		var inset = 14f * M3.Scale;
		_ = M3Widgets.WindowActions("##tutorial_actions", new Vector2(right - inset, top + inset), [], out var closed, closeTooltip: "Close the tutorial");
		if (closed)
		{
			IsOpen = false;
		}
	}

	private void DrawStepper(float width, float height, bool compact)
	{
		using var child = ImRaii.Child("##tutorial_stepper", new Vector2(width, height), false, ImGuiWindowFlags.NoScrollbar);
		if (!child)
		{
			return;
		}

		var s = M3.Scheme;
		var scale = M3.Scale;
		var rowWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
		var rowHeight = M3.FitText(38f, 7f);
		var drawList = ImGui.GetWindowDrawList();

		float numberHeight;
		using (ImRaii.PushFont(M3.LabelSmall))
		{
			numberHeight = ImGui.GetTextLineHeight();
		}

		var diameter = MathF.Min(MathF.Max(24f * scale, numberHeight + (8f * scale)), rowHeight - (6f * scale));
		var radius = diameter * 0.5f;
		var connectorGap = 3f * scale;

		using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
		for (var i = 0; i < _steps.Length; ++i)
		{
			var step = _steps[i];
			var current = i == _stepIndex;
			var done = _seen[i] && !current;

			if (current && _revealStep)
			{
				ImGui.SetScrollHereY(0.5f);
				_revealStep = false;
			}

			if (ImGui.InvisibleButton($"##tutorial_step_{i}", new Vector2(rowWidth, rowHeight)) && !current)
			{
				ShowStep(i);
			}

			var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
			var held = ImGui.IsItemActive();
			var min = ImGui.GetItemRectMin();
			var max = ImGui.GetItemRectMax();
			var rounding = rowHeight * 0.5f;
			var selection = M3Motion.Approach($"##tutorial_step_selection_{i}", current ? 1f : 0f, M3Motion.EmphasisedDuration);

			if (selection > 0.01f)
			{
				drawList.AddRectFilled(min, max, M3.U32(s.SecondaryContainer, 0.95f * selection), rounding);
			}

			if (hovered || held)
			{
				drawList.AddRectFilled(min, max, M3.U32(s.OnSurface, held ? M3.StatePressed : M3.StateHover), rounding);
				ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
			}

			var center = new Vector2(compact ? min.X + (rowWidth * 0.5f) : min.X + (10f * scale) + radius, min.Y + (rowHeight * 0.5f));

			if (i > 0)
			{
				DrawConnector(drawList, center.X, min.Y, center.Y - radius - connectorGap, Reached(i));
			}

			if (i < _steps.Length - 1)
			{
				DrawConnector(drawList, center.X, center.Y + radius + connectorGap, max.Y, Reached(i + 1));
			}

			if (current)
			{
				drawList.AddCircleFilled(center, radius, M3.U32(s.Primary), 32);
				DrawStepNumber(drawList, center, i + 1, s.OnPrimary);
			}
			else if (done)
			{
				drawList.AddCircleFilled(center, radius, M3.U32(s.PrimaryContainer), 32);
				M3Draw.IconCentered(drawList, FontAwesomeIcon.Check, center - new Vector2(radius), center + new Vector2(radius), s.OnPrimaryContainer);
			}
			else
			{
				drawList.AddCircleFilled(center, radius, M3.U32(s.SurfaceContainerHighest), 32);
				drawList.AddCircle(center, radius - (0.75f * scale), M3.U32(s.Outline, 0.8f), 32, 1.5f * scale);
				DrawStepNumber(drawList, center, i + 1, s.OnSurfaceVariant);
			}

			if (!compact)
			{
				var textX = center.X + radius + (12f * scale);
				var label = M3Navigation.Truncate(step.Title, MathF.Max(8f * scale, max.X - textX - (10f * scale)));
				var color = current ? s.OnSecondaryContainer
					: done ? M3.Alpha(s.OnSurface, 0.9f)
					: M3.Alpha(s.OnSurfaceVariant, 0.85f);
				drawList.AddText(new Vector2(textX, center.Y - (ImGui.CalcTextSize(label).Y * 0.5f)), M3.TextU32(color), label);
			}
			else if (hovered)
			{
				M3Tooltip.Show($"{i + 1}. {step.Title}");
			}
		}
	}

	private static void DrawConnector(ImDrawListPtr drawList, float x, float top, float bottom, bool reached)
	{
		if (bottom - top < 0.5f)
		{
			return;
		}

		var s = M3.Scheme;
		var color = reached ? M3.Alpha(s.Primary, 0.7f) : M3.Alpha(s.OutlineVariant, 0.9f);
		drawList.AddLine(new Vector2(x, top), new Vector2(x, bottom), M3.U32(color), 2f * M3.Scale);
	}

	private static void DrawStepNumber(ImDrawListPtr drawList, Vector2 center, int number, Vector4 color)
	{
		using var font = ImRaii.PushFont(M3.LabelSmall);
		var text = number.ToString();
		drawList.AddText(center - (ImGui.CalcTextSize(text) * 0.5f), M3.TextU32(color), text);
	}

	private void DrawPage(float height)
	{
		var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(M3.Space1, 0f));
		using var child = ImRaii.Child("##tutorial_page", new Vector2(0f, height), false, ImGuiWindowFlags.AlwaysUseWindowPadding);
		padding.Dispose();

		if (!child)
		{
			return;
		}

		if (_scrollToTop)
		{
			ImGui.SetScrollY(0f);
			_scrollToTop = false;
		}

		var duration = M3Motion.Scaled(PageTransitionDuration);
		var progress = duration <= 0f ? 1f : Math.Clamp((float)(ImGui.GetTime() - _stepShownAt) / duration, 0f, 1f);
		progress = progress * progress * (3f - (2f * progress));
		using var fade = ImRaii.PushStyle(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * (0.2f + (0.8f * progress)));
		ImGui.Dummy(new Vector2(0f, M3.Space1 + ((1f - progress) * 10f * M3.Scale)));

		var step = _steps[_stepIndex];
		DrawStepHeader(step);

		using (ImRaii.PushId(_stepIndex))
		{
			step.Draw();
		}

		ImGui.Dummy(new Vector2(0f, M3.Space3));
	}

	private void DrawStepHeader(Step step)
	{
		var s = M3.Scheme;
		var scale = M3.Scale;
		var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
		var origin = ImGui.GetCursorScreenPos();
		var diameter = 48f * scale;
		var textX = origin.X + diameter + (16f * scale);
		var textWidth = MathF.Max(32f * scale, origin.X + width - textX);

		float overlineHeight;
		float titleHeight;
		using (ImRaii.PushFont(M3.LabelSmall))
		{
			overlineHeight = ImGui.GetTextLineHeight();
		}

		using (ImRaii.PushFont(M3.HeadlineSmall))
		{
			titleHeight = ImGui.CalcTextSize(step.Title, false, textWidth).Y;
		}

		var textHeight = overlineHeight + (4f * scale) + titleHeight;
		var height = MathF.Max(diameter, textHeight);
		var drawList = ImGui.GetWindowDrawList();

		var circleMin = new Vector2(origin.X, origin.Y + ((height - diameter) * 0.5f));
		var circleMax = circleMin + new Vector2(diameter);
		drawList.AddCircleFilled((circleMin + circleMax) * 0.5f, diameter * 0.5f, M3.U32(s.PrimaryContainer), 48);
		M3Draw.IconCentered(drawList, step.Icon, circleMin, circleMax, s.OnPrimaryContainer);

		var textTop = origin.Y + ((height - textHeight) * 0.5f);
		using (ImRaii.PushFont(M3.LabelSmall))
		{
			drawList.AddText(new Vector2(textX, textTop), M3.TextU32(s.Primary), M3Navigation.Truncate(ChapterName(step.Chapter), textWidth));
		}

		using (ImRaii.PushFont(M3.HeadlineSmall))
		{
			_ = M3Draw.WrappedText(step.Title, new Vector2(textX, textTop + overlineHeight + (4f * scale)), textWidth, s.OnSurface);
		}

		ImGui.SetCursorScreenPos(new Vector2(origin.X, origin.Y + height));
		ImGui.Dummy(new Vector2(width, M3.Space1));

		using (ImRaii.PushColor(ImGuiCol.Text, M3.TextColor(s.OnSurfaceVariant, 0.95f)))
		{
			ImGui.TextWrapped(step.Summary);
		}

		if (step.Pages.Length > 0)
		{
			ImGui.Dummy(new Vector2(0f, M3.Space1));
			var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
			for (var i = 0; i < step.Pages.Length; ++i)
			{
				var page = step.Pages[i];
				if (i > 0 && ImGui.GetItemRectMax().X + M3.Space2 + M3Widgets.ButtonWidth(FontAwesomeIcon.ExternalLinkAlt, page.Label) <= right)
				{
					ImGui.SameLine(0f, M3.Space2);
				}

				if (M3Widgets.Button($"##tutorial_open_page_{i}", page.Label, M3ButtonStyle.Tonal, FontAwesomeIcon.ExternalLinkAlt,
					tooltip: "Opens the NavReborn window on this page. The tutorial stays open."))
				{
					_window.Open(page.PageId);
				}
			}
		}

		ImGui.Dummy(new Vector2(0f, M3.Space3));
	}

	private void DrawFooter()
	{
		const string skipLabel = "Skip tutorial";
		const string backLabel = "Back";

		var s = M3.Scheme;
		var scale = M3.Scale;
		var last = _stepIndex == _steps.Length - 1;
		var origin = ImGui.GetCursorScreenPos();
		var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
		var right = origin.X + width;
		var gap = M3.Space2;
		var y = origin.Y + M3.Space2;

		ImGui.GetWindowDrawList().AddLine(origin, new Vector2(right, origin.Y), M3.U32(s.OutlineVariant, 0.5f), 1f * scale);

		var nextWidth = MathF.Max(M3Widgets.ButtonWidth(FontAwesomeIcon.ArrowRight, "Next"), M3Widgets.ButtonWidth(FontAwesomeIcon.Check, "Finish"));
		var backWidth = M3Widgets.ButtonWidth(FontAwesomeIcon.ArrowLeft, backLabel);

		ImGui.SetCursorScreenPos(new Vector2(right - nextWidth, y));
		if (M3Widgets.Button("##tutorial_next", last ? "Finish" : "Next", M3ButtonStyle.Filled, last ? FontAwesomeIcon.Check : FontAwesomeIcon.ArrowRight, nextWidth))
		{
			if (last)
			{
				IsOpen = false;
			}
			else
			{
				ShowStep(_stepIndex + 1);
			}
		}

		ImGui.SetCursorScreenPos(new Vector2(right - nextWidth - gap - backWidth, y));
		if (M3Widgets.Button("##tutorial_back", backLabel, M3ButtonStyle.Outlined, FontAwesomeIcon.ArrowLeft, backWidth, _stepIndex > 0))
		{
			ShowStep(_stepIndex - 1);
		}

		var progressLeft = origin.X;
		if (!last)
		{
			ImGui.SetCursorScreenPos(new Vector2(origin.X, y));
			if (M3Widgets.Button("##tutorial_skip", skipLabel, M3ButtonStyle.Text, tooltip: "Close the tutorial. You can reopen it any time from the About page."))
			{
				IsOpen = false;
			}

			progressLeft += M3Widgets.ButtonWidth(FontAwesomeIcon.None, skipLabel);
		}

		progressLeft += gap * 2f;
		var progressRight = right - nextWidth - gap - backWidth - (gap * 2f);
		if (progressRight - progressLeft >= 96f * scale)
		{
			DrawProgress(progressLeft, progressRight, y, M3Widgets.ButtonHeight);
		}

		ImGui.SetCursorScreenPos(new Vector2(origin.X, y + M3Widgets.ButtonHeight));
		ImGui.Dummy(new Vector2(width, 0f));
	}

	private void DrawProgress(float left, float right, float top, float height)
	{
		var scale = M3.Scale;
		var label = $"Step {_stepIndex + 1} of {_steps.Length}";
		var width = MathF.Min(right - left, 320f * scale);
		left += (right - left - width) * 0.5f;

		using var font = ImRaii.PushFont(M3.LabelSmall);
		var labelSize = ImGui.CalcTextSize(label);
		var barHeight = 4f * scale;
		var labelGap = 6f * scale;
		var blockTop = top + ((height - (labelSize.Y + labelGap + barHeight)) * 0.5f);

		ImGui.GetWindowDrawList().AddText(new Vector2(left + ((width - labelSize.X) * 0.5f), blockTop), M3.TextU32(M3.Scheme.OnSurfaceVariant, 0.9f), label);

		var fraction = M3Motion.Approach("##tutorial_progress", (_stepIndex + 1) / (float)_steps.Length, M3Motion.EmphasisedDuration);
		ImGui.SetCursorScreenPos(new Vector2(left, blockTop + labelSize.Y + labelGap));
		M3Widgets.LinearProgress(new Vector2(width, barHeight), fraction);
	}

	private static void DrawWelcome()
	{
		var s = M3.Scheme;

		M3Widgets.SectionLabel("How it works");
		DrawTiles(
		[
			new(FontAwesomeIcon.Map, "Maps the zone",
				"Reads the zone's terrain and objects, and builds a mesh of everywhere you can walk or fly.", s.Primary),
			new(FontAwesomeIcon.Route, "Finds a path",
				"Works out a path across that mesh from where you are to your destination.", s.Tertiary),
			new(FontAwesomeIcon.Running, "Moves your character",
				"Follows the path point by point until you arrive or stop it.", s.Secondary),
		]);

		Gap(12f);
		DrawInfoCard("tutorial_welcome_tour", "In this tutorial", FontAwesomeIcon.MapSigns,
			"Appearance settings and the pages of the NavReborn window.",
			"Loading and building meshes, and preloading them for zones and duties.",
			"Movement, stuck detection, the server info bar and overlays.",
			"Chat commands and fixing problems.");

		DrawNote("Other plugins can use NavReborn to move your character, such as GatherBuddy Reborn and BossMod Reborn. These settings apply to that movement too.");
		DrawNote("The settings in this tutorial are the same ones as in the NavReborn window, and changes apply straight away. Use the list on the left to jump between steps. You can close the tutorial at any time.");
	}

	private static void DrawWindowTour()
	{
		var s = M3.Scheme;

		DrawTiles(
		[
			new(FontAwesomeIcon.Route, "Overview",
				"Shows the mesh for the zone you're in and the path being followed. Has buttons to reload or rebuild the mesh and to stop the path.", s.Primary),
			new(FontAwesomeIcon.Cog, "General settings",
				"Loading, movement, stuck detection, the server info bar and overlays.", s.Primary),
			new(FontAwesomeIcon.MapMarkedAlt, "Meshes",
				"Lists which zones and duties have a mesh. Has buttons to build the missing ones.", s.Tertiary),
			new(FontAwesomeIcon.Search, "Search",
				"Use the field above the page list to find any setting, zone or duty by name.", s.Tertiary),
			new(FontAwesomeIcon.Undo, "Reset arrow",
				"Appears next to a setting you have changed. Click it to go back to the default.", s.Secondary),
			new(FontAwesomeIcon.Plug, "Plug icon",
				"Appears while another plugin has temporarily changed a setting. If you change it yourself, your value is kept.", s.Secondary),
		]);

		Gap(12f);
		DrawInfoCard("tutorial_window_options", "Window options", FontAwesomeIcon.WindowMaximize,
			"The window options menu in the top-right bar can pin the window to lock it in place, or make it clickthrough so that clicks pass through it.",
			"That menu also sets the window's opacity and background blur. The Appearance page has the same options.",
			"The pages under Tools are for inspecting meshes and collision. You won't normally need them.");
	}

	private void DrawLoading()
	{
		var (status, accent) = MeshStatus();
		_ = M3Widgets.Pill("##tutorial_mesh_status", $"This zone: {status}", accent, tooltip: "Updates as the mesh loads.");
		Gap(12f);

		DrawGroup(NavRebornSettings.GeneralPageId, "loading");

		DrawInfoCard("tutorial_loading_more", "More about loading", FontAwesomeIcon.InfoCircle,
			"The first build can take a while in large zones. Later visits load the saved mesh, which is much faster.",
			"With automatic loading off, the mesh isn't loaded until you press Reload on the Overview page or run /navreborn reload.",
			"With \"Build in separate process\" on, builds can use CPU cores that the game isn't using. If the separate process isn't available, meshes are built inside the game instead.");
	}

	private static void DrawPreloading()
	{
		var s = M3.Scheme;

		if (MeshPreloader.UnavailableReason is { } reason)
		{
			_ = M3Widgets.Banner("##tutorial_preload_unavailable", reason, M3Severity.Warning, FontAwesomeIcon.ExclamationTriangle);
			Gap(12f);
		}

		DrawTiles(
		[
			new(FontAwesomeIcon.Map, "Zones",
				"Overworld zones and cities. Each expansion has its own Preload button.", s.Primary),
			new(FontAwesomeIcon.Dungeon, "Duties",
				"Dungeons, trials, raids and other duties. Choose an expansion and a duty type, then preload everything in the list.", s.Tertiary),
		]);

		Gap(12f);
		DrawInfoCard("tutorial_preload_more", "More about preloading", FontAwesomeIcon.InfoCircle,
			"Preloading runs in the background and pauses while the zone you're in loads its own mesh. Press Stop to cancel the rest.",
			"The text next to the button shows how much disk space the built meshes use, and roughly how much more the missing ones need.",
			"A zone is skipped if quests you haven't finished will change its layout. Its mesh is built when you visit instead.");

		DrawNote("Preloading is optional. With automatic loading on, a missing mesh is built the first time you enter the zone or duty.");
	}

	private void DrawMovement()
	{
		DrawGroup(NavRebornSettings.GeneralPageId, "movement");

		DrawInfoCard("tutorial_movement_more", "More about movement", FontAwesomeIcon.InfoCircle,
			"With \"Cancel on input\" on, moving your character yourself stops the path. With it off, use /navreborn stop or the Stop button on the Overview page.",
			"\"Randomness\" only affects flying. Set it to 0 to get the same flight path every time.",
			"To keep your character still without cancelling the path, turn off \"Allow movement\" on the Overview page.");
	}

	private void DrawStuck()
	{
		DrawGroup(NavRebornSettings.GeneralPageId, "stuck");
		DrawNote("The defaults for tolerance and timeout suit most players. If a path stops while your character is still moving slowly, raise the timeout first.");
	}

	private void DrawStatus()
	{
		DrawGroup(NavRebornSettings.GeneralPageId, "dtr");
		DrawGroup(NavRebornSettings.GeneralPageId, "overlays");
		DrawNote("\"Show game collision\" draws a lot of geometry and is mostly useful for tracking down problems, so leave it off for normal play.");
	}

	private static void DrawCommands()
	{
		for (var i = 0; i < Commands.Length; ++i)
		{
			var command = Commands[i];
			if (M3SettingRow.NavigationRow($"##tutorial_command_{i}", command.Command, command.Description, FontAwesomeIcon.Terminal, FontAwesomeIcon.Copy))
			{
				ImGui.SetClipboardText(command.Command);
				M3Snackbar.Show($"Copied {command.Command}");
			}
		}

		Gap(8f);
		DrawNote("There are more commands, such as ones that move to exact coordinates. Type /xlhelp in chat to see them all.");
	}

	private void DrawTroubleshooting()
	{
		DrawInfoCard("tutorial_fix_route", "If a path looks wrong", FontAwesomeIcon.Route,
			"Hold Rebuild on the Overview page, or run /navreborn rebuild, to build the zone's mesh again.",
			"In a duty, rebuild once you're inside. Some arenas change as the duty loads, and a mesh preloaded from outside can miss those changes.",
			"Turn on \"Show waypoints\" to see the path being followed.");

		DrawGroup(NavRebornSettings.GeneralPageId, "diagnostics");
		DrawNote($"To report a problem, turn on \"Log recent paths\" and make the problem happen again. Then use \"Open folder\" to find {PathLog.FileName}, and attach it to your report.");
	}

	private void DrawFinish()
	{
		_ = M3Widgets.Banner("##tutorial_try_it",
			"Place a flag on your map somewhere nearby, then run /navreborn moveflag to walk there. Run /navreborn stop to cancel.",
			M3Severity.Success, FontAwesomeIcon.Flag);

		Gap(12f);
		M3Widgets.SectionLabel("Next steps");

		if (M3SettingRow.NavigationRow("##tutorial_finish_overview", "Open the Overview page",
			"Check that this zone's mesh is ready.", FontAwesomeIcon.Route, FontAwesomeIcon.ChevronRight))
		{
			_window.Open(MainWindow.OverviewPageId);
		}

		if (M3SettingRow.NavigationRow("##tutorial_finish_meshes", "Preload some meshes",
			"Build meshes for the zones and duties you visit most.", FontAwesomeIcon.MapMarkedAlt, FontAwesomeIcon.ChevronRight))
		{
			_window.Open(MeshSettings.PageId);
		}

		if (M3SettingRow.NavigationRow("##tutorial_finish_discord", "Get help on Discord",
			"Questions, bug reports and feedback.", FontAwesomeIcon.Comments, FontAwesomeIcon.ExternalLinkAlt))
		{
			MaterialUI.OpenLink(M3Support.DiscordInvite, "Discord");
		}

		Gap(8f);
		DrawNote("You can reopen this tutorial any time from the About page or with /navreborn tutorial.");
	}

	private (string Status, Vector4 Accent) MeshStatus()
	{
		var s = M3.Scheme;
		var progress = _manager.LoadTaskProgress;
		if (progress >= 0)
		{
			return ($"building, {progress * 100:f0}%", s.Info);
		}

		return _manager.Navmesh != null ? ("mesh ready", s.Success) : ("no mesh loaded", s.OnSurfaceVariant);
	}

	private void DrawGroup(string pageId, string groupId)
	{
		var group = _settings.FindGroup(pageId, groupId);
		using var card = M3Card.Begin($"tutorial_{group.Id}", group.Title, group.Icon, subtitle: group.Subtitle);
		foreach (var entry in group.Entries)
		{
			if (entry.IsVisible)
			{
				entry.Draw();
			}
		}
	}

	private static void Gap(float height)
	{
		ImGui.Dummy(new Vector2(0f, height * M3.Scale));
	}

	private static void DrawTiles(ReadOnlySpan<Tile> tiles)
	{
		var scale = M3.Scale;
		var width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
		var gap = M3.Space2;

		var columns = Math.Clamp((int)((width + gap) / ((200f * scale) + gap)), 1, tiles.Length);
		var rows = (tiles.Length + columns - 1) / columns;
		columns = (tiles.Length + rows - 1) / rows;

		var tileWidth = (width - (gap * (columns - 1))) / columns;
		var padding = 14f * scale;
		var textWidth = MathF.Max(16f * scale, tileWidth - (padding * 2f));
		var origin = ImGui.GetCursorScreenPos();
		var y = origin.Y;

		for (var first = 0; first < tiles.Length; first += columns)
		{
			var row = tiles.Slice(first, Math.Min(columns, tiles.Length - first));
			var height = 0f;
			foreach (ref readonly var tile in row)
			{
				height = MathF.Max(height, TileHeight(tile, textWidth, padding));
			}

			for (var i = 0; i < row.Length; ++i)
			{
				DrawTile(row[i], new Vector2(origin.X + ((tileWidth + gap) * i), y), new Vector2(tileWidth, height), padding, textWidth);
			}

			y += height + gap;
		}

		ImGui.SetCursorScreenPos(new Vector2(origin.X, y - gap));
		ImGui.Dummy(new Vector2(width, 0f));
	}

	private static float TileIconDiameter => 36f * M3.Scale;

	private static float TileHeight(in Tile tile, float textWidth, float padding)
	{
		float titleHeight;
		using (ImRaii.PushFont(M3.TitleMedium))
		{
			titleHeight = ImGui.CalcTextSize(tile.Title, false, textWidth).Y;
		}

		return padding + TileIconDiameter + (10f * M3.Scale) + titleHeight + (4f * M3.Scale) + ImGui.CalcTextSize(tile.Text, false, textWidth).Y + padding;
	}

	private static void DrawTile(in Tile tile, Vector2 min, Vector2 size, float padding, float textWidth)
	{
		var s = M3.Scheme;
		var scale = M3.Scale;
		var max = min + size;
		var drawList = ImGui.GetWindowDrawList();

		drawList.AddRectFilled(min, max, M3.U32(s.SurfaceContainerLow, 0.92f), M3.ShapeMedium);
		drawList.AddRect(min, max, M3.U32(s.OutlineVariant, 0.55f), M3.ShapeMedium, ImDrawFlags.None, 1f * scale);

		var iconMin = min + new Vector2(padding);
		var iconMax = iconMin + new Vector2(TileIconDiameter);
		drawList.AddCircleFilled((iconMin + iconMax) * 0.5f, TileIconDiameter * 0.5f, M3.U32(tile.Accent, 0.16f), 32);
		M3Draw.IconCentered(drawList, tile.Icon, iconMin, iconMax, tile.Accent);

		float titleBottom;
		using (ImRaii.PushFont(M3.TitleMedium))
		{
			titleBottom = M3Draw.WrappedText(tile.Title, new Vector2(min.X + padding, iconMax.Y + (10f * scale)), textWidth, s.OnSurface);
		}

		_ = M3Draw.WrappedText(tile.Text, new Vector2(min.X + padding, titleBottom + (4f * scale)), textWidth, M3.Alpha(s.OnSurfaceVariant, 0.92f));
	}

	private static void DrawInfoCard(string id, string title, FontAwesomeIcon icon, params ReadOnlySpan<string> bullets)
	{
		using var card = M3Card.Begin(id, title, icon);
		using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f) * M3.Scale);
		foreach (var bullet in bullets)
		{
			M3Text.Bullet(bullet);
		}
	}

	private static void DrawNote(string text)
	{
		_ = M3Widgets.Banner("##tutorial_note", text, M3Severity.Info, FontAwesomeIcon.Lightbulb);
		Gap(8f);
	}
}
