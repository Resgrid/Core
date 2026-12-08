using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftSharing;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Controllers
{
	/// <summary>
	/// The anonymous shift pages (shifts plan SM2): the live roster link (VS7, optional station maps VS6) at /public/shifts/roster/{token} and
	/// the station display at /public/shifts/display/{token}, each with a feed.json for the department's own widgets. Reached only by an
	/// unguessable, revocable, expiring token (only its hash is stored) whose scope decides the groups, shifts, days and whether names show;
	/// contact data never does. An unknown, revoked or expired token, a token of the other kind, the Shifts module or the Shifts.Workspace
	/// flag being off all give the same "not available" page with a 404. Strict CSP: no scripts, no frames, this site's styles and images
	/// only; the pages refresh themselves with a meta refresh. No cookies, noindex, no referrer, rate limited per address.
	/// </summary>
	[AllowAnonymous]
	[Route("public/shifts")]
	public class PublicShiftsController : Controller
	{
		public const int RequestsPerMinute = 120;
		/// <summary>The live roster's own refresh interval (meta refresh), in seconds.</summary>
		public const int RosterRefreshSeconds = 300;
		/// <summary>The station display's own refresh interval (meta refresh), in seconds.</summary>
		public const int DisplayRefreshSeconds = 60;
		/// <summary>The query a page's own refresh adds, so refreshes are not counted as views.</summary>
		public const string RefreshQuery = "r";

		private static readonly PayPageRateLimiter Limiter = new PayPageRateLimiter();

		private static readonly JsonSerializerSettings FeedJson = new JsonSerializerSettings
		{
			DateTimeZoneHandling = DateTimeZoneHandling.Utc,
			NullValueHandling = NullValueHandling.Include
		};

		private readonly IRosterShareService _shares;
		private readonly IShiftRosterPublishingService _publishing;

		public PublicShiftsController(IRosterShareService shares, IShiftRosterPublishingService publishing)
		{
			_shares = shares;
			_publishing = publishing;
		}

		[HttpGet("roster/{token}")]
		public async Task<IActionResult> Roster(string token, CancellationToken cancellationToken)
		{
			if (!Allowed())
				return StatusCode(StatusCodes.Status429TooManyRequests);

			Secure(ProtocolPublicPages.PageCsp, "no-store");
			var resolution = await ResolveAsync(token, RosterShareKinds.RosterLink, cancellationToken);
			if (resolution == null)
				return Unavailable();

			SharedRosterView view;
			try
			{
				view = await _publishing.GetSharedRosterAsync(resolution.Department, resolution.Scope, DateTime.UtcNow, cancellationToken);
			}
			catch (RosterUnavailableException ex)
			{
				Logging.LogException(ex, $"Live roster link {resolution.Token.RosterShareTokenId} could not read the roster.");
				return Unavailable(StatusCodes.Status503ServiceUnavailable);
			}

			await CountAsync(resolution, cancellationToken);
			ViewData["Token"] = RosterShareUrls.TrimFeedToken(token);
			return View("~/Views/PublicShifts/Roster.cshtml", view);
		}

		/// <summary>The same roster as JSON (UTC instants plus department wall-clock times), readable from any origin. Poll at most every 30 seconds.</summary>
		[HttpGet("roster/{token}/feed.json")]
		public async Task<IActionResult> RosterFeed(string token, CancellationToken cancellationToken)
		{
			if (!Allowed())
				return StatusCode(StatusCodes.Status429TooManyRequests);

			Secure("default-src 'none'; frame-ancestors 'none'", "public, max-age=30");
			var resolution = await ResolveAsync(token, RosterShareKinds.RosterLink, cancellationToken);
			if (resolution == null)
				return NotFound();

			try
			{
				var view = await _publishing.GetSharedRosterAsync(resolution.Department, resolution.Scope, DateTime.UtcNow, cancellationToken);
				Response.Headers["Access-Control-Allow-Origin"] = "*";
				return Content(JsonConvert.SerializeObject(RosterFeedModel(view), FeedJson), "application/json; charset=utf-8");
			}
			catch (RosterUnavailableException ex)
			{
				Logging.LogException(ex, $"Live roster feed {resolution.Token.RosterShareTokenId} could not read the roster.");
				return StatusCode(StatusCodes.Status503ServiceUnavailable);
			}
		}

		/// <summary>A station's map in the department's map style (VS6), only when the link shows maps and the group is in its scope.</summary>
		[HttpGet("roster/{token}/map/{groupId:int}.png")]
		public async Task<IActionResult> Map(string token, int groupId, CancellationToken cancellationToken)
		{
			if (!Allowed())
				return StatusCode(StatusCodes.Status429TooManyRequests);

			Secure("default-src 'none'; frame-ancestors 'none'", "private, max-age=3600");
			var resolution = await ResolveAsync(token, RosterShareKinds.RosterLink, cancellationToken);
			if (resolution == null || !resolution.Scope.ShowMap || groupId <= 0 || !resolution.Scope.CoversGroup(groupId))
				return NotFound();

			try
			{
				var image = await _publishing.GetGroupMapAsync(resolution.Department, groupId, cancellationToken);
				if (image == null)
					return NotFound();
				return File(image.Bytes, string.IsNullOrWhiteSpace(image.ContentType) ? "image/png" : image.ContentType);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Live roster map {resolution.Token.RosterShareTokenId}/{groupId} failed.");
				return NotFound();
			}
		}

		[HttpGet("display/{token}")]
		public async Task<IActionResult> Display(string token, CancellationToken cancellationToken)
		{
			if (!Allowed())
				return StatusCode(StatusCodes.Status429TooManyRequests);

			Secure(ProtocolPublicPages.PageCsp, "no-store");
			var resolution = await ResolveAsync(token, RosterShareKinds.StationDisplay, cancellationToken);
			if (resolution == null)
				return Unavailable();

			StationDisplayView view;
			try
			{
				view = await _publishing.GetStationDisplayAsync(resolution.Department, resolution.Scope, DateTime.UtcNow, cancellationToken);
			}
			catch (RosterUnavailableException ex)
			{
				Logging.LogException(ex, $"Station display {resolution.Token.RosterShareTokenId} could not read the roster.");
				return Unavailable(StatusCodes.Status503ServiceUnavailable);
			}

			await CountAsync(resolution, cancellationToken);
			return View("~/Views/PublicShifts/Display.cshtml", view);
		}

		/// <summary>The station display as JSON: the shifts on now and the next ones at the station. Poll at most every 30 seconds.</summary>
		[HttpGet("display/{token}/feed.json")]
		public async Task<IActionResult> DisplayFeed(string token, CancellationToken cancellationToken)
		{
			if (!Allowed())
				return StatusCode(StatusCodes.Status429TooManyRequests);

			Secure("default-src 'none'; frame-ancestors 'none'", "public, max-age=30");
			var resolution = await ResolveAsync(token, RosterShareKinds.StationDisplay, cancellationToken);
			if (resolution == null)
				return NotFound();

			try
			{
				var view = await _publishing.GetStationDisplayAsync(resolution.Department, resolution.Scope, DateTime.UtcNow, cancellationToken);
				Response.Headers["Access-Control-Allow-Origin"] = "*";
				var feed = new
				{
					view.DepartmentName,
					view.StationName,
					view.StationGroupId,
					view.IncludeNames,
					view.GeneratedOnUtc,
					Current = view.Current.Select(FeedShift).ToList(),
					Next = view.Next.Select(FeedShift).ToList()
				};
				return Content(JsonConvert.SerializeObject(feed, FeedJson), "application/json; charset=utf-8");
			}
			catch (RosterUnavailableException ex)
			{
				Logging.LogException(ex, $"Station display feed {resolution.Token.RosterShareTokenId} could not read the roster.");
				return StatusCode(StatusCodes.Status503ServiceUnavailable);
			}
		}

		/// <summary>The feed.json shape of a live roster (public: the allowlisted view fields only).</summary>
		public static object RosterFeedModel(SharedRosterView view) => new
		{
			view.DepartmentName,
			view.TimeZone,
			view.GeneratedOnUtc,
			view.IncludeNames,
			Days = view.Days.Select(d => new { LocalDate = d.LocalDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), Shifts = d.Shifts.Select(FeedShift).ToList() }).ToList()
		};

		private static object FeedShift(SharedRosterShift s) => new
		{
			s.Key,
			s.Name,
			s.Color,
			s.IsStatic,
			s.StartsOnUtc,
			s.EndsOnUtc,
			StartsLocal = Wall(s.StartsLocal),
			EndsLocal = Wall(s.EndsLocal),
			s.IsActive,
			s.OnDutyCount,
			s.OpenCount,
			Groups = s.Groups.Select(g => new
			{
				g.GroupId,
				g.Name,
				g.OnDutyCount,
				g.OpenCount,
				Members = g.Members.Select(m => new { m.Name, m.Roles, State = (int)m.State, m.Partial, StartsLocal = Wall(m.StartsLocal), EndsLocal = Wall(m.EndsLocal), m.Traded }).ToList(),
				Needs = g.Needs.Select(n => new { n.RoleName, n.Required, n.Open }).ToList()
			}).ToList()
		};

		private static string Wall(DateTime local) => local.ToString("yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture);

		private bool Allowed() => Limiter.Allow(IpAddressHelper.GetRequestIP(Request, true) ?? "unknown", RequestsPerMinute, DateTime.UtcNow);

		private async Task<RosterShareResolution> ResolveAsync(string token, RosterShareKinds kind, CancellationToken cancellationToken)
		{
			try
			{
				return await _shares.ResolveAsync(RosterShareUrls.TrimFeedToken(token), kind, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Public shift page token could not be resolved.");
				return null;
			}
		}

		/// <summary>A view per page load (never the page's own refresh, the feed or the map): a count per department-local day, no viewer data.</summary>
		private async Task CountAsync(RosterShareResolution resolution, CancellationToken cancellationToken)
		{
			if (Request.Query.ContainsKey(RefreshQuery))
				return;
			await _shares.RecordViewAsync(resolution.Token, resolution.Department, cancellationToken);
		}

		private IActionResult Unavailable(int status = StatusCodes.Status404NotFound)
		{
			var view = View("~/Views/PublicShifts/Unavailable.cshtml");
			view.StatusCode = status;
			return view;
		}

		/// <summary>The headers every answer carries (the 404s too); replaces the site-wide frame-ancestors 'self'.</summary>
		private void Secure(string csp, string cacheControl)
		{
			Response.Headers["Content-Security-Policy"] = csp;
			Response.Headers["X-Frame-Options"] = "DENY";
			Response.Headers["Referrer-Policy"] = "no-referrer";
			Response.Headers["X-Content-Type-Options"] = "nosniff";
			Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
			Response.Headers["Cache-Control"] = cacheControl;
		}
	}
}
