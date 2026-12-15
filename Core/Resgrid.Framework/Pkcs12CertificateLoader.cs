using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Resgrid.Framework
{
	/// <summary>
	/// Loads PKCS#12 (.pfx/.p12) files configured through <see cref="Config.ConfigProcessor"/>.
	/// ConfigProcessor passes environment values through verbatim, and a Kubernetes Secret created from a
	/// file or an unterminated echo keeps its trailing newline — which causes X509CertificateLoader's MAC
	/// check to fail with "password may be incorrect" (or locks a whitespace-only value instead of trying
	/// empty/null). Tries the configured password verbatim first so passwords with intentional surrounding
	/// spaces keep working, then retries once with outer whitespace trimmed on CryptographicException.
	/// Never logs or embeds the password value.
	/// </summary>
	public static class Pkcs12CertificateLoader
	{
		public static X509Certificate2 LoadFromFile(string path, string password)
		{
			if (string.IsNullOrWhiteSpace(path))
				throw new ArgumentException("A certificate path is required.", nameof(path));

			var trimmedPath = path.Trim();
			var rawPassword = string.IsNullOrEmpty(password) ? null : password;
			var trimmedPassword = string.IsNullOrWhiteSpace(password) ? null : password.Trim();
			var hasOuterWhitespace = !string.Equals(rawPassword, trimmedPassword, StringComparison.Ordinal);

			try
			{
				return X509CertificateLoader.LoadPkcs12FromFile(trimmedPath, rawPassword);
			}
			catch (CryptographicException ex) when (ex is not Pkcs12LoadLimitExceededException
				&& ex.InnerException is not System.IO.IOException and not UnauthorizedAccessException)
			{
				if (hasOuterWhitespace)
				{
					try
					{
						var certificate = X509CertificateLoader.LoadPkcs12FromFile(trimmedPath, trimmedPassword);
						Logging.LogWarning(
							$"Loaded PKCS#12 certificate from '{trimmedPath}' only after trimming leading/trailing whitespace from the configured password; remove trailing newlines from the configured secret.");
						return certificate;
					}
					catch (CryptographicException retryEx) when (retryEx is not Pkcs12LoadLimitExceededException)
					{
						// Fall through and surface the failure with non-secret diagnostic context below.
					}
				}

				throw new CryptographicException(
					$"{ex.Message} (path='{trimmedPath}', passwordConfigured={!string.IsNullOrEmpty(trimmedPassword)}, passwordHadOuterWhitespace={hasOuterWhitespace}).",
					ex);
			}
		}
	}
}
