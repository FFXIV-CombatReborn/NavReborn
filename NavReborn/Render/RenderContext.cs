using System;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NavReborn.Render;

public unsafe class RenderContext : IDisposable
{
	public ID3D11Device* Device { get; private set; }
	public ID3D11DeviceContext* Context { get; private set; }

	public RenderContext()
	{
		Device = (ID3D11Device*)FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance()->D3D11Forwarder;
		ID3D11DeviceContext* context;
		Check(Device->CreateDeferredContext(0, &context), "CreateDeferredContext");
		Context = context;
	}

	public void Dispose()
	{
		Release(Context);
		Context = null;
		GC.SuppressFinalize(this);
	}

	public void Execute()
	{
		ID3D11CommandList* cmds;
		Check(Context->FinishCommandList(BOOL.FALSE, &cmds), "FinishCommandList");
		ID3D11DeviceContext* immediate;
		Device->GetImmediateContext(&immediate);
		immediate->ExecuteCommandList(cmds, BOOL.TRUE);
		Release(immediate);
		Release(cmds);
	}

	public static void Check(HRESULT hr, string what)
	{
		if (hr.FAILED)
		{
			Marshal.ThrowExceptionForHR(hr.Value);
			throw new InvalidOperationException($"{what} failed: 0x{hr.Value:X8}");
		}
	}

	public static void Release<T>(T* obj) where T : unmanaged, IUnknown.Interface
	{
		if (obj != null)
		{
			obj->Release();
		}
	}
}
