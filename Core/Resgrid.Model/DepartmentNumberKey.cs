using System;
using System.Security.Cryptography;
using System.Text;

namespace Resgrid.Model
{
	public static class DepartmentNumberKey
	{
		public static string Normalize(string number) => number?.Trim().Normalize().ToUpperInvariant();

		public static string Compute(string number)
			=> string.IsNullOrWhiteSpace(number) ? null : FromCanonical(Normalize(number));

		public static string FromCanonical(string number)
			=> Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(number)));
	}
}
