using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using DotRecast.Recast;
using NavReborn.Core;
using NavReborn.Core.Mesh;
using NavReborn.Core.Query;
using NavReborn.Customizations;
using NavReborn.Management;
using NavReborn.Plugin;
using NavReborn.Scene;
using NavReborn.Utils;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Timer = NavReborn.Core.Utils.Timer;

namespace NavReborn.Debug.DevTools;

class DebugNavmeshCustom : IDisposable
{
	public class Customization : NavmeshCustomization
	{
		public bool Flyable;
		public bool LoadExisting = true;

		public override int Version => 1;
		public override bool IsFlyingSupported(SceneDefinition definition)
		{
			return Flyable;
		}

		public NavmeshCustomization? Existing;

		public override void CustomizeScene(SceneExtractor scene)
		{
			if (LoadExisting)
			{
				Existing?.CustomizeScene(scene);
			}
		}

		public override void CustomizeSettings(NavTileCreateParams config)
		{
			if (LoadExisting)
			{
				Existing?.CustomizeSettings(config);
			}
		}

		public override void CustomizeMesh(Navmesh mesh, List<uint> festivalLayers)
		{
			if (LoadExisting)
			{
				Existing?.CustomizeMesh(mesh, festivalLayers);
			}
		}
	}

	// async navmesh builder
	public class AsyncBuilder(NavmeshManager manager) : IDisposable
	{
		public enum State { NotBuilt, InProgress, Failed, Ready }

		public class IntermediateData(int numTilesX, int numTilesZ)
		{
			public int NumTilesX = numTilesX;
			public int NumTilesZ = numTilesZ;
			public RcBuilderResult?[,] Tiles = new RcBuilderResult?[numTilesX, numTilesZ];
		}

		// results - should not be accessed while task is running
		private SceneDefinition? _scene;
		private NavmeshBuilder? _builder;
		private NavmeshQuery? _query;
		private IntermediateData? _intermediates;
		private Task? _task;
		private CancellationTokenSource? _cancel;
		private readonly NavmeshManager _manager = manager;

		public State CurrentState => _task == null ? State.NotBuilt : !_task.IsCompleted ? State.InProgress : !_task.IsCompletedSuccessfully ? State.Failed : State.Ready;
		public SceneDefinition? Scene => _task != null && _task.IsCompletedSuccessfully ? _scene : null;
		public SceneExtractor? Extractor => _task != null && _task.IsCompletedSuccessfully ? _builder?.Scene : null;
		public IntermediateData? Intermediates => _task != null && _task.IsCompletedSuccessfully ? _intermediates : null;
		public NavmeshQuery? Query => _task != null && _task.IsCompletedSuccessfully ? _query : null;
		public NavMesh? Navmesh => _task != null && _task.IsCompletedSuccessfully ? _builder?.Navmesh.Mesh : null;

		public bool Owns(Navmesh mesh) => ReferenceEquals(_builder?.Navmesh, mesh);

		public void Dispose()
		{
			Clear();
			GC.SuppressFinalize(this);
		}

		public void Rebuild(Customization settings, bool includeTiles)
		{
			Clear();
			Service.Log.Debug("[navmesh] extract from scene");
			_scene = new();
			_scene.FillFromActiveLayout();
			Service.Log.Debug("[navmesh] schedule async build");
			settings.Existing = NavmeshCustomizationRegistry.ForTerritory(_scene.TerritoryID);
			_cancel = new();
			_task = BuildAsync(_scene, settings, includeTiles, _manager.MeshLifetime, _cancel.Token);
		}

		public void Clear()
		{
			_cancel?.Cancel();
			_cancel?.Dispose();
			_cancel = null;
			_task = null;
			_scene = null;
			_builder = null;
			_query = null;
			_intermediates = null;
		}

		private async Task BuildAsync(SceneDefinition scene, NavmeshCustomization customization, bool includeTiles, CancellationToken meshLifetime, CancellationToken cancel)
		{
			try
			{
				var timer = Timer.Create();
				var (builder, intermediates, query) = await Task.Run(() =>
				{
					var builder = new NavmeshBuilder(scene, customization);
					IntermediateData? intermediates = null;
					if (includeTiles)
					{
						intermediates = new(builder.NumTilesX, builder.NumTilesZ);
						builder.BuildTiles(onIntermediates: result => intermediates.Tiles[result.tileX, result.tileZ] = result, cancel: cancel);
						customization.CustomizeMesh(builder.Navmesh, [.. scene.FestivalLayers]);
					}
					return (builder, intermediates, new NavmeshQuery(builder.Navmesh, logDebug: msg => Service.Log.Debug(msg), logError: msg => Service.Log.Error(msg)));
				}, cancel);
				await Service.Framework.Run(() =>
				{
					cancel.ThrowIfCancellationRequested();
					_builder = builder;
					_intermediates = intermediates;
					_query = query;
					if (includeTiles && !meshLifetime.IsCancellationRequested)
					{
						_manager.ReplaceMesh(builder.Navmesh);
					}
				}, cancel);
				Service.Log.Debug($"navmesh build time: {timer.Value().TotalMilliseconds}ms");
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Service.Log.Error($"Error building navmesh: {ex}");
				throw;
			}
		}
	}

	// TODO: should each debug drawer handle tiled geometry itself?
	private class PerTile : IDisposable
	{
		public DebugSolidHeightfield? DrawSolidHeightfield;
		public DebugCompactHeightfield? DrawCompactHeightfield;
		public DebugContourSet? DrawContourSet;
		public DebugPolyMesh? DrawPolyMesh;
		public DebugPolyMeshDetail? DrawPolyMeshDetail;

