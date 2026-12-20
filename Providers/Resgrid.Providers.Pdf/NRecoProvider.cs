using System;
using NReco.PdfGenerator;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Providers;

namespace Resgrid.Providers.PdfProvider
{
	/// <summary>
	/// wkhtmltopdf through NReco. Every render is locked down, because much of the HTML carries department text (call notes, record
	/// fields, document bodies) and wkhtmltopdf is a full browser engine: it runs scripts, fetches any URL a page names (an image, a
	/// stylesheet, an iframe) and draws what it fetched into the PDF. Left open, a page could read internal services or cloud metadata
	/// back out through the PDF, or reach any host on the internet from Resgrid's servers. So scripts are off, local files are off and
	/// every network request goes to a proxy host that can never resolve (RFC 2606 ".invalid"), which fails at once and cannot be
	/// answered by anything listening on the server. Pages must be self-contained: inline styles, data: URI images. Resgrid's own
	/// templates already are (their relative asset paths never resolved from the renderer's temporary file).
	/// </summary>
	public class NRecoProvider : IPdfProvider
	{
		/// <summary>The proxy every request of the renderer is sent to: a reserved name that never resolves, so nothing is fetched.</summary>
		public const string BlackholeProxy = "http://blocked.invalid:9";

		/// <summary>The longest a render may run before wkhtmltopdf is stopped.</summary>
		public static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(60);

		public byte[] ConvertHtmlToPdf(string html)
			=> Convert(html, null);

		public byte[] ConvertHtmlToPdf(string html, string pageSize)
			=> Convert(html, pageSize);

		/// <summary>
		/// The wkhtmltopdf arguments for a render: the lockdown always, and the page footer when a page size is given. While the
		/// network is blackholed, a resource the page names (an external image in call notes, a stylesheet, a frame) is skipped
		/// rather than failing the whole render: wkhtmltopdf aborts on a failed page load by default.
		/// </summary>
		public static string BuildArguments(string pageSize)
		{
			var args = PrintConfig.PdfRendererAllowNetworkAccess
				? "--disable-javascript --disable-local-file-access"
				: "--disable-javascript --disable-local-file-access --load-error-handling ignore --load-media-error-handling ignore --proxy " + BlackholeProxy;

			if (pageSize != null)
				args += " --footer-right \"Page [page] of [topage]\" --footer-font-size 8";

			return args;
		}

		private byte[] Convert(string html, string pageSize)
		{
			var converter = new HtmlToPdfConverter
			{
				CustomWkHtmlArgs = BuildArguments(pageSize),
				ExecutionTimeout = RenderTimeout
			};

			if (pageSize != null)
				converter.Size = string.Equals(pageSize, "A4", StringComparison.OrdinalIgnoreCase) ? PageSize.A4 : PageSize.Letter;

			if (OS.IsLinux() || OS.IsMacOS())
			{
				converter.WkHtmlToPdfExeName = "wkhtmltopdf";
				converter.PdfToolPath = "/usr/local/bin/";
			}
			else
			{
				converter.WkHtmlToPdfExeName = "wkhtmltopdf.exe";
				converter.PdfToolPath = "C:\\Program Files\\wkhtmltopdf\\bin\\";
			}

			if (!String.IsNullOrWhiteSpace(PrintConfig.NRecoPdfOwner) && !String.IsNullOrWhiteSpace(PrintConfig.NRecoPdfKey))
				converter.License.SetLicenseKey(PrintConfig.NRecoPdfOwner, PrintConfig.NRecoPdfKey);

			return converter.GeneratePdf(html);
		}
	}
}
