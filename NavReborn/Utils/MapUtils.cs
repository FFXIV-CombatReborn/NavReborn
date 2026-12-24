using NavReborn.Core.Query;
using NavReborn.Plugin;
using System.Numerics;

namespace NavReborn.Utils;

public static class MapUtils
{
	public static Vector3? FlagToPoint(NavmeshQuery q)
	{
		var flag = Service.Framework.IsInFrameworkUpdateThread
			? GetFlagPosition()
			: Service.Framework.Run(GetFlagPosition).GetAwaiter().GetResult();
		if (flag == null)
		{
			return null;
		}

		return q.FindPointOnFloor(new(flag.Value.X, 1024, flag.Value.Y));
	}

	internal unsafe static Vector2? GetFlagPosition()
	{
		var map = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();
		if (map == null || map->FlagMarkerCount == 0)
		{
			return null;
		}

		var marker = map->FlagMapMarkers[0];
		if (marker.TerritoryId == 0 || marker.TerritoryId != Service.ClientState.TerritoryType)
		{
			return null;
		}
		return new(marker.XFloat, marker.YFloat);
	}
}
