using NavReborn.Core.Build;
using NavReborn.Core.Utils;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace NavReborn.Builder;

internal static class Program
{
	private static int Main(string[] args)
	{
		if (args.Length >= 1 && args[0] == "--check")
		{
			_ = SimdCapabilities.Describe();
			Console.WriteLine("OK");
			return 0;
		}

		if (args.Length < 2)
		{
			Console.Error.WriteLine("Usage: NavReborn.Builder <jobFile> <outputNavmesh> [parentPid]");
			return 2;
		}

		var jobPath = args[0];
		var outputPath = args[1];
		var parentPid = args.Length >= 3 && int.TryParse(args[2], out var parsedPid) ? parsedPid : -1;

		try
		{
			Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
		}
		catch
		{
		}

		var useAllAvailable = false;
		if (Win32Affinity.TryGetProcessAffinity(out var inheritedMask, out var sysMask) && sysMask != 0)
		{
			var unusedMask = sysMask & ~inheritedMask;
			if (unusedMask != 0 && Win32Affinity.TrySetProcessAffinity(unusedMask))
			{
				useAllAvailable = true;
				Log($"affinity shifted from 0x{inheritedMask:X} to 0x{unusedMask:X}");
			}
			else
			{
				Log($"affinity inherited=0x{inheritedMask:X} sys=0x{sysMask:X}");
			}
		}

		using var cts = new CancellationTokenSource();
		Process? parentProc = null;
		if (parentPid > 0)
		{
			try
			{
				parentProc = Process.GetProcessById(parentPid);
				parentProc.EnableRaisingEvents = true;
				parentProc.Exited += (_, _) =>
				{
					try
					{ cts.Cancel(); }
					catch { }
				};
				if (parentProc.HasExited)
				{
					return 3;
				}
			}
			catch
			{
				return 3;
			}
		}

		var tempOutput = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			BuildJob job;
			using (var fs = new FileStream(jobPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
			using (var reader = new BinaryReader(fs))
			{
				job = BuildJob.Deserialize(reader);
			}

			var builder = new CoreNavmeshBuilder(job, Log);
			var totalTiles = builder.NumTilesX * builder.NumTilesZ;
			var finished = 0;
			builder.BuildTiles(
				onTileFinished: () =>
				{
					var done = Interlocked.Increment(ref finished);
					Console.WriteLine($"P {done}/{totalTiles}");
				},
				cancel: cts.Token,
				useAllAvailableThreads: useAllAvailable);

			cts.Token.ThrowIfCancellationRequested();

			using (var fs = new FileStream(tempOutput, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
			using (var writer = new BinaryWriter(fs))
			{
				builder.Navmesh.Serialize(writer);
			}

			cts.Token.ThrowIfCancellationRequested();
			File.Move(tempOutput, outputPath, true);
			return 0;
		}
		catch (OperationCanceledException)
		{
			return 3;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(ex.ToString());
			return 1;
		}
		finally
		{
			parentProc?.Dispose();
			try
			{
				if (File.Exists(tempOutput))
				{
					File.Delete(tempOutput);
				}
			}
			catch { }
		}
	}

	private static void Log(string msg)
	{
		Console.WriteLine($"L {msg}");
	}
}
