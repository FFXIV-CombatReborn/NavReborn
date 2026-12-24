using FFXIVClientStructs.FFXIV.Client.UI;

namespace NavReborn.Movement;

internal unsafe static class OverrideAFK
{
	public static void ResetTimers()
	{
		var ui = UIModule.Instance();
		var module = ui != null ? ui->GetInputTimerModule() : null;
		if (module == null)
		{
			return;
		}
		module->AfkTimer = 0;
		module->ContentInputTimer = 0;
		module->InputTimer = 0;
	}
}
