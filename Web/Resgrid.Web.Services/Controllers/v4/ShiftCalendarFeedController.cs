using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftSharing;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.ShiftSharing;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shift calendar feeds (shifts plan SM1 VS49): the anonymous iCal feeds a calendar app subscribes to (a member's own shifts, or a
	/// department feed a shift admin created), and the member's own feed management for Omni. A token is a bearer secret: only its hash is
	/// stored and the URL is returned once. An unknown, revoked or expired token, a token of the other feed kind, a member who left, a
	/// department whose Shifts module is off and the feeds being turned off are all a plain 404.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class ShiftCalendarFeedController : V4AuthenticatedApiControllerbase
	{
		private readonly IRosterShareService _shares;
		private readonly IShiftRosterPublishingService _publishing;

		public ShiftCalendarFeedController(IRosterShareService shares, IShiftRosterPublishingService publishing)
		{
			_shares = shares;
			_publishing = publishing;
		}

		/// <summary>A member's shift days (anonymous; the token is the credential). ".ics" on the end is optional.</summary>
		[HttpGet("Member/{token}")]
		[AllowAnonymous]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
		public Task<IActionResult> Member(string token, CancellationToken cancellationToken) => FeedAsync(token, RosterShareKinds.MemberCalendar, cancellationToken);

		/// <summary>A department feed's shift days (anonymous; the token is the credential). ".ics" on the end is optional.</summary>
		[HttpGet("Department/{token}")]
		[AllowAnonymous]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
		public Task<IActionResult> Department(string token, CancellationToken cancellationToken) => FeedAsync(token, RosterShareKinds.DepartmentCalendar, cancellationToken);

		/// <summary>Whether the member has a feed (never its URL: that is shown once, by <see cref="CreateMyFeed"/>).</summary>
		[HttpGet("GetMyFeed")]
		[Authorize(Policy = ResgridResources.Shift_View)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftCalendarFeedResult>> GetMyFeed()
		{
			var access = await _shares.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.Enabled || !access.IsMember)
				return NotFound();

			var token = await _shares.GetMemberCalendarAsync(DepartmentId, UserId);
			var result = new ShiftCalendarFeedResult();
			if (token != null)
			{
				result.Data.Active = true;
				result.Data.TokenPrefix = token.TokenPrefix;
				result.Data.CreatedOnUtc = token.CreatedOnUtc;
				result.Data.LastUsedOnUtc = token.LastUsedOnUtc;
			}

			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>Issues the member's feed (replacing an earlier one, whose URL stops at once) and returns its URL this one time.</summary>
		[HttpPost("CreateMyFeed")]
		[Authorize(Policy = ResgridResources.Shift_View)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftCalendarFeedResult>> CreateMyFeed(CancellationToken cancellationToken)
		{
			var outcome = await _shares.IssueAsync(new RosterShareRequest { DepartmentId = DepartmentId, Kind = RosterShareKinds.MemberCalendar }, UserId, cancellationToken);
			if (!outcome.Success)
				return outcome.Error == RosterShareErrors.Disabled || outcome.Error == RosterShareErrors.NotMember ? NotFound() : BadRequest();

			Response.Headers["Cache-Control"] = "no-store";
			var url = RosterShareUrls.FullUrl(RosterShareKinds.MemberCalendar, outcome.PlainToken);
			var result = new ShiftCalendarFeedResult();
			result.Data.Active = true;
			result.Data.TokenPrefix = outcome.Token.TokenPrefix;
			result.Data.CreatedOnUtc = outcome.Token.CreatedOnUtc;
			result.Data.Url = url;
			result.Data.WebcalUrl = RosterShareUrls.Webcal(url);
			result.Status = ResponseHelper.Created;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>Revokes the member's feed (idempotent: Revoked false when there was none).</summary>
		[HttpDelete("RevokeMyFeed")]
		[Authorize(Policy = ResgridResources.Shift_View)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<ShiftCalendarFeedResult>> RevokeMyFeed(CancellationToken cancellationToken)
		{
			var token = await _shares.GetMemberCalendarAsync(DepartmentId, UserId);
			var result = new ShiftCalendarFeedResult();
			if (token != null)
			{
				var outcome = await _shares.RevokeAsync(DepartmentId, token.RosterShareTokenId, UserId, cancellationToken);
				result.Data.Revoked = outcome.Success;
			}

			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		private async Task<IActionResult> FeedAsync(string token, RosterShareKinds kind, CancellationToken cancellationToken)
		{
			Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
			Response.Headers["Referrer-Policy"] = "no-referrer";
			if (!CalendarConfig.ICalFeedEnabled)
				return NotFound();

			var resolution = await _shares.ResolveAsync(RosterShareUrls.TrimFeedToken(token), kind, cancellationToken);
			if (resolution == null)
				return NotFound();

			string ics;
			try
			{
				ics = kind == RosterShareKinds.MemberCalendar
					? await _publishing.GetMemberCalendarAsync(resolution.Token, resolution.Department, DateTime.UtcNow, cancellationToken)
					: await _publishing.GetDepartmentCalendarAsync(resolution.Token, resolution.Department, DateTime.UtcNow, cancellationToken);
			}
			catch (RosterUnavailableException ex)
			{
				// A calendar app keeps its last copy on a 503 and tries again later; never an empty calendar that would delete every event.
				Logging.LogException(ex, $"Shift calendar feed {resolution.Token.RosterShareTokenId} could not read the roster.");
				return StatusCode(StatusCodes.Status503ServiceUnavailable);
			}

			Response.Headers["X-WR-CACHETIME"] = $"PT{Math.Max(1, CalendarConfig.ICalFeedCacheDurationMinutes)}M";
			Response.Headers["Cache-Control"] = "private, max-age=300";
			return File(Encoding.UTF8.GetBytes(ics), "text/calendar; charset=utf-8", kind == RosterShareKinds.MemberCalendar ? "my-shifts.ics" : "shifts.ics");
		}
	}
}
