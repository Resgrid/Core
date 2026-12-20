namespace Resgrid.Config
{
	/// <summary>
	/// Configurations for managing printers and print services
	/// </summary>
	public static class PrintConfig
	{
		/// <summary>
		/// PrintNode (https://www.printnode.com/en/docs/api/curl) api url
		/// </summary>
		public static string PrintNodeBaseUrl = "https://api.printnode.com";

		/// <summary>
		/// The NReco Pdf License Owner
		/// </summary>
		public static string NRecoPdfOwner = "";

		/// <summary>
		/// The NReco Pdf License Key
		/// </summary>
		public static string NRecoPdfKey = "";

		/// <summary>
		/// Lets the PDF renderer (wkhtmltopdf) fetch the URLs a page names. Off: every request goes to an address that never resolves, so a
		/// page made from department text cannot read internal services or reach the internet from Resgrid's servers, and only
		/// self-contained pages (inline styles, data: URI images) render fully. Scripts and local files stay off either way.
		/// </summary>
		public static bool PdfRendererAllowNetworkAccess = false;
	}
}
