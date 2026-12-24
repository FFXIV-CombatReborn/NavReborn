using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace NavReborn.Core.Utils;

public static unsafe class Win32Affinity
{
	private const int RelationProcessorCore = 0;

	[StructLayout(LayoutKind.Sequential)]
	private struct GroupAffinity
	{
		public nuint Mask;
		public ushort Group;
		public ushort Reserved0;
		public ushort Reserved1;
		public ushort Reserved2;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct ProcessorRelationship
	{
		public byte Flags;
		public byte EfficiencyClass;
		public fixed byte Reserved[20];
		public ushort GroupCount;
		public GroupAffinity GroupMask0;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct SystemLogicalProcessorInformationEx
	{
		public int Relationship;
		public uint Size;
		public ProcessorRelationship Processor;
	}

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GetCurrentProcess();

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nint GetCurrentThread();

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetProcessAffinityMask(nint hProcess, out nuint lpProcessAffinityMask, out nuint lpSystemAffinityMask);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool SetProcessAffinityMask(nint hProcess, nuint dwProcessAffinityMask);

	[DllImport("kernel32.dll", SetLastError = true)]
	private static extern nuint SetThreadAffinityMask(nint hThread, nuint dwThreadAffinityMask);

	[DllImport("kernel32.dll", SetLastError = true)]
	[return: MarshalAs(UnmanagedType.Bool)]
	private static extern bool GetLogicalProcessorInformationEx(int relationshipType, void* buffer, ref uint returnedLength);

	public static bool TryGetProcessAffinity(out nuint procMask, out nuint sysMask)
	{
		return GetProcessAffinityMask(GetCurrentProcess(), out procMask, out sysMask);
	}

	public static bool TrySetProcessAffinity(nuint mask)
	{
		return mask != 0 && SetProcessAffinityMask(GetCurrentProcess(), mask);
	}

	public static void ApplyThreadAffinity(nuint mask)
	{
		if (mask != 0)
		{
			SetThreadAffinityMask(GetCurrentThread(), mask);
		}
	}

	public static (int ThreadCount, nuint AffinityMask) SelectWorkerConfig(bool useAllAvailable = false)
	{
		if (!TryGetProcessAffinity(out var procMask, out _) || procMask == 0)
		{
			return (Math.Max(1, useAllAvailable ? Environment.ProcessorCount : Environment.ProcessorCount / 2), 0);
		}

		if (useAllAvailable)
		{
			return (Math.Max(1, BitOperations.PopCount(procMask)), procMask);
		}

		var cores = new List<(byte Efficiency, nuint Mask)>();
		uint bufLen = 0;
		GetLogicalProcessorInformationEx(RelationProcessorCore, null, ref bufLen);
		if (bufLen > 0)
		{
			var buf = new byte[bufLen];
			fixed (byte* pBuf = buf)
			{
				if (GetLogicalProcessorInformationEx(RelationProcessorCore, pBuf, ref bufLen))
				{
					uint offset = 0;
					while (offset < bufLen)
					{
						var entry = (SystemLogicalProcessorInformationEx*)(pBuf + offset);
						if (entry->Size == 0)
						{
							break;
						}

						nuint coreMask = 0;
						var groups = &entry->Processor.GroupMask0;
						for (var g = 0; g < entry->Processor.GroupCount; ++g)
						{
							if (groups[g].Group == 0)
							{
								coreMask |= groups[g].Mask & procMask;
							}
						}
						if (coreMask != 0)
						{
							cores.Add((entry->Processor.EfficiencyClass, coreMask));
						}

						offset += entry->Size;
					}
				}
			}
		}

		if (cores.Count > 0)
		{
			var minEff = cores[0].Efficiency;
			var maxEff = minEff;
			for (var i = 1; i < cores.Count; ++i)
			{
				var eff = cores[i].Efficiency;
				if (eff < minEff)
				{
					minEff = eff;
				}

				if (eff > maxEff)
				{
					maxEff = eff;
				}
			}

			var isHybrid = minEff != maxEff;
			for (var i = 1; i < cores.Count; ++i)
			{
				var key = cores[i];
				var keyBit = BitOperations.TrailingZeroCount(key.Mask);
				var j = i - 1;
				while (j >= 0 && (isHybrid
					? cores[j].Efficiency < key.Efficiency || (cores[j].Efficiency == key.Efficiency && BitOperations.TrailingZeroCount(cores[j].Mask) > keyBit)
					: BitOperations.TrailingZeroCount(cores[j].Mask) > keyBit))
				{
					cores[j + 1] = cores[j];
					--j;
				}
				cores[j + 1] = key;
			}

			nuint combined = 0;
			var picked = 0;
			if (isHybrid)
			{
				var totalLogical = BitOperations.PopCount(procMask);
				var targetThreads = Math.Max(1, totalLogical / 2);
				var startCore = cores.Count >= 4 ? 1 : 0;
				for (var i = startCore; i < cores.Count && picked < targetThreads; ++i)
				{
					var m = cores[i].Mask;
					while (m != 0 && picked < targetThreads)
					{
						var bit = BitOperations.TrailingZeroCount(m);
						var flag = (nuint)1 << bit;
						combined |= flag;
						m &= ~flag;
						++picked;
					}
				}
			}
			else
			{
				var coreCount = Math.Max(1, cores.Count / 2);
				for (var i = cores.Count - coreCount; i < cores.Count; ++i)
				{
					var m = cores[i].Mask;
					combined |= m;
					picked += BitOperations.PopCount(m);
				}
			}

			if (picked > 0)
			{
				return (picked, combined);
			}
		}

		var available = BitOperations.PopCount(procMask);
		var count = Math.Max(1, available / 2);
		nuint fallbackMask = 0;
		var fallbackPicked = 0;
		for (var bit = (IntPtr.Size * 8) - 1; bit >= 0 && fallbackPicked < count; --bit)
		{
			var flag = (nuint)1 << bit;
			if ((procMask & flag) != 0)
			{
				fallbackMask |= flag;
				++fallbackPicked;
			}
		}
		return (Math.Max(1, fallbackPicked), fallbackMask);
	}
}
