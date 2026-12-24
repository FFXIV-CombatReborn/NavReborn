using NavReborn.Plugin;
using Newtonsoft.Json.Linq;

namespace NavReborn.Configuration;

internal static class LegacyConfig
{
	private const string MainWindowId = "NavRebornMain";

	public static JObject Convert(JObject root)
	{
		if (root["Payload"] is not JObject payload)
		{
			return [];
		}

		MoveWindowValue(payload, "UiWindowOpacity", nameof(Config.WindowOpacities));
		MoveWindowValue(payload, "UiBackgroundBlur", nameof(Config.WindowBlurs));
		return payload;
	}

	private static void MoveWindowValue(JObject payload, string from, string to)
	{
		if (payload[from] is { Type: JTokenType.Float or JTokenType.Integer } value)
		{
			payload[to] = new JObject { [MainWindowId] = value.DeepClone() };
		}
	}
}
