namespace Resgrid.Config;

public static class ReleaseNotesConfig
{
	public static string Mode = "Off";
	public static bool UseCatalog = false;
	public static string RunningBuild = "";
	public static bool DevelopmentBuildIsNewest = false;
	public static string PreviewDepartmentIds = "";
	public static string AllowedLinkHosts = "resgrid.com,docs.resgrid.com,academy.resgrid.com";
	public static string AllowedPublicOrigins = "";
	public static string Hosting = "";
	// JSON array of issued SHA-256 token hashes bound to producer name, provider, project and product.
	public static string BuildProducers = "";
	public static string FeedSource = "";
	public static string FeedUrl = "";
	public static string FeedToken = "";
	public static string ReplicationReaders = "";
	public static string FeedScope = "public";
	public static int SyncMinutes = 15;
	public static string InferenceEndpoint = "";
	public static string InferenceApiKey = "";
	public static string InferenceModel = "";
	public static bool InferenceAllowPrivateEndpoint = false;
	public static int InferenceDailyTokenBudget = 100000;
	public static int BuildRetentionDays = 90;
	public static int CompositionRetentionDays = 30;
}
