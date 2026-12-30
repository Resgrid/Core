using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Announcements;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4.Announcements;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Department announcements: a message the apps show full screen when they are opened, once per member. Every member reads and closes
	/// their own; publishing, withdrawing and receipts need Publish Announcements (157) or a department admin, checked by the service.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class AnnouncementsController : V4AuthenticatedApiControllerbase
	{
		private readonly IDepartmentAnnouncementsService _announcements;

		public AnnouncementsController(IDepartmentAnnouncementsService announcements)
		{
			_announcements = announcements;
		}

		/// <summary>The announcements showing now that are for the calling member and that they have not closed, oldest first.</summary>
		[HttpGet("GetActive")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<GetActiveAnnouncementsResult>> GetActive(CancellationToken cancellationToken)
		{
			var result = new GetActiveAnnouncementsResult
			{
				Data = (await _announcements.GetActiveForUserAsync(DepartmentId, UserId, cancellationToken)).Select(a => Fill(new ActiveAnnouncementResultData(), a)).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// Records that the calling member closed an announcement. Safe to repeat, and accepted late: a device that was offline may report it
		/// after the announcement ended or was withdrawn. Data.Success is false only when the department has no such announcement or revision.
		/// </summary>
		[HttpPost("Acknowledge")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<AnnouncementActionResult>> Acknowledge([FromBody] AcknowledgeAnnouncementInput input, CancellationToken cancellationToken)
		{
			if (input == null || input.AnnouncementId <= 0 || input.Revision <= 0)
				return BadRequest();

			var recorded = await _announcements.AcknowledgeAsync(DepartmentId, UserId, input.AnnouncementId, input.Revision, input.AcknowledgedOn?.UtcDateTime, cancellationToken);
			return ActionReply(recorded ? DepartmentAnnouncementErrors.None : DepartmentAnnouncementErrors.NotFound, input.AnnouncementId);
		}

		/// <summary>Every announcement of the department, newest first (publishers).</summary>
		[HttpGet("GetAll")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<GetAnnouncementsResult>> GetAll(CancellationToken cancellationToken)
		{
			var all = await _announcements.GetAllAsync(DepartmentId, UserId, cancellationToken);
			if (all == null)
				return Forbid();

			var counts = await _announcements.GetAckCountsAsync(DepartmentId, UserId, cancellationToken);
			var now = System.DateTime.UtcNow;
			var result = new GetAnnouncementsResult
			{
				Data = all.Select(a =>
				{
					var data = Fill(new AnnouncementResultData(), a);
					data.State = a.StateAt(now).ToString();
					data.Audience = a.Audience.Select(r => new AnnouncementAudienceData { Kind = r.Kind, RefId = r.RefId ?? string.Empty }).ToList();
					data.SendPush = a.SendPush;
					data.PushedOn = a.PushedOn;
					data.CreatedOn = a.CreatedOn;
					data.CreatedByUserId = a.CreatedByUserId;
					data.UpdatedOn = a.UpdatedOn;
					data.WithdrawnOn = a.WithdrawnOn;
					data.AcknowledgedCount = counts.TryGetValue(a.DepartmentAnnouncementId, out var count) ? count : 0;
					return data;
				}).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>Who has and has not closed one announcement (publishers).</summary>
		[HttpGet("GetReceipts")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<GetAnnouncementReceiptsResult>> GetReceipts(int announcementId, CancellationToken cancellationToken)
		{
			if (!await _announcements.CanPublishAsync(DepartmentId, UserId))
				return Forbid();

			var receipts = await _announcements.GetReceiptsAsync(DepartmentId, UserId, announcementId, cancellationToken);
			if (receipts == null)
				return NotFound();

			static List<AnnouncementReceiptResultData> Rows(IEnumerable<DepartmentAnnouncementReceipt> rows) =>
				rows.Select(r => new AnnouncementReceiptResultData { UserId = r.UserId, Name = r.Name, AcknowledgedOn = r.AcknowledgedOn }).ToList();
			var result = new GetAnnouncementReceiptsResult
			{
				Data = new AnnouncementReceiptsResultData
				{
					AnnouncementId = Id(receipts.Announcement.DepartmentAnnouncementId),
					Revision = receipts.Announcement.Revision,
					Acknowledged = Rows(receipts.Acknowledged),
					Waiting = Rows(receipts.Waiting)
				}
			};
			return Reply(result, 1);
		}

		/// <summary>Publishes a new announcement, or edits one that is scheduled or showing (publishers). A refusal says why in Data.ErrorCode.</summary>
		[HttpPost("Save")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<AnnouncementActionResult>> Save([FromBody] SaveAnnouncementInput input, CancellationToken cancellationToken)
		{
			if (input == null || input.AnnouncementId < 0)
				return BadRequest();

			var outcome = await _announcements.SaveAsync(DepartmentId, new DepartmentAnnouncementInput
			{
				DepartmentAnnouncementId = input.AnnouncementId,
				Title = input.Title,
				Body = input.Body,
				StartsOn = input.StartsOn?.UtcDateTime,
				EndsOn = input.EndsOn?.UtcDateTime,
				Audience = (input.Audience ?? new List<AnnouncementAudienceData>()).Where(r => r != null).Select(r => new ContentAudienceRule { Kind = r.Kind, RefId = r.RefId }).ToList(),
				SendPush = input.SendPush,
				ShowAgain = input.ShowAgain
			}, Actor(), cancellationToken);
			return ActionReply(outcome.Error, outcome.Announcement?.DepartmentAnnouncementId ?? input.AnnouncementId);
		}

		/// <summary>Stops an announcement showing (publishers). It cannot be started again.</summary>
		[HttpPost("Withdraw")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<ActionResult<AnnouncementActionResult>> Withdraw([FromBody] WithdrawAnnouncementInput input, CancellationToken cancellationToken)
		{
			if (input == null || input.AnnouncementId <= 0)
				return BadRequest();

			var outcome = await _announcements.WithdrawAsync(DepartmentId, input.AnnouncementId, Actor(), cancellationToken);
			return ActionReply(outcome.Error, input.AnnouncementId);
		}

		private DepartmentAnnouncementActor Actor() => new DepartmentAnnouncementActor
		{
			UserId = UserId,
			IpAddress = IpAddressHelper.GetRequestIP(Request, true),
			UserAgent = Request.Headers["User-Agent"].ToString()
		};

		private static string Id(int id) => id.ToString(CultureInfo.InvariantCulture);

		private static T Fill<T>(T data, DepartmentAnnouncement a) where T : ActiveAnnouncementResultData
		{
			data.AnnouncementId = Id(a.DepartmentAnnouncementId);
			data.Revision = a.Revision;
			data.Title = a.Title;
			data.Body = a.Body;
			data.StartsOn = a.StartsOn;
			data.EndsOn = a.EndsOn;
			return data;
		}

		private static string ErrorCode(DepartmentAnnouncementErrors error) => error switch
		{
			DepartmentAnnouncementErrors.None => string.Empty,
			DepartmentAnnouncementErrors.TitleRequired => "title_required",
			DepartmentAnnouncementErrors.TitleTooLong => "title_too_long",
			DepartmentAnnouncementErrors.BodyRequired => "body_required",
			DepartmentAnnouncementErrors.BodyTooLong => "body_too_long",
			DepartmentAnnouncementErrors.EndBeforeStart => "end_before_start",
			DepartmentAnnouncementErrors.EndInPast => "end_in_past",
			DepartmentAnnouncementErrors.AudienceRequired => "audience_required",
			DepartmentAnnouncementErrors.AudienceUnknown => "audience_unknown",
			DepartmentAnnouncementErrors.TooManyOpen => "too_many_open",
			DepartmentAnnouncementErrors.Closed => "closed",
			DepartmentAnnouncementErrors.PushLimit => "push_limit",
			_ => "not_found"
		};

		private ActionResult<AnnouncementActionResult> ActionReply(DepartmentAnnouncementErrors error, int announcementId)
		{
			if (error == DepartmentAnnouncementErrors.NotAllowed)
				return Forbid();

			var ok = error == DepartmentAnnouncementErrors.None;
			var result = new AnnouncementActionResult { Data = new AnnouncementActionResultData { Success = ok, AnnouncementId = Id(announcementId), ErrorCode = ErrorCode(error) } };
			return Reply(result, 1, ok ? ResponseHelper.Success : ResponseHelper.Failure);
		}

		private ActionResult<T> Reply<T>(T result, int pageSize, string status = null) where T : Models.v4.StandardApiResponseV4Base
		{
			result.PageSize = pageSize;
			result.Status = status ?? ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}
	}
}
