using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Resgrid.WebCore.Models
{
	/// <summary>
	/// What the public "trust Resgrid document seals" page shows about this site's seal certificate: its name, issuer, validity
	/// and SHA-256 fingerprint (colon-separated upper-case hex, so a reader can compare it with Acrobat's certificate details).
	/// Public parts only. <see cref="Configured"/> is false when sealing has no key on this site or the certificate cannot be read.
	/// </summary>
	public sealed class SealCertificateView
	{
		public bool Configured { get; set; }

		public string SubjectName { get; set; }

		public string IssuerName { get; set; }

		public DateTime NotBeforeUtc { get; set; }

		public DateTime NotAfterUtc { get; set; }

		public string Sha256Fingerprint { get; set; }

		/// <summary>Reads the leaf certificate's DER; anything empty or unreadable gives the "not set up" view.</summary>
		public static SealCertificateView From(byte[] der)
		{
			if (der == null || der.Length == 0)
				return new SealCertificateView();

			try
			{
				using var certificate = X509CertificateLoader.LoadCertificate(der);
				return new SealCertificateView
				{
					Configured = true,
					SubjectName = certificate.GetNameInfo(X509NameType.SimpleName, false),
					IssuerName = certificate.GetNameInfo(X509NameType.SimpleName, true),
					NotBeforeUtc = certificate.NotBefore.ToUniversalTime(),
					NotAfterUtc = certificate.NotAfter.ToUniversalTime(),
					Sha256Fingerprint = Fingerprint(der)
				};
			}
			catch (CryptographicException ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "The seal certificate could not be parsed for the public trust page.");
				return new SealCertificateView();
			}
		}

		/// <summary>SHA-256 of the DER as "AB:CD:…", the form certificate viewers print.</summary>
		public static string Fingerprint(byte[] der) =>
			string.Join(":", SHA256.HashData(der).Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
	}
}
