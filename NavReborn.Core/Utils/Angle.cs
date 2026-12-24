using System;
using System.Numerics;

namespace NavReborn.Core.Utils;

// wrapper around float, stores angle in radians, provides type-safety and convenience
// when describing rotation in world, common convention is 0 for 'south'/'down'/(0, -1) and increasing counterclockwise - so +90 is 'east'/'right'/(1, 0)
public struct Angle(float radians = 0)
{
	public const float RadToDeg = 180 / MathF.PI;
	public const float DegToRad = MathF.PI / 180;

	public float Rad = radians;
	public readonly float Deg => Rad * RadToDeg;

	public static Angle FromDirection(Vector2 dir)
	{
		return new(MathF.Atan2(dir.X, dir.Y));
	}

	public static Angle FromDirectionXZ(Vector3 dir)
	{
		return new(MathF.Atan2(dir.X, dir.Z));
	}

	public readonly Vector2 ToDirection()
	{
		return new(Sin(), Cos());
	}

	public readonly Vector3 ToDirectionXZ()
	{
		return new(Sin(), 0, Cos());
	}

	public static Angle operator +(Angle a, Angle b) => new(a.Rad + b.Rad);
	public static Angle operator -(Angle a, Angle b) => new(a.Rad - b.Rad);
	public static Angle operator -(Angle a) => new(-a.Rad);
	public static Angle operator *(Angle a, float b) => new(a.Rad * b);
	public static Angle operator *(float a, Angle b) => new(a * b.Rad);
	public static Angle operator /(Angle a, float b) => new(a.Rad / b);
	public readonly Angle Abs()
	{
		return new(Math.Abs(Rad));
	}

	public readonly float Sin()
	{
		return MathF.Sin(Rad);
	}

	public readonly float Cos()
	{
		return MathF.Cos(Rad);
	}

	public readonly float Tan()
	{
		return MathF.Tan(Rad);
	}

	public static Angle Asin(float x)
	{
		return new(MathF.Asin(x));
	}

	public static Angle Acos(float x)
	{
		return new(MathF.Acos(x));
	}

	public readonly Angle Normalized()
	{
		if (!float.IsFinite(Rad))
		{
			return default;
		}

		return new(MathF.IEEERemainder(Rad, MathF.Tau));
	}

	public readonly bool AlmostEqual(Angle other, float epsRad)
	{
		return Math.Abs((this - other).Normalized().Rad) <= epsRad;
	}

	public static bool operator ==(Angle l, Angle r) => l.Rad == r.Rad;
	public static bool operator !=(Angle l, Angle r) => l.Rad != r.Rad;
	public override readonly bool Equals(object? obj)
	{
		return obj is Angle && this == (Angle)obj;
	}

	public override readonly int GetHashCode()
	{
		return Rad.GetHashCode();
	}

	public override readonly string ToString()
	{
		return Deg.ToString("f0");
	}
}

public static class AngleExtensions
{
	public static Angle Radians(this float radians)
	{
		return new(radians);
	}

	public static Angle Degrees(this float degrees)
	{
		return new(degrees * Angle.DegToRad);
	}

	public static Angle Degrees(this int degrees)
	{
		return new(degrees * Angle.DegToRad);
	}
}
