namespace Resgrid.Config
{
	/// <summary>
	/// The public "Is Resgrid right for my department?" fit check on resgrid.com/fit-check. A signed-out visitor describes their
	/// organization and the AI maps it onto the capability catalog the marketing site publishes. Off until an operator turns it
	/// on; it also needs the operator AI endpoint (<see cref="AiConfig"/>) to be configured.
	/// </summary>
	public static class FitCheckConfig
	{
		/// <summary>Turns the anonymous FitCheck endpoint on. When off it answers 404 and the site uses its in-browser analysis.</summary>
		public static bool Enabled = false;

		/// <summary>
		/// The capability catalog the site publishes; the only capabilities the AI may cite. Must be https (http is accepted only for
		/// a localhost catalog in development).
		/// </summary>
		public static string CatalogUrl = "https://resgrid.com/fit-check/catalog.json";

		/// <summary>How long a loaded catalog is reused before it is fetched again.</summary>
		public static int CatalogCacheMinutes = 60;

		/// <summary>Shortest description accepted (about a paragraph).</summary>
		public static int MinTextLength = 200;

		/// <summary>
		/// Longest description accepted. The prompt always has room for 4000 characters of English (FitCheckPrompt.MaxDescriptionLength);
		/// a longer limit, or a long description in a non-Latin script, can be refused with 413 when it does not fit next to the catalog.
		/// </summary>
		public static int MaxTextLength = 4000;

		/// <summary>
		/// Fit checks per caller network per clock hour (an IPv4 address, or an IPv6 /64), counted across every API instance; 0 turns
		/// the per-address cap off.
		/// </summary>
		public static int IpRequestsPerHour = 6;

		/// <summary>Fit checks per minute across all visitors, so a burst cannot spend the daily cap at once; 0 turns it off.</summary>
		public static int GlobalRequestsPerMinute = 20;

		/// <summary>Fit checks per UTC day across all visitors, which bounds model spend; 0 turns the daily cap off.</summary>
		public static int DailyRequestLimit = 500;

		/// <summary>
		/// Fit checks one API instance may have waiting on the operator model at once, so anonymous traffic cannot crowd out
		/// departments' own AI requests on the shared model; 0 turns the cap off. Read once at startup.
		/// </summary>
		public static int MaxConcurrentRequests = 4;

		/// <summary>Output token budget for one answer (the operator client allows at most 2048).</summary>
		public static int MaxOutputTokens = 2000;

		/// <summary>How long one model call may take before the visitor gets the site's in-browser analysis instead.</summary>
		public static int TimeoutSeconds = 40;
	}
}
