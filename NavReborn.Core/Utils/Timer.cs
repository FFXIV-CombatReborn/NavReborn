using System;
using System.Diagnostics;

namespace NavReborn.Core.Utils;

public struct Timer
{
	public long Start;

	public static Timer Create()
	{
		return new() { Start = Stopwatch.GetTimestamp() };
	}

	public TimeSpan Value()
	{
		var now = Stopwatch.GetTimestamp();
		var delta = Stopwatch.GetElapsedTime(Start, now);
		Start = now;
		return delta;
	}
}
