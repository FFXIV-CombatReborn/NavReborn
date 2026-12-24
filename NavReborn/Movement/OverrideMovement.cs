using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using NavReborn.Core.Query;
using NavReborn.Core.Utils;
using NavReborn.Plugin;
using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace NavReborn.Movement;

[StructLayout(LayoutKind.Explicit, Size = 0x18)]
public struct PlayerMoveControllerFlyInput
{
	[FieldOffset(0x0)] public float Forward;
	[FieldOffset(0x4)] public float Left;
	[FieldOffset(0x8)] public float Up;
	[FieldOffset(0xC)] public float Turn;
	[FieldOffset(0x10)] public float u10;
	[FieldOffset(0x14)] public byte DirMode;
	[FieldOffset(0x15)] public byte HaveBackwardOrStrafe;
}

public unsafe class OverrideMovement : IDisposable
{
	public bool Enabled
	{
		get => _rmiWalkHook.IsEnabled;
		set
		{
			if (Enabled == value)
			{
				return;
			}

			if (value)
			{
				_rmiWalkHook.Enable();
				_rmiFlyHook.Enable();
			}
			else
			{
				UserInput = false;
				_rmiWalkHook.Disable();
				_rmiFlyHook.Disable();
			}
		}
	}

	public bool IgnoreUserInput; // if true - override even if user tries to change camera orientation, otherwise override only if user does nothing
	public Vector3 DesiredPosition;

	public bool UserInput { get; private set; }

	private bool _legacyMode;

	private delegate bool RMIWalkIsInputEnabled(void* self);
	private readonly RMIWalkIsInputEnabled _rmiWalkIsInputEnabled1;
	private readonly RMIWalkIsInputEnabled _rmiWalkIsInputEnabled2;

	private delegate void RMIWalkDelegate(void* self, float* sumLeft, float* sumForward, float* sumTurnLeft, byte* haveBackwardOrStrafe, byte* a6, byte bAdditiveUnk);
	[Signature("E8 ?? ?? ?? ?? 80 7B 3E 00 48 8D 3D")]
	private readonly Hook<RMIWalkDelegate> _rmiWalkHook = null!;

	private delegate void RMIFlyDelegate(void* self, PlayerMoveControllerFlyInput* result);
	[Signature("E8 ?? ?? ?? ?? 0F B6 0D ?? ?? ?? ?? B8")]
	private readonly Hook<RMIFlyDelegate> _rmiFlyHook = null!;

	public OverrideMovement()
	{
		try
		{
			var rmiWalkIsInputEnabled1Addr = Service.SigScanner.ScanText("E8 ?? ?? ?? ?? 84 C0 75 10 38 43 3C");
			var rmiWalkIsInputEnabled2Addr = Service.SigScanner.ScanText("E8 ?? ?? ?? ?? 84 C0 75 03 88 47 3F");
			Service.Log.Information($"RMIWalkIsInputEnabled1 address: 0x{rmiWalkIsInputEnabled1Addr:X}");
			Service.Log.Information($"RMIWalkIsInputEnabled2 address: 0x{rmiWalkIsInputEnabled2Addr:X}");
			_rmiWalkIsInputEnabled1 = Marshal.GetDelegateForFunctionPointer<RMIWalkIsInputEnabled>(rmiWalkIsInputEnabled1Addr);
			_rmiWalkIsInputEnabled2 = Marshal.GetDelegateForFunctionPointer<RMIWalkIsInputEnabled>(rmiWalkIsInputEnabled2Addr);

			Service.Hook.InitializeFromAttributes(this);
			Service.Log.Information($"RMIWalk address: 0x{_rmiWalkHook!.Address:X}");
			Service.Log.Information($"RMIFly address: 0x{_rmiFlyHook!.Address:X}");
			Service.GameConfig.UiControlChanged += OnConfigChanged;
			UpdateLegacyMode();
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	public void Dispose()
	{
		Service.GameConfig.UiControlChanged -= OnConfigChanged;
		_rmiWalkHook?.Dispose();
		_rmiFlyHook?.Dispose();
		GC.SuppressFinalize(this);
	}

	private void RMIWalkDetour(void* self, float* sumLeft, float* sumForward, float* sumTurnLeft, byte* haveBackwardOrStrafe, byte* a6, byte bAdditiveUnk)
	{
		_rmiWalkHook.Original(self, sumLeft, sumForward, sumTurnLeft, haveBackwardOrStrafe, a6, bAdditiveUnk);
		// TODO: we really need to introduce some extra checks that PlayerMoveController::readInput does - sometimes it skips reading input, and returning something non-zero breaks stuff...
		var movementAllowed = bAdditiveUnk == 0 && _rmiWalkIsInputEnabled1(self) && _rmiWalkIsInputEnabled2(self);
		UserInput = bAdditiveUnk == 0 && (*sumLeft != 0 || *sumForward != 0);
		if (movementAllowed && (IgnoreUserInput || *sumLeft == 0 && *sumForward == 0) && DirectionToDestination(false) is var relDir && relDir != null)
		{
			var dir = relDir.Value.h.ToDirection();
			*sumLeft = dir.X;
			*sumForward = dir.Y;
		}
	}

	private void RMIFlyDetour(void* self, PlayerMoveControllerFlyInput* result)
	{
		_rmiFlyHook.Original(self, result);
		UserInput = result->Forward != 0 || result->Left != 0 || result->Up != 0;
		// TODO: we really need to introduce some extra checks that PlayerMoveController::readInput does - sometimes it skips reading input, and returning something non-zero breaks stuff...
		if ((IgnoreUserInput || result->Forward == 0 && result->Left == 0 && result->Up == 0) && DirectionToDestination(true) is var relDir && relDir != null)
		{
			var dir = relDir.Value.h.ToDirection();
			result->Forward = dir.Y;
			result->Left = dir.X;
			result->Up = relDir.Value.v.Rad;
		}
	}

	private (Angle h, Angle v)? DirectionToDestination(bool allowVertical)
	{
		var player = Service.ObjectTable.LocalPlayer;
		if (player == null)
		{
			return null;
		}

		var dist = DesiredPosition - player.Position;
		var distSq = allowVertical ? dist.LengthSquared() : dist.X * dist.X + dist.Z * dist.Z;
		if (distSq <= MovementTolerance.Precision * MovementTolerance.Precision)
		{
			return null;
		}

		var dirH = Angle.FromDirectionXZ(dist);
		var dirV = allowVertical ? Angle.FromDirection(new(dist.Y, new Vector2(dist.X, dist.Z).Length())) : default;

		Angle refDir;
		if (_legacyMode)
		{
			var camMgr = CameraManager.Instance();
			var activeCam = camMgr != null ? (CameraEx*)camMgr->GetActiveCamera() : null;
			if (activeCam == null)
			{
				return null;
			}
			refDir = activeCam->DirH.Radians() + 180.Degrees();
		}
		else
		{
			refDir = player.Rotation.Radians();
		}
		return (dirH - refDir, dirV);
	}

	private void OnConfigChanged(object? sender, ConfigChangeEvent evt)
	{
		UpdateLegacyMode();
	}

	private void UpdateLegacyMode()
	{
		_legacyMode = Service.GameConfig.UiControl.TryGetUInt("MoveMode", out var mode) && mode == 1;
		Service.Log.Info($"Legacy mode is now {(_legacyMode ? "enabled" : "disabled")}");
	}
}
