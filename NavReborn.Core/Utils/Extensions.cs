using DotRecast.Core.Numerics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace NavReborn.Core.Utils;

public static class Extensions
{
	public static RcVec3f SystemToRecast(this Vector3 v)
	{
		return new(v.X, v.Y, v.Z);
	}

	public static Vector3 RecastToSystem(this RcVec3f v)
	{
		return new(v.X, v.Y, v.Z);
	}

	public static Vector3 Floor(this Vector3 v)
	{
		return new(MathF.Floor(v.X), MathF.Floor(v.Y), MathF.Floor(v.Z));
	}

	public static Vector3 Ceiling(this Vector3 v)
	{
		return new(MathF.Ceiling(v.X), MathF.Ceiling(v.Y), MathF.Ceiling(v.Z));
	}

	public static string JoinHex(IReadOnlyList<long> values, string separator = ", ")
	{
		var sb = new StringBuilder();
		Span<char> buf = stackalloc char[16];
		for (var i = 0; i < values.Count; ++i)
		{
			if (i > 0)
			{
				sb.Append(separator);
			}

			values[i].TryFormat(buf, out var written, "X", CultureInfo.InvariantCulture);
			sb.Append(buf[..written]);
		}
		return sb.ToString();
	}

	public static string JoinHex(List<uint> values, string separator)
	{
		var sb = new StringBuilder();
		Span<char> buf = stackalloc char[16];
		for (var i = 0; i < values.Count; ++i)
		{
			if (i > 0)
			{
				sb.Append(separator);
			}

			values[i].TryFormat(buf, out var written, "X", CultureInfo.InvariantCulture);
			sb.Append(buf[..written]);
		}
		return sb.ToString();
	}

	public static string JoinHex(SortedSet<uint> values, string separator)
	{
		var sb = new StringBuilder();
		Span<char> buf = stackalloc char[16];
		var first = true;
		foreach (var v in values)
		{
			if (!first)
			{
				sb.Append(separator);
			}

			first = false;
			v.TryFormat(buf, out var written, "X", CultureInfo.InvariantCulture);
			sb.Append(buf[..written]);
		}
		return sb.ToString();
	}
}
