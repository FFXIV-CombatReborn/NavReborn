using DotRecast.Recast;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using NavReborn.Core.Utils;
using NavReborn.Plugin;
using NavReborn.Render;
using NavReborn.Utils;
using System;
using System.Numerics;

namespace NavReborn.Debug.DevTools;

public class DebugSolidHeightfield : DebugRecast
{
	private readonly RcHeightfield _hf;
	private readonly UITree _tree;
	private readonly DebugDrawer _dd;
	private readonly int _numNullSpans;
	private readonly int _numWalkableSpans;
	private readonly int[,] _spanCellOffsets;
	private EffectMesh.Data? _visu;

	private static Vector4 _colAreaNull = new(0.25f, 0.25f, 0.25f, 0.7f);
	private static Vector4 _colAreaWalkable = new(0.25f, 0.5f, 0.63f, 0.7f);
	private static Vector4 AreaColor(int area)
	{
		return area == 0 ? _colAreaNull : _colAreaWalkable; // TODO: other colors for other areas
	}

	public DebugSolidHeightfield(RcHeightfield hf, UITree tree, DebugDrawer dd)
	{
		_hf = hf;
		_tree = tree;
		_dd = dd;

		_spanCellOffsets = new int[hf.width, hf.height];
		for (var z = 0; z < hf.height; ++z)
		{
			for (var x = 0; x < hf.width; ++x)
			{
				_spanCellOffsets[x, z] = _numNullSpans + _numWalkableSpans;
				foreach (ref readonly var span in hf.Column(x, z))
				{
					if (span.area == 0)
					{
						++_numNullSpans;
					}
					else
					{
						++_numWalkableSpans;
					}
				}
			}
		}
	}

	public override void Dispose()
	{
		_visu?.Dispose();
		GC.SuppressFinalize(this);
	}

	public void Draw()
	{
		using var nr = _tree.Node("Solid heightfield");
		if (!nr.Opened)
		{
			return;
		}

		DrawBaseInfo(_tree, _hf.width, _hf.height, _hf.bmin, _hf.bmax, _hf.cs, _hf.ch);
		_tree.LeafNode($"Border size: {_hf.borderSize}");

		using var nc = _tree.Node("Cells");
		if (nc.SelectedOrHovered)
		{
			Visualize();
		}

		if (!nc.Opened)
		{
			return;
		}

		for (var z = 0; z < _hf.height; ++z)
		{
			UITree.NodeRaii? nz = null;
			for (var x = 0; x < _hf.width; ++x)
			{
				var column = _hf.Column(x, z);
				if (column.IsEmpty)
				{
					continue;
				}

				nz ??= _tree.Node($"[*x{z}]");
				if (!nz.Value.Opened)
				{
					break;
				}

				using var nx = _tree.Node($"[{x}x{z}]");
				if (nx.SelectedOrHovered)
				{
					VisualizeCell(x, z);
				}

				if (nx.Opened)
				{
					for (var ispan = 0; ispan < column.Length; ++ispan)
					{
						ref readonly var span = ref column[ispan];
						if (_tree.LeafNode($"{span.smin}-{span.smax} = {span.area:X}").SelectedOrHovered)
						{
							VisualizeSpan(_spanCellOffsets[x, z] + ispan);
						}
					}
				}
			}
			nz?.Dispose();
		}
	}

	private EffectMesh.Data GetOrInitVisualizer()
	{
		if (_visu == null)
		{
			_visu = new(_dd.RenderContext, 8, 12, _numNullSpans + _numWalkableSpans, false);
			using var builder = _visu.Map(_dd.RenderContext);
			var box = new AnalyticMeshBox(builder);

			var timer = Timer.Create();
			// TODO: one thing i don't like about current visualization is the lack of edges and/or any depth cues
			var icnt = 0;
			Matrix4x3 world = new()
			{
				M11 = _hf.cs * 0.5f,
				M33 = _hf.cs * 0.5f,
				M43 = _hf.bmin.Z + _hf.cs * 0.5f
			}; // x/z scale never changes
			var x0 = _hf.bmin.X + _hf.cs * 0.5f;
			var chh = _hf.ch * 0.5f;
			for (var z = 0; z < _hf.height; ++z)
			{
				world.M41 = x0;
				for (var x = 0; x < _hf.width; ++x)
				{
					foreach (ref readonly var span in _hf.Column(x, z))
					{
						world.M22 = (span.smax - span.smin) * chh;
						world.M42 = _hf.bmin.Y + (span.smin + span.smax) * chh;
						builder.AddInstance(new(world, AreaColor(span.area)));
						builder.AddMesh(box.FirstVertex, box.FirstPrimitive, box.NumPrimitives, icnt++, 1);
					}
					world.M41 += _hf.cs;
				}
				world.M43 += _hf.cs;
			}
			Service.Log.Debug($"hf visualization build time: {timer.Value().TotalMilliseconds:f3}ms");
		}
		return _visu;
	}

	private void Visualize()
	{
		_dd.EffectMesh?.Draw(_dd.RenderContext, GetOrInitVisualizer());
	}

	private void VisualizeCell(int x, int z)
	{
		var numSpans = _hf.Column(x, z).Length;
		if (numSpans > 0)
		{
			_dd.EffectMesh?.DrawSubset(_dd.RenderContext, GetOrInitVisualizer(), _spanCellOffsets[x, z], numSpans);
		}
	}

	private void VisualizeSpan(int spanIndex)
	{
		_dd.EffectMesh?.DrawSubset(_dd.RenderContext, GetOrInitVisualizer(), spanIndex, 1);
	}
}
