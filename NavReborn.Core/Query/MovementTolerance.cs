using System;

namespace NavReborn.Core.Query;

public static class MovementTolerance
{
	public const float Precision = 0.01f;
	public const float GroundHeight = 1f;

	public static float Waypoint(float requested) => MathF.Max(Precision, requested);

	internal static float DetourRadius(float radius) => radius * 1.02f + Precision;

	public static bool Arrived(float distance, float range, float waypointTolerance)
		=> distance <= (range > 0 ? range + Precision : Waypoint(waypointTolerance));
}
