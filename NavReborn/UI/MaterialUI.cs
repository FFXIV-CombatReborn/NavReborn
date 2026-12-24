using Dalamud.Interface;
using Dalamud.Plugin;
using NavReborn.Plugin;
using RebornMaterial;
using System;
using System.Numerics;

namespace NavReborn.UI;

internal static class MaterialUI
{
	public const string ProductName = "NavReborn";
	public const string ShortName = "NR";

	private const string LogoResource = "NavReborn.Logo.png";
	private const float LogoCornerFraction = 0.047f;

	public static readonly Vector4 DefaultAccent = M3ColorMath.FromRgb(0xB5AA7A);

	private static bool _frameFailed;

	public static void Initialize(IDalamudPluginInterface pluginInterface, IM3Settings settings)
	{
		M3.ElementBaseline = M3Appearance.StandardElementBaseline;
		M3.Initialize(pluginInterface, settings);

		M3Brand.Name = ProductName;
		M3Brand.Version = pluginInterface.Manifest.AssemblyVersion.ToString();
		M3Brand.FallbackIcon = FontAwesomeIcon.Route;
		M3Brand.LogoCornerFraction = LogoCornerFraction;
		M3Brand.SetLogoResource(typeof(MaterialUI).Assembly, LogoResource);
	}

	public static void BeginFrame()
	{
		if (_frameFailed || !M3.IsInitialized)
		{
			return;
		}

		try
		{
			M3Appearance.ApplyDensity();
			M3.BeginFrame();
		}
		catch (Exception ex)
		{
			_frameFailed = true;
			Service.Log.Error($"[RebornUI] Per-frame update failed; it stays off until the plugin reloads.\n{ex}");
		}
	}

	public static void Dispose()
	{
		if (!M3.IsInitialized)
		{
			return;
		}

		try
		{
			M3.Dispose();
		}
		catch (Exception ex)
		{
			Service.Log.Error($"[RebornUI] Cleanup failed.\n{ex}");
		}
	}

	public static void OpenLink(string url, string what)
	{
		try
		{
			using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
		}
		catch (Exception ex)
		{
			Service.Log.Error($"Could not open {url}:\n{ex}");
			M3Snackbar.Show($"The {what} link couldn't be opened.", severity: M3Severity.Error);
		}
	}
}
