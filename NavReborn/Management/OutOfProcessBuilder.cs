using NavReborn.Core.Build;
using NavReborn.Plugin;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
namespace NavReborn.Management;

internal static unsafe class OutOfProcessBuilder
{
	public enum AvailabilityState
	{
		Unchecked,
		Checking,
		Available,
		Unavailable,
	}

	private static readonly Lock _verifyLock = new();
	private static volatile int _status = (int)AvailabilityState.Unchecked;
	private static volatile string _statusMessage = "Not verified yet.";

	public static AvailabilityState Status => (AvailabilityState)_status;
	public static string StatusMessage => _statusMessage;

	public static void EnsureCheckedAsync()
	{
		if (Status != AvailabilityState.Unchecked)
		{
			return;
		}
		StartVerifyAsync();
	}

	public static void RecheckAsync()
	{
		StartVerifyAsync();
	}

	private static void StartVerifyAsync()
	{
		lock (_verifyLock)
		{
			if (Status == AvailabilityState.Checking)
			{
				return;
			}
			_status = (int)AvailabilityState.Checking;
			_statusMessage = "Verifying companion builder...";
		}

		_ = Task.Run(VerifySync);
	}

	private static string? GetPluginDirectory()
	{
		var dir = Service.PluginInterface?.AssemblyLocation.DirectoryName;
		if (!string.IsNullOrEmpty(dir))
		{
			return dir;
		}
		return Path.GetDirectoryName(typeof(OutOfProcessBuilder).Assembly.Location);
	}

	private static void VerifySync()
	{
		try
		{
			var assemblyDir = GetPluginDirectory();
			if (string.IsNullOrEmpty(assemblyDir))
			{
				SetUnavailable("Could not determine plugin directory.");
				return;
			}

			string[] requiredFiles =
			[
				"NavReborn.Builder.exe",
				"NavReborn.Builder.dll",
				"NavReborn.Builder.runtimeconfig.json",
				"NavReborn.Core.dll",
			];

			for (var i = 0; i < requiredFiles.Length; ++i)
			{
				var path = Path.Combine(assemblyDir, requiredFiles[i]);
				if (!File.Exists(path))
				{
					SetUnavailable($"Missing required file: {requiredFiles[i]}");
					return;
				}
				using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			}

			var builderExe = Path.Combine(assemblyDir, "NavReborn.Builder.exe");
			var psi = new ProcessStartInfo
			{
				FileName = builderExe,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = assemblyDir,
			};
			psi.ArgumentList.Add("--check");

			var dotnetRoot = FindDotnetRoot();
			if (!string.IsNullOrEmpty(dotnetRoot))
			{
				psi.Environment["DOTNET_ROOT"] = dotnetRoot;
				psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
			}

			using var proc = Process.Start(psi);
			if (proc == null)
			{
				SetUnavailable("Failed to start NavReborn.Builder.exe.");
				return;
			}

			var errors = proc.StandardError.ReadToEndAsync();
			var output = proc.StandardOutput.ReadToEndAsync();
			if (!Task.WhenAll(proc.WaitForExitAsync(), output, errors).Wait(5000))
			{
				try
				{ proc.Kill(true); }
				catch { }
				SetUnavailable("NavReborn.Builder.exe timed out during verification.");
				return;
			}

			var stdout = output.GetAwaiter().GetResult().Trim();
			if (proc.ExitCode != 0 || stdout != "OK")
			{
				var errText = errors.GetAwaiter().GetResult().Trim();
				SetUnavailable(errText.Length > 0
					? $"Verification failed (exit {proc.ExitCode}): {errText}"
					: $"Verification failed (exit {proc.ExitCode}).");
				return;
			}

			_statusMessage = "Verified and ready.";
			_status = (int)AvailabilityState.Available;
			Service.Log.Debug("[OutOfProcessBuilder] Companion builder verified and ready.");
		}
		catch (Exception ex)
		{
			SetUnavailable($"Cannot access NavReborn.Builder.exe: {ex.Message}");
		}
	}

	private static void SetUnavailable(string reason)
	{
		_statusMessage = reason;
		_status = (int)AvailabilityState.Unavailable;
		Service.Log.Warning($"[OutOfProcessBuilder] Unavailable: {reason}");
	}

	private const int JobObjectExtendedLimitInformation = 9;
	private const uint JobObjectLimitKillOnJobClose = 0x2000;

