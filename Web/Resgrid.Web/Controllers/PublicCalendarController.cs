using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Controllers
{
	/// <summary>
	/// The anonymous RSVP page opened from the Yes / No / Maybe buttons in a calendar email: /public/calendar/rsvp?t=..&amp;r=yes.
	/// The GET shows the event and asks to confirm the clicked answer; it records nothing, because mail scanners open
	/// every link in a message. Only the POST records the answer and sends the confirmation email (with the event as an
	/// .ics file for Yes and Maybe). The signed token names one member and one event (CalendarRsvpLinks) and expires when
	/// the event ends. No-store; rate-limited per address like the pay page.
	/// </summary>
	[AllowAnonymous]
	[Route("public/calendar")]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	public class PublicCalendarController : Controller
	{
		private const string RateLimitCachePrefix = "calendar:rsvp-page:rate:";
		private static readonly PayPageRateLimiter Limiter = new PayPageRateLimiter();

		private readonly ICalendarRsvpLinkService _rsvpLinks;
		private readonly ICacheProvider _cacheProvider;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Calendar.Calendar> _strings;

		public PublicCalendarController(ICalendarRsvpLinkService rsvpLinks, ICacheProvider cacheProvider,
			IStringLocalizer<Resgrid.Localization.Areas.User.Calendar.Calendar> strings)
		{
			_rsvpLinks = rsvpLinks;
			_cacheProvider = cacheProvider;
			_strings = strings;
		}

		[HttpGet("rsvp")]
		public async Task<IActionResult> Rsvp(string t, string r)
		{
			if (await ThrottledAsync()) return TooMany();

			if (!CalendarRsvpChoiceMapping.TryParse(r, out var choice))
				choice = CalendarRsvpChoices.Yes;

			var model = await _rsvpLinks.GetPageAsync(t, choice);
			return View("Rsvp", model);
		}

		[HttpPost("rsvp")]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Respond(string t, string r, CancellationToken cancellationToken)
		{
			if (await ThrottledAsync()) return TooMany();

			if (!CalendarRsvpChoiceMapping.TryParse(r, out var choice))
			{
				var page = await _rsvpLinks.GetPageAsync(t, CalendarRsvpChoices.Yes);
				return View("Rsvp", page);
			}

			var model = await _rsvpLinks.RespondAsync(t, choice, cancellationToken);
			return View("Rsvp", model);
		}

		private async Task<bool> ThrottledAsync()
		{
			// The token rides in the page URL; never hand it to another site as a Referer.
			Response.Headers["Referrer-Policy"] = "no-referrer";

			var ip = IpAddressHelper.GetRequestIP(Request, true) ?? "unknown";
			var perMinute = Math.Max(1, CalendarConfig.RsvpPageRateLimitPerMinute);
			var now = DateTime.UtcNow;

			// Same scheme as the pay page: a fixed one-minute window on the shared cache counter, keyed by a hash of the
			// address, with the in-process limiter only while that counter is unavailable.
			var window = now.Ticks / TimeSpan.TicksPerMinute;
			var count = await _cacheProvider.IncrementAsync($"{RateLimitCachePrefix}{Hash(ip)}:{window}", TimeSpan.FromMinutes(2));
			if (count > 0)
				return count > perMinute;
			return !Limiter.Allow(ip, perMinute, now);
		}

		private static string Hash(string value) =>
			Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty))).ToLowerInvariant();

		private IActionResult TooMany()
		{
			Response.Headers["Retry-After"] = "60";
			return StatusCode(429, _strings["RsvpTooManyRequests"].Value);
		}
	}
}
