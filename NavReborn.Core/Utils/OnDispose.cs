using System;

namespace NavReborn.Core.Utils;

// usage: using var x = new OnDispose(action);
public readonly record struct OnDispose(Action a) : IDisposable
{
	public void Dispose()
	{
		a();
	}
}
