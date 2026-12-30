using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftTimeOff;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Time off (Shifts SM4, shifts plan §4.7, §12.4, D14, D45): My time off, the request wizard (form, review through
	/// <see cref="ITimeOffService.PreviewAsync"/>, submit and an optional document), a request's page (history, documents, approve / deny,
	/// withdraw, cancel, end early), the approval queue, Employees off, and the department admins' time-off types and policies with their
	/// blackouts. Every page 404s while the Shifts.TimeOff flag is off or the department has turned the Shifts module off. ITimeOffService enforces every rule; this controller shapes pages,
	/// checks what a page offers, and maps refusals to messages. The reason, decision notes and documents are private: shown only where the
	/// request view carries them (the member, their approvers and Approve Time Off holders).
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftTimeOffController : SecureBaseController
	{
		public const string ShellKey = "ShiftTimeOffShell";
		public const string MessageKey = "ShiftTimeOffMessage";
		public const string ErrorKey = "ShiftTimeOffError";

		/// <summary>My time off lists requests that ended in the last 90 days, and everything ahead.</summary>
		public const int IndexPastDays = 90;

		/// <summary>
		/// "Everything ahead": the end of the window is the last instant either database stores, not a horizon. A policy's advance limit goes
		/// up to 3660 days and supervisor-recorded or unlimited requests have none, so any shorter end would hide a request that was saved.
		/// </summary>
		public static readonly DateTime IndexFutureEndUtc = DateTime.SpecifyKind(DateTime.MaxValue.Date, DateTimeKind.Utc);

		/// <summary>Employees off opens on today and the next 13 days.</summary>
		public const int DefaultOffDays = 14;

		/// <summary>The upload limit of the request forms: the largest document plus the form around it.</summary>
		public const long UploadLimit = TimeOffRequestFile.MaxBytes + 256 * 1024;

		private const int MaxFileNameLength = 200;
		private const int MaxBlackoutLabelLength = 200;
		private const int MaxHours = 24 * 366;

		private static readonly HashSet<string> InlineSafeContentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"application/pdf", "image/png", "image/jpeg", "image/gif", "image/webp", "image/heic", "image/tiff", "text/plain",
			"application/msword", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
		};

		private readonly ITimeOffService _timeOff;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly ICustomStateService _customStates;
		private readonly IApprovalChainService _approvals;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftTimeOff.ShiftTimeOff> _text;

		/// <summary>The approval queue, read once per request: the shell's badge and the Approvals page use the same rows.</summary>
		private List<TimeOffRequest> _approvalQueue;

		public ShiftTimeOffController(ITimeOffService timeOff, IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles,
			ICustomStateService customStates, IApprovalChainService approvals, IStringLocalizer<Resgrid.Localization.Areas.User.ShiftTimeOff.ShiftTimeOff> text)
		{
			_timeOff = timeOff;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_customStates = customStates;
			_approvals = approvals;
			_text = text;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			// Shifts.TimeOff (fails closed) and the department's Shifts module switch: the pages do not exist while either is off
			// (the menu hides the entry on the same two checks).
			if (!SettingsHelper.IsShiftsEnabled() || !await _timeOff.IsEnabledAsync(DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			var action = context.RouteData?.Values["action"]?.ToString();
			if (!string.Equals(action, nameof(Download), StringComparison.OrdinalIgnoreCase))
				ViewData[ShellKey] = await ShellAsync();

			await next();
		}

		private async Task<List<TimeOffRequest>> ApprovalQueueAsync() =>
			_approvalQueue ??= await _timeOff.GetApprovalQueueAsync(DepartmentId, UserId) ?? new List<TimeOffRequest>();

		/// <summary>
		/// Whether the approvals engine's page opens for this user: it admits department admins, the submitter and the chain's step holders
		/// and signers (<see cref="IApprovalChainService.CanViewAsync"/>, the page's own admission without building the page), so an Approve
		/// Time Off holder outside the chain gets no link to a 404.
		/// </summary>
		private async Task<bool> CanOpenApprovalAsync(int? approvalRequestId)
		{
			if (!approvalRequestId.HasValue)
				return false;
			if (ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return true;
			try
			{
				return await _approvals.CanViewAsync(DepartmentId, approvalRequestId.Value, UserId, false);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Resgrid.Framework.Logging.LogException(ex, "Shifts time off: the approval request could not be read; its link is hidden.");
				return false;
			}
		}

		private async Task<TimeOffShellView> ShellAsync()
		{
			var queue = await ApprovalQueueAsync();
			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			return new TimeOffShellView
			{
				IsDepartmentAdmin = ClaimsAuthorizationHelper.IsUserDepartmentAdmin(),
				ShowApprovals = queue.Count > 0 || await _timeOff.CanApproveAnyAsync(DepartmentId, UserId),
				PendingApprovals = queue.Count,
				// Banners left by the post this page was redirected from (read on the page that shows them only).
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null
			};
		}

		private TimeOffShellView Shell => ViewData[ShellKey] as TimeOffShellView ?? new TimeOffShellView();

		private string L(string key) => _text[key].Value;

		private string L(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, _text[key].Value, args);

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null)
				return;
			if (!string.IsNullOrWhiteSpace(message))
				TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error))
				TempData[ErrorKey] = error;
		}

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private Task<Department> DepartmentAsync() => _departments.GetDepartmentByIdAsync(DepartmentId, false);

		/// <summary>A refusal as the member reads it ("Refusal.{name}"); slot and blackout refusals name their dates.</summary>
		internal string RefusalText(TimeOffRefusals refusal, IEnumerable<DateTime> dates = null)
		{
			var list = (dates ?? Enumerable.Empty<DateTime>()).Select(d => d.Date).Distinct().OrderBy(d => d).ToList();
			if (refusal == TimeOffRefusals.SlotsFull && list.Count > 0)
				return L("Refusal.SlotsFullOn", string.Join(", ", list.Select(FormatDate)));
			if (refusal == TimeOffRefusals.Blackout && list.Count > 0)
				return L("Refusal.BlackoutOn", string.Join(", ", list.Select(FormatDate)));

			var text = _text["Refusal." + refusal];
			return text == null || text.ResourceNotFound ? L("Refusal.InvalidRequest") : text.Value;
		}

		private string CategoryName(int category)
		{
			if (!Enum.IsDefined(typeof(TimeOffCategories), category))
				category = (int)TimeOffCategories.Other;
			var text = _text["Category." + (TimeOffCategories)category];
			return text == null || text.ResourceNotFound ? ((TimeOffCategories)category).ToString() : text.Value;
		}

		private string StateName(int state)
		{
			var text = Enum.IsDefined(typeof(TimeOffRequestStates), state) ? _text["State." + (TimeOffRequestStates)state] : null;
			return text == null || text.ResourceNotFound ? state.ToString(CultureInfo.InvariantCulture) : text.Value;
		}

		private string OutcomeName(int outcome)
		{
			var text = Enum.IsDefined(typeof(TimeOffDecisionOutcomes), outcome) ? _text["Outcome." + (TimeOffDecisionOutcomes)outcome] : null;
			return text == null || text.ResourceNotFound ? outcome.ToString(CultureInfo.InvariantCulture) : text.Value;
		}

		// ---------------------------------------------------------------- formatting (department-local)

		internal static string Iso(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

		private static string FormatDate(DateTime date) =>
			date.ToString("ddd", CultureInfo.CurrentUICulture) + " " + date.ToString("d", CultureInfo.CurrentCulture);

		private static string FormatTime(DateTime local, Department department) =>
			local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", CultureInfo.CurrentCulture);

		private static DateTime Local(DateTime utc, Department department) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);

		private static string FormatInstant(DateTime utc, Department department)
		{
			if (utc == default)
				return null;
			var local = Local(utc, department);
			return FormatDate(local.Date) + " " + FormatTime(local, department);
		}

		private static DateTime LocalToday(Department department) => Local(DateTime.UtcNow, department).Date;

		private string HoursText(decimal hours) => L("HoursValue", hours.ToString("0.##", CultureInfo.CurrentCulture));

		/// <summary>The window's dates ("Mon 12/8/2026", a range, or a day with its hours) and its length.</summary>
		private (string Dates, string Days) DatesOf(TimeOffWindow window, Department department)
		{
			if (window == null)
				return (string.Empty, string.Empty);

			if (window.IsPartial)
				return (L("PartialDates", FormatDate(window.FirstLocalDate), FormatTime(Local(window.StartsOnUtc, department), department),
					FormatTime(Local(window.EndsOnUtc, department), department)), L("PartialDay"));

			var dates = window.Days <= 1 ? FormatDate(window.FirstLocalDate) : L("DateRange", FormatDate(window.FirstLocalDate), FormatDate(window.LastLocalDate));
			return (dates, window.Days <= 1 ? L("OneDay") : L("DaysValue", window.Days));
		}

		/// <summary>A yyyy-MM-dd date within <see cref="TimeOffRules.EarliestLocalDate"/>..<see cref="TimeOffRules.LatestLocalDate"/> (the next day and the shift to UTC never overflow).</summary>
		private static bool TryDate(string value, out DateTime date)
		{
			if (DateTime.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) && TimeOffRules.IsSupportedLocalDate(parsed))
			{
				date = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Unspecified);
				return true;
			}
			date = default;
			return false;
		}

		private static bool TryTime(string value, out TimeSpan time)
		{
			var v = value?.Trim();
			if (v == "24:00")
			{
				time = TimeSpan.FromDays(1);
				return true;
			}
			if (TimeSpan.TryParseExact(v, new[] { @"hh\:mm", @"h\:mm", @"hh\:mm\:ss" }, CultureInfo.InvariantCulture, out var parsed) && parsed >= TimeSpan.Zero && parsed < TimeSpan.FromDays(1))
			{
				time = parsed;
				return true;
			}
			time = default;
			return false;
		}

		// ---------------------------------------------------------------- lookups

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
			{
				if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
					names.TryAdd(name.UserId, name.Name);
			}
			return names;
		}

		private string NameFor(Dictionary<string, string> names, string userId) =>
			userId != null && names != null && names.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : L("UnknownMember");

		private async Task<Dictionary<int, TimeOffType>> TypesByIdAsync() =>
			(await _timeOff.GetTypesAsync(DepartmentId, true) ?? new List<TimeOffType>()).Where(t => t != null)
				.GroupBy(t => t.TimeOffTypeId).ToDictionary(g => g.Key, g => g.First());

		private async Task<Dictionary<string, int>> GroupOfUserAsync() =>
			new Dictionary<string, int>(await _groups.GetGroupIdsForAllUsersInDepartmentAsync(DepartmentId) ?? new Dictionary<string, int>(), StringComparer.OrdinalIgnoreCase);

		private static int? GroupOf(Dictionary<string, int> groupOfUser, string userId) =>
			userId != null && groupOfUser != null && groupOfUser.TryGetValue(userId, out var group) && group > 0 ? group : (int?)null;

		/// <summary>The policy a member's group falls under, the same way the service resolves it: the group's, else the department's, else built in.</summary>
		private TimeOffPolicy PolicyForGroup(List<TimeOffPolicy> policies, int? groupId) =>
			(groupId.HasValue ? policies.FirstOrDefault(p => p.DepartmentGroupId == groupId) : null)
			?? policies.FirstOrDefault(p => !p.DepartmentGroupId.HasValue)
			?? TimeOffPolicy.BuiltIn(DepartmentId);

		private TimeOffRequestRow Row(TimeOffRequest request, Department department, Dictionary<int, TimeOffType> types, Dictionary<string, string> names)
		{
			types.TryGetValue(request.TimeOffTypeId, out var type);
			var (dates, days) = DatesOf(TimeOffRules.Of(request, department), department);
			return new TimeOffRequestRow
			{
				TimeOffRequestId = request.TimeOffRequestId,
				MemberName = names == null ? null : NameFor(names, request.UserId),
				TypeName = type?.Name,
				TypeColor = type?.Color,
				Dates = dates,
				Days = days,
				Hours = HoursText(request.Hours),
				ShiftDays = request.ShiftDays,
				State = request.State,
				SubmittedOn = FormatInstant(request.SubmittedOn, department),
				Escalated = request.EscalatedOn.HasValue,
				HasDocument = request.HasDocument,
				ApprovalRequestId = request.ApprovalMode == (int)TimeOffApprovalModes.ApprovalChain ? request.ApprovalRequestId : null
			};
		}

		// ---------------------------------------------------------------- My time off

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			var department = await DepartmentAsync();
			var now = DateTime.UtcNow;
			var requests = await _timeOff.GetMemberRequestsAsync(DepartmentId, UserId, now.AddDays(-IndexPastDays), IndexFutureEndUtc) ?? new List<TimeOffRequest>();
			var types = await TypesByIdAsync();
			var policies = await _timeOff.GetPoliciesAsync(DepartmentId) ?? new List<TimeOffPolicy>();
			var memberPolicy = await _timeOff.GetPolicyForMemberAsync(DepartmentId, UserId);

			var model = new TimeOffIndexView { PastDays = IndexPastDays };
			foreach (var request in requests.Where(r => r != null).OrderBy(r => r.StartsOnUtc))
			{
				var row = Row(request, department, types, null);
				var policy = policies.FirstOrDefault(p => p.TimeOffPolicyId == request.TimeOffPolicyId) ?? memberPolicy;
				var mayCancel = TimeOffRules.CanMemberCancel(request, policy, now) == TimeOffRefusals.None;
				row.CanWithdraw = request.IsPending && mayCancel;
				row.CanCancel = request.IsApproved && mayCancel;
				row.IsUpcoming = request.EndsOnUtc > now;
				if (row.IsUpcoming)
					model.Upcoming.Add(row);
				else
					model.Past.Insert(0, row);
			}

			model.MemberCancelRule = memberPolicy?.MemberCancelUntilHours is int hours ? L("MemberCancelRule", hours) : L("MemberCancelRuleApproverOnly");
			return View(model);
		}

		// ---------------------------------------------------------------- Request wizard

		[HttpGet]
		public async Task<IActionResult> New(string userId = null)
		{
			var model = await NewViewAsync(new TimeOffRequestInput { UserId = userId });
			if (model.Types.Count == 0)
				model.Error = Shell.IsDepartmentAdmin ? L("NoTypesAdmin") : L("NoTypes");
			return View(model);
		}

		/// <summary>Back from the review step: the form again with what was entered.</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> New(TimeOffRequestInput input)
		{
			return View(await NewViewAsync(input ?? new TimeOffRequestInput()));
		}

		private async Task<TimeOffNewView> NewViewAsync(TimeOffRequestInput input, string error = null)
		{
			var department = await DepartmentAsync();
			var today = Iso(LocalToday(department));
			input.StartDate = string.IsNullOrWhiteSpace(input.StartDate) ? today : input.StartDate;
			input.EndDate = string.IsNullOrWhiteSpace(input.EndDate) ? input.StartDate : input.EndDate;
			input.PartialDate = string.IsNullOrWhiteSpace(input.PartialDate) ? input.StartDate : input.PartialDate;

			// Seeds Vacation, Sick and Personal the first time, so a department whose admin never opened Settings still has types.
			var types = (await _timeOff.EnsureDefaultTypesAsync(DepartmentId, UserId, CancellationToken.None) ?? new List<TimeOffType>())
				.Where(t => t != null && !t.IsArchived)
				.OrderBy(t => t.SortOrder).ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			if (types.Count > 0 && types.All(t => t.TimeOffTypeId != input.TimeOffTypeId))
				input.TimeOffTypeId = types[0].TimeOffTypeId;

			return new TimeOffNewView
			{
				Input = input,
				Types = types.Select(Choice).ToList(),
				Members = await RecordableMembersAsync(input.UserId),
				Today = today,
				Error = error
			};
		}

		private TimeOffTypeChoice Choice(TimeOffType type)
		{
			var choice = new TimeOffTypeChoice { Type = type, CategoryName = CategoryName(type.Category) };
			choice.Rules.Add(type.RequiresApproval ? L("RuleNeedsApproval") : L("RuleNoApproval"));
			choice.Rules.Add(type.MinNoticeHours > 0 ? L("RuleNotice", type.MinNoticeHours) : L("RuleNoNotice", TimeOffRules.MaxRetroDays));
			if (type.RequiresReason)
				choice.Rules.Add(L("RuleReasonRequired"));
			if (type.RequiresDocumentation)
				choice.Rules.Add(L("RuleDocumentRequired"));
			choice.Rules.Add(type.AllowPartialDay ? L("RulePartialAllowed") : L("RuleWholeDaysOnly"));
			if (type.ExemptFromLimits)
				choice.Rules.Add(L("RuleExempt"));
			return choice;
		}

		/// <summary>
		/// The members the user may record time off for (a supervisor taking a sick call): an approver of the member's policy, or an Approve
		/// Time Off holder for them. Yourself first; empty when the user may record only their own.
		/// </summary>
		private async Task<List<SelectListItem>> RecordableMembersAsync(string selected)
		{
			var items = new List<SelectListItem>();
			var actor = await _timeOff.GetActorAsync(DepartmentId, UserId);
			if (actor == null)
				return items;

			var policies = await _timeOff.GetPoliciesAsync(DepartmentId) ?? new List<TimeOffPolicy>();
			var maybe = actor.IsDepartmentAdmin || actor.HoldsApproveTimeOff || (actor.AdminOfGroupIds?.Count ?? 0) > 0 ||
			            ((actor.RoleIds?.Count ?? 0) > 0 && policies.Any(p => p.GetApproverRoleIds().Any(actor.RoleIds.Contains)));
			if (!maybe)
				return items;

			var groupOfUser = await GroupOfUserAsync();
			foreach (var person in (await _departments.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>())
				         .Where(p => p != null && !string.IsNullOrWhiteSpace(p.UserId)).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				if (Same(person.UserId, UserId))
					continue;
				var groupId = GroupOf(groupOfUser, person.UserId);
				if (TimeOffAuthority.CanRecordFor(actor, PolicyForGroup(policies, groupId), groupId))
					items.Add(new SelectListItem(person.Name, person.UserId, Same(person.UserId, selected)));
			}

			if (items.Count > 0)
				items.Insert(0, new SelectListItem(L("MemberYourself"), string.Empty, string.IsNullOrWhiteSpace(selected) || Same(selected, UserId)));
			return items;
		}

		/// <summary>The member's own user id when the user may record time off for them (checked the way the service decides); null otherwise.</summary>
		private async Task<string> RecordableMemberAsync(string requested)
		{
			var users = await _departments.GetAllUsersForDepartmentAsync(DepartmentId, true) ?? new List<Resgrid.Model.Identity.IdentityUser>();
			var user = users.FirstOrDefault(u => u != null && Same(u.Id, requested));
			if (user == null)
				return null;

			var actor = await _timeOff.GetActorAsync(DepartmentId, UserId);
			var policy = await _timeOff.GetPolicyForMemberAsync(DepartmentId, user.Id);
			var groupId = GroupOf(await GroupOfUserAsync(), user.Id);
			return TimeOffAuthority.CanRecordFor(actor, policy, groupId) ? user.Id : null;
		}

		private sealed class ParsedRequest
		{
			public TimeOffSubmitInput Input { get; set; }
			public TimeOffType Type { get; set; }
			public string Error { get; set; }
			public bool Forbidden { get; set; }
		}

		/// <summary>The form as a submission: the type, the member (yourself, or someone you may record for), the dates and the reason.</summary>
		private async Task<ParsedRequest> ParseAsync(TimeOffRequestInput form)
		{
			var result = new ParsedRequest();
			var type = form.TimeOffTypeId > 0 ? await _timeOff.GetTypeAsync(DepartmentId, form.TimeOffTypeId) : null;
			if (type == null || type.IsArchived)
			{
				result.Error = RefusalText(TimeOffRefusals.TypeNotFound);
				return result;
			}
			result.Type = type;

			var memberId = UserId;
			if (!string.IsNullOrWhiteSpace(form.UserId) && !Same(form.UserId, UserId))
			{
				memberId = await RecordableMemberAsync(form.UserId.Trim());
				if (memberId == null)
				{
					result.Forbidden = true;
					return result;
				}
			}

			var input = new TimeOffSubmitInput
			{
				DepartmentId = DepartmentId,
				UserId = memberId,
				ActingUserId = UserId,
				TimeOffTypeId = type.TimeOffTypeId,
				IsPartial = form.IsPartial
			};

			if (form.IsPartial)
			{
				if (!TryDate(form.PartialDate, out var day) || !TryTime(form.FromTime, out var from) || !TryTime(form.ToTime, out var to))
				{
					result.Error = L("ErrorPartialTimes");
					return result;
				}
				if (to <= from)
				{
					result.Error = L("ErrorPartialOrder");
					return result;
				}
				input.StartLocalDate = day;
				input.EndLocalDate = day;
				input.FromTime = from;
				input.ToTime = to;
			}
			else
			{
				if (!TryDate(form.StartDate, out var start) || !TryDate(form.EndDate, out var end))
				{
					result.Error = L("ErrorDates");
					return result;
				}
				if (end < start)
				{
					result.Error = L("ErrorDatesOrder");
					return result;
				}
				input.StartLocalDate = start;
				input.EndLocalDate = end;
			}

			// The reason is asked for only when the type requires one (the field is hidden otherwise), and it is private.
			var reason = type.RequiresReason ? form.Reason?.Trim() : null;
			if (!string.IsNullOrEmpty(reason) && reason.Length > TimeOffRequest.MaxReasonLength)
			{
				result.Error = L("ErrorReasonLength", TimeOffRequest.MaxReasonLength);
				return result;
			}
			if (type.RequiresReason && string.IsNullOrEmpty(reason))
			{
				result.Error = RefusalText(TimeOffRefusals.ReasonRequired);
				return result;
			}
			input.Reason = string.IsNullOrEmpty(reason) ? null : reason;

			result.Input = input;
			return result;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Review(TimeOffRequestInput input)
		{
			input ??= new TimeOffRequestInput();
			var parsed = await ParseAsync(input);
			if (parsed.Forbidden)
				return Unauthorized();
			if (parsed.Error != null)
				return View("New", await NewViewAsync(input, parsed.Error));

			var model = await ReviewViewAsync(input, parsed, null);
			if (model == null)
				return View("New", await NewViewAsync(input, L("ErrorGeneric")));
			return View("Review", model);
		}

		private async Task<TimeOffReviewView> ReviewViewAsync(TimeOffRequestInput form, ParsedRequest parsed, string error, string uploadError = null)
		{
			var preview = await _timeOff.PreviewAsync(parsed.Input);
			if (preview == null)
				return null;

			var department = await DepartmentAsync();
			var window = preview.Window ?? (parsed.Input.IsPartial
				? TimeOffRules.Partial(parsed.Input.StartLocalDate, parsed.Input.FromTime ?? TimeSpan.Zero, parsed.Input.ToTime ?? TimeSpan.Zero, department)
				: TimeOffRules.WholeDays(parsed.Input.StartLocalDate, parsed.Input.EndLocalDate, department));
			var (dates, days) = DatesOf(window, department);
			var forSomeoneElse = !Same(parsed.Input.UserId, UserId);

			return new TimeOffReviewView
			{
				Input = form,
				Type = parsed.Type,
				CategoryName = CategoryName(parsed.Type.Category),
				ForSomeoneElse = forSomeoneElse,
				MemberName = forSomeoneElse ? NameFor(await NamesAsync(), parsed.Input.UserId) : null,
				Dates = dates,
				Days = days,
				Hours = HoursText(preview.Hours),
				ShiftDays = preview.ShiftDays,
				RosteredDays = (preview.RosteredDays ?? new List<TimeOffRosteredDay>()).Where(d => d != null).OrderBy(d => d.LocalStart)
					// A shift day that ends on a later date (24-hour shifts) shows that date too, not "7:00 AM – 7:00 AM".
					.Select(d => L("RosteredDayFormat", d.ShiftName, FormatDate(d.LocalStart.Date) + " " + FormatTime(d.LocalStart, department),
						(d.LocalEnd.Date != d.LocalStart.Date ? FormatDate(d.LocalEnd.Date) + " " : string.Empty) + FormatTime(d.LocalEnd, department)))
					.ToList(),
				FullDates = (preview.FullDates ?? new List<DateTime>()).Select(d => d.Date).Distinct().OrderBy(d => d).Select(FormatDate).ToList(),
				PlacesLeft = (preview.PlacesLeft ?? new Dictionary<DateTime, int>()).OrderBy(p => p.Key).Select(p => new KeyValuePair<string, int>(FormatDate(p.Key.Date), p.Value)).ToList(),
				AutoApproves = preview.AutoApproves,
				UsesApprovalChain = preview.UsesApprovalChain,
				DocumentRequired = preview.DocumentRequired || parsed.Type.RequiresDocumentation,
				Refusal = error ?? (preview.Refusal == TimeOffRefusals.None ? null
					: RefusalText(preview.Refusal, preview.Refusal == TimeOffRefusals.Blackout ? preview.BlackoutDates : preview.FullDates)),
				UploadError = uploadError,
				MaxFileMegabytes = TimeOffRequestFile.MaxBytes / (1024 * 1024)
			};
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[RequestSizeLimit(UploadLimit)]
		[RequestFormLimits(MultipartBodyLengthLimit = UploadLimit)]
		public async Task<IActionResult> Submit(TimeOffRequestInput input, IFormFile document, CancellationToken cancellationToken)
		{
			input ??= new TimeOffRequestInput();
			var parsed = await ParseAsync(input);
			if (parsed.Forbidden)
				return Unauthorized();
			if (parsed.Error != null)
				return View("New", await NewViewAsync(input, parsed.Error));

			// A document that cannot be attached is refused before the request is sent, so nothing half-done is left behind. It is an upload
			// error, not a refusal: the review page keeps the file picker and Send so a smaller file can be chosen there.
			var fileError = CheckFile(document, false);
			if (fileError != null)
			{
				var review = await ReviewViewAsync(input, parsed, null, fileError);
				return review == null ? View("New", await NewViewAsync(input, fileError)) : View("Review", review);
			}

			var result = await _timeOff.SubmitAsync(parsed.Input, cancellationToken);
			if (result == null)
				return await ReviewOrNewAsync(input, parsed, L("ErrorGeneric"));
			if (!result.Success)
			{
				if (result.Refusal == TimeOffRefusals.NotAllowed && !Same(parsed.Input.UserId, UserId))
					return Unauthorized();
				return await ReviewOrNewAsync(input, parsed, RefusalText(result.Refusal, result.FullDates));
			}

			var id = result.Request?.TimeOffRequestId ?? 0;
			if (id <= 0)
			{
				Flash(L("SubmittedPending"));
				return RedirectToAction("Index");
			}

			if (document != null && document.Length > 0)
			{
				string attachError;
				try
				{
					(_, attachError) = await AttachAsync(id, document, cancellationToken);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					// The request is already saved: land on it with the banner, so only the upload is retried (not a second request).
					Resgrid.Framework.Logging.LogException(ex, "Shifts time off: the document could not be attached after the request was saved.");
					attachError = L("ErrorGeneric");
				}
				if (attachError != null)
					Flash(error: L("AttachFailedAfterSubmit", attachError));
			}

			Flash(result.Request.IsApproved
				? (Same(parsed.Input.UserId, UserId) ? L("SubmittedApproved") : L("RecordedApproved"))
				: L("SubmittedPending"));
			return RedirectToAction("Detail", new { id });
		}

		private async Task<IActionResult> ReviewOrNewAsync(TimeOffRequestInput input, ParsedRequest parsed, string error)
		{
			var model = await ReviewViewAsync(input, parsed, error);
			return model == null ? View("New", await NewViewAsync(input, error)) : View("Review", model);
		}

		// ---------------------------------------------------------------- A request

		[HttpGet]
		public async Task<IActionResult> Detail(int id)
		{
			var view = id > 0 ? await _timeOff.GetRequestViewAsync(DepartmentId, id, UserId) : null;
			if (view?.Request == null)
				return NotFound();

			var department = await DepartmentAsync();
			var request = view.Request;
			var names = await NamesAsync();
			var (dates, days) = DatesOf(TimeOffRules.Of(request, department), department);
			var isOwn = Same(request.UserId, UserId);

			var model = new TimeOffDetailView
			{
				View = view,
				MemberName = string.IsNullOrWhiteSpace(view.MemberName) ? NameFor(names, request.UserId) : view.MemberName,
				IsOwn = isOwn,
				Dates = dates,
				Days = days,
				Hours = HoursText(request.Hours),
				ShiftDays = request.ShiftDays,
				State = request.State,
				SubmittedOn = FormatInstant(request.SubmittedOn, department),
				SubmittedBy = !string.IsNullOrWhiteSpace(request.SubmittedByUserId) && !Same(request.SubmittedByUserId, request.UserId)
					? NameFor(names, request.SubmittedByUserId) : null,
				DecidedOn = request.DecidedOn.HasValue ? FormatInstant(request.DecidedOn.Value, department) : null,
				TypeName = view.SeesDetails ? view.Type?.Name : null,
				TypeColor = view.SeesDetails ? view.Type?.Color : null,
				CategoryName = view.SeesDetails && view.Type != null ? CategoryName(view.Type.Category) : null,
				DocumentRequired = view.SeesDetails && view.Type?.RequiresDocumentation == true && request.IsPending && (view.Files?.Count ?? 0) == 0,
				ShowApprovalLink = await CanOpenApprovalAsync(view.ApprovalRequestId),
				MaxFileMegabytes = TimeOffRequestFile.MaxBytes / (1024 * 1024)
			};

			if (view.SeesDetails)
			{
				model.History = (view.History ?? new List<TimeOffDecisionView>()).Where(h => h?.Decision != null).OrderBy(h => h.Decision.OccurredOn)
					.ThenBy(h => h.Decision.TimeOffDecisionId)
					.Select(h => new TimeOffHistoryRow
					{
						When = FormatInstant(h.Decision.OccurredOn, department),
						Outcome = OutcomeName(h.Decision.Outcome),
						ActorName = string.IsNullOrWhiteSpace(h.ActorName) ? (h.Decision.ActorUserId == null ? L("System") : NameFor(names, h.Decision.ActorUserId)) : h.ActorName,
						Note = h.Decision.Note,
						OutsideChain = h.Decision.OutsideChain
					}).ToList();
				model.Files = (view.Files ?? new List<TimeOffRequestFile>()).Where(f => f != null).OrderBy(f => f.UploadedOn)
					.Select(f => new TimeOffFileRow
					{
						TimeOffRequestFileId = f.TimeOffRequestFileId,
						FileName = string.IsNullOrWhiteSpace(f.FileName) ? L("DocumentFallbackName") : f.FileName,
						Size = L("FileSizeKb", Math.Max(1, (int)Math.Ceiling(f.Size / 1024d))),
						UploadedOn = FormatInstant(f.UploadedOn, department)
					}).ToList();
			}

			return View(model);
		}

		/// <summary>Where a request's buttons go back to: the approval queue, My time off, or the request.</summary>
		private IActionResult Back(int id, string from) => (from ?? string.Empty).ToLowerInvariant() switch
		{
			"approvals" => RedirectToAction("Approvals"),
			"index" => RedirectToAction("Index"),
			_ => id > 0 ? RedirectToAction("Detail", new { id }) : RedirectToAction("Index")
		};

		private static string Note(string note)
		{
			var n = note?.Trim();
			return string.IsNullOrEmpty(n) ? null : n;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Decide(int id, bool approve, string note, string from, CancellationToken cancellationToken)
		{
			note = Note(note);
			if (note != null && note.Length > TimeOffDecision.MaxNoteLength)
			{
				Flash(error: L("ErrorNoteLength", TimeOffDecision.MaxNoteLength));
				return Back(id, from);
			}

			var result = await _timeOff.DecideAsync(new TimeOffDecideInput
			{
				DepartmentId = DepartmentId,
				TimeOffRequestId = id,
				ActingUserId = UserId,
				Approve = approve,
				Note = note
			}, cancellationToken);

			if (result == null)
				Flash(error: L("ErrorGeneric"));
			else if (result.Success)
				Flash(approve ? L("DecidedApproved") : L("DecidedDenied"));
			else if (result.Refusal == TimeOffRefusals.NotAllowed)
				return Unauthorized();
			else
				Flash(error: RefusalText(result.Refusal, result.FullDates));

			return Back(id, from);
		}

		/// <summary>Withdraws a pending request or cancels approved time off (the member within the policy's window, or an approver).</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Cancel(int id, string note, string from, CancellationToken cancellationToken)
		{
			note = Note(note);
			if (note != null && note.Length > TimeOffDecision.MaxNoteLength)
			{
				Flash(error: L("ErrorNoteLength", TimeOffDecision.MaxNoteLength));
				return Back(id, from);
			}

			var result = await _timeOff.CancelAsync(DepartmentId, id, UserId, note, cancellationToken);
			if (result == null)
				Flash(error: L("ErrorGeneric"));
			else if (result.Success)
				Flash(result.Request?.State == (int)TimeOffRequestStates.Withdrawn ? L("Withdrawn") : L("Cancelled"));
			else
				Flash(error: RefusalText(result.Refusal));

			return Back(id, from);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EndEarly(int id, CancellationToken cancellationToken)
		{
			var result = await _timeOff.EndEarlyAsync(DepartmentId, id, UserId, cancellationToken);
			if (result == null)
				Flash(error: L("ErrorGeneric"));
			else if (result.Success)
				Flash(L("EndedEarly"));
			else if (result.Refusal == TimeOffRefusals.NotAllowed)
				return Unauthorized();
			else
				Flash(error: RefusalText(result.Refusal));

			return Back(id, null);
		}

		// ---------------------------------------------------------------- Documents

		private string CheckFile(IFormFile document, bool required)
		{
			if (document == null || document.Length <= 0)
				return required ? L("ErrorFileMissing") : null;
			if (document.Length > TimeOffRequestFile.MaxBytes)
				return L("ErrorFileTooLarge", TimeOffRequestFile.MaxBytes / (1024 * 1024));
			return null;
		}

		/// <summary>Attaches a document; (forbidden, null) when the service says the user may not, (false, message) for any other refusal.</summary>
		private async Task<(bool Forbidden, string Error)> AttachAsync(int requestId, IFormFile document, CancellationToken cancellationToken)
		{
			var error = CheckFile(document, true);
			if (error != null)
				return (false, error);

			byte[] data;
			using (var stream = new MemoryStream())
			{
				await document.CopyToAsync(stream, cancellationToken);
				data = stream.ToArray();
			}

			var name = Path.GetFileName(document.FileName ?? string.Empty).Trim();
			if (string.IsNullOrEmpty(name))
				name = L("DocumentFallbackName");
			if (name.Length > MaxFileNameLength)
			{
				var extension = Path.GetExtension(name);
				name = name.Substring(0, MaxFileNameLength - Math.Min(extension.Length, 20)) + (extension.Length <= 20 ? extension : string.Empty);
			}

			var result = await _timeOff.AttachFileAsync(DepartmentId, requestId, UserId, name,
				string.IsNullOrWhiteSpace(document.ContentType) ? "application/octet-stream" : document.ContentType, data, cancellationToken);
			if (result == null)
				return (false, L("ErrorGeneric"));
			if (result.Success)
				return (false, null);
			return (result.Refusal == TimeOffRefusals.NotAllowed, RefusalText(result.Refusal));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[RequestSizeLimit(UploadLimit)]
		[RequestFormLimits(MultipartBodyLengthLimit = UploadLimit)]
		public async Task<IActionResult> Attach(int id, IFormFile document, CancellationToken cancellationToken)
		{
			var (forbidden, error) = await AttachAsync(id, document, cancellationToken);
			if (forbidden)
				return Unauthorized();
			if (error != null)
				Flash(error: error);
			else
				Flash(L("DocumentAttached"));
			return RedirectToAction("Detail", new { id });
		}

		/// <summary>A document, for a reader who sees the request's details; always a download, never shown inline.</summary>
		[HttpGet]
		public async Task<IActionResult> Download(int id)
		{
			var (file, data) = id > 0 ? await _timeOff.GetFileAsync(DepartmentId, id, UserId) : default;
			if (file == null || data == null)
				return NotFound();

			var contentType = !string.IsNullOrWhiteSpace(file.ContentType) && InlineSafeContentTypes.Contains(file.ContentType.Trim())
				? file.ContentType.Trim() : "application/octet-stream";
			var name = string.IsNullOrWhiteSpace(file.FileName) ? L("DocumentFallbackName") : Path.GetFileName(file.FileName);
			Response.Headers["X-Content-Type-Options"] = "nosniff";
			return File(data, contentType, name);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteFile(int id, int requestId, CancellationToken cancellationToken)
		{
			if (await _timeOff.DeleteFileAsync(DepartmentId, id, UserId, cancellationToken))
				Flash(L("DocumentDeleted"));
			else
				Flash(error: L("ErrorDocumentDelete"));
			return RedirectToAction("Detail", new { id = requestId });
		}

		// ---------------------------------------------------------------- Approvals

		[HttpGet]
		public async Task<IActionResult> Approvals()
		{
			if (!Shell.ShowApprovals)
				return Unauthorized();

			// The rows the shell already read for its badge (same request, same filter); the service still decides every POST.
			var queue = await ApprovalQueueAsync();
			var model = new TimeOffApprovalsView();
			if (queue.Count == 0)
				return View(model);

			var department = await DepartmentAsync();
			var types = await TypesByIdAsync();
			var names = await NamesAsync();
			var actor = await _timeOff.GetActorAsync(DepartmentId, UserId);
			var policies = await _timeOff.GetPoliciesAsync(DepartmentId) ?? new List<TimeOffPolicy>();
			var groupOfUser = await GroupOfUserAsync();

			foreach (var request in queue.Where(r => r != null))
			{
				var row = Row(request, department, types, names);
				var groupId = GroupOf(groupOfUser, request.UserId);
				var policy = policies.FirstOrDefault(p => p.TimeOffPolicyId == request.TimeOffPolicyId) ?? PolicyForGroup(policies, groupId);
				row.OutsideChain = TimeOffAuthority.DecideRights(actor, request, policy, groupId) == TimeOffDecideRights.OutsideChain;
				row.CanOpenApproval = await CanOpenApprovalAsync(row.ApprovalRequestId);
				model.Rows.Add(row);
			}

			return View(model);
		}

		// ---------------------------------------------------------------- Employees off

		[HttpGet]
		public async Task<IActionResult> Off(DateTime? from, DateTime? to)
		{
			var department = await DepartmentAsync();
			var today = LocalToday(department);
			var model = new TimeOffOffView { MaxRangeDays = TimeOffRules.MaxRangeDays };
			// A date the pages cannot show (year 1 or 9999 from a hand-edited link) falls back to the default window, not an overflow.
			if ((from.HasValue && !TimeOffRules.IsSupportedLocalDate(from.Value)) || (to.HasValue && !TimeOffRules.IsSupportedLocalDate(to.Value)))
			{
				from = null;
				to = null;
				model.Error = L("ErrorDates");
			}
			var start = (from ?? today).Date;
			var end = (to ?? start.AddDays(DefaultOffDays - 1)).Date;

			if (end < start)
			{
				end = start.AddDays(DefaultOffDays - 1);
				model.Error = L("ErrorRangeOrder");
			}
			if ((end - start).TotalDays + 1 > TimeOffRules.MaxRangeDays)
			{
				end = start.AddDays(TimeOffRules.MaxRangeDays - 1);
				model.Error = L("ErrorRangeTooLong", TimeOffRules.MaxRangeDays);
			}

			model.From = Iso(start);
			model.To = Iso(end);

			var entries = (await _timeOff.GetEmployeesOffAsync(DepartmentId, UserId, start, end) ?? new List<TimeOffOffEntry>()).Where(e => e != null).ToList();
			for (var day = start; day <= end; day = day.AddDays(1))
			{
				var current = day;
				model.Days.Add(new TimeOffOffDay
				{
					Label = current.ToString("D", CultureInfo.CurrentUICulture),
					IsToday = current == today,
					IsWeekend = current.DayOfWeek == DayOfWeek.Saturday || current.DayOfWeek == DayOfWeek.Sunday,
					Entries = entries.Where(e => e.FirstLocalDate.Date <= current && e.LastLocalDate.Date >= current)
						.OrderBy(e => e.MemberName, StringComparer.CurrentCultureIgnoreCase)
						.Select(e => new TimeOffOffRow
						{
							TimeOffRequestId = e.TimeOffRequestId,
							MemberName = string.IsNullOrWhiteSpace(e.MemberName) ? L("UnknownMember") : e.MemberName,
							GroupName = e.GroupName,
							Hours = e.IsPartial ? L("TimeRange", FormatTime(Local(e.StartsOnUtc, department), department), FormatTime(Local(e.EndsOnUtc, department), department)) : null,
							Pending = e.State == (int)TimeOffRequestStates.Pending,
							TypeName = e.TypeName,
							TypeColor = e.TypeName == null ? null : e.TypeColor
						}).ToList()
				});
			}

			return View(model);
		}

		// ---------------------------------------------------------------- Settings: types

		[HttpGet]
		public async Task<IActionResult> Settings(int? id = null, int? category = null)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			// First visit: Vacation, Sick and Personal, so the department starts with something to request.
			await _timeOff.EnsureDefaultTypesAsync(DepartmentId, UserId, CancellationToken.None);
			var types = await _timeOff.GetTypesAsync(DepartmentId, true) ?? new List<TimeOffType>();

			TimeOffTypeInput edit = null;
			if (id > 0)
			{
				var type = types.FirstOrDefault(t => t.TimeOffTypeId == id.Value);
				if (type == null)
				{
					Flash(error: L("ErrorTypeNotFound"));
					return RedirectToAction("Settings");
				}
				edit = TimeOffTypeInput.From(type);
			}
			else if (category.HasValue)
			{
				var chosen = Enum.IsDefined(typeof(TimeOffCategories), category.Value) ? (TimeOffCategories)category.Value : TimeOffCategories.Other;
				edit = TimeOffTypeInput.From(TimeOffType.Defaults(chosen));
				edit.SortOrder = types.Count == 0 ? 0 : types.Max(t => t.SortOrder) + 1;
			}

			return View(await TypesViewAsync(types, edit));
		}

		private async Task<List<(int Id, string Name, bool Active)>> StaffingLevelsAsync()
		{
			var set = await _customStates.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);
			if (set != null)
			{
				var active = (set.GetActiveDetails() ?? new List<CustomStateDetail>()).Where(d => d != null).Select(d => d.CustomStateDetailId).ToHashSet();
				return (set.Details ?? new List<CustomStateDetail>()).Where(d => d != null)
					.Select(d => (d.CustomStateDetailId, d.ButtonText, active.Contains(d.CustomStateDetailId))).ToList();
			}
			return (_customStates.GetDefaultPersonStaffings() ?? new List<CustomStateDetail>()).Where(d => d != null)
				.Select(d => (d.CustomStateDetailId, d.ButtonText, true)).ToList();
		}

		private List<SelectListItem> StaffingOptions(List<(int Id, string Name, bool Active)> levels, int? selected, string noneText)
		{
			var items = new List<SelectListItem> { new SelectListItem(noneText, string.Empty, !selected.HasValue) };
			items.AddRange(levels.Where(l => l.Active).Select(l => new SelectListItem(l.Name, l.Id.ToString(CultureInfo.InvariantCulture), selected == l.Id)));
			// A saved level no longer offered stays as its own entry so saving the form never changes it.
			if (selected.HasValue && levels.All(l => !l.Active || l.Id != selected.Value))
			{
				var name = levels.FirstOrDefault(l => l.Id == selected.Value).Name;
				items.Add(new SelectListItem(L("StaffingSavedOption", string.IsNullOrWhiteSpace(name) ? "#" + selected.Value.ToString(CultureInfo.InvariantCulture) : name),
					selected.Value.ToString(CultureInfo.InvariantCulture), true));
			}
			return items;
		}

		private async Task<TimeOffTypesView> TypesViewAsync(List<TimeOffType> types, TimeOffTypeInput edit, string error = null)
		{
			var levels = await StaffingLevelsAsync();
			string LevelName(int? id) => !id.HasValue ? null
				: levels.FirstOrDefault(l => l.Id == id.Value).Name is string name && !string.IsNullOrWhiteSpace(name) ? name : "#" + id.Value.ToString(CultureInfo.InvariantCulture);

			var model = new TimeOffTypesView
			{
				Types = types.Where(t => t != null).OrderBy(t => t.IsArchived).ThenBy(t => t.SortOrder).ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
					.Select(t => new TimeOffTypeRow
					{
						Type = t,
						CategoryName = CategoryName(t.Category),
						StaffingName = LevelName(t.StaffingLevel),
						ReturnStaffingName = LevelName(t.ReturnStaffingLevel)
					}).ToList(),
				Edit = edit,
				Error = error
			};

			foreach (TimeOffCategories category in Enum.GetValues(typeof(TimeOffCategories)))
				model.Categories.Add(new SelectListItem(CategoryName((int)category), ((int)category).ToString(CultureInfo.InvariantCulture), edit != null && edit.Category == (int)category));
			model.Categories = model.Categories.OrderBy(c => c.Value == "0").ThenBy(c => c.Text, StringComparer.CurrentCultureIgnoreCase).ToList();

			if (edit != null)
			{
				model.StaffingLevels = StaffingOptions(levels, edit.StaffingLevel, L("StaffingLeaveAlone"));
				model.ReturnStaffingLevels = StaffingOptions(levels, edit.ReturnStaffingLevel, L("StaffingLeaveAlone"));
			}
			return model;
		}

		private string UnreadableTypeField()
		{
			bool Invalid(string field) => ModelState.TryGetValue("Edit." + field, out var entry) && entry.Errors.Count > 0;
			if (Invalid(nameof(TimeOffTypeInput.MinNoticeHours)))
				return L("ErrorNoticeHours", MaxHours);
			if (Invalid(nameof(TimeOffTypeInput.SortOrder)))
				return L("ErrorSortOrder");
			if (Invalid(nameof(TimeOffTypeInput.StaffingLevel)) || Invalid(nameof(TimeOffTypeInput.ReturnStaffingLevel)))
				return L("ErrorStaffing");
			return null;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveType([Bind(Prefix = "Edit")] TimeOffTypeInput input, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			input ??= new TimeOffTypeInput();
			var types = await _timeOff.GetTypesAsync(DepartmentId, true) ?? new List<TimeOffType>();
			var existing = input.TimeOffTypeId > 0 ? types.FirstOrDefault(t => t.TimeOffTypeId == input.TimeOffTypeId) : null;
			if (input.TimeOffTypeId > 0 && existing == null)
			{
				Flash(error: L("ErrorTypeNotFound"));
				return RedirectToAction("Settings");
			}

			var error = UnreadableTypeField() ?? await ValidateTypeAsync(input, existing);
			if (error != null)
				return View("Settings", await TypesViewAsync(types, input, error));

			var saved = await _timeOff.SaveTypeAsync(new TimeOffType
			{
				TimeOffTypeId = input.TimeOffTypeId,
				DepartmentId = DepartmentId,
				Name = input.Name.Trim(),
				Code = string.IsNullOrWhiteSpace(input.Code) ? null : input.Code.Trim(),
				Color = string.IsNullOrWhiteSpace(input.Color) ? null : input.Color.Trim(),
				Category = input.Category,
				IsPaid = input.IsPaid,
				CountsAsHoursWorked = input.CountsAsHoursWorked,
				RequiresApproval = input.RequiresApproval,
				MinNoticeHours = input.MinNoticeHours,
				RequiresDocumentation = input.RequiresDocumentation,
				RequiresReason = input.RequiresReason,
				PausesTraining = input.PausesTraining,
				ExemptFromLimits = input.ExemptFromLimits,
				AllowPartialDay = input.AllowPartialDay,
				StaffingLevel = input.StaffingLevel,
				ReturnStaffingLevel = input.ReturnStaffingLevel,
				SortOrder = input.SortOrder,
				// Saving the form never archives or restores a type, and never touches the Workforce Pro (SM7) pay code or accrual bank.
				IsArchived = existing?.IsArchived ?? false,
				PayCodeId = existing?.PayCodeId,
				AccrualBankTypeId = existing?.AccrualBankTypeId
			}, UserId, cancellationToken);

			if (saved == null)
				return View("Settings", await TypesViewAsync(types, input, L("ErrorGeneric")));

			Flash(L("TypeSaved"));
			return RedirectToAction("Settings");
		}

		private async Task<string> ValidateTypeAsync(TimeOffTypeInput input, TimeOffType existing)
		{
			var name = input.Name?.Trim();
			if (string.IsNullOrEmpty(name))
				return L("ErrorTypeName");
			if (name.Length > TimeOffType.MaxNameLength)
				return L("ErrorTypeNameLength", TimeOffType.MaxNameLength);
			if (!string.IsNullOrWhiteSpace(input.Code) && input.Code.Trim().Length > TimeOffType.MaxCodeLength)
				return L("ErrorTypeCodeLength", TimeOffType.MaxCodeLength);
			if (!string.IsNullOrWhiteSpace(input.Color))
			{
				var color = input.Color.Trim().TrimStart('#');
				if (color.Length != 6 || !color.All(Uri.IsHexDigit))
					return L("ErrorTypeColor");
			}
			if (!Enum.IsDefined(typeof(TimeOffCategories), input.Category))
				return L("ErrorTypeCategory");
			if (input.MinNoticeHours < 0 || input.MinNoticeHours > MaxHours)
				return L("ErrorNoticeHours", MaxHours);
			if (input.SortOrder < 0 || input.SortOrder > 9999)
				return L("ErrorSortOrder");

			// A staffing level must be one the department offers, or the one already saved on the type.
			var levels = await StaffingLevelsAsync();
			bool Allowed(int? value, int? saved) => !value.HasValue || value == saved || levels.Any(l => l.Active && l.Id == value.Value);
			if (!Allowed(input.StaffingLevel, existing?.StaffingLevel) || !Allowed(input.ReturnStaffingLevel, existing?.ReturnStaffingLevel))
				return L("ErrorStaffing");
			return null;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> ArchiveType(int id, bool archived, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			if (await _timeOff.SetTypeArchivedAsync(DepartmentId, id, archived, UserId, cancellationToken))
				Flash(archived ? L("TypeArchived") : L("TypeRestored"));
			else
				Flash(error: L("ErrorTypeNotFound"));
			return RedirectToAction("Settings");
		}

		// ---------------------------------------------------------------- Settings: policies and blackouts

		[HttpGet]
		public async Task<IActionResult> Policies(int? id = null, bool add = false, int? groupId = null)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			var policies = await _timeOff.GetPoliciesAsync(DepartmentId) ?? new List<TimeOffPolicy>();
			TimeOffPolicyInput edit = null;
			if (id > 0)
			{
				var policy = policies.FirstOrDefault(p => p.TimeOffPolicyId == id.Value);
				if (policy == null)
				{
					Flash(error: L("ErrorPolicyNotFound"));
					return RedirectToAction("Policies");
				}
				edit = PolicyInput(policy);
			}
			else if (add)
			{
				// add without a group: the department default while it has none, else the form picks one of the groups left.
				var scope = groupId > 0 ? groupId : null;
				var same = scope.HasValue ? policies.FirstOrDefault(p => p.DepartmentGroupId == scope) : null;
				if (same != null)
					return RedirectToAction("Policies", new { id = same.TimeOffPolicyId });

				var fresh = TimeOffPolicy.BuiltIn(DepartmentId);
				fresh.DepartmentGroupId = scope;
				edit = PolicyInput(fresh);
			}

			return View(await PoliciesViewAsync(policies, edit));
		}

		private static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture);

		private static TimeOffPolicyInput PolicyInput(TimeOffPolicy policy) => new TimeOffPolicyInput
		{
			TimeOffPolicyId = policy.TimeOffPolicyId,
			DepartmentGroupId = policy.DepartmentGroupId,
			ApprovalMode = policy.ApprovalMode,
			GroupAdminsApprove = policy.GroupAdminsApprove,
			ApproverRoleIds = policy.GetApproverRoleIds(),
			EscalateAfterHours = Number(policy.EscalateAfterHours),
			MaxOffPerDay = Number(policy.MaxOffPerDay),
			MaxOffPerShiftDay = Number(policy.MaxOffPerShiftDay),
			MaxAdvanceDays = Number(policy.MaxAdvanceDays),
			MaxRequestDays = Number(policy.MaxRequestDays),
			AutoApproveMaxHours = policy.AutoApproveMaxHours?.ToString("0.##", CultureInfo.InvariantCulture),
			MemberCancelUntilHours = Number(policy.MemberCancelUntilHours)
		};

		private async Task<TimeOffPoliciesView> PoliciesViewAsync(List<TimeOffPolicy> policies, TimeOffPolicyInput edit, string error = null)
		{
			var department = await DepartmentAsync();
			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(g => g != null && g.DepartmentId == DepartmentId)
				.GroupBy(g => g.DepartmentGroupId).Select(g => g.First()).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			var groupNames = groups.ToDictionary(g => g.DepartmentGroupId, g => g.Name);
			var roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == DepartmentId)
				.GroupBy(r => r.PersonnelRoleId).Select(r => r.First()).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			var roleNames = roles.ToDictionary(r => r.PersonnelRoleId, r => r.Name);
			var blackouts = await _timeOff.GetBlackoutsAsync(DepartmentId) ?? new List<TimeOffBlackout>();

			string ScopeName(int? groupId) => !groupId.HasValue ? L("DepartmentDefault")
				: groupNames.TryGetValue(groupId.Value, out var name) ? name : L("UnknownGroup");

			var model = new TimeOffPoliciesView
			{
				HasDepartmentPolicy = policies.Any(p => !p.DepartmentGroupId.HasValue),
				Edit = edit,
				Error = error
			};

			foreach (var policy in policies.OrderBy(p => p.DepartmentGroupId.HasValue).ThenBy(p => ScopeName(p.DepartmentGroupId), StringComparer.CurrentCultureIgnoreCase))
			{
				var row = new TimeOffPolicyRow
				{
					Policy = policy,
					Scope = ScopeName(policy.DepartmentGroupId),
					Mode = policy.ApprovalMode == (int)TimeOffApprovalModes.ApprovalChain ? L("Mode.ApprovalChain") : L("Mode.Supervisors"),
					Blackouts = blackouts.Count(b => b.TimeOffPolicyId == policy.TimeOffPolicyId)
				};

				var approvers = new List<string> { L("ApproverDepartmentAdmins") };
				if (policy.GroupAdminsApprove)
					approvers.Add(L("ApproverGroupAdmins"));
				approvers.AddRange(policy.GetApproverRoleIds().Select(r => roleNames.TryGetValue(r, out var name) ? name : null).Where(n => n != null));
				row.Approvers = string.Join(", ", approvers);

				if (policy.MaxOffPerDay.HasValue) row.Limits.Add(L("LimitPerDay", policy.MaxOffPerDay.Value));
				if (policy.MaxOffPerShiftDay.HasValue) row.Limits.Add(L("LimitPerShiftDay", policy.MaxOffPerShiftDay.Value));
				if (policy.MaxAdvanceDays.HasValue) row.Limits.Add(L("LimitAdvance", policy.MaxAdvanceDays.Value));
				if (policy.MaxRequestDays.HasValue) row.Limits.Add(L("LimitLength", policy.MaxRequestDays.Value));
				if (policy.AutoApproveMaxHours.HasValue) row.Limits.Add(L("LimitAutoApprove", policy.AutoApproveMaxHours.Value.ToString("0.##", CultureInfo.CurrentCulture)));
				if (policy.EscalateAfterHours.HasValue) row.Limits.Add(L("LimitEscalate", policy.EscalateAfterHours.Value));
				row.Limits.Add(policy.MemberCancelUntilHours.HasValue ? L("LimitMemberCancel", policy.MemberCancelUntilHours.Value) : L("MemberCancelRuleApproverOnly"));
				model.Policies.Add(row);
			}

			model.Modes.Add(new SelectListItem(L("Mode.Supervisors"), ((int)TimeOffApprovalModes.Supervisors).ToString(CultureInfo.InvariantCulture), edit?.ApprovalMode != (int)TimeOffApprovalModes.ApprovalChain));
			model.Modes.Add(new SelectListItem(L("Mode.ApprovalChain"), ((int)TimeOffApprovalModes.ApprovalChain).ToString(CultureInfo.InvariantCulture), edit?.ApprovalMode == (int)TimeOffApprovalModes.ApprovalChain));

			if (edit != null)
			{
				var scope = edit.DepartmentGroupId > 0 ? edit.DepartmentGroupId : null;
				model.EditScope = ScopeName(scope);

				// A new policy picks a scope that has none yet; a saved policy keeps its scope (one policy per group).
				if (edit.TimeOffPolicyId <= 0)
				{
					if (!model.HasDepartmentPolicy)
						model.Groups.Add(new SelectListItem(L("DepartmentDefault"), string.Empty, !scope.HasValue));
					foreach (var group in groups.Where(g => policies.All(p => p.DepartmentGroupId != g.DepartmentGroupId)))
						model.Groups.Add(new SelectListItem(group.Name, group.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), scope == group.DepartmentGroupId));
				}

				var selectedRoles = new HashSet<int>(edit.ApproverRoleIds ?? new List<int>());
				model.Roles = roles.Select(r => new SelectListItem(r.Name, r.PersonnelRoleId.ToString(CultureInfo.InvariantCulture), selectedRoles.Contains(r.PersonnelRoleId))).ToList();

				if (edit.TimeOffPolicyId > 0)
				{
					model.Blackouts = blackouts.Where(b => b.TimeOffPolicyId == edit.TimeOffPolicyId).OrderBy(b => b.StartDate)
						.Select(b => new TimeOffBlackoutRow
						{
							TimeOffBlackoutId = b.TimeOffBlackoutId,
							Dates = b.EndDate.Date <= b.StartDate.Date ? FormatDate(b.StartDate.Date) : L("DateRange", FormatDate(b.StartDate.Date), FormatDate(b.EndDate.Date)),
							Label = b.Label
						}).ToList();
					var today = Iso(LocalToday(department));
					model.NewBlackout = new TimeOffBlackoutInput { TimeOffPolicyId = edit.TimeOffPolicyId, StartDate = today, EndDate = today };
				}
			}

			return model;
		}

		/// <summary>An optional whole number in [min, max]; blank is "no value". False (with the message) when it is neither.</summary>
		private bool TryOptionalInt(string value, string labelKey, int min, int max, out int? result, out string error)
		{
			result = null;
			error = null;
			var v = value?.Trim();
			if (string.IsNullOrEmpty(v))
				return true;
			if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= min && parsed <= max)
			{
				result = parsed;
				return true;
			}
			error = L("ErrorWholeNumber", L(labelKey), min, max);
			return false;
		}

		/// <summary>
		/// Hours with up to two decimals, read invariant first and then in the UI culture (a "7,5" from a German form). Only a decimal point
		/// is allowed, never a group separator: with <see cref="NumberStyles.Number"/> the invariant read took "7,5" as 75.
		/// </summary>
		private bool TryOptionalHours(string value, string labelKey, out decimal? result, out string error)
		{
			result = null;
			error = null;
			var v = value?.Trim();
			if (string.IsNullOrEmpty(v))
				return true;
			if ((decimal.TryParse(v, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) ||
			     decimal.TryParse(v, NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out parsed)) && parsed > 0 && parsed <= MaxHours)
			{
				result = Math.Round(parsed, 2);
				return true;
			}
			error = L("ErrorHoursNumber", L(labelKey), MaxHours);
			return false;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SavePolicy([Bind(Prefix = "Edit")] TimeOffPolicyInput input, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			input ??= new TimeOffPolicyInput();
			input.ApproverRoleIds ??= new List<int>();
			var policies = await _timeOff.GetPoliciesAsync(DepartmentId) ?? new List<TimeOffPolicy>();
			var existing = input.TimeOffPolicyId > 0 ? policies.FirstOrDefault(p => p.TimeOffPolicyId == input.TimeOffPolicyId) : null;
			if (input.TimeOffPolicyId > 0 && existing == null)
			{
				Flash(error: L("ErrorPolicyNotFound"));
				return RedirectToAction("Policies");
			}

			// A saved policy keeps its scope; a new one must take a scope with no policy yet.
			int? scope = existing != null ? existing.DepartmentGroupId : (input.DepartmentGroupId > 0 ? input.DepartmentGroupId : null);
			input.DepartmentGroupId = scope;
			string error = null;
			if (existing == null)
			{
				if (policies.Any(p => p.DepartmentGroupId == scope))
					error = L("ErrorPolicyScopeTaken");
				else if (scope.HasValue)
				{
					var group = await _groups.GetGroupByIdAsync(scope.Value, false);
					if (group == null || group.DepartmentId != DepartmentId)
						error = L("ErrorPolicyScope");
				}
			}

			if (!Enum.IsDefined(typeof(TimeOffApprovalModes), input.ApprovalMode))
				error ??= L("ErrorPolicyMode");

			var roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == DepartmentId)
				.Select(r => r.PersonnelRoleId).ToHashSet();
			if (input.ApproverRoleIds.Any(r => !roles.Contains(r)))
				error ??= L("ErrorPolicyRoles");

			int? escalate = null, perDay = null, perShiftDay = null, advance = null, length = null, cancelUntil = null;
			decimal? autoApprove = null;
			// Each parser leaves its message in error when it refuses; the chain stops at the first refusal.
			if (error == null)
				_ = TryOptionalInt(input.EscalateAfterHours, "PolicyEscalateLabel", 1, MaxHours, out escalate, out error) &&
				    TryOptionalInt(input.MaxOffPerDay, "PolicyMaxPerDayLabel", 1, 10000, out perDay, out error) &&
				    TryOptionalInt(input.MaxOffPerShiftDay, "PolicyMaxPerShiftDayLabel", 1, 10000, out perShiftDay, out error) &&
				    TryOptionalInt(input.MaxAdvanceDays, "PolicyMaxAdvanceLabel", 1, 3660, out advance, out error) &&
				    TryOptionalInt(input.MaxRequestDays, "PolicyMaxLengthLabel", 1, TimeOffRules.MaxRequestDaysCap, out length, out error) &&
				    TryOptionalHours(input.AutoApproveMaxHours, "PolicyAutoApproveLabel", out autoApprove, out error) &&
				    TryOptionalInt(input.MemberCancelUntilHours, "PolicyMemberCancelLabel", 0, MaxHours, out cancelUntil, out error);

			if (error != null)
				return View("Policies", await PoliciesViewAsync(policies, input, error));

			var policy = new TimeOffPolicy
			{
				TimeOffPolicyId = existing?.TimeOffPolicyId ?? 0,
				DepartmentId = DepartmentId,
				DepartmentGroupId = scope,
				ApprovalMode = input.ApprovalMode,
				GroupAdminsApprove = input.GroupAdminsApprove,
				EscalateAfterHours = escalate,
				MaxOffPerDay = perDay,
				MaxOffPerShiftDay = perShiftDay,
				MaxAdvanceDays = advance,
				MaxRequestDays = length,
				AutoApproveMaxHours = autoApprove,
				MemberCancelUntilHours = cancelUntil
			};
			policy.SetApproverRoleIds(input.ApproverRoleIds);

			var saved = await _timeOff.SavePolicyAsync(policy, UserId, cancellationToken);
			if (saved == null)
			{
				// A new policy can lose its scope to another admin's save between the check above and the insert (one policy per scope):
				// say so on a fresh list rather than "something went wrong".
				var current = await _timeOff.GetPoliciesAsync(DepartmentId) ?? new List<TimeOffPolicy>();
				var taken = existing == null && current.Any(p => p != null && p.DepartmentGroupId == scope);
				return View("Policies", await PoliciesViewAsync(current, input, L(taken ? "ErrorPolicyScopeTaken" : "ErrorGeneric")));
			}

			Flash(L("PolicySaved"));
			return RedirectToAction("Policies", new { id = saved.TimeOffPolicyId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeletePolicy(int id, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			if (await _timeOff.DeletePolicyAsync(DepartmentId, id, UserId, cancellationToken))
				Flash(L("PolicyDeleted"));
			else
				Flash(error: L("ErrorPolicyNotFound"));
			return RedirectToAction("Policies");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveBlackout([Bind(Prefix = "NewBlackout")] TimeOffBlackoutInput input, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			input ??= new TimeOffBlackoutInput();
			var label = input.Label?.Trim();
			string error = null;
			var startRead = TryDate(input.StartDate, out var start);
			var endRead = TryDate(input.EndDate, out var end);
			if (!startRead || !endRead)
				error = L("ErrorDates");
			else if (end < start)
				error = L("ErrorDatesOrder");
			else if ((end - start).TotalDays + 1 > TimeOffRules.MaxRequestDaysCap)
				error = L("ErrorBlackoutLength", TimeOffRules.MaxRequestDaysCap);
			else if (label != null && label.Length > MaxBlackoutLabelLength)
				error = L("ErrorBlackoutLabel", MaxBlackoutLabelLength);

			if (error == null)
			{
				var saved = await _timeOff.SaveBlackoutAsync(new TimeOffBlackout
				{
					DepartmentId = DepartmentId,
					TimeOffPolicyId = input.TimeOffPolicyId,
					StartDate = start,
					EndDate = end,
					Label = string.IsNullOrEmpty(label) ? null : label
				}, UserId, cancellationToken);
				if (saved == null)
					error = L("ErrorBlackoutSave");
			}

			if (error != null)
				Flash(error: error);
			else
				Flash(L("BlackoutSaved"));
			return input.TimeOffPolicyId > 0 ? RedirectToAction("Policies", new { id = input.TimeOffPolicyId }) : RedirectToAction("Policies");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteBlackout(int id, int policyId, CancellationToken cancellationToken)
		{
			if (!ClaimsAuthorizationHelper.IsUserDepartmentAdmin())
				return Unauthorized();

			if (await _timeOff.DeleteBlackoutAsync(DepartmentId, id, UserId, cancellationToken))
				Flash(L("BlackoutDeleted"));
			else
				Flash(error: L("ErrorBlackoutNotFound"));
			return policyId > 0 ? RedirectToAction("Policies", new { id = policyId }) : RedirectToAction("Policies");
		}
	}
}
