using System;
using System.Security.Cryptography;
using System.Text;
using Resgrid.Framework;

namespace Resgrid.Services
{
	/// <summary>
	/// Encrypts a station's print service API key at rest. The key is typed by a department admin, so it has an encryption key of
	/// its own: when it shared the link passphrase, an admin could type the text of another department's file link and be handed
	/// back that link. Values saved before this are still read.
	/// </summary>
	public static class PrinterKeyProtection
	{
		private const string Prefix = "v2:";
		private const int NonceSize = 12;
		private const int TagSize = 16;

		public static string Protect(string apiKey)
		{
			var plain = Encoding.UTF8.GetBytes(apiKey ?? string.Empty);
			var output = new byte[NonceSize + TagSize + plain.Length];
			RandomNumberGenerator.Fill(output.AsSpan(0, NonceSize));

			using var aes = new AesGcm(Key(), TagSize);
			aes.Encrypt(output.AsSpan(0, NonceSize), plain, output.AsSpan(NonceSize + TagSize), output.AsSpan(NonceSize, TagSize));
			return Prefix + Convert.ToBase64String(output);
		}

		public static string Unprotect(string stored)
		{
			if (string.IsNullOrWhiteSpace(stored))
				return null;

			if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
				return SymmetricEncryption.Decrypt(stored, Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase);

			var data = Convert.FromBase64String(stored.Substring(Prefix.Length));
			if (data.Length < NonceSize + TagSize)
				throw new CryptographicException("The stored printer key is too short.");

			var plain = new byte[data.Length - NonceSize - TagSize];
			using var aes = new AesGcm(Key(), TagSize);
			aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plain);
			return Encoding.UTF8.GetString(plain);
		}

		private static byte[] Key() => SHA256.HashData(Encoding.UTF8.GetBytes("resgrid-printer-key|" + (Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase ?? string.Empty)));
	}
}
