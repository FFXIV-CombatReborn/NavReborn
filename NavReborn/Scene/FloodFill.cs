using NavReborn.Plugin;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Seeds = System.Collections.Generic.Dictionary<uint, System.Collections.Generic.List<NavReborn.Scene.JsonVec>>;

namespace NavReborn.Scene;

public record struct JsonVec(float X, float Y, float Z)
{
	public static implicit operator Vector3(JsonVec v) => new(v.X, v.Y, v.Z);
	public static implicit operator JsonVec(Vector3 v) => new(v.X, v.Y, v.Z);
}

public class FloodFill
{
	private static readonly Lock _initLock = new();
	private static Task<FloodFill>? _initialization;

	public Action<uint, Vector3> PointAdded = delegate { };

	public static readonly string LocalSource;
	private readonly Seeds _embedded;
	private readonly Seeds SeedsLocal;
	private readonly Lock _localLock = new();
	private readonly SemaphoreSlim _saveLock = new(1, 1);

	private FloodFill(Seeds embedded, Seeds local)
	{
		_embedded = embedded;
		SeedsLocal = local;
	}

	static FloodFill()
	{
		var dir = new DirectoryInfo(Service.PluginInterface.GetPluginConfigDirectory());
		if (!dir.Exists)
		{
			dir.Create();
		}

		LocalSource = Path.Join(Service.PluginInterface.GetPluginConfigDirectory(), "seeds-local.json");
	}

	internal static void Clear()
	{
		lock (_initLock)
		{
			_initialization = null;
		}
	}

	public static FloodFill? Get()
	{
		var task = Volatile.Read(ref _initialization);
		return task is { IsCompletedSuccessfully: true } ? task.Result : null;
	}

	public static Task<FloodFill> GetAsync()
	{
		lock (_initLock)
		{
			if (_initialization == null || _initialization.IsFaulted || _initialization.IsCanceled)
			{
				_initialization = Task.Run(Init);
			}
			return _initialization;
		}
	}

	public async Task AddPoint(uint zone, Vector3 point)
	{
		lock (_localLock)
		{
			if (!SeedsLocal.TryGetValue(zone, out var list))
			{
				list = [];
				SeedsLocal[zone] = list;
			}
			list.Add(point);
		}
		await Serialize();
		PointAdded.Invoke(zone, point);
	}

	public async Task Serialize()
	{
		await _saveLock.WaitAsync().ConfigureAwait(false);
		try
		{
			await SaveSnapshot().ConfigureAwait(false);
		}
		finally
		{
			_saveLock.Release();
		}
	}

	private async Task SaveSnapshot()
	{
		var snapshot = new SortedDictionary<uint, List<JsonVec>>();
		lock (_localLock)
		{
			foreach (var (zone, list) in SeedsLocal)
			{
				snapshot[zone] = [.. list];
			}
		}

		var tmp = LocalSource + ".tmp";
		await using (var st = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
		{
			await JsonSerializer.SerializeAsync(st, snapshot, serOpts).ConfigureAwait(false);
		}
		File.Move(tmp, LocalSource, true);
	}

	private static async Task<FloodFill> Init()
	{
		using var resource = typeof(FloodFill).Assembly.GetManifestResourceStream("NavReborn.seeds.json")
			?? throw new InvalidDataException("Missing embedded navigation seeds");
		var embedded = await FromStream(resource);
		Seeds local = [];
		try
		{
			if (File.Exists(LocalSource))
			{
				using var stream = File.OpenRead(LocalSource);
				local = await FromStream(stream);
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Service.Log.Warning(ex, "Unable to read local navigation seeds");
		}

		return new(embedded, local);
	}

	private static readonly JsonSerializerOptions deOpts = new() { ReadCommentHandling = JsonCommentHandling.Skip };
	private static readonly JsonSerializerOptions serOpts = new()
	{
		WriteIndented = true,
		IndentSize = 2
	};

	private static async Task<Seeds> FromStream(Stream s)
	{
		try
		{
			return await JsonSerializer.DeserializeAsync<Seeds>(s, deOpts) ?? [];
		}
		catch (JsonException ex)
		{
			Service.Log.Warning(ex, "Unable to load flood points");
			return [];
		}
	}

	public bool TryLookup(uint territoryType, out List<Vector3> points)
	{
		var collA = _embedded.TryGetValue(territoryType, out var r) ? r : null;
		lock (_localLock)
		{
			var collB = SeedsLocal.TryGetValue(territoryType, out var l) ? l : null;

			points = new List<Vector3>((collA?.Count ?? 0) + (collB?.Count ?? 0));
			if (collA != null)
			{
				for (var i = 0; i < collA.Count; ++i)
				{
					points.Add(collA[i]);
				}
			}

			if (collB != null)
			{
				for (var i = 0; i < collB.Count; ++i)
				{
					points.Add(collB[i]);
				}
			}
		}

		return points.Count > 0;
	}
}
