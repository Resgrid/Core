namespace Resgrid.Config;

public static class ExternalVoiceOccupancyConfig
{
	public static bool Enabled = false;

	/// <summary>Regional deployment secrets keyed by department and feed. Each entry accepts a current and optional previous key.</summary>
	public static string FeedKeysJson = "[]";
}
