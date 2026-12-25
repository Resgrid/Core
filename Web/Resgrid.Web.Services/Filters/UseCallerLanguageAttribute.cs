using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Resgrid.Localization;

namespace Resgrid.Web.Services.Filters
{
	/// <summary>
	/// Runs an endpoint whose answer is screen text in the caller's language: the first language of <c>Accept-Language</c> that
	/// Resgrid supports. The API itself has no request language, so without this such an endpoint always answers in English.
	/// Only the language of the texts changes; numbers and dates keep the server's format.
	/// </summary>
	[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
	public sealed class UseCallerLanguageAttribute : Attribute, IAsyncActionFilter
	{
		public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			var language = LanguageOf(context.HttpContext.Request);
			if (language == null)
			{
				await next();
				return;
			}

			var before = CultureInfo.CurrentUICulture;
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
			try
			{
				await next();
			}
			finally
			{
				CultureInfo.CurrentUICulture = before;
			}
		}

		/// <summary>The caller's preferred supported language, or null when none of theirs is supported.</summary>
		public static string LanguageOf(HttpRequest request) =>
			request.GetTypedHeaders().AcceptLanguage?
				.Where(l => l.Quality != 0)
				.OrderByDescending(l => l.Quality ?? 1)
				.Select(l => (l.Value.Value ?? string.Empty).Split('-')[0].ToLowerInvariant())
				.FirstOrDefault(SupportedLocales.SupportedLanguagesMap.ContainsKey);
	}
}
