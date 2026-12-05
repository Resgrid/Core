using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Controllers
{
	/// <summary>
	/// The public conditions page (lifeguard use case G1): /public/conditions/{token} for anyone, /public/conditions/{token}/embed for an
	/// iframe on the department's site, and /public/conditions/{token}/feed.json for its own widgets. Opt-in (the board is off until a
	/// department admin turns it on), behind the Public.Conditions flag, and reached only by the board's unguessable token. Unknown tokens,
	/// boards that are off and the flag being off are all a plain 404. Strict CSP like the public protocol pages: no scripts, no frames,
	/// this site's styles only; the page refreshes itself with a meta refresh. No cookies, noindex, a minute of public caching at most.
	/// </summary>
	[AllowAnonymous]
	[Route("public/conditions")]
	public class PublicConditionsPageController : Controller
	{
		public const int RequestsPerMinute = 120;
		/// <summary>The page's own refresh interval (meta refresh), in seconds.</summary>
		public const int RefreshSeconds = 60;
		private static readonly PayPageRateLimiter Limiter = new PayPageRateLimiter();

		private static readonly JsonSerializerSettings FeedJson = new JsonSerializerSettings
		{
			ContractResolver = new CamelCasePropertyNamesContractResolver(),
			DateTimeZoneHandling = DateTimeZoneHandling.Utc,
			NullValueHandling = NullValueHandling.Include
		};

		private readonly IPublicConditionsService _conditions;

		public PublicConditionsPageController(IPublicConditionsService conditions)
		{
			_conditions = conditions;
		}

		[HttpGet("{token}")]
		public async Task<IActionResult> Index(string token)
		{
			if (!Allowed())
				return StatusCode(429);

			var page = await LoadAsync(token);
			Secure(ProtocolPublicPages.PageCsp, frameable: false);
			if (page == null)
				return NotFound();

			ViewData["Embedded"] = false;
			return View("~/Views/PublicConditions/Index.cshtml", page);
		}

		[HttpGet("{token}/embed")]
		public async Task<IActionResult> Embed(string token)
		{
			if (!Allowed())
				return StatusCode(429);

			PublicConditionsEmbedPolicy policy;
			try
			{
				policy = await _conditions.GetEmbedPolicyAsync(token);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Public conditions embed policy failed.");
				policy = null;
			}

			if (policy == null || !policy.Enabled)
			{
				Secure(ProtocolPublicPages.PageCsp, frameable: false);
				return NotFound();
			}

			var page = await LoadAsync(token);
			Secure(ProtocolPublicPages.EmbedCsp(policy.FrameAncestors), frameable: true);
			if (page == null)
				return NotFound();

			ViewData["Embedded"] = true;
			return View("~/Views/PublicConditions/Index.cshtml", page);
		}

		/// <summary>The same allowlisted data as JSON (UTC times), readable from any origin: it is public by the department's choice.</summary>
		[HttpGet("{token}/feed.json")]
		public async Task<IActionResult> Feed(string token)
		{
			if (!Allowed())
				return StatusCode(429);

			var page = await LoadAsync(token);
			Secure("default-src 'none'; frame-ancestors 'none'", frameable: false);
			if (page == null)
				return NotFound();

			Response.Headers["Access-Control-Allow-Origin"] = "*";
			var feed = new
			{
				page.DepartmentName,
				page.Title,
				page.Intro,
				page.LevelSet,
				GeneratedOn = page.GeneratedOnUtc,
				Locations = page.Locations.Select(l => new
				{
					l.Name, l.Level, l.LevelColor, l.Hazards, l.Note, UpdatedOn = l.UpdatedOnUtc, l.Staffed, l.StaffedPosts, l.Posts,
					Notices = l.Notices.Select(FeedNotice).ToList(),
					Marine = l.Marine == null ? null : new
					{
						l.Marine.WaterTemperatureC, l.Marine.WaveHeightM, l.Marine.WavePeriodS, l.Marine.RipCurrentRisk, l.Marine.SurfHeight,
						ObservedOn = l.Marine.ObservedOnUtc, SurfForecastIssuedOn = l.Marine.SurfForecastIssuedOnUtc,
						NextTides = l.Marine.NextTides.Select(t => new { Type = t.High ? "high" : "low", t.HeightM, Time = t.TimeUtc }).ToList(),
						Source = "NOAA"
					}
				}).ToList(),
				Notices = page.Notices.Select(FeedNotice).ToList(),
				WeatherAlerts = page.WeatherAlerts.Select(a => new { a.Event, a.Headline, Severity = ((WeatherAlertSeverity)a.Severity).ToString(), a.Area, a.Instruction, ExpiresOn = a.ExpiresOnUtc }).ToList()
			};
			return Content(JsonConvert.SerializeObject(feed, FeedJson), "application/json; charset=utf-8");
		}

		private static object FeedNotice(PublicConditionsPageNotice n) => new
		{
			Severity = ((PublicNoticeSeverities)n.Severity).ToString(), n.Title, n.Body, StartsOn = n.StartsOnUtc, ExpiresOn = n.ExpiresOnUtc
		};

		private bool Allowed() => Limiter.Allow(IpAddressHelper.GetRequestIP(Request, true) ?? "unknown", RequestsPerMinute, DateTime.UtcNow);

		private async Task<PublicConditionsPage> LoadAsync(string token)
		{
			if (!ProtocolPublicPages.IsTokenShape(token))
				return null;
			try
			{
				return await _conditions.GetPublicPageAsync(token);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Public conditions page failed.");
				return null;
			}
		}

		/// <summary>The headers every answer carries (the 404s too); replaces the site-wide frame-ancestors 'self'.</summary>
		private void Secure(string csp, bool frameable)
		{
			Response.Headers["Content-Security-Policy"] = csp;
			if (frameable)
				Response.Headers.Remove("X-Frame-Options");
			else
				Response.Headers["X-Frame-Options"] = "DENY";
			Response.Headers["Referrer-Policy"] = "no-referrer";
			Response.Headers["X-Content-Type-Options"] = "nosniff";
			Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
			// Conditions change during the day and a replaced link must stop working quickly: shared caches keep an answer for 30 seconds.
			Response.Headers["Cache-Control"] = "public, max-age=30";
		}
	}
}
