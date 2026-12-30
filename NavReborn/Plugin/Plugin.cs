using Dalamud.Common;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons;
using NavReborn.Configuration;
using NavReborn.Core.Utils;
using NavReborn.Debug;
using NavReborn.Management;
using NavReborn.Movement;
using NavReborn.Scene;
using NavReborn.UI;
using NavReborn.Utils;
using System;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace NavReborn.Plugin;

public sealed class Plugin : IDalamudPlugin
{
	private readonly WindowSystem WindowSystem = new("NavReborn");
	private readonly NavmeshManager _navmeshManager = null!;
	private readonly MeshPreloader _meshPreloader = null!;
	private readonly FollowPath _followPath = null!;
	private readonly AsyncMoveRequest _asyncMove = null!;
	private readonly DTRProvider _dtrProvider = null!;
	private readonly MainWindow _wndMain = null!;
	private readonly IPCProvider _ipcProvider = null!;
	private readonly ConfigHost _configHost = null!;
	private readonly bool _ecommonsInitialized;
	private readonly bool _materialUiInitialized;
	private readonly bool _commandRegistered;

	private const string Command = "/navreborn";

	public Plugin(IDalamudPluginInterface dalamud)
	{
		if (!dalamud.ConfigDirectory.Exists)
		{
			dalamud.ConfigDirectory.Create();
		}

		var dalamudRoot = dalamud.GetType().Assembly.
				GetType("Dalamud.Service`1", true)!.MakeGenericType(dalamud.GetType().Assembly.GetType("Dalamud.Dalamud", true)!).
				GetMethod("Get")!.Invoke(null, BindingFlags.Default, null, [], null);
		var dalamudStartInfo = (DalamudStartInfo)dalamudRoot?.GetType().GetProperty("StartInfo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(dalamudRoot)!;
		InteropGenerator.Runtime.Resolver.GetInstance.Setup(0, dalamudStartInfo.GameVersion?.ToString() ?? "", new(Path.Combine(dalamud.ConfigDirectory.FullName, "cs.json")));
		FFXIVClientStructs.Interop.Generated.Addresses.Register();
		InteropGenerator.Runtime.Resolver.GetInstance.Resolve();

		dalamud.Create<Service>();
		try
		{
			ECommonsMain.Init(dalamud, this);
			_ecommonsInitialized = true;
			Service.Log.Information($"SIMD capabilities: {SimdCapabilities.Describe()}");
			OutOfProcessBuilder.EnsureCheckedAsync();
			var store = ConfigStore.Load(dalamud.ConfigFile.FullName);
			store.Changed += OnSettingChanged;
			Service.Config = store.Config;

			MaterialUI.Initialize(dalamud, Service.Config);
			_materialUiInitialized = true;

			_navmeshManager = new(new($"{dalamud.ConfigDirectory.FullName}/meshcache"));
			_meshPreloader = new(_navmeshManager);
			_followPath = new(dalamud, _navmeshManager);
			_asyncMove = new(_navmeshManager, _followPath);
			_dtrProvider = new(_navmeshManager, _asyncMove, _followPath);
			_wndMain = new(_navmeshManager, _followPath, _asyncMove, _dtrProvider, _meshPreloader, dalamud.ConfigDirectory.FullName);
			_ipcProvider = new(_navmeshManager, _followPath, _asyncMove, _wndMain);

			WindowSystem.AddWindow(_wndMain);
			WindowSystem.AddWindow(_wndMain.Tutorial);
			_configHost = new(dalamud, Service.Framework, Service.NotificationManager, store, WindowSystem);

			dalamud.UiBuilder.Draw += Draw;
			dalamud.UiBuilder.OpenMainUi += OpenMainUi;
			dalamud.UiBuilder.OpenConfigUi += _wndMain.OpenSettings;

			var cmd = new CommandInfo(OnCommand)
			{
				HelpMessage = """
            Opens the NavReborn window.
            /navreborn moveto <X> <Y> <Z> → move to raw coordinates
            /navreborn movedir <X> <Y> <Z> → move this many units over (relative to player facing)
            /navreborn movetarget → move to target's position
            /navreborn moveflag → move to flag position
            /navreborn flyto <X> <Y> <Z> → fly to raw coordinates
            /navreborn flydir <X> <Y> <Z> → fly this many units over (relative to player facing)
            /navreborn flytarget → fly to target's position
            /navreborn flyflag → fly to flag position
            /navreborn stop → stop all movement
            /navreborn reload → reload the current zone's saved mesh
            /navreborn rebuild → rebuild the current zone's mesh from scratch
            /navreborn aligncamera → toggle aligning camera to movement direction
            /navreborn aligncamera true|yes|enable → enable aligning camera to movement direction
            /navreborn aligncamera false|no|disable → disable aligning camera to movement direction
            /navreborn dtr → show or hide the server info bar entry
            /navreborn collider → show or hide the game's collision geometry
            /navreborn cfg → list, read and change settings from chat
            /navreborn tutorial → open the tutorial
            """,

				ShowInHelp = true,
			};
			Service.CommandManager.AddHandler(Command, cmd);
			_commandRegistered = true;

			Service.Framework.Update += OnUpdate;
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	private static void SafeDispose(Action action)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			Service.Log.Error($"Dispose step failed: {ex}");
		}
	}

	public void Dispose()
	{
		SafeDispose(() => Service.Framework.Update -= OnUpdate);
		if (_commandRegistered)
		{
			SafeDispose(() => Service.CommandManager.RemoveHandler(Command));
		}
		SafeDispose(() => Service.PluginInterface.UiBuilder.Draw -= Draw);
		SafeDispose(() => Service.PluginInterface.UiBuilder.OpenMainUi -= OpenMainUi);
		if (_wndMain != null)
		{
			SafeDispose(() => Service.PluginInterface.UiBuilder.OpenConfigUi -= _wndMain.OpenSettings);
		}
		SafeDispose(() => _configHost?.Dispose());
		SafeDispose(WindowSystem.RemoveAllWindows);
		SafeDispose(() => _ipcProvider?.Dispose());
		SafeDispose(() => _wndMain?.Dispose());
		SafeDispose(() => _dtrProvider?.Dispose());
		SafeDispose(() => _asyncMove?.Dispose());
		SafeDispose(() => _followPath?.Dispose());
		SafeDispose(() => _meshPreloader?.Dispose());
		SafeDispose(() => _navmeshManager?.Dispose());
		if (_materialUiInitialized)
		{
			SafeDispose(MaterialUI.Dispose);
		}
		SafeDispose(FloodFill.Clear);
		if (_ecommonsInitialized)
		{
			SafeDispose(ECommonsMain.Dispose);
		}
	}

	private static void OnSettingChanged(ConfigSetting setting)
	{
		if (setting.Key == nameof(Config.LogRecentPaths))
		{
			PathLog.OnEnabledChanged();
		}
	}

	public static void DuoLog(Exception ex)
	{
		DuoLog(ex, ex.Message);
		ExceptionDispatchInfo.Capture(ex).Throw();
	}

	public static void DuoLog(Exception ex, string message)
	{
		Service.ChatGui.Print($"[{Service.PluginInterface.Manifest.Name}] {message}");
		Service.Log.Error(ex, message);
	}

	private void OnUpdate(IFramework fwk)
	{
		_navmeshManager.Update();
		_meshPreloader.Update();
		_followPath.Update(fwk);
		_asyncMove.Update();
		_dtrProvider.Update();
	}

	private void OpenMainUi()
	{
		_wndMain.Open(MainWindow.OverviewPageId);
	}

	private void Draw()
	{
		MaterialUI.BeginFrame();
		_configHost.BeforeDraw();
		WindowSystem.Draw();
		_configHost.AfterDraw();
		_wndMain.EndFrame();
	}

	private void OnCommand(string command, string arguments)
	{
		Service.Log.Debug($"cmd: '{command}', args: '{arguments}'");
		if (arguments.Length == 0)
		{
			_wndMain.Toggle();
			return;
		}

		var args = arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		if (args.Length == 0)
		{
			return;
		}

		switch (args[0])
		{
			case "reload":
			_navmeshManager.Reload(true);
			break;
			case "rebuild":
			_navmeshManager.Reload(false);
			break;
			case "moveto":
			MoveToCommand(args, false, false);
			break;
			case "movedir":
			MoveToCommand(args, true, false);
			break;
			case "movetarget":
			var moveTarget = Service.TargetManager.Target;
			if (moveTarget != null)
			{
				_asyncMove.MoveTo(moveTarget.Position, false);
			}
			break;
			case "moveflag":
			MoveFlagCommand(false);
			break;
			case "flyto":
			MoveToCommand(args, false, true);
			break;
			case "flydir":
			MoveToCommand(args, true, true);
			break;
			case "flytarget":
			var flyTarget = Service.TargetManager.Target;
			if (flyTarget != null)
			{
				_asyncMove.MoveTo(flyTarget.Position, true);
			}
			break;
			case "flyflag":
			MoveFlagCommand(true);
			break;
			case "stop":
			_asyncMove.Stop();
			break;
			case "aligncamera":
			if (args.Length == 1)
			{
				Config.Set(nameof(Config.AlignCameraToMovement), !Service.Config.AlignCameraToMovement);
			}
			else
			{
				AlignCameraCommand(args[1]);
			}
			break;
			case "dtr":
			Config.Set(nameof(Config.EnableDTR), !Service.Config.EnableDTR);
			break;
			case "collider":
			Config.Set(nameof(Config.ForceShowGameCollision), !Service.Config.ForceShowGameCollision);
			break;
			case "tutorial":
			_wndMain.Tutorial.Show();
			break;
			case "cfg":
			foreach (var line in ConfigCommand.Run(ConfigStore.Instance, arguments.Trim()[args[0].Length..]))
			{
				Service.ChatGui.Print(line);
			}
			break;
		}
	}

	private void MoveToCommand(string[] args, bool relativeToPlayer, bool fly)
	{
		var originActor = relativeToPlayer ? Service.ObjectTable.LocalPlayer : null;
		var origin = originActor?.Position ?? new();
		static bool TryCoordinate(string arg, out float value) =>
			float.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

		if (args.Length != 4 || !TryCoordinate(args[1], out var x) || !TryCoordinate(args[2], out var y) || !TryCoordinate(args[3], out var z))
		{
			Service.ChatGui.Print($"Usage: {Command} {args[0]} <X> <Y> <Z>");
			return;
		}
		var offset = new Vector3(x, y, z);
		if (originActor != null)
		{
			offset = Vector3.Transform(offset, Matrix4x4.CreateRotationY(originActor.Rotation));
		}

		_asyncMove.MoveTo(origin + offset, fly);
	}

	private void MoveFlagCommand(bool fly)
	{
		if (_navmeshManager.Query == null)
		{
			return;
		}

		var pt = MapUtils.FlagToPoint(_navmeshManager.Query);
		if (pt == null)
		{
			return;
		}

		_asyncMove.MoveTo(pt.Value, fly);
	}

	private static void AlignCameraCommand(string arg)
	{
		arg = arg.ToLower();
		if (arg == "true" || arg == "yes" || arg == "enable")
		{
			Config.Set(nameof(Config.AlignCameraToMovement), true);
		}
		else if (arg == "false" || arg == "no" || arg == "disable")
		{
			Config.Set(nameof(Config.AlignCameraToMovement), false);
		}
	}
}
