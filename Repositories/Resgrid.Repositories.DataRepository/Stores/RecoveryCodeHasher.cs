using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Resgrid.Config;

namespace Resgrid.Repositories.DataRepository.Stores
{
	/// <summary>
	/// Recovery-code verifiers (plan section 6.2): HMAC-SHA256 keyed from the system master key, so a database copy alone
	/// cannot brute-force the ~47-bit codes, and the hash is deterministic so redemption is a single guarded UPDATE.
	/// </summary>
	public static class RecoveryCodeHasher
	{
		/// <summary>Stored with every row; bump when the key derivation changes so old rows can be recognised.</summary>
		public const int CurrentVersion = 1;

		private static readonly byte[] Info = Encoding.UTF8.GetBytes("Resgrid.RecoveryCodes.v1");

		/// <summary>
		/// Codes are compared by their letters and digits only, without case, so "abcde-fghij", "ABCDEFGHIJ" and a code pasted
		/// with a long dash or an invisible space are the same code. The user id is bound into the MAC input.
		/// </summary>
		public static byte[] Hash(string userId, string code) => Hash(userId, code, SecurityConfig.EncryptionKey, SecurityConfig.EncryptionSaltValue);

		/// <summary>
		/// Every verifier <paramref name="code"/> may be stored under: the current key's first, then the previous key's when one is
		/// configured, so codes people saved before the master key changed still work.
		/// </summary>
		public static IReadOnlyList<byte[]> RedeemableHashes(string userId, string code)
		{
			var hashes = new List<byte[]> { Hash(userId, code) };
			if (SecurityConfig.HasPreviousEncryptionKey())
				hashes.Add(Hash(userId, code, SecurityConfig.PreviousEncryptionKey, SecurityConfig.PreviousEncryptionSalt()));
			return hashes;
		}

		private static byte[] Hash(string userId, string code, string masterKey, string salt)
		{
			if (string.IsNullOrWhiteSpace(userId))
				throw new ArgumentException("A user id is required.", nameof(userId));

			return HMACSHA256.HashData(DeriveKey(masterKey, salt), Encoding.UTF8.GetBytes(userId + ":" + Normalize(code)));
		}

		public static string Normalize(string code)
			=> string.Concat((code ?? string.Empty).Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant();

		// Fails closed: without the master key there is no verifier, so recovery codes can neither be issued nor redeemed.
		private static byte[] DeriveKey(string masterKey, string salt)
		{
			if (string.IsNullOrWhiteSpace(masterKey))
				throw new InvalidOperationException("SecurityConfig.EncryptionKey is required to issue or redeem recovery codes.");

			return HKDF.DeriveKey(HashAlgorithmName.SHA256,
				Encoding.UTF8.GetBytes(masterKey),
				32,
				Encoding.UTF8.GetBytes(salt ?? string.Empty),
				Info);
		}
	}
}
