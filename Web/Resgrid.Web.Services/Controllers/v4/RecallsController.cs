using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Helpers;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.Recalls;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM5 emergency recall with headcount and deployment availability poll for the apps (free, SMS and voice metered by count; shifts
	/// plan §4.10, VS26, VS28): list recalls, read a console, start and close a recall or a poll, and read and answer one's own recalls (by the
	/// token the "RC:{token}" push code carries, or by recall id). 404 while the Shifts module or the Shifts.Recall flag is off; start, close
	/// and the console need Start Recall (151) or a department admin (403). <see cref="IRecallService"/> enforces every rule.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class RecallsController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		/// <summary>The most days GetRecalls reads back.</summary>
		public const int MaxDays = 90;

		private readonly IRecallService _recalls;
		private readonly IDepartmentsService _departments;

		/// <summary>Shifts emergency recall and deployment poll for the apps.</summary>
		public RecallsController(IRecallService recalls, IDepartmentsService departments)
		{
			_recalls = recalls;
			_departments = departments;
		}
		#endregion Members and Constructors

		/// <summary>The open recalls and those started in the last <paramref name="days"/> days (1–90, default 30), newest first.</summary>
		[HttpGet("GetRecalls")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetRecallsResult>> GetRecalls(int days = 30)
		{
			var refusal = await GateAsync(true);
			if (refusal != null)
				return refusal;
			if (days < 1 || days > MaxDays)
				return BadRequest();

			var now = DateTime.UtcNow;
			var recalls = (await _recalls.GetOpenRecallsAsync(DepartmentId) ?? new List<Recall>())
				.Concat(await _recalls.GetRecallsAsync(DepartmentId, now.AddDays(-days), now) ?? new List<Recall>())
				.Where(r => r != null).GroupBy(r => r.RecallId).Select(g => g.First())
				.OrderByDescending(r => r.StartedOn).ToList();
			var result = new GetRecallsResult { Data = recalls.Select(RecallData).ToList() };
			return Reply(result, result.Data.Count);
		}

		/// <summary>A recall's console: the headcount against the number needed and every recipient's answer.</summary>
		[HttpGet("GetRecall")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetRecallResult>> GetRecall(int recallId)
		{
			var refusal = await GateAsync(true);
			if (refusal != null)
				return refusal;

			var console = await _recalls.GetConsoleAsync(DepartmentId, recallId);
			if (console == null)
				return NotFound();

			var names = await NamesAsync();
			var count = console.Headcount ?? new RecallHeadcount();
			var onDeployment = console.OnDeploymentUserIds ?? new HashSet<string>();
			var data = new RecallConsoleResultData
			{
				Recall = RecallData(console.Recall),
				Headcount = new RecallHeadcountResultData
				{
					Recipients = count.Recipients,
					Coming = count.Coming,
					Cant = count.Cant,
					Pending = count.Pending,
					NoAnswer = count.NoAnswer,
					NotReached = count.Bounced,
					Unsent = count.Unsent,
					Needed = count.Needed,
					Short = count.Short
				},
				GroupName = console.GroupName,
				RoleNames = console.RoleNames ?? new List<string>(),
				DeploymentName = console.DeploymentName,
				Responses = (console.Responses ?? new List<RecallResponse>()).Where(r => r != null).Select(r => new RecallResponseResultData
				{
					UserId = r.UserId,
					Name = r.UserId != null && names.TryGetValue(r.UserId, out var name) ? name : null,
					Answer = r.Answer,
					EtaMinutes = r.EtaMinutes,
					ChannelsSent = r.ChannelsSent,
					SentOn = Utc(r.SentOn),
					RespondedOn = Utc(r.RespondedOn),
					ResponseChannel = r.ResponseChannel,
					OnDeployment = r.UserId != null && onDeployment.Contains(r.UserId)
				}).ToList()
			};
			return Reply(new GetRecallResult { Data = data }, data.Responses.Count);
		}

		/// <summary>
		/// Starts an emergency recall: critical push (and SMS, voice, email as asked and the delivery policy allows) to the active, off-duty
		/// members of the group and roles who are not on leave or held by a deployment. Life safety: it ignores quiet hours and the delivery
		/// caps (its SMS and voice still count toward the month).
		/// </summary>
		[HttpPost("StartRecall")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RecallActionResult>> StartRecall([FromBody] StartRecallInput input)
		{
			var refusal = await GateAsync(true);
			if (refusal != null)
				return refusal;
			if (input == null)
				return BadRequest();

			var outcome = await _recalls.StartRecallAsync(BuildRequest(input, false), Actor(), CancellationToken.None);
			return ActionReply(outcome);
		}

		/// <summary>Starts a deployment availability poll (recipients answer Available or Can't come). Honours quiet hours and the caps.</summary>
		[HttpPost("StartDeploymentPoll")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RecallActionResult>> StartDeploymentPoll([FromBody] StartRecallInput input)
		{
			var refusal = await GateAsync(true);
			if (refusal != null)
				return refusal;
			if (input == null || string.IsNullOrWhiteSpace(input.DeploymentId))
				return BadRequest();

			var outcome = await _recalls.StartDeploymentPollAsync(BuildRequest(input, true), Actor(), CancellationToken.None);
			return ActionReply(outcome);
		}

		/// <summary>Closes a recall: pending answers become no answer; optionally a stand-down push to the members who said they were coming.</summary>
		[HttpPost("CloseRecall")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status403Forbidden)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RecallActionResult>> CloseRecall([FromBody] CloseRecallInput input)
		{
			var refusal = await GateAsync(true);
			if (refusal != null)
				return refusal;
			if (input == null || input.RecallId <= 0)
				return BadRequest();

			var outcome = await _recalls.CloseRecallAsync(DepartmentId, input.RecallId, input.StandDown, Actor(), CancellationToken.None);
			if (outcome?.Error == RecallErrors.NotFound)
				return NotFound();
			return ActionReply(outcome, input.RecallId);
		}

		/// <summary>The caller's own open recalls and polls with their answer.</summary>
		[HttpGet("GetMyRecalls")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetMyRecallsResult>> GetMyRecalls()
		{
			var refusal = await GateAsync(false);
			if (refusal != null)
				return refusal;

			var mine = await _recalls.GetMyOpenRecallsAsync(DepartmentId, UserId) ?? new List<MemberRecall>();
			var result = new GetMyRecallsResult
			{
				Data = mine.Where(m => m?.Recall != null && m.Response != null).Select(m => new MyRecallResultData
				{
					Recall = RecallData(m.Recall),
					Answer = m.Response.Answer,
					EtaMinutes = m.Response.EtaMinutes,
					RespondedOn = Utc(m.Response.RespondedOn),
					Token = m.Response.Token
				}).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// Answers one of the caller's own open recalls, by the token of its "RC:{token}" push code or by recall id: Coming (a poll: available)
		/// with an optional ETA (0–720 minutes), or Can't come. Changeable while the recall is open. A token of another member is not found.
		/// </summary>
		[HttpPost("Respond")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<RecallRespondResult>> Respond([FromBody] RecallRespondInput input)
		{
			var refusal = await GateAsync(false);
			if (refusal != null)
				return refusal;
			if (input == null || (string.IsNullOrWhiteSpace(input.Token) && !(input.RecallId > 0)))
				return BadRequest();

			var eta = input.Coming ? input.EtaMinutes : null;
			if (eta.HasValue && (eta.Value < 0 || eta.Value > RecallResponse.MaxEtaMinutes))
				return RespondReply(new RecallRespondResultData { ErrorCode = "invalid_eta", RecallId = input.RecallId });

			var recallId = input.RecallId ?? 0;
			var channel = OutreachResponseChannels.Omni;
			if (!string.IsNullOrWhiteSpace(input.Token))
			{
				// The token is answered only as the caller's own: it must be one of their open recall responses in this department.
				var token = NormalizeToken(input.Token);
				var mine = await _recalls.GetOpenForUserAsync(DepartmentId, UserId) ?? new List<RecallResponse>();
				var match = mine.FirstOrDefault(r => r != null && string.Equals(r.Token, token, StringComparison.OrdinalIgnoreCase));
				if (match == null || (input.RecallId > 0 && input.RecallId != match.RecallId))
					return RespondReply(new RecallRespondResultData { ErrorCode = "not_found", RecallId = input.RecallId });
				recallId = match.RecallId;
				channel = OutreachResponseChannels.Push;
			}

			var answer = await _recalls.RespondAsync(DepartmentId, recallId, UserId, input.Coming, eta, channel, CancellationToken.None);
			return RespondReply(new RecallRespondResultData
			{
				Recorded = answer?.Outcome == RecallResponseOutcomes.Recorded,
				ErrorCode = answer == null || answer.Outcome == RecallResponseOutcomes.NotFound ? "not_found"
					: answer.Outcome == RecallResponseOutcomes.Closed ? "recall_closed" : string.Empty,
				RecallId = answer?.RecallId ?? recallId,
				Kind = answer?.Kind ?? 0,
				ReportTo = answer?.ReportTo
			});
		}

		#region Helpers
		/// <summary>A recall answer token as stored: the "RC:" push code prefix removed, trimmed and lower case.</summary>
		public static string NormalizeToken(string token)
		{
			var value = (token ?? string.Empty).Trim();
			if (value.StartsWith(RecallResponse.PushCodePrefix, StringComparison.OrdinalIgnoreCase))
				value = value.Substring(RecallResponse.PushCodePrefix.Length);
			return value.Trim().ToLowerInvariant();
		}

		/// <summary>RecallErrors as the snake_case codes the mobile apps translate.</summary>
		public static string ToErrorCode(RecallErrors error)
		{
			switch (error)
			{
				case RecallErrors.None: return "";
				case RecallErrors.Disabled: return "disabled";
				case RecallErrors.NotAllowed: return "not_allowed";
				case RecallErrors.NotFound: return "not_found";
				case RecallErrors.InvalidMessage: return "invalid_message";
				case RecallErrors.InvalidReportTo: return "invalid_report_to";
				case RecallErrors.InvalidGroup: return "invalid_group";
				case RecallErrors.InvalidRoles: return "invalid_roles";
				case RecallErrors.InvalidNeeded: return "invalid_needed";
				case RecallErrors.InvalidCloses: return "invalid_closes";
				case RecallErrors.NoRecipients: return "no_recipients";
				case RecallErrors.DeploymentNotFound: return "deployment_not_found";
				case RecallErrors.DeploymentClosed: return "deployment_closed";
				case RecallErrors.AlreadyClosed: return "already_closed";
				case RecallErrors.InvalidEta: return "invalid_eta";
				case RecallErrors.TooMany: return "too_many";
				default: return "invalid_request";
			}
		}

		/// <summary>404 while recall is off or the caller is not a member; 403 when <paramref name="mustStart"/> and they may not start.</summary>
		private async Task<ActionResult> GateAsync(bool mustStart)
		{
			if (!await _recalls.IsEnabledAsync(DepartmentId))
				return NotFound();
			var access = await _recalls.GetAccessAsync(DepartmentId, UserId);
			if (access == null || !access.Enabled || !access.IsMember)
				return NotFound();
			if (mustStart && !access.CanStart)
				return Forbid();
			return null;
		}

		private StartRecallRequest BuildRequest(StartRecallInput input, bool isPoll) => new StartRecallRequest
		{
			DepartmentId = DepartmentId,
			Message = input.Message,
			ReportTo = input.ReportTo,
			DepartmentGroupId = input.GroupId > 0 ? input.GroupId : null,
			RoleIds = (input.RoleIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList(),
			NeededCount = input.NeededCount,
			Channels = input.Channels | (int)OutreachChannels.Push,
			IncludeOnDuty = input.IncludeOnDuty,
			ClosesInMinutes = input.ClosesInMinutes,
			CallId = input.CallId > 0 ? input.CallId : null,
			DeploymentId = isPoll ? input.DeploymentId?.Trim() : null
		};

		private RecallActor Actor() => new RecallActor
		{
			UserId = UserId,
			IpAddress = IpAddressHelper.GetRequestIP(HttpContext?.Request, true),
			UserAgent = HttpContext?.Request?.Headers["User-Agent"].ToString()
		};

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
					names.TryAdd(name.UserId, name.Name);
			return names;
		}

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		private static DateTime? Utc(DateTime? value) => value.HasValue ? Utc(value.Value) : null;

		private static RecallResultData RecallData(Recall r) => new RecallResultData
		{
			RecallId = r.RecallId,
			Kind = r.Kind,
			Status = r.Status,
			Message = r.Message,
			ReportTo = r.ReportTo,
			GroupId = r.DepartmentGroupId,
			RoleIds = RecallRules.ParseRoleIds(r.RoleIds),
			NeededCount = r.NeededCount,
			DeploymentId = r.DeploymentId,
			Channels = r.Channels,
			IncludeOnDuty = r.IncludeOnDuty,
			Recipients = r.Recipients,
			StartedOn = Utc(r.StartedOn),
			StartedByUserId = r.StartedByUserId,
			ClosesOn = Utc(r.ClosesOn),
			ClosedOn = Utc(r.ClosedOn)
		};

		private ActionResult<RecallActionResult> ActionReply(RecallOutcome outcome, int? recallId = null)
		{
			outcome ??= RecallOutcome.Fail(RecallErrors.NotFound);
			var data = new RecallActionResultData
			{
				Success = outcome.Success,
				ErrorCode = ToErrorCode(outcome.Error),
				RecallId = outcome.Recall?.RecallId ?? recallId,
				Recipients = outcome.Recipients,
				Sent = outcome.Sent
			};
			var result = new RecallActionResult { Data = data, PageSize = 1, Status = data.Success ? ResponseHelper.Success : ResponseHelper.Failure };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private ActionResult<RecallRespondResult> RespondReply(RecallRespondResultData data)
		{
			data.ErrorCode ??= string.Empty;
			var result = new RecallRespondResult { Data = data, PageSize = 1, Status = data.Recorded ? ResponseHelper.Success : ResponseHelper.Failure };
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		private OkObjectResult Reply<T>(T result, int count = 1) where T : StandardApiResponseV4Base
		{
			result.PageSize = count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}
		#endregion Helpers
	}
}
