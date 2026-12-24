using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using NavReborn.Plugin;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D_PRIMITIVE_TOPOLOGY;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_CULL_MODE;
using static TerraFX.Interop.DirectX.D3D11_FILL_MODE;
using static TerraFX.Interop.DirectX.D3D11_INPUT_CLASSIFICATION;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

namespace NavReborn.Render;

public unsafe class EffectMesh : IDisposable
{
	public record struct Mesh(int FirstVertex, int FirstPrimitive, int NumPrimitives, int FirstInstance, int NumInstances);

	[StructLayout(LayoutKind.Sequential)]
	public struct Constants
	{
		public Matrix4x4 ViewProj;
		public Vector3 CameraPos;
		public float LightingWorldYThreshold; // to match recast demo, this should be equal to cos of max walkable angle
	}

	// can't use tuple of 3 ints directly because of alignment :(
	[StructLayout(LayoutKind.Sequential)]
	public struct Triangle
	{
		public int V1;
		public int V2;
		public int V3;

		public Triangle((int v1, int v2, int v3) tuple) => (V1, V2, V3) = tuple;
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct Instance(Matrix4x3 world, Vector4 color)
	{
		public Vector4 WorldColX = new(world.M11, world.M21, world.M31, world.M41);
		public Vector4 WorldColY = new(world.M12, world.M22, world.M32, world.M42);
		public Vector4 WorldColZ = new(world.M13, world.M23, world.M33, world.M43);
		public Vector4 Color = color;
	}

	public class Data : IDisposable
	{
		public class Builder : IDisposable
		{
			private readonly Data _data;
			private readonly RenderBuffer<Vector3>.Builder _vertices;
			private readonly RenderBuffer<Triangle>.Builder _primitives;
			private readonly RenderBuffer<Instance>.Builder _instances;

			public int NumVertices => _vertices.CurElements;
			public int NumPrimitives => _primitives.CurElements;
			public int NumInstances => _instances.CurElements;
			public int MaxVertices => _vertices.MaxElements;
			public int MaxPrimitives => _primitives.MaxElements;
			public int MaxInstances => _instances.MaxElements;

			internal Builder(RenderContext ctx, Data data)
			{
				_data = data;
				try
				{
					_vertices = data._vertexBuffer.Map(ctx);
					_primitives = data._primBuffer.Map(ctx);
					_instances = data._instanceBuffer.Map(ctx);
				}
				catch
				{
					_vertices?.Dispose();
					_primitives?.Dispose();
					_instances?.Dispose();
					throw;
				}

				data._meshes.Clear();
			}

			public void Dispose()
			{
				_vertices.Dispose();
				_primitives.Dispose();
				_instances.Dispose();
				GC.SuppressFinalize(this);
			}

			// manually fill the mesh
			public void AddVertex(Vector3 v)
			{
				_vertices.Add(v);
			}

			public void AddTriangle(int v1, int v2, int v3)
			{
				_primitives.Add(new((v1, v2, v3)));
			}

			public void AddInstance(Instance i)
			{
				_instances.Add(ref i);
			}

			public void AddMesh(int firstVertex, int firstPrimitive, int numPrimitives, int firstInstance, int numInstances)
			{
				_data._meshes.Add(new(firstVertex, firstPrimitive, numPrimitives, firstInstance, numInstances));
			}
		}

		private readonly RenderBuffer<Vector3> _vertexBuffer;
		private readonly RenderBuffer<Triangle> _primBuffer;
		private readonly RenderBuffer<Instance> _instanceBuffer;
		private readonly List<Mesh> _meshes = [];

		public Data(RenderContext ctx, int maxVertices, int maxPrimitives, int maxInstances, bool dynamic)
		{
			try
			{
				_vertexBuffer = new(ctx, maxVertices, D3D11_BIND_VERTEX_BUFFER, dynamic);
				_primBuffer = new(ctx, maxPrimitives, D3D11_BIND_INDEX_BUFFER, dynamic);
				_instanceBuffer = new(ctx, maxInstances, D3D11_BIND_VERTEX_BUFFER, dynamic);
			}
			catch
			{
				_vertexBuffer?.Dispose();
				_primBuffer?.Dispose();
				_instanceBuffer?.Dispose();
				throw;
			}
		}

		public IReadOnlyList<Mesh> Meshes => _meshes;

		public void Dispose()
		{
			_vertexBuffer.Dispose();
			_primBuffer.Dispose();
			_instanceBuffer.Dispose();
			GC.SuppressFinalize(this);
		}

		public Builder Map(RenderContext ctx)
		{
			return new(ctx, this);
		}

		// bind buffers without drawing - useful for drawing multiple meshes manually in a loop
		public void Bind(RenderContext ctx)
		{
			var buffers = stackalloc ID3D11Buffer*[2] { _vertexBuffer.Buffer, _instanceBuffer.Buffer };
			var strides = stackalloc uint[2] { (uint)_vertexBuffer.ElementSize, (uint)_instanceBuffer.ElementSize };
			var offsets = stackalloc uint[2] { 0, 0 };
			ctx.Context->IASetVertexBuffers(0, 2, buffers, strides, offsets);
			ctx.Context->IASetIndexBuffer(_primBuffer.Buffer, DXGI_FORMAT_R32_UINT, 0);
		}

