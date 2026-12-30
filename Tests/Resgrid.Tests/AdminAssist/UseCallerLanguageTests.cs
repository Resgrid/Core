using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using NUnit.Framework;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Filters;

namespace Resgrid.Tests.AdminAssist
{
	/// <summary>The Admin Assist API answers with screen text, so it answers in the caller's language.</summary>
	[TestFixture]
	public class UseCallerLanguageTests
	{
		[TestCase("nl", "nl")]
		[TestCase("nl-BE,nl;q=0.9,en;q=0.8", "nl")]
		[TestCase("en;q=0.5,de;q=0.9", "de")]
		[TestCase("ja,fr;q=0.4", "fr")]
		[TestCase("nl;q=0,sv;q=0.1", "sv")]
		[TestCase("ja", null)]
		[TestCase("not a language!", null)]
		[TestCase(null, null)]
		public async Task Uses_the_first_supported_language_for_texts_only(string header, string expected)
		{
			var before = CultureInfo.CurrentUICulture;
			var format = CultureInfo.CurrentCulture;
			var http = new DefaultHttpContext();
			if (header != null)
				http.Request.Headers.AcceptLanguage = header;
			var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
			var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), new Dictionary<string, object>(), null);

			string seen = null, seenFormat = null;
			await new UseCallerLanguageAttribute().OnActionExecutionAsync(context, () =>
			{
				seen = CultureInfo.CurrentUICulture.Name;
				seenFormat = CultureInfo.CurrentCulture.Name;
				return Task.FromResult(new ActionExecutedContext(action, new List<IFilterMetadata>(), null));
			});

			Assert.That(seen, Is.EqualTo(expected ?? before.Name));
			Assert.That(seenFormat, Is.EqualTo(format.Name));
			Assert.That(CultureInfo.CurrentUICulture, Is.EqualTo(before));
		}

		[Test]
		public void Admin_Assist_uses_it() =>
			Assert.That(typeof(AdminAssistController).IsDefined(typeof(UseCallerLanguageAttribute), true), Is.True);
	}
}
