using System;

namespace NavReborn.Core.Utils;

// a bunch of utilities for approximating curves with line segments
// we need them, since clipping and rendering works with polygons
public static class CurveApprox
{
	public static int CalculateCircleSegments(float radius, Angle angularLength, float maxError)
	{
		if (radius <= 0)
		{
			return 4;
		}

		if (maxError <= 0)
		{
			return 512;
		}

		var tessAngle = 2 * MathF.Acos(1 - MathF.Min(maxError / radius, 1));
		var raw = MathF.Ceiling(angularLength.Rad / tessAngle);
		if (!float.IsFinite(raw) || raw >= 512)
		{
			return 512;
		}

		var tessNumSegments = ((int)raw + 1) & ~1;
		return Math.Clamp(tessNumSegments, 4, 512);
	}
}
