using System.Collections.Generic;
using System.Threading;
using NavReborn.Plugin;

namespace NavReborn.Configuration;

internal static class ConfigProblems
{
	private static readonly List<string> Problems = [];
	private static int _count;

	public static void Report(string problem)
	{
		Service.Log.Warning($"[Config] {problem}");
		lock (Problems)
		{
			Problems.Add(problem);
			Volatile.Write(ref _count, Problems.Count);
		}
	}

	public static string? Take()
	{
		if (Volatile.Read(ref _count) == 0)
		{
			return null;
		}

		lock (Problems)
		{
			var text = string.Join("\n", Problems);
			Problems.Clear();
			Volatile.Write(ref _count, 0);
			return text;
		}
	}
}
