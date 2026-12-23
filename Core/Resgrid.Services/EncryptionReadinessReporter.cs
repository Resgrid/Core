using System;
using Resgrid.Config;
using Resgrid.Framework;

namespace Resgrid.Services
{
	/// <summary>
	/// Says at startup that the system encryption key is still the one published in the source. The host starts anyway: refusing, or
	/// changing the key, would lose what an installation has already stored under it.
	/// </summary>
	public static class EncryptionReadinessReporter
	{
		public static bool UsesPublishedValues() => IsPublished(SecurityConfig.EncryptionKey) || IsPublished(SecurityConfig.EncryptionSaltValue);

		public static void Report(bool isDevelopment)
		{
			if (!isDevelopment && UsesPublishedValues())
				Logging.LogError("SecurityConfig.EncryptionKey or SecurityConfig.EncryptionSaltValue is blank or still the published default: anyone can read or forge what this installation encrypts with it (single sign-on, webhook and workflow secrets, department tokens). Set your own values; secrets stored under the old ones must be entered again.");

			// Map links keep working with the sample value (refusing would blank the maps of an installation that never changed it).
			if (!isDevelopment && !SignedLinkTokens.HasPrivatePassphrase())
				Logging.LogError("SystemBehaviorConfig.ExternalLinkUrlParamPassphrase is blank or still the published sample value: file, printout, calendar and payment links are off, and anyone can forge a link to this installation's custom maps. Set it to a private value.");
		}

		private static bool IsPublished(string value) =>
			string.IsNullOrWhiteSpace(value) || value.Contains("CHANGEME", StringComparison.OrdinalIgnoreCase);
	}
}
