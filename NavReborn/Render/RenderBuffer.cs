using System;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;

namespace NavReborn.Render;

public unsafe class RenderBuffer<T> : IDisposable where T : unmanaged
{
	public class Builder : IDisposable
	{
		private readonly RenderContext _ctx;
		private readonly RenderBuffer<T> _buffer;
		private readonly T* _data;
		private ID3D11Buffer* _staging;
		private bool _disposed;

		public int CurElements => _buffer.CurElements;
		public int MaxElements => _buffer.MaxElements;

		internal Builder(RenderContext ctx, RenderBuffer<T> buffer)
		{
			_ctx = ctx;
			_buffer = buffer;
			buffer.CurElements = 0;
			D3D11_MAPPED_SUBRESOURCE mapped;
			if (buffer.Dynamic)
			{
				RenderContext.Check(ctx.Context->Map((ID3D11Resource*)buffer.Buffer, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped), "Map");
			}
			else
			{
				var desc = new D3D11_BUFFER_DESC()
				{
					ByteWidth = (uint)(buffer.ElementSize * buffer.MaxElements),
					Usage = D3D11_USAGE_STAGING,
					CPUAccessFlags = (uint)D3D11_CPU_ACCESS_WRITE,
				};
				ID3D11Buffer* staging;
				RenderContext.Check(ctx.Device->CreateBuffer(&desc, null, &staging), "CreateBuffer (staging)");
				_staging = staging;
				try
				{
					RenderContext.Check(ctx.Context->Map((ID3D11Resource*)_staging, 0, D3D11_MAP_WRITE, 0, &mapped), "Map (staging)");
				}
				catch
				{
					RenderContext.Release(_staging);
					_staging = null;
					throw;
				}
			}
			_data = (T*)mapped.pData;
		}

		public void Dispose()
		{
			if (_disposed)
			{
				return;
			}
			_disposed = true;
			if (_buffer.Dynamic)
			{
				_ctx.Context->Unmap((ID3D11Resource*)_buffer.Buffer, 0);
			}
			else
			{
				_ctx.Context->Unmap((ID3D11Resource*)_staging, 0);
				_ctx.Context->CopyResource((ID3D11Resource*)_buffer.Buffer, (ID3D11Resource*)_staging);
				RenderContext.Release(_staging);
				_staging = null;
			}
			GC.SuppressFinalize(this);
		}

		public void Add(ref T item)
		{
			if (_buffer.CurElements >= _buffer.MaxElements)
			{
				throw new ArgumentOutOfRangeException("Buffer overflow");
			}

			_data[_buffer.CurElements++] = item;
		}
		public void Add(T item)
		{
			Add(ref item);
		}
	}

	public bool Dynamic { get; init; }
	public int ElementSize { get; init; }
	public int MaxElements { get; init; }
	public int CurElements { get; private set; }
	public ID3D11Buffer* Buffer { get; private set; }

	public RenderBuffer(RenderContext ctx, int maxElements, D3D11_BIND_FLAG bindFlags, bool dynamic)
	{
		dynamic = true; // TODO: figure why it doesn't work as expected..
		Dynamic = dynamic;
		ElementSize = sizeof(T);
		MaxElements = Math.Max(1, maxElements);
		var desc = new D3D11_BUFFER_DESC()
		{
			ByteWidth = (uint)(ElementSize * MaxElements),
			Usage = dynamic ? D3D11_USAGE_DYNAMIC : D3D11_USAGE_DEFAULT,
			BindFlags = (uint)bindFlags,
			CPUAccessFlags = dynamic ? (uint)D3D11_CPU_ACCESS_WRITE : 0,
		};
		ID3D11Buffer* buffer;
		RenderContext.Check(ctx.Device->CreateBuffer(&desc, null, &buffer), "CreateBuffer");
		Buffer = buffer;
	}

	public void Dispose()
	{
		RenderContext.Release(Buffer);
		Buffer = null;
		GC.SuppressFinalize(this);
	}

	public Builder Map(RenderContext ctx)
	{
		return new(ctx, this);
	}
}
