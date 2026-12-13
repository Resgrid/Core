using System;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Resgrid.Config;

namespace Resgrid.Web.Services.Helpers
{
	/// <summary>
	/// Registers the configured OpenIddict X.509 encryption and signing certificates, including optional previous
	/// certificates for zero-downtime key rollover (shared by Startup and tests).
	/// </summary>
	public static class OidcServerCertificates
	{
		public static OpenIddictServerBuilder AddConfiguredCertificates(this OpenIddictServerBuilder options)
		{
			ArgumentNullException.ThrowIfNull(options);

			AddCertificates(OidcConfig.EncryptionCert, OidcConfig.PreviousEncryptionCert, cert => options.AddEncryptionCertificate(cert));
			AddCertificates(OidcConfig.SigningCert, OidcConfig.PreviousSigningCert, cert => options.AddSigningCertificate(cert));

			return options;
		}

		private static void AddCertificates(string primaryBase64, string previousBase64, Action<X509Certificate2> register)
		{
			var primary = primaryBase64?.Trim();
			var previous = previousBase64?.Trim();

			if (!string.IsNullOrEmpty(primary))
				register(LoadPkcs12(primary));

			if (!string.IsNullOrEmpty(previous) && !string.Equals(previous, primary, StringComparison.Ordinal))
				register(LoadPkcs12(previous));
		}

		private static X509Certificate2 LoadPkcs12(string base64)
		{
			var bytes = Convert.FromBase64String(base64);
			return X509CertificateLoader.LoadPkcs12(bytes, password: null);
		}
	}
}
