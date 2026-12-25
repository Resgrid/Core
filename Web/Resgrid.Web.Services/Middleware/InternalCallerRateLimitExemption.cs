using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Resgrid.Config;

namespace Resgrid.Web.Services.Middleware
{
	/// <summary>
	/// The Web application gets every signed-in user's API token from the token endpoint, so to the per-address rules it looks like one
	/// very busy client. A token request that carries the internal key is not counted; anything else is.
	/// </summary>
	public static class InternalCallerRateLimitExemption
	{
		public const string InternalKeyHeader = "X-Resgrid-Internal-Key";

		public static bool Applies(HttpRequest request)
		{
			if (string.IsNullOrWhiteSpace(ApiConfig.BackendInternalApikey) ||
				!string.Equals(request.Path.Value?.TrimEnd('/'), "/api/v4/connect/token", StringComparison.OrdinalIgnoreCase))
				return false;

			var supplied = request.Headers[InternalKeyHeader].ToString();
			return supplied.Length > 0 && CryptographicOperations.FixedTimeEquals(
				SHA256.HashData(Encoding.UTF8.GetBytes(supplied)), SHA256.HashData(Encoding.UTF8.GetBytes(ApiConfig.BackendInternalApikey)));
		}
	}
}
