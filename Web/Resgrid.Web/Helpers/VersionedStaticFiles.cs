using System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;

namespace Resgrid.Web.Helpers
{
	/// <summary>
	/// Lets browsers keep a static file asked for by asp-append-version's address. The address carries the content's hash, so
	/// new content has a new address. Every other address keeps revalidating.
	/// </summary>
	public static class VersionedStaticFiles
	{
		public const string CacheControl = "public,max-age=31536000,immutable";

		public static void OnPrepareResponse(StaticFileResponseContext context)
		{
			if (IsCurrentVersion(context.Context.Request, context.Context.RequestServices.GetService<IFileVersionProvider>()))
				context.Context.Response.Headers["Cache-Control"] = CacheControl;
		}

		/// <summary>
		/// True when the address's v is the hash of the file as this server has it. During a rolling deployment a page from a
		/// new server can ask an old one for the new address; the old content must not be kept under it.
		/// </summary>
		public static bool IsCurrentVersion(HttpRequest request, IFileVersionProvider versions)
		{
			var version = request.Query["v"].ToString();
			if (versions == null || string.IsNullOrEmpty(version))
				return false;

			var current = versions.AddFileVersionToPath(request.PathBase, request.Path.Value);
			return !string.IsNullOrEmpty(current) && current.EndsWith("?v=" + version, StringComparison.Ordinal);
		}
	}
}