		// draw custom mesh; assumes both effect and data were bound
		public void DrawManual(RenderContext ctx, Mesh mesh)
		{
			ctx.Context->DrawIndexedInstanced((uint)(mesh.NumPrimitives * 3), (uint)mesh.NumInstances, (uint)(mesh.FirstPrimitive * 3), mesh.FirstVertex, (uint)mesh.FirstInstance);
		}

		// Draw* should be called after Bind set up its state
		public void DrawSubset(RenderContext ctx, int firstMesh, int numMeshes)
		{
			Bind(ctx);
			var end = Math.Min(firstMesh + numMeshes, _meshes.Count);
			for (var i = Math.Max(firstMesh, 0); i < end; ++i)
			{
				DrawManual(ctx, _meshes[i]);
			}
		}

		public void DrawAll(RenderContext ctx)
		{
			Bind(ctx);
			foreach (var m in _meshes)
			{
				DrawManual(ctx, m);
			}
		}
	}

	private const int ConstantBufferSize = 4 * 64;

	private ID3D11Buffer* _constantBuffer;
	private ID3D11InputLayout* _il;
	private ID3D11VertexShader* _vs;
	private ID3D11PixelShader* _psUnlit;
	private ID3D11PixelShader* _ps;
	private ID3D11RasterizerState* _rsWireframe;

	public EffectMesh(RenderContext ctx)
	{
		var shader = """
            struct Vertex
            {
                float3 pos : Position;
            };

            struct Instance
            {
                float4 worldColX : World0;
                float4 worldColY : World1;
                float4 worldColZ : World2;
                float4 color : Color;
            };

            struct VSOutput
            {
                float3 relPos : Position;
                float4 color : Color;
                float4 projPos : SV_Position;
            };

            struct Constants
            {
                float4x4 viewProj;
                float3 cameraPos;
                float lightingWorldYThreshold;
            };
            Constants k : register(c0);

            VSOutput vs(Vertex v, Instance i)
            {
                VSOutput res;
                float4 lp = float4(v.pos, 1.0);
                float wx = dot(lp, i.worldColX);
                float wy = dot(lp, i.worldColY);
                float wz = dot(lp, i.worldColZ);
                res.relPos = float3(wx, wy, wz) - k.cameraPos;
                res.color = i.color;
                res.projPos = mul(float4(wx, wy, wz, 1), k.viewProj);
                return res;
            }

            float4 psUnlit(VSOutput input) : SV_Target
            {
                return input.color;
            }

            float4 ps(VSOutput input) : SV_Target
            {
                // calculate world-space triangle normal
                float3 ab = ddx(input.relPos);
                float3 ac = ddy(input.relPos);
                float3 normal = normalize(cross(ab, ac));

                // lighting calculations are taken from recast demo
                float tint = 0.216 * (2 + normal.x + normal.z);
                float3 lighting = float3(tint, tint, tint);
                if (-normal.y < k.lightingWorldYThreshold)
                    lighting = lerp(lighting, float3(0.45, 0.15, 0), 0.4);

                float4 color = input.color;
                color.rgb *= lighting;

                return color;
            }
            """;
		var device = ctx.Device;
		ID3DBlob* vs = null;
		ID3DBlob* psUnlit = null;
		ID3DBlob* ps = null;
		try
		{
			vs = CompileShader(shader, "vs", "vs_5_0");
			psUnlit = CompileShader(shader, "psUnlit", "ps_5_0");
			ps = CompileShader(shader, "ps", "ps_5_0");

			ID3D11VertexShader* vsObj;
			RenderContext.Check(device->CreateVertexShader(vs->GetBufferPointer(), vs->GetBufferSize(), null, &vsObj), "CreateVertexShader");
			_vs = vsObj;

			ID3D11PixelShader* psObj;
			RenderContext.Check(device->CreatePixelShader(psUnlit->GetBufferPointer(), psUnlit->GetBufferSize(), null, &psObj), "CreatePixelShader (unlit)");
			_psUnlit = psObj;
			RenderContext.Check(device->CreatePixelShader(ps->GetBufferPointer(), ps->GetBufferSize(), null, &psObj), "CreatePixelShader");
			_ps = psObj;

			var cbDesc = new D3D11_BUFFER_DESC() { ByteWidth = ConstantBufferSize, Usage = D3D11_USAGE_DEFAULT, BindFlags = (uint)D3D11_BIND_CONSTANT_BUFFER };
			ID3D11Buffer* cb;
			RenderContext.Check(device->CreateBuffer(&cbDesc, null, &cb), "CreateBuffer (constants)");
			_constantBuffer = cb;

			fixed (byte* position = "Position\0"u8, world = "World\0"u8, color = "Color\0"u8)
			{
				var elements = stackalloc D3D11_INPUT_ELEMENT_DESC[5];
				elements[0] = new() { SemanticName = (sbyte*)position, SemanticIndex = 0, Format = DXGI_FORMAT_R32G32B32_FLOAT, InputSlot = 0, AlignedByteOffset = 0, InputSlotClass = D3D11_INPUT_PER_VERTEX_DATA };
				for (uint i = 0; i < 3; ++i)
				{
					elements[1 + i] = new() { SemanticName = (sbyte*)world, SemanticIndex = i, Format = DXGI_FORMAT_R32G32B32A32_FLOAT, InputSlot = 1, AlignedByteOffset = D3D11.D3D11_APPEND_ALIGNED_ELEMENT, InputSlotClass = D3D11_INPUT_PER_INSTANCE_DATA, InstanceDataStepRate = 1 };
				}
				elements[4] = new() { SemanticName = (sbyte*)color, SemanticIndex = 0, Format = DXGI_FORMAT_R32G32B32A32_FLOAT, InputSlot = 1, AlignedByteOffset = D3D11.D3D11_APPEND_ALIGNED_ELEMENT, InputSlotClass = D3D11_INPUT_PER_INSTANCE_DATA, InstanceDataStepRate = 1 };
				ID3D11InputLayout* il;
				RenderContext.Check(device->CreateInputLayout(elements, 5, vs->GetBufferPointer(), vs->GetBufferSize(), &il), "CreateInputLayout");
				_il = il;
			}

			var rsDesc = new D3D11_RASTERIZER_DESC()
			{
				FillMode = D3D11_FILL_WIREFRAME,
				CullMode = D3D11_CULL_BACK,
				FrontCounterClockwise = false,
				DepthClipEnable = true,
			};
			ID3D11RasterizerState* rs;
			RenderContext.Check(device->CreateRasterizerState(&rsDesc, &rs), "CreateRasterizerState");
			_rsWireframe = rs;
		}
		catch
		{
			Dispose();
			throw;
		}
		finally
		{
			RenderContext.Release(vs);
			RenderContext.Release(psUnlit);
			RenderContext.Release(ps);
		}
	}

