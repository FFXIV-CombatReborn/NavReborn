using Dalamud.Bindings.ImGui;
using System;
using System.Numerics;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CLEAR_FLAG;
using static TerraFX.Interop.DirectX.D3D11_COMPARISON_FUNC;
using static TerraFX.Interop.DirectX.D3D11_DEPTH_WRITE_MASK;
using static TerraFX.Interop.DirectX.D3D11_STENCIL_OP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace NavReborn.Render;

public unsafe class RenderTarget : IDisposable
{
	public Vector2 Size { get; private set; }
	private readonly bool _inverseZ;
	private ID3D11Texture2D* _rt;
	private ID3D11RenderTargetView* _rtRTV;
	private ID3D11ShaderResourceView* _rtSRV;
	private ID3D11Texture2D* _depth;
	private ID3D11DepthStencilView* _depthDSV;
	private ID3D11DepthStencilState* _dss;

	public ImTextureID ImguiHandle => new((nint)_rtSRV);

	public RenderTarget(RenderContext ctx, int width, int height, bool inverseZ = true)
	{
		Size = new(width, height);
		_inverseZ = inverseZ;
		var device = ctx.Device;
		try
		{
			var rtDesc = new D3D11_TEXTURE2D_DESC()
			{
				Width = (uint)width,
				Height = (uint)height,
				MipLevels = 1,
				ArraySize = 1,
				Format = DXGI_FORMAT_R8G8B8A8_UNORM,
				SampleDesc = new(1, 0),
				Usage = D3D11_USAGE_DEFAULT,
				BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
			};
			ID3D11Texture2D* rt;
			RenderContext.Check(device->CreateTexture2D(&rtDesc, null, &rt), "CreateTexture2D (color)");
			_rt = rt;

			ID3D11RenderTargetView* rtv;
			RenderContext.Check(device->CreateRenderTargetView((ID3D11Resource*)_rt, null, &rtv), "CreateRenderTargetView");
			_rtRTV = rtv;

			ID3D11ShaderResourceView* srv;
			RenderContext.Check(device->CreateShaderResourceView((ID3D11Resource*)_rt, null, &srv), "CreateShaderResourceView");
			_rtSRV = srv;

			var depthDesc = rtDesc;
			depthDesc.Format = DXGI_FORMAT_D32_FLOAT;
			depthDesc.BindFlags = (uint)D3D11_BIND_DEPTH_STENCIL;
			ID3D11Texture2D* depth;
			RenderContext.Check(device->CreateTexture2D(&depthDesc, null, &depth), "CreateTexture2D (depth)");
			_depth = depth;

			ID3D11DepthStencilView* dsv;
			RenderContext.Check(device->CreateDepthStencilView((ID3D11Resource*)_depth, null, &dsv), "CreateDepthStencilView");
			_depthDSV = dsv;

			var defaultStencilOp = new D3D11_DEPTH_STENCILOP_DESC()
			{
				StencilFailOp = D3D11_STENCIL_OP_KEEP,
				StencilDepthFailOp = D3D11_STENCIL_OP_KEEP,
				StencilPassOp = D3D11_STENCIL_OP_KEEP,
				StencilFunc = D3D11_COMPARISON_ALWAYS,
			};
			var dssDesc = new D3D11_DEPTH_STENCIL_DESC()
			{
				DepthEnable = true,
				DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ALL,
				DepthFunc = _inverseZ ? D3D11_COMPARISON_GREATER_EQUAL : D3D11_COMPARISON_LESS,
				StencilEnable = false,
				StencilReadMask = 0xFF,
				StencilWriteMask = 0xFF,
				FrontFace = defaultStencilOp,
				BackFace = defaultStencilOp,
			};
			ID3D11DepthStencilState* dss;
			RenderContext.Check(device->CreateDepthStencilState(&dssDesc, &dss), "CreateDepthStencilState");
			_dss = dss;
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	public void Dispose()
	{
		RenderContext.Release(_rt);
		RenderContext.Release(_rtRTV);
		RenderContext.Release(_rtSRV);
		RenderContext.Release(_depth);
		RenderContext.Release(_depthDSV);
		RenderContext.Release(_dss);
		_rt = null;
		_rtRTV = null;
		_rtSRV = null;
		_depth = null;
		_depthDSV = null;
		_dss = null;
		GC.SuppressFinalize(this);
	}

	public void Bind(RenderContext ctx)
	{
		var context = ctx.Context;
		var clearColor = stackalloc float[4] { 0, 0, 0, 0 };
		context->ClearRenderTargetView(_rtRTV, clearColor);
		context->ClearDepthStencilView(_depthDSV, (uint)D3D11_CLEAR_DEPTH, _inverseZ ? 0 : 1, 0);
		var viewport = new D3D11_VIEWPORT() { TopLeftX = 0, TopLeftY = 0, Width = Size.X, Height = Size.Y, MinDepth = 0, MaxDepth = 1 };
		context->RSSetViewports(1, &viewport);
		context->OMSetDepthStencilState(_dss, 0);
		var rtv = _rtRTV;
		context->OMSetRenderTargets(1, &rtv, _depthDSV);
	}
}
