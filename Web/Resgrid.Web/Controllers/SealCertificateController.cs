using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model.Providers;
using Resgrid.WebCore.Models;

namespace Resgrid.Web.Controllers
{
	/// <summary>
	/// The public "trust Resgrid document seals" page. Seals made with a certificate from Resgrid's own certificate authority show
	/// "signature validity is unknown" in Adobe Acrobat / Reader until the reader trusts that certificate. /verify/seal shows this
	/// site's seal certificate (name, issuer, validity, SHA-256 fingerprint) and the Acrobat steps; /verify/seal/certificate
	/// downloads the certificate (public part only, DER). Only the seal certificate is offered, never the Resgrid root: trusting
	/// the root would also trust every other certificate the CA issues, and a root in an operating-system store would trust them
	/// for TLS too. Each cluster seals with its own certificate, so each site serves its own. "Not set up" / NotFound while sealing
	/// has no key here.
	/// </summary>
	[AllowAnonymous]
	[Route("verify/seal")]
	public class SealCertificateController : Controller
	{
		public const string DownloadFileName = "resgrid-document-seal.cer";
		public const string CertificateContentType = "application/pkix-cert";

		private readonly ISigningKeyProvider _signingKey;

		public SealCertificateController(ISigningKeyProvider signingKey)
		{
			_signingKey = signingKey;
		}

		[HttpGet("")]
		public async Task<IActionResult> Index(CancellationToken cancellationToken)
		{
			var der = await GetCertificateAsync(cancellationToken);
			return View("Index", SealCertificateView.From(der));
		}

		[HttpGet("certificate")]
		[ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any)]
		public async Task<IActionResult> Certificate(CancellationToken cancellationToken)
		{
			var der = await GetCertificateAsync(cancellationToken);
			if (der == null)
				return NotFound();

			return File(der, CertificateContentType, DownloadFileName);
		}

		private async Task<byte[]> GetCertificateAsync(CancellationToken cancellationToken)
		{
			try
			{
				if (!_signingKey.IsConfigured)
					return null;

				var info = await _signingKey.GetCertificateAsync(cancellationToken);
				return info?.Certificate is { Length: > 0 } der ? der : null;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "The seal certificate could not be read for the public trust page.");
				return null;
			}
		}
	}
}