	[StructLayout(LayoutKind.Sequential)]
	private struct JobObjectBasicLimitInformation
	{
		public long PerProcessUserTimeLimit;
		public long PerJobUserTimeLimit;
		public uint LimitFlags;
		public nuint MinimumWorkingSetSize;
		public nuint MaximumWorkingSetSize;
		public uint ActiveProcessLimit;
		public nuint Affinity;
		public uint PriorityClass;
		public uint SchedulingClass;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct IoCounters
	{
		public ulong ReadOperationCount;
		public ulong WriteOperationCount;
		public ulong OtherOperationCount;
		public ulong ReadTransferCount;
		public ulong WriteTransferCount;
		public ulong OtherTransferCount;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct JobObjectExtendedLimitInformationStruct
	{
		public JobObjectBasicLimitInformation BasicLimitInformation;
		public IoCounters IoInfo;
		public nuint ProcessMemoryLimit;
		public nuint JobMemoryLimit;
		public nuint PeakProcessMemoryUsed;
		public nuint PeakJobMemoryUsed;
	}

	[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetInformationJobObject(nint hJob, int jobObjectInfoClass, void* lpJobObjectInfo, uint cbJobObjectInfoLength);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool CloseHandle(nint hObject);

	private static string? FindDotnetRoot()
	{
		try
		{
			var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			var dir = Directory.GetParent(runtimeDir);
			dir = dir?.Parent;
			dir = dir?.Parent;
			if (dir != null && Directory.Exists(Path.Combine(dir.FullName, "host", "fxr")))
			{
				return dir.FullName;
			}
		}
		catch
		{
		}
		return null;
	}

	public static bool TryBuild(BuildJob job, string outputPath, DirectoryInfo tempDir, Action<float> onProgress, CancellationToken cancel)
	{
		var assemblyDir = GetPluginDirectory();
		if (string.IsNullOrEmpty(assemblyDir))
		{
			return false;
		}

		var builderExe = Path.Combine(assemblyDir, "NavReborn.Builder.exe");
		if (!File.Exists(builderExe))
		{
			Service.Log.Warning($"[OutOfProcessBuilder] Companion executable not found at {builderExe}; falling back to in-process build.");
			return false;
		}

		var jobPath = Path.Combine(tempDir.FullName, "build_" + Guid.NewGuid().ToString("N") + ".buildjob");
		nint jobHandle = 0;
		Process? proc = null;

		try
		{
			using (var fs = new FileStream(jobPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
			using (var writer = new BinaryWriter(fs))
			{
				job.Serialize(writer);
			}

			cancel.ThrowIfCancellationRequested();

			var psi = new ProcessStartInfo
			{
				FileName = builderExe,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				WorkingDirectory = assemblyDir,
			};
			psi.ArgumentList.Add(jobPath);
			psi.ArgumentList.Add(outputPath);
			psi.ArgumentList.Add(Environment.ProcessId.ToString());

			var dotnetRoot = FindDotnetRoot();
			if (!string.IsNullOrEmpty(dotnetRoot))
			{
				psi.Environment["DOTNET_ROOT"] = dotnetRoot;
				psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
			}

			proc = Process.Start(psi);
			if (proc == null)
			{
				return false;
			}

			jobHandle = CreateJobObjectW(0, null);
			if (jobHandle != 0)
			{
				var info = new JobObjectExtendedLimitInformationStruct
				{
					BasicLimitInformation = new JobObjectBasicLimitInformation
					{
						LimitFlags = JobObjectLimitKillOnJobClose
					}
				};
				if (SetInformationJobObject(jobHandle, JobObjectExtendedLimitInformation, &info, (uint)sizeof(JobObjectExtendedLimitInformationStruct)))
				{
					AssignProcessToJobObject(jobHandle, proc.Handle);
				}
			}

			using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(cancel);
			var stallTimeout = TimeSpan.FromMinutes(5);
			watchdog.CancelAfter(stallTimeout);
			var lastCompleted = 0;

			var stderr = new StringBuilder();
			proc.ErrorDataReceived += (_, e) =>
			{
				if (e.Data != null)
				{
					stderr.AppendLine(e.Data);
				}
			};
			proc.BeginErrorReadLine();

			string? line;
			while ((line = proc.StandardOutput.ReadLineAsync().WaitAsync(watchdog.Token).GetAwaiter().GetResult()) != null)
			{
				watchdog.Token.ThrowIfCancellationRequested();
				if (line.Length >= 3 && line[0] == 'P' && line[1] == ' ')
				{
					var slash = line.IndexOf('/', 2);
					if (slash > 2 &&
						int.TryParse(line.AsSpan(2, slash - 2), out var done) &&
						int.TryParse(line.AsSpan(slash + 1), out var total) &&
						done > lastCompleted && done <= total)
					{
						lastCompleted = done;
						watchdog.CancelAfter(stallTimeout);
						onProgress(0.99f * done / total);
					}
				}
				else if (line.Length >= 3 && line[0] == 'L' && line[1] == ' ')
				{
					Service.Log.Debug($"[NavReborn.Builder] {line[2..]}");
				}
			}

			proc.WaitForExitAsync(watchdog.Token).GetAwaiter().GetResult();
			cancel.ThrowIfCancellationRequested();

			if (proc.ExitCode != 0)
			{
				Service.Log.Warning($"[OutOfProcessBuilder] Builder exited with code {proc.ExitCode}: {stderr.ToString().Trim()}");
				return false;
			}

			return File.Exists(outputPath);
		}
		catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
		{
			Service.Log.Warning("[OutOfProcessBuilder] No build progress for five minutes. Falling back to in-process build.");
			return false;
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			Service.Log.Warning(ex, "[OutOfProcessBuilder] Out-of-process build failed; falling back to in-process build.");
			return false;
		}
		finally
		{
			if (proc != null)
			{
				try
				{
					if (!proc.HasExited)
					{
						proc.Kill(true);
					}
				}
				catch
				{
				}
				proc.Dispose();
			}

			if (jobHandle != 0)
			{
				CloseHandle(jobHandle);
			}

			try
			{
				if (File.Exists(jobPath))
				{
					File.Delete(jobPath);
				}
			}
			catch { }
		}
	}
}