		public void Dispose()
		{
			DrawSolidHeightfield?.Dispose();
			DrawCompactHeightfield?.Dispose();
			DrawContourSet?.Dispose();
			DrawPolyMesh?.Dispose();
			DrawPolyMeshDetail?.Dispose();
		}
	}

	private readonly Customization _settings = new();
	private readonly AsyncBuilder _navmesh;
	private readonly NavmeshManager _manager;
	private readonly UITree _tree = new();
	private readonly DebugDrawer _dd;
	private readonly DebugGameCollision _coll;
	private DebugExtractedCollision? _drawExtracted;
	private PerTile[,]? _debugTiles;

	private Vector3 _dest = new();

	private readonly string _configDirectory;

	public DebugNavmeshCustom(DebugDrawer dd, DebugGameCollision coll, NavmeshManager manager, string configDir)
	{
		_dd = dd;
		_coll = coll;
		_manager = manager;
		_configDirectory = configDir;
		_navmesh = new(manager);
		_manager.OnNavmeshChanged += OnNavmeshChanged;
	}

	public void Dispose()
	{
		_manager.OnNavmeshChanged -= OnNavmeshChanged;
		Clear();
	}

	private void OnNavmeshChanged(Navmesh? navmesh, NavmeshQuery? query)
	{
		if (navmesh == null || !_navmesh.Owns(navmesh))
		{
			Clear();
		}
	}

	public void Draw()
	{
		using (var nsettings = _tree.Node("Navmesh properties"))
		{
			if (nsettings.Opened)
			{
				using var disabled = ImRaii.Disabled(_navmesh.CurrentState == AsyncBuilder.State.InProgress);
				ImGui.Checkbox("Support flying", ref _settings.Flyable);
				ImGui.Checkbox("Load existing territory customization", ref _settings.LoadExisting);
				_settings.Settings.Draw();
			}
		}

		using (var d = ImRaii.Disabled(_navmesh.CurrentState == AsyncBuilder.State.InProgress))
		{
			if (ImGui.Button("Rebuild navmesh"))
			{
				Clear();
				_navmesh.Rebuild(_settings, true);
			}
			ImGui.SameLine();
			if (ImGui.Button("Rebuild scene extract only"))
			{
				Clear();
				_navmesh.Rebuild(_settings, false);
			}
			ImGui.SameLine();
			ImGui.TextUnformatted($"State: {_navmesh.CurrentState}");
		}

		if (_navmesh.CurrentState != AsyncBuilder.State.Ready)
		{
			return;
		}

		ImGui.InputFloat("X", ref _dest.X);
		ImGui.InputFloat("Y", ref _dest.Y);
		ImGui.InputFloat("Z", ref _dest.Z);
		if (ImGui.Button("Pathfind"))
		{
			var player = Service.ObjectTable.LocalPlayer;
			var playerPos = player?.Position ?? default;
			_navmesh.Query!.PathfindMesh(playerPos, _dest, true, true, 0, new());
		}

		var navmesh = _navmesh.Navmesh!;
		navmesh.CalcTileLoc(Service.ObjectTable.LocalPlayer?.Position ?? default, out var playerTileX, out var playerTileZ);
		_tree.LeafNode($"Player tile: {playerTileX}x{playerTileZ}");

		_drawExtracted ??= new(_navmesh.Scene!, _navmesh.Extractor!, _tree, _dd, _coll, _configDirectory);
		_drawExtracted.Draw();
		var intermediates = _navmesh.Intermediates;
		if (intermediates != null)
		{
			using var n = _tree.Node("Intermediates");
			if (n.Opened)
			{
				_debugTiles ??= new PerTile[intermediates.NumTilesX, intermediates.NumTilesZ];

				for (var z = 0; z < intermediates.NumTilesZ; ++z)
				{
					for (var x = 0; x < intermediates.NumTilesX; ++x)
					{
						var inter = intermediates.Tiles[x, z];
						if (inter == null)
						{
							continue;
						}

						using var nt = _tree.Node($"Tile {x}x{z}");
						if (!nt.Opened)
						{
							continue;
						}

						var debug = _debugTiles[x, z] ??= new();
						debug.DrawSolidHeightfield ??= new(inter.GetSolidHeightfield(), _tree, _dd);
						debug.DrawSolidHeightfield.Draw();
						debug.DrawCompactHeightfield ??= new(inter.GetCompactHeightfield(), _tree, _dd);
						debug.DrawCompactHeightfield.Draw();
						debug.DrawContourSet ??= new(inter.GetContourSet(), _tree, _dd);
						debug.DrawContourSet.Draw();
						debug.DrawPolyMesh ??= new(inter.GetMesh(), _tree, _dd);
						debug.DrawPolyMesh.Draw();
						if (inter.GetMeshDetail() is { } det)
						{
							debug.DrawPolyMeshDetail ??= new(det, _tree, _dd);
							debug.DrawPolyMeshDetail.Draw();
						}
					}
				}
			}
		}

		using var dt = _tree.Node("Detour navmesh");
		if (dt.Opened)
		{
			_tree.LeafNode("Loaded mesh replaced with custom build, check Navmesh Manager tab");
		}
	}

	private void Clear()
	{
		_drawExtracted?.Dispose();
		_drawExtracted = null;
		if (_debugTiles != null)
		{
			foreach (var t in _debugTiles)
			{
				t?.Dispose();
			}
		}

		_debugTiles = null;
		_navmesh.Clear();
	}
}
