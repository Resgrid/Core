using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.TimeOff;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM4 time off for the apps: the department's time-off types, the member's own requests, the request wizard (preview, submit,
	/// attach a document), withdraw / cancel / end early, one request with its history, the approver queue and decisions, and who is off.
	/// Every action is 404 while the department's Shifts.TimeOff flag is off. The service decides every right; a request's type, reason,
	/// notes and documents reach only the member, their approvers and Approve Time Off holders (D14), and no list carries the reason.
	/// Department-local dates are yyyy-MM-dd and local times HH:mm.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class TimeOffController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private const string DateFormat = "yyyy-MM-dd";
		private const string LocalMomentFormat = "yyyy-MM-ddTHH:mm:ss";

		/// <summary>GetMyTimeOff's default window: 90 days back, a year ahead.</summary>
		private const int MyTimeOffDefaultDaysBack = 90;
		private const int MyTimeOffDefaultDaysAhead = 365;

		/// <summary>The widest GetMyTimeOff window.</summary>
		private const int MyTimeOffMaxRangeDays = 3 * 366;

		/// <summary>GetEmployeesOff's default window when no end is given: two weeks from the start.</summary>
		private const int EmployeesOffDefaultDays = 13;

		/// <summary>Room for the multipart framing around the largest document.</summary>
		private const int AttachRequestSizeLimit = TimeOffRequestFile.MaxBytes + 512 * 1024;

		private readonly ITimeOffService _timeOffService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IUserProfileService _userProfileService;

		/// <summary>Shifts time off for the apps.</summary>
		public TimeOffController(ITimeOffService timeOffService, IDepartmentsService departmentsService, IDepartmentGroupsService departmentGroupsService,
			IUserProfileService userProfileService)
		{
			_timeOffService = timeOffService;
			_departmentsService = departmentsService;
			_departmentGroupsService = departmentGroupsService;
			_userProfileService = userProfileService;
		}
		#endregion Members and Constructors

		/// <summary>The department's active time-off types, in their display order.</summary>
		[HttpGet("GetTimeOffTypes")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetTimeOffTypesResult>> GetTimeOffTypes()
		{
			if (!await IsEnabledAsync())
				return NotFound();

			// A department that has never opened the web Settings page still gets Vacation, Sick and Personal (seeded once, only when it has
			// no types at all, archived included), so the app's request screen is never empty.
			var types = await _timeOffService.EnsureDefaultTypesAsync(DepartmentId, UserId, CancellationToken.None) ?? new List<TimeOffType>();
			var result = new GetTimeOffTypesResult
			{
				Data = types.Where(t => t != null && !t.IsArchived)
					.OrderBy(t => t.SortOrder).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
					.Select(t => new TimeOffTypeResultData
					{
						TimeOffTypeId = t.TimeOffTypeId,
						Name = t.Name,
						Code = t.Code,
						Color = t.Color,
						Category = t.Category,
						RequiresReason = t.RequiresReason,
						RequiresDocumentation = t.RequiresDocumentation,
						AllowPartialDay = t.AllowPartialDay,
						MinNoticeHours = t.MinNoticeHours,
						RequiresApproval = t.RequiresApproval
					}).ToList()
			};

			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// The caller's own requests overlapping the department-local dates <paramref name="from"/>..<paramref name="to"/> (yyyy-MM-dd,
		/// inclusive; default 90 days back to a year ahead), newest first.
		/// </summary>
		[HttpGet("GetMyTimeOff")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetMyTimeOffResult>> GetMyTimeOff(string from = null, string to = null)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var department = await GetDepartmentAsync();
			var today = LocalToday(department);

			var first = today.AddDays(-MyTimeOffDefaultDaysBack);
			var last = today.AddDays(MyTimeOffDefaultDaysAhead);
			if (!String.IsNullOrWhiteSpace(from) && !TryParseLocalDate(from, out first))
				return BadRequest("from must be a date, yyyy-MM-dd, from 1900-01-01 to 9998-12-31.");
			if (!String.IsNullOrWhiteSpace(to) && !TryParseLocalDate(to, out last))
				return BadRequest("to must be a date, yyyy-MM-dd, from 1900-01-01 to 9998-12-31.");
			if (last < first)
				return BadRequest("to must not be before from.");
			if ((last - first).TotalDays + 1 > MyTimeOffMaxRangeDays)
				return BadRequest($"Ask for at most {MyTimeOffMaxRangeDays} days at once.");

			var requests = await _timeOffService.GetMemberRequestsAsync(DepartmentId, UserId, StartOfLocalDayUtc(first, department),
				StartOfLocalDayUtc(last.AddDays(1), department)) ?? new List<TimeOffRequest>();
			var types = await GetTypeLookupAsync();
			var policy = await _timeOffService.GetPolicyForMemberAsync(DepartmentId, UserId);
			var now = DateTime.UtcNow;

			var result = new GetMyTimeOffResult();
			foreach (var request in requests.Where(r => r != null && SameUser(r.UserId, UserId)).OrderByDescending(r => r.StartsOnUtc).ThenByDescending(r => r.TimeOffRequestId))
			{
				var row = new TimeOffRequestResultData();
				FillRow(row, request, department, types.TryGetValue(request.TimeOffTypeId, out var type) ? type : null, true);
				SetMemberFlags(row, request, policy, now);
				result.Data.Add(row);
			}

			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// What the request would do, without saving it: the refusal (0 None when it can be sent), hours and rostered shift days it takes,
		/// full dates and places left under the limits, whether it is approved at once or routed to the approval chain, and whether a document
		/// is needed. <c>ForUserId</c> previews time off a supervisor records for another member.
		/// </summary>
		[HttpPost("PreviewTimeOff")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<PreviewTimeOffResult>> PreviewTimeOff([FromBody] TimeOffRequestInput input)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var (submit, error) = ToSubmitInput(input);
			if (error != null)
				return BadRequest(error);

			var result = new PreviewTimeOffResult { Data = new TimeOffPreviewResultData() };
			var refusal = await CheckRecordForAsync(submit.UserId);
			if (refusal != TimeOffRefusals.None)
			{
				SetRefusal(result.Data, refusal);
				return Reply(result);
			}

			var preview = await _timeOffService.PreviewAsync(submit);
			if (preview == null)
			{
				SetRefusal(result.Data, TimeOffRefusals.InvalidRequest);
				return Reply(result);
			}

			SetRefusal(result.Data, preview.Refusal);
			result.Data.StartsOnUtc = preview.Window != null ? Utc(preview.Window.StartsOnUtc) : (DateTime?)null;
			result.Data.EndsOnUtc = preview.Window != null ? Utc(preview.Window.EndsOnUtc) : (DateTime?)null;
			result.Data.Hours = preview.Hours;
			result.Data.ShiftDays = preview.ShiftDays;
			result.Data.AutoApproves = preview.AutoApproves;
			result.Data.UsesApprovalChain = preview.UsesApprovalChain;
			result.Data.FullDates = LocalDates(preview.FullDates);
			result.Data.PlacesLeft = (preview.PlacesLeft ?? new Dictionary<DateTime, int>()).OrderBy(x => x.Key)
				.Select(x => new TimeOffPlacesLeftResultData { Date = LocalDateString(x.Key), Places = x.Value }).ToList();
			result.Data.RosteredDays = (preview.RosteredDays ?? new List<TimeOffRosteredDay>()).Where(x => x != null).OrderBy(x => x.LocalStart)
				.Select(x => new TimeOffRosteredDayResultData
				{
					ShiftDayId = x.ShiftDayId,
					ShiftName = x.ShiftName,
					LocalStart = x.LocalStart.ToString(LocalMomentFormat, CultureInfo.InvariantCulture),
					LocalEnd = x.LocalEnd.ToString(LocalMomentFormat, CultureInfo.InvariantCulture)
				}).ToList();
			result.Data.DocumentRequired = preview.DocumentRequired;

			return Reply(result);
		}

		/// <summary>
		/// Sends the request. It is approved at once when the type needs no approval or it is within the policy's auto-approve hours,
		/// unless the type requires documentation: then a member's own request waits for the approvers (State 1 Pending) so the document
		/// can be checked, whatever the approval settings. Otherwise it waits for the approvers. A supervisor recording time off for
		/// another member (<c>ForUserId</c>) records and approves it. Read the outcome from the returned <c>State</c> (or the preview's
		/// <c>AutoApproves</c>), not from the type's <c>RequiresApproval</c>. Refused requests come back with Success false and the refusal
		/// (SlotsFull lists the full dates).
		/// </summary>
		[HttpPost("SubmitTimeOff")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TimeOffActionResult>> SubmitTimeOff([FromBody] TimeOffRequestInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var (submit, error) = ToSubmitInput(input);
			if (error != null)
				return BadRequest(error);

			var refusal = await CheckRecordForAsync(submit.UserId);
			if (refusal != TimeOffRefusals.None)
				return ActionReply(TimeOffResult.Refused(refusal));

			return ActionReply(await _timeOffService.SubmitAsync(submit, cancellationToken));
		}

		/// <summary>
		/// Attaches a document (a doctor's note, orders) to a pending or approved request: multipart form with <c>TimeOffRequestId</c> and
		/// <c>file</c> (at most 5 MB). The member or one of their approvers.
		/// </summary>
		[HttpPost("AttachTimeOffFile")]
		[Consumes("multipart/form-data")]
		[RequestSizeLimit(AttachRequestSizeLimit)]
		[RequestFormLimits(MultipartBodyLengthLimit = AttachRequestSizeLimit)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TimeOffActionResult>> AttachTimeOffFile([FromForm] int timeOffRequestId, IFormFile file, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			if (timeOffRequestId <= 0)
				return BadRequest("TimeOffRequestId is required.");
			if (file == null || file.Length == 0)
				return BadRequest("Choose a file to attach.");
			if (file.Length > TimeOffRequestFile.MaxBytes)
				return BadRequest($"Attach a file of at most {TimeOffRequestFile.MaxBytes / (1024 * 1024)} MB.");

			byte[] data;
			using (var stream = new MemoryStream())
			{
				await file.CopyToAsync(stream, cancellationToken);
				data = stream.ToArray();
			}

			var fileName = Path.GetFileName(file.FileName ?? String.Empty);
			var outcome = await _timeOffService.AttachFileAsync(DepartmentId, timeOffRequestId, UserId, String.IsNullOrWhiteSpace(fileName) ? "document" : fileName,
				file.ContentType, data, cancellationToken);

			return ActionReply(outcome, timeOffRequestId);
		}

		/// <summary>
		/// Withdraws a pending request or cancels approved time off: the member (approved time off only within the policy's cancel window),
		/// or an approver before it starts. <c>Note</c> is private.
		/// </summary>
		[HttpPost("CancelTimeOff")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TimeOffActionResult>> CancelTimeOff([FromBody] CancelTimeOffInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			if (input == null || input.TimeOffRequestId <= 0)
				return BadRequest("TimeOffRequestId is required.");

			var outcome = await _timeOffService.CancelAsync(DepartmentId, input.TimeOffRequestId, UserId, NullIfEmpty(input.Note), cancellationToken);
			return ActionReply(outcome, input.TimeOffRequestId);
		}

		/// <summary>Ends running approved time off now (the member came back): the leave record, limits and roster follow.</summary>
		[HttpPost("EndTimeOffEarly")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TimeOffActionResult>> EndTimeOffEarly([FromBody] EndTimeOffEarlyInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			if (input == null || input.TimeOffRequestId <= 0)
				return BadRequest("TimeOffRequestId is required.");

			var outcome = await _timeOffService.EndEarlyAsync(DepartmentId, input.TimeOffRequestId, UserId, cancellationToken);
			return ActionReply(outcome, input.TimeOffRequestId);
		}

		/// <summary>
		/// One request as the caller may see it, with its history, documents and what the caller may do. The type, reason, notes and documents
		/// are filled only when <c>SeesDetails</c>; 404 when the caller may not see the request at all.
		/// </summary>
		[HttpGet("GetTimeOffRequest")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetTimeOffRequestResult>> GetTimeOffRequest(int id)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			if (id <= 0)
				return NotFound();

			var view = await _timeOffService.GetRequestViewAsync(DepartmentId, id, UserId);
			var request = view?.Request;
			if (request == null || request.DepartmentId != DepartmentId)
				return NotFound();

			var department = await GetDepartmentAsync();
			var seesDetails = view.SeesDetails;
			var data = new TimeOffRequestDetailResultData();
			FillRow(data, request, department, view.Type, seesDetails);

			data.UserId = request.UserId;
			data.MemberName = view.MemberName;
			data.SeesDetails = seesDetails;
			data.Reason = seesDetails ? view.Reason : null;
			data.CanApprove = view.CanApprove;
			data.DecidesOutsideChain = view.CanApprove && view.DecidesOutsideChain;
			data.CanCancel = view.CanCancel;
			data.CanWithdraw = view.CanWithdraw;
			data.CanEndEarly = view.CanEndEarly;
			data.CanAttach = view.CanAttach;
			data.ApprovalRequestId = view.ApprovalRequestId;
			data.History = (view.History ?? new List<TimeOffDecisionView>()).Where(h => h?.Decision != null)
				.Select(h => new TimeOffHistoryResultData
				{
					Outcome = h.Decision.Outcome,
					OutcomeName = EnumName<TimeOffDecisionOutcomes>(h.Decision.Outcome),
					ActorName = h.ActorName,
					Note = seesDetails ? h.Decision.Note : null,
					OccurredOn = Utc(h.Decision.OccurredOn),
					OutsideChain = h.Decision.OutsideChain
				}).ToList();
			data.Files = !seesDetails
				? new List<TimeOffFileResultData>()
				: (view.Files ?? new List<TimeOffRequestFile>()).Where(f => f != null)
					.Select(f => new TimeOffFileResultData
					{
						TimeOffRequestFileId = f.TimeOffRequestFileId,
						FileName = f.FileName,
						ContentType = f.ContentType,
						Size = f.Size,
						UploadedOn = Utc(f.UploadedOn)
					}).ToList();

			return Reply(new GetTimeOffRequestResult { Data = data });
		}

		/// <summary>Downloads a request's document, for a caller who sees the request's details; 404 otherwise.</summary>
		[HttpGet("GetTimeOffFile")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<IActionResult> GetTimeOffFile(int id)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			if (id <= 0)
				return NotFound();

			var (file, data) = await _timeOffService.GetFileAsync(DepartmentId, id, UserId);
			if (file == null || data == null || file.DepartmentId != DepartmentId)
				return NotFound();

			Response.Headers["Cache-Control"] = "no-store";
			Response.Headers["X-Content-Type-Options"] = "nosniff";

			var contentType = String.IsNullOrWhiteSpace(file.ContentType) ? MediaTypeNames.Application.Octet : file.ContentType;
			var fileName = String.IsNullOrWhiteSpace(file.FileName) ? "document" : file.FileName;
			return File(data, contentType, fileName);
		}

		/// <summary>Pending requests the caller may decide (as an approver of the member's policy or a backup approver), oldest first.</summary>
		[HttpGet("GetTimeOffApprovalQueue")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetTimeOffApprovalQueueResult>> GetTimeOffApprovalQueue()
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var requests = await _timeOffService.GetApprovalQueueAsync(DepartmentId, UserId) ?? new List<TimeOffRequest>();
			var result = new GetTimeOffApprovalQueueResult();
			if (requests.Count > 0)
			{
				var department = await GetDepartmentAsync();
				var types = await GetTypeLookupAsync();
				var profiles = await _userProfileService.GetAllProfilesForDepartmentAsync(DepartmentId) ?? new Dictionary<string, UserProfile>();

				foreach (var request in requests.Where(r => r != null && r.DepartmentId == DepartmentId))
				{
					// The queue holds what the caller may decide, so the caller is one of the request's approvers and sees its type (D14).
					var row = new TimeOffApprovalQueueResultData
					{
						UserId = request.UserId,
						MemberName = NameFor(profiles, request.UserId)
					};
					FillRow(row, request, department, types.TryGetValue(request.TimeOffTypeId, out var type) ? type : null, true);
					row.CanWithdraw = request.IsPending && SameUser(request.UserId, UserId);
					row.CanCancel = false;
					row.CanEndEarly = false;
					result.Data.Add(row);
				}
			}

			return Reply(result, result.Data.Count);
		}

		/// <summary>
		/// Approves or denies a pending request (an approver of the member's policy, or an Approve Time Off holder outside the chain, which
		/// is audited). <c>Note</c> is private.
		/// </summary>
		[HttpPost("DecideTimeOff")]
		[Consumes(MediaTypeNames.Application.Json)]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TimeOffActionResult>> DecideTimeOff([FromBody] DecideTimeOffInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			if (input == null || input.TimeOffRequestId <= 0)
				return BadRequest("TimeOffRequestId is required.");

			var outcome = await _timeOffService.DecideAsync(new TimeOffDecideInput
			{
				DepartmentId = DepartmentId,
				TimeOffRequestId = input.TimeOffRequestId,
				ActingUserId = UserId,
				Approve = input.Approve,
				Note = NullIfEmpty(input.Note)
			}, cancellationToken);

			return ActionReply(outcome, input.TimeOffRequestId);
		}

		/// <summary>
		/// Who is off between the department-local dates <paramref name="from"/> and <paramref name="to"/> (yyyy-MM-dd, inclusive, at most
		/// 93 days; default today and the 13 days after <paramref name="from"/>): approved time off for everyone, pending requests and the
		/// type only where the caller sees the request's details.
		/// </summary>
		[HttpGet("GetEmployeesOff")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetEmployeesOffResult>> GetEmployeesOff(string from = null, string to = null)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var department = await GetDepartmentAsync();
			var first = LocalToday(department);
			if (!String.IsNullOrWhiteSpace(from) && !TryParseLocalDate(from, out first))
				return BadRequest("from must be a date, yyyy-MM-dd, from 1900-01-01 to 9998-12-31.");

			DateTime last;
			if (String.IsNullOrWhiteSpace(to))
				last = first.AddDays(EmployeesOffDefaultDays);
			else if (!TryParseLocalDate(to, out last))
				return BadRequest("to must be a date, yyyy-MM-dd, from 1900-01-01 to 9998-12-31.");
			if (last < first)
				return BadRequest("to must not be before from.");
			if ((last - first).TotalDays + 1 > TimeOffRules.MaxRangeDays)
				return BadRequest($"Ask for at most {TimeOffRules.MaxRangeDays} days at once.");

			var entries = await _timeOffService.GetEmployeesOffAsync(DepartmentId, UserId, first, last) ?? new List<TimeOffOffEntry>();
			var result = new GetEmployeesOffResult
			{
				Data = entries.Where(e => e != null).Select(e => new TimeOffEmployeeOffResultData
				{
					TimeOffRequestId = e.TimeOffRequestId,
					UserId = e.UserId,
					MemberName = e.MemberName,
					GroupId = e.GroupId,
					GroupName = e.GroupName,
					StartsOnUtc = Utc(e.StartsOnUtc),
					EndsOnUtc = Utc(e.EndsOnUtc),
					FirstLocalDate = LocalDateString(e.FirstLocalDate),
					LastLocalDate = LocalDateString(e.LastLocalDate),
					IsPartial = e.IsPartial,
					State = e.State,
					StateName = EnumName<TimeOffRequestStates>(e.State),
					TypeName = e.TypeName,
					TypeColor = e.TypeName != null ? e.TypeColor : null
				}).ToList()
			};

			return Reply(result, result.Data.Count);
		}

		#region Helpers

		private async Task<bool> IsEnabledAsync() => await _timeOffService.IsEnabledAsync(DepartmentId);

		private async Task<Department> GetDepartmentAsync() => await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);

		private async Task<Dictionary<int, TimeOffType>> GetTypeLookupAsync()
		{
			var types = await _timeOffService.GetTypesAsync(DepartmentId, true) ?? new List<TimeOffType>();
			return types.Where(t => t != null).GroupBy(t => t.TimeOffTypeId).ToDictionary(g => g.Key, g => g.First());
		}

		/// <summary>
		/// A supervisor may record time off for another member (a sick call) when they are an approver of that member or hold Approve Time
		/// Off; the caller's own request needs no check here.
		/// </summary>
		private async Task<TimeOffRefusals> CheckRecordForAsync(string forUserId)
		{
			if (SameUser(forUserId, UserId))
				return TimeOffRefusals.None;

			var member = await _departmentsService.GetDepartmentMemberAsync(forUserId, DepartmentId, false);
			if (member == null || member.IsDeleted)
				return TimeOffRefusals.NotAMember;

			var actor = await _timeOffService.GetActorAsync(DepartmentId, UserId);
			var policy = await _timeOffService.GetPolicyForMemberAsync(DepartmentId, forUserId);
			var group = await _departmentGroupsService.GetGroupForUserAsync(forUserId, DepartmentId);

			return TimeOffAuthority.CanRecordFor(actor, policy, group?.DepartmentGroupId) ? TimeOffRefusals.None : TimeOffRefusals.NotAllowed;
		}

		/// <summary>The service input for a preview or submission, or the 400 message for unreadable dates and times.</summary>
		private (TimeOffSubmitInput Input, string Error) ToSubmitInput(TimeOffRequestInput input)
		{
			if (input == null)
				return (null, "The request is required.");

			if (!TryParseLocalDate(input.StartDate, out var startDate))
				return (null, "StartDate must be a date, yyyy-MM-dd, from 1900-01-01 to 9998-12-31.");

			var endDate = startDate;
			if (!input.IsPartial && !String.IsNullOrWhiteSpace(input.EndDate) && !TryParseLocalDate(input.EndDate, out endDate))
				return (null, "EndDate must be a date, yyyy-MM-dd, from 1900-01-01 to 9998-12-31.");

			TimeSpan? fromTime = null;
			TimeSpan? toTime = null;
			if (input.IsPartial)
			{
				if (!TryParseLocalTime(input.FromTime, out var parsedFrom))
					return (null, "FromTime must be a time, HH:mm.");
				if (!TryParseLocalTime(input.ToTime, out var parsedTo))
					return (null, "ToTime must be a time, HH:mm.");
				fromTime = parsedFrom;
				toTime = parsedTo;
			}

			var forUserId = String.IsNullOrWhiteSpace(input.ForUserId) ? UserId : input.ForUserId.Trim();
			return (new TimeOffSubmitInput
			{
				DepartmentId = DepartmentId,
				UserId = forUserId,
				ActingUserId = UserId,
				TimeOffTypeId = input.TimeOffTypeId,
				StartLocalDate = startDate,
				EndLocalDate = input.IsPartial ? startDate : endDate,
				IsPartial = input.IsPartial,
				FromTime = fromTime,
				ToTime = toTime,
				Reason = NullIfEmpty(input.Reason)
			}, null);
		}

		/// <summary>The request fields every row carries. The type is left out unless <paramref name="seesType"/> (D14).</summary>
		private static void FillRow(TimeOffRequestResultData row, TimeOffRequest request, Department department, TimeOffType type, bool seesType)
		{
			var window = department != null ? TimeOffRules.Of(request, department) : null;

			row.TimeOffRequestId = request.TimeOffRequestId;
			row.TimeOffTypeId = seesType ? request.TimeOffTypeId : (int?)null;
			row.TypeName = seesType ? type?.Name : null;
			row.TypeColor = seesType ? type?.Color : null;
			row.StartsOnUtc = Utc(request.StartsOnUtc);
			row.EndsOnUtc = Utc(request.EndsOnUtc);
			row.FirstLocalDate = LocalDateString(window?.FirstLocalDate ?? request.StartsOnUtc);
			row.LastLocalDate = LocalDateString(window?.LastLocalDate ?? request.EndsOnUtc.AddTicks(-1));
			row.IsPartial = request.IsPartial;
			row.Hours = request.Hours;
			row.ShiftDays = request.ShiftDays;
			row.State = request.State;
			row.Source = request.Source;
			row.StateName = EnumName<TimeOffRequestStates>(request.State);
			row.HasDocument = seesType && request.HasDocument;
			row.SubmittedOn = Utc(request.SubmittedOn);
			row.DecidedOn = request.DecidedOn.HasValue ? Utc(request.DecidedOn.Value) : (DateTime?)null;
		}

		/// <summary>What the member may do to their own request (the same rules the service applies to the member).</summary>
		private static void SetMemberFlags(TimeOffRequestResultData row, TimeOffRequest request, TimeOffPolicy policy, DateTime nowUtc)
		{
			var memberCancel = TimeOffRules.CanMemberCancel(request, policy, nowUtc) == TimeOffRefusals.None;
			row.CanWithdraw = request.IsPending && memberCancel;
			row.CanCancel = request.IsApproved && memberCancel;
			row.CanEndEarly = TimeOffRules.CanEndEarly(request, nowUtc);
		}

		private static void SetRefusal(TimeOffPreviewResultData data, TimeOffRefusals refusal)
		{
			data.Refusal = (int)refusal;
			data.RefusalName = refusal.ToString();
		}

		private ActionResult<TimeOffActionResult> ActionReply(TimeOffResult outcome, int? timeOffRequestId = null)
		{
			outcome ??= TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			var request = outcome.Request;
			var data = new TimeOffActionResultData
			{
				Success = outcome.Success,
				Refusal = (int)outcome.Refusal,
				RefusalName = outcome.Refusal.ToString(),
				TimeOffRequestId = request?.TimeOffRequestId ?? timeOffRequestId,
				State = request?.State,
				StateName = request != null ? EnumName<TimeOffRequestStates>(request.State) : null,
				FullDates = LocalDates(outcome.FullDates)
			};

			var result = new TimeOffActionResult { Data = data, PageSize = 1, Status = data.Success ? ResponseHelper.Success : ResponseHelper.Failure };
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

		private static DateTime LocalToday(Department department) =>
			department != null ? TrainingDueDates.LocalDate(DateTime.UtcNow, department) : DateTime.UtcNow.Date;

		private static DateTime StartOfLocalDayUtc(DateTime localDate, Department department) =>
			department != null ? TrainingDueDates.StartOfLocalDayUtc(localDate, department) : DateTime.SpecifyKind(localDate.Date, DateTimeKind.Utc);

		/// <summary>
		/// A yyyy-MM-dd department-local date within <see cref="TimeOffRules.EarliestLocalDate"/>..<see cref="TimeOffRules.LatestLocalDate"/>:
		/// the end-exclusive next day, the default windows and the shift to UTC are then always representable (9999-12-31 would overflow).
		/// </summary>
		private static bool TryParseLocalDate(string value, out DateTime date)
		{
			date = default;
			if (String.IsNullOrWhiteSpace(value))
				return false;

			if (!DateTime.TryParseExact(value.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
			    !TimeOffRules.IsSupportedLocalDate(parsed))
				return false;

			date = parsed.Date;
			return true;
		}

		/// <summary>HH:mm (or H:mm); 24:00 is the end of the day.</summary>
		private static bool TryParseLocalTime(string value, out TimeSpan time)
		{
			time = default;
			var trimmed = value?.Trim();
			if (String.IsNullOrEmpty(trimmed))
				return false;

			if (trimmed == "24:00")
			{
				time = TimeSpan.FromDays(1);
				return true;
			}

			if (!DateTime.TryParseExact(trimmed, new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
				return false;

			time = parsed.TimeOfDay;
			return true;
		}

		private static string LocalDateString(DateTime date) => date.ToString(DateFormat, CultureInfo.InvariantCulture);

		private static List<string> LocalDates(IEnumerable<DateTime> dates) =>
			(dates ?? Enumerable.Empty<DateTime>()).Select(d => d.Date).Distinct().OrderBy(d => d).Select(LocalDateString).ToList();

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		private static string EnumName<TEnum>(int value) where TEnum : struct, Enum =>
			Enum.GetName(typeof(TEnum), value) ?? value.ToString(CultureInfo.InvariantCulture);

		private static string NameFor(Dictionary<string, UserProfile> profiles, string userId)
		{
			if (String.IsNullOrWhiteSpace(userId) || profiles == null)
				return null;

			if (profiles.TryGetValue(userId, out var profile) && profile != null)
				return profile.FullName.AsFirstNameLastName.Trim();

			var match = profiles.FirstOrDefault(x => SameUser(x.Key, userId)).Value;
			return match?.FullName.AsFirstNameLastName.Trim();
		}

		private static bool SameUser(string a, string b) => String.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string NullIfEmpty(string value) => String.IsNullOrWhiteSpace(value) ? null : value.Trim();

		#endregion Helpers
	}
}