	private static ID3DBlob* CompileShader(string source, string entryPoint, string target)
	{
		var src = Encoding.UTF8.GetBytes(source);
		var entry = Encoding.ASCII.GetBytes(entryPoint + '\0');
		var profile = Encoding.ASCII.GetBytes(target + '\0');
		ID3DBlob* code = null;
		ID3DBlob* errors = null;
		fixed (byte* pSrc = src, pEntry = entry, pProfile = profile)
		{
			var hr = DirectX.D3DCompile(pSrc, (nuint)src.Length, null, null, null, (sbyte*)pEntry, (sbyte*)pProfile, 0, 0, &code, &errors);
			var message = errors != null ? Marshal.PtrToStringAnsi((nint)errors->GetBufferPointer(), (int)errors->GetBufferSize()) : "";
			RenderContext.Release(errors);
			Service.Log.Debug($"{entryPoint} compile: {message}");
			if (hr.FAILED || code == null)
			{
				RenderContext.Release(code);
				throw new InvalidOperationException($"Failed to compile shader '{entryPoint}' (0x{hr.Value:X8}): {message}");
			}
		}
		return code;
	}

	public void Dispose()
	{
		RenderContext.Release(_constantBuffer);
		RenderContext.Release(_il);
		RenderContext.Release(_vs);
		RenderContext.Release(_psUnlit);
		RenderContext.Release(_ps);
		RenderContext.Release(_rsWireframe);
		_constantBuffer = null;
		_il = null;
		_vs = null;
		_psUnlit = null;
		_ps = null;
		_rsWireframe = null;
		GC.SuppressFinalize(this);
	}

	public void UpdateConstants(RenderContext ctx, Constants consts)
	{
		consts.ViewProj = Matrix4x4.Transpose(consts.ViewProj);
		// UpdateSubresource without a box reads the whole buffer, so stage the constants into a buffer-sized block
		var staging = stackalloc byte[ConstantBufferSize];
		new Span<byte>(staging, ConstantBufferSize).Clear();
		*(Constants*)staging = consts;
		ctx.Context->UpdateSubresource((ID3D11Resource*)_constantBuffer, 0, null, staging, 0, 0);
	}

	public void Bind(RenderContext ctx, bool unlit, bool wireframe)
	{
		var context = ctx.Context;
		context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
		context->IASetInputLayout(_il);
		context->VSSetShader(_vs, null, 0);
		var cb = _constantBuffer;
		context->VSSetConstantBuffers(0, 1, &cb);
		context->RSSetState(wireframe ? _rsWireframe : null);

		context->PSSetShader(unlit ? _psUnlit : _ps, null, 0);
		context->PSSetConstantBuffers(0, 1, &cb);
	}

	// shortcut to bind + draw
	public void Draw(RenderContext ctx, Data data)
	{
		Bind(ctx, false, false);
		data.DrawAll(ctx);
	}

	public void DrawSubset(RenderContext ctx, Data data, int firstMesh, int numMeshes)
	{
		Bind(ctx, false, false);
		data.DrawSubset(ctx, firstMesh, numMeshes);
	}

	public void DrawSingle(RenderContext ctx, Data data, int index)
	{
		Bind(ctx, false, false);
		data.DrawSubset(ctx, index, 1);
	}
}
