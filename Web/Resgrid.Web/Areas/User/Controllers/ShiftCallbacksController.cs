using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.LaborRules;
using Resgrid.Web.Areas.User.Models.ShiftCallbacks;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Callbacks (Shifts SM5, shifts plan §4.10; free, SMS and voice metered by count): open seats (vacancies), first-come callback
	/// campaigns with a preview, the read-only hash-chained offer log, fill by hand, cancel, the member's own offers, the delivery settings
	/// (setting 157) and metrics. Every active member answers their own offers; Manage Vacancies (150) holders and department admins run the
	/// rest (a group-locked holder the vacancies of their own groups; the delivery settings and the offer log check need department-wide
	/// rights). Every page 404s while the Shifts.Vacancies flag or the Shifts module is off. <see cref="IVacancyService"/> enforces every
	/// rule; this controller shapes pages.
	/// Workforce Pro SM6 Hiring Assistant (§4.11) rides on top while Workforce.HiringAssistant is on: ranked (list order) and overtime posting
	/// callbacks with a list, fill kind and posting window, multi-vacancy batches from the overview, forced hire with its confirmation, the
	/// replay link, bids and batch seat choice on My offers, and the Ranking lists / My lists tabs. They need the add-on in force and the
	/// acting member's seat; after a lapse first-come callbacks keep working (D34).
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftCallbacksController : SecureBaseController
	{
		public const string ShellKey = "ShiftCallbacksShell";
		public const string MessageKey = "ShiftCallbacksMessage";
		public const string ErrorKey = "ShiftCallbacksError";

		/// <summary>How far ahead the new vacancy form lists shift days.</summary>
		public const int ShiftDaysAhead = 14;

		private readonly IVacancyService _vacancies;
		private readonly IRosterService _roster;
		private readonly IShiftsService _shifts;
		private readonly IShiftPositionsService _positions;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCallbacks.ShiftCallbacks> _text;
		private readonly ICallbackListService _hiring;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.CallbackLists.CallbackLists> _hiringText;

		private VacancyAccess _access;
		private CallbackListAccess _hiringAccess;
		private Department _department;
		private Dictionary<string, string> _names;
		private Dictionary<int, string> _listNames;
		private SeatNames _seats;

		public ShiftCallbacksController(IVacancyService vacancies, IRosterService roster, IShiftsService shifts, IShiftPositionsService positions,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCallbacks.ShiftCallbacks> text, ICallbackListService hiring,
			IWorkforceProAccessService workforcePro,
			IStringLocalizer<Resgrid.Localization.Areas.User.CallbackLists.CallbackLists> hiringText)
		{
			_vacancies = vacancies;
			_roster = roster;
			_shifts = shifts;
			_positions = positions;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_text = text;
			_hiring = hiring;
			_workforcePro = workforcePro;
			_hiringText = hiringText;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled() || !await _vacancies.IsEnabledAsync(DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			_access = await _vacancies.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.IsMember)
			{
				context.Result = NotFound();
				return;
			}

			_hiringAccess = await HiringAccessAsync();
			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new CallbacksShellView
			{
				CanManage = _access.CanManageAny,
				CanManageDepartment = _access.CanManageDepartment,
				ListsOffered = _hiringAccess.Offered && _hiringAccess.IsMember,
				CanViewLists = _hiringAccess.CanView && _hiringAccess.IsMember,
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null
			};

			await next();
		}

		/// <summary>Workforce Pro SM6: the member's Hiring Assistant access (not offered when Workforce.Pro is off or it cannot be read).</summary>
		private async Task<CallbackListAccess> HiringAccessAsync()
		{
			try
			{
				if (!await WorkforceProRequestGate.IsOfferedAsync(HttpContext, _workforcePro, DepartmentId))
					return new CallbackListAccess();
				return await _hiring.GetAccessAsync(DepartmentId, UserId) ?? new CallbackListAccess();
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Shifts callbacks: the hiring assistant access could not be read; ranked callbacks stay off.");
				return new CallbackListAccess();
			}
		}

		/// <summary>Ranked and posting callbacks and forced hire: Manage Vacancies plus the add-on in force and the actor's seat (D33).</summary>
		private bool CanRunRanked => _access.CanManageAny && _hiringAccess != null && _hiringAccess.Licensed && _hiringAccess.HoldsSeat && _hiringAccess.IsMember;

		/// <summary>Forced hire also needs Manage Callback Lists (plan §9): Manage Vacancies, licensed, seated and permitted.</summary>
		private bool CanForceHireAny => CanRunRanked && _hiringAccess.CanManage;

		/// <summary>Why ranked callbacks are not available to this manager (empty when they are, or when the Hiring Assistant is not offered).</summary>
		private string RankedUnavailableText()
		{
			if (_hiringAccess == null || !_hiringAccess.Offered || CanRunRanked)
				return string.Empty;
			return HiringErrorText(!_hiringAccess.Licensed ? HiringErrors.WorkforceProRequired : HiringErrors.SeatRequired);
		}

		private string H(string key) => _hiringText[key].Value;

		private string H(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, _hiringText[key].Value, args);

		private string HiringLookup(string key, string fallback)
		{
			var text = _hiringText[key];
			return text == null || text.ResourceNotFound ? fallback : text.Value;
		}

		private string HiringErrorText(HiringErrors error) => HiringLookup("Error." + error, H("Error.NotAllowed"));

		/// <summary>A Hiring Assistant refusal as text: the SM5 vacancy refusal when the vacancy refused, else the hiring code.</summary>
		private string HiringErrorText<T>(HiringOutcome<T> outcome)
		{
			if (outcome == null)
				return H("Error.NotFound");
			if (outcome.Error == HiringErrors.Vacancy)
				return ErrorText(outcome.VacancyError);
			if (outcome.Error == HiringErrors.InvalidPolicy && outcome.PolicyErrors != null && outcome.PolicyErrors.Count > 0)
				return string.Join(" ", outcome.PolicyErrors.Distinct().Select(e => HiringLookup("PolicyError." + e, H("Error.InvalidPolicy"))));
			return HiringErrorText(outcome.Error);
		}

		/// <summary>The department's list names when the member may read lists (campaign rows and pickers); empty otherwise.</summary>
		private async Task<Dictionary<int, string>> ListNamesAsync()
		{
			if (_listNames != null)
				return _listNames;
			_listNames = new Dictionary<int, string>();
			if (_hiringAccess?.CanView != true)
				return _listNames;
			try
			{
				var lists = await _hiring.GetListsAsync(DepartmentId, UserId, true);
				if (lists.Succeeded)
					foreach (var summary in lists.Value ?? new List<CallbackListSummary>())
						if (summary?.List != null)
							_listNames[summary.List.CallbackListId] = summary.List.Name;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex, "Shifts callbacks: the ranking list names could not be read.");
			}
			return _listNames;
		}

		private string ListName(int? callbackListId) =>
			!callbackListId.HasValue ? string.Empty
			: _listNames != null && _listNames.TryGetValue(callbackListId.Value, out var name) && !string.IsNullOrWhiteSpace(name) ? name
			: H("ListNumber", callbackListId.Value);

		private string L(string key) => _text[key].Value;

		private string L(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, _text[key].Value, args);

		private string Lookup(string key, string fallback)
		{
			var text = _text[key];
			return text == null || text.ResourceNotFound ? fallback : text.Value;
		}

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null)
				return;
			if (!string.IsNullOrWhiteSpace(message))
				TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error))
				TempData[ErrorKey] = error;
		}

		/// <summary>The localization key of a refusal.</summary>
		public static string ErrorKeyFor(VacancyErrors error) => "Error." + error;

		private string ErrorText(VacancyErrors error) => Lookup(ErrorKeyFor(error), L("Error.NotAllowed"));

		private VacancyActor Actor => new VacancyActor(UserId, IpAddressHelper.GetRequestIP(Request, true), Request?.Headers["User-Agent"].ToString());

		private async Task<Department> DepartmentAsync() => _department ??= await _departments.GetDepartmentByIdAsync(DepartmentId, false);

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			if (_names != null)
				return _names;
			_names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
				if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
					_names.TryAdd(name.UserId, name.Name);
			return _names;
		}

		private string NameFor(string userId) =>
			string.IsNullOrWhiteSpace(userId) ? string.Empty : _names != null && _names.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : L("UnknownMember");

		public static string FormatInstant(DateTime? utc, Department department)
		{
			if (!utc.HasValue || utc.Value == default)
				return string.Empty;
			var local = DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString("ddd", CultureInfo.CurrentUICulture) + " " + local.ToString("d", CultureInfo.CurrentCulture) + " " +
			       local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", CultureInfo.CurrentCulture);
		}

		private static string FormatWindow(DateTime startsUtc, DateTime endsUtc, Department department) =>
			FormatInstant(startsUtc, department) + " – " + FormatInstant(endsUtc, department);

		/// <summary>A department-local date ("yyyy-MM-dd") and time ("HH:mm") as UTC; null when either is missing or malformed.</summary>
		public static DateTime? LocalToUtc(string date, string time, Department department)
		{
			if (!DateTime.TryParseExact((date ?? string.Empty).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
				return null;
			var minute = ParseMinute(time);
			if (!minute.HasValue)
				return null;
			var local = DateTime.SpecifyKind(day.AddMinutes(minute.Value), DateTimeKind.Unspecified);
			return DateTime.SpecifyKind(department == null ? local : local.DepartmentLocalToUtc(department), DateTimeKind.Utc);
		}

		/// <summary>"HH:mm" as minutes of the day, or null.</summary>
		public static int? ParseMinute(string value)
		{
			var parts = (value ?? string.Empty).Trim().Split(':');
			if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h) &&
			    int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m) && h >= 0 && h < 24 && m >= 0 && m < 60)
				return h * 60 + m;
			return null;
		}

		public static string FormatMinute(int minute) =>
			(minute / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (minute % 60).ToString("00", CultureInfo.InvariantCulture);

		/// <summary>The flags of an <see cref="OutreachChannels"/> value as names ("Push, SMS").</summary>
		private string ChannelsText(int channels)
		{
			var names = new List<string>();
			foreach (var flag in new[] { OutreachChannels.Push, OutreachChannels.Sms, OutreachChannels.Voice, OutreachChannels.Email })
				if ((channels & (int)flag) != 0)
					names.Add(L("Channel." + flag));
			return names.Count == 0 ? L("Channel.None") : string.Join(", ", names);
		}

		private static int ChannelsValue(IEnumerable<int> values) =>
			(values ?? Enumerable.Empty<int>()).Aggregate(0, (all, v) => all | (v & (int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Voice | OutreachChannels.Email)));

		private List<CallbackChoice> ChannelChoices(int selected) =>
			new[] { OutreachChannels.Push, OutreachChannels.Sms, OutreachChannels.Voice, OutreachChannels.Email }
				.Select(c => new CallbackChoice(((int)c).ToString(CultureInfo.InvariantCulture), L("Channel." + c), (selected & (int)c) != 0)).ToList();

		private string EnumText<T>(string prefix, int value) where T : struct, Enum =>
			Enum.IsDefined(typeof(T), value) ? L(prefix + "." + (T)(object)value) : value.ToString(CultureInfo.InvariantCulture);

		private string StatusText(int status) => EnumText<VacancyStatuses>("Status", status);

		public static string StatusClass(int status) => (VacancyStatuses)status switch
		{
			VacancyStatuses.Open => "label-warning",
			VacancyStatuses.Offering => "label-info",
			VacancyStatuses.Filled => "label-primary",
			VacancyStatuses.Expired => "label-danger",
			_ => "label-default"
		};

		public static string OfferStatusClass(int status) => (VacancyOfferStatuses)status switch
		{
			VacancyOfferStatuses.Accepted => "label-primary",
			VacancyOfferStatuses.Sent => "label-info",
			VacancyOfferStatuses.Declined => "label-default",
			VacancyOfferStatuses.Skipped => "label-default",
			VacancyOfferStatuses.Bounced => "label-danger",
			VacancyOfferStatuses.NoAnswer => "label-warning",
			VacancyOfferStatuses.TooLate => "label-warning",
			_ => "label-default"
		};

		public static string CampaignStatusClass(int status) => (VacancyCampaignStatuses)status switch
		{
			VacancyCampaignStatuses.Running => "label-info",
			VacancyCampaignStatuses.Filled => "label-primary",
			VacancyCampaignStatuses.CapReached => "label-danger",
			VacancyCampaignStatuses.Exhausted => "label-warning",
			VacancyCampaignStatuses.Expired => "label-warning",
			_ => "label-default"
		};

		private List<CallbackChoice> ReasonChoices(bool includeNone) =>
			Enum.GetValues(typeof(VacancyReasonCodes)).Cast<VacancyReasonCodes>().Where(r => includeNone || r != VacancyReasonCodes.None)
				.Select(r => new CallbackChoice(((int)r).ToString(CultureInfo.InvariantCulture), L("Reason." + r))).ToList();

		/// <summary>Names of shifts, groups, roles and (per shift, read on demand) positions for labelling vacancies.</summary>
		private sealed class SeatNames
		{
			public Dictionary<int, string> Shifts = new Dictionary<int, string>();
			public Dictionary<int, string> Groups = new Dictionary<int, string>();
			public Dictionary<int, string> Roles = new Dictionary<int, string>();
			public Dictionary<int, Dictionary<int, string>> Positions = new Dictionary<int, Dictionary<int, string>>();
		}

		private async Task<SeatNames> SeatsAsync()
		{
			if (_seats != null)
				return _seats;
			_seats = new SeatNames();
			foreach (var shift in await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>())
				if (shift != null)
					_seats.Shifts[shift.ShiftId] = shift.Name;
			foreach (var group in await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				if (group != null)
					_seats.Groups[group.DepartmentGroupId] = group.Name;
			foreach (var role in await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>())
				if (role != null)
					_seats.Roles[role.PersonnelRoleId] = role.Name;
			return _seats;
		}

		private async Task<string> PositionNameAsync(int shiftId, int positionId)
		{
			var seats = await SeatsAsync();
			if (!seats.Positions.TryGetValue(shiftId, out var positions))
			{
				positions = new Dictionary<int, string>();
				foreach (var position in await _positions.GetPositionsAsync(DepartmentId, shiftId) ?? new List<ShiftPosition>())
					if (position != null)
						positions[position.ShiftPositionId] = position.Name;
				seats.Positions[shiftId] = positions;
			}
			return positions.TryGetValue(positionId, out var name) ? name : null;
		}

		private async Task<(string Shift, string Seat)> LabelAsync(StaffingVacancy vacancy)
		{
			var seats = await SeatsAsync();
			var shift = vacancy.ShiftId.HasValue && seats.Shifts.TryGetValue(vacancy.ShiftId.Value, out var shiftName) ? shiftName : L("NoShift");
			string seat = null;
			if (vacancy.ShiftPositionId.HasValue && vacancy.ShiftId.HasValue)
				seat = await PositionNameAsync(vacancy.ShiftId.Value, vacancy.ShiftPositionId.Value);
			if (seat == null && vacancy.RoleId.HasValue && seats.Roles.TryGetValue(vacancy.RoleId.Value, out var roleName))
				seat = roleName;
			var parts = new List<string>();
			parts.Add(string.IsNullOrWhiteSpace(seat) ? L("AnySeat") : seat);
			if (vacancy.DepartmentGroupId.HasValue && seats.Groups.TryGetValue(vacancy.DepartmentGroupId.Value, out var groupName))
				parts.Add(groupName);
			return (shift, string.Join(" · ", parts));
		}

		private async Task<List<CallbackChoice>> GroupChoicesAsync(int? selected)
		{
			var seats = await SeatsAsync();
			return seats.Groups.OrderBy(g => g.Value, StringComparer.CurrentCultureIgnoreCase)
				.Select(g => new CallbackChoice(g.Key.ToString(CultureInfo.InvariantCulture), g.Value, selected == g.Key)).ToList();
		}

		private List<CallbackChoice> CauseChoices(int? selected) =>
			Enum.GetValues(typeof(VacancyCauses)).Cast<VacancyCauses>()
				.Select(c => new CallbackChoice(((int)c).ToString(CultureInfo.InvariantCulture), L("Cause." + c), selected == (int)c)).ToList();

		// ---------------------------------------------------------------- overview

		[HttpGet]
		public async Task<IActionResult> Index(int? status, int? groupId, int? cause)
		{
			if (!_access.CanManageAny)
				return RedirectToAction(nameof(MyOffers));

			var department = await DepartmentAsync();
			await NamesAsync();
			var counts = await _vacancies.GetCountsAsync(DepartmentId, UserId, DateTime.UtcNow) ?? new VacancyCounts();
			var model = new CallbacksIndexView
			{
				Open = counts.Open,
				Offering = counts.Offering,
				Filled30Days = counts.Filled30Days,
				Unfilled30Days = counts.Unfilled30Days,
				Status = status,
				GroupId = groupId,
				Cause = cause,
				Statuses = Enum.GetValues(typeof(VacancyStatuses)).Cast<VacancyStatuses>()
					.Select(s => new CallbackChoice(((int)s).ToString(CultureInfo.InvariantCulture), L("Status." + s), status == (int)s)).ToList(),
				Groups = await GroupChoicesAsync(groupId),
				Causes = CauseChoices(cause),
				CanBatch = CanRunRanked,
				MaxBatch = MaxBatchVacancies
			};

			var now = DateTime.UtcNow;
			var rows = await _vacancies.GetVacanciesAsync(DepartmentId, UserId, new VacancyFilter { Status = status, GroupId = groupId, Cause = cause })
			           ?? new List<StaffingVacancy>();
			foreach (var vacancy in rows)
			{
				var (shift, seat) = await LabelAsync(vacancy);
				model.Vacancies.Add(new VacancyRow
				{
					Id = vacancy.StaffingVacancyId,
					When = FormatWindow(vacancy.StartsOnUtc, vacancy.EndsOnUtc, department),
					ShiftName = shift,
					Seat = seat,
					CauseName = EnumText<VacancyCauses>("Cause", vacancy.Cause),
					SourceName = EnumText<VacancySources>("Source", vacancy.Source),
					StatusName = StatusText(vacancy.Status),
					StatusClass = StatusClass(vacancy.Status),
					ReplacesName = NameFor(vacancy.ReplacesUserId),
					FilledByName = NameFor(vacancy.FilledByUserId),
					IsOpen = vacancy.IsOpen,
					CanSelect = model.CanBatch && vacancy.Status == (int)VacancyStatuses.Open && vacancy.StartsOnUtc > now
				});
			}
			return View(model);
		}

		/// <summary>Most vacancies one ranked batch offers together (the service's limit).</summary>
		public const int MaxBatchVacancies = 10;

		// ---------------------------------------------------------------- new vacancy

		[HttpGet]
		public async Task<IActionResult> New(int? shiftDayId)
		{
			if (!_access.CanManageAny)
				return NotFound();
			return View(await NewViewAsync(new VacancyNewForm { ShiftDayId = shiftDayId }, null));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> New(VacancyNewForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			form ??= new VacancyNewForm();
			var department = await DepartmentAsync();
			var input = new VacancyOpenInput
			{
				DepartmentId = DepartmentId,
				ShiftDayId = form.ShiftDayId > 0 ? form.ShiftDayId : null,
				ShiftPositionId = form.ShiftPositionId > 0 ? form.ShiftPositionId : null,
				RoleId = form.RoleId > 0 ? form.RoleId : null,
				DepartmentGroupId = form.DepartmentGroupId > 0 ? form.DepartmentGroupId : null,
				Cause = form.Cause,
				ReplacesUserId = string.IsNullOrWhiteSpace(form.ReplacesUserId) ? null : form.ReplacesUserId
			};

			var errors = new List<string>();
			var hasStart = !string.IsNullOrWhiteSpace(form.StartDate) || !string.IsNullOrWhiteSpace(form.StartTime);
			var hasEnd = !string.IsNullOrWhiteSpace(form.EndDate) || !string.IsNullOrWhiteSpace(form.EndTime);
			if (hasStart)
			{
				input.StartsOnUtc = LocalToUtc(form.StartDate, form.StartTime, department);
				if (!input.StartsOnUtc.HasValue)
					errors.Add(L("StartInvalid"));
			}
			if (hasEnd)
			{
				input.EndsOnUtc = LocalToUtc(form.EndDate, form.EndTime, department);
				if (!input.EndsOnUtc.HasValue)
					errors.Add(L("EndInvalid"));
			}
			if (!input.ShiftDayId.HasValue && (!hasStart || !hasEnd))
				errors.Add(L("Error.InvalidWindow"));
			if (errors.Count > 0)
				return View(await NewViewAsync(form, errors));

			var outcome = await _vacancies.OpenVacancyAsync(input, Actor, cancellationToken);
			if (!outcome.Succeeded)
				return View(await NewViewAsync(form, new List<string> { ErrorText(outcome.Error) }));
			Flash(L("VacancyOpened"));
			return RedirectToAction(nameof(Details), new { id = outcome.Value.StaffingVacancyId });
		}

		private async Task<VacancyNewView> NewViewAsync(VacancyNewForm form, List<string> errors)
		{
			var department = await DepartmentAsync();
			var model = new VacancyNewView { Form = form ?? new VacancyNewForm(), Errors = errors ?? new List<string>() };
			var now = DateTime.UtcNow;
			List<ShiftDaySchedule> schedules;
			try
			{
				schedules = await _roster.GetSchedulesOverlappingAsync(DepartmentId, now, now.AddDays(ShiftDaysAhead)) ?? new List<ShiftDaySchedule>();
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex,"Shifts callbacks: the shift days could not be listed for a new vacancy.");
				schedules = new List<ShiftDaySchedule>();
			}

			foreach (var schedule in schedules.Where(s => s?.Shift != null && s.Day != null && s.StartsOnUtc > now).OrderBy(s => s.StartsOnUtc).ThenBy(s => s.Shift.Name))
			{
				var selected = model.Form.ShiftDayId == schedule.Day.ShiftDayId;
				var label = schedule.Shift.Name + " — " + FormatWindow(schedule.StartsOnUtc, schedule.EndsOnUtc, department);
				model.ShiftDays.Add(new CallbackChoice(schedule.Day.ShiftDayId.ToString(CultureInfo.InvariantCulture), label, selected));
				if (!selected)
					continue;
				model.ShiftDayLabel = label;
				foreach (var position in (await _positions.GetPositionsAsync(DepartmentId, schedule.Shift.ShiftId) ?? new List<ShiftPosition>())
				         .Where(p => p != null && !p.IsDeleted).OrderBy(p => p.SortOrder).ThenBy(p => p.Name))
					model.Positions.Add(new CallbackChoice(position.ShiftPositionId.ToString(CultureInfo.InvariantCulture), position.Name,
						model.Form.ShiftPositionId == position.ShiftPositionId));
			}
			if (model.Form.ShiftDayId.HasValue && model.ShiftDayLabel == null)
				model.Form.ShiftDayId = null;

			var seats = await SeatsAsync();
			model.Roles = seats.Roles.OrderBy(r => r.Value, StringComparer.CurrentCultureIgnoreCase)
				.Select(r => new CallbackChoice(r.Key.ToString(CultureInfo.InvariantCulture), r.Value, model.Form.RoleId == r.Key)).ToList();
			model.Groups = await GroupChoicesAsync(model.Form.DepartmentGroupId);
			model.Causes = CauseChoices(model.Form.Cause);
			foreach (var person in await _departments.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId))
					model.Members.Add(new CallbackChoice(person.UserId, person.Name, string.Equals(person.UserId, model.Form.ReplacesUserId, StringComparison.OrdinalIgnoreCase)));
			return model;
		}

		// ---------------------------------------------------------------- details and the offer log

		[HttpGet]
		public async Task<IActionResult> Details(int id)
		{
			var detail = _access.CanManageAny ? await _vacancies.GetVacancyAsync(DepartmentId, id, UserId) : null;
			if (detail?.Vacancy == null)
				return NotFound();

			var department = await DepartmentAsync();
			await NamesAsync();
			var vacancy = detail.Vacancy;
			var (shift, seat) = await LabelAsync(vacancy);
			var now = DateTime.UtcNow;
			var model = new VacancyDetailView
			{
				Id = vacancy.StaffingVacancyId,
				ShiftName = shift,
				Seat = seat,
				When = FormatWindow(vacancy.StartsOnUtc, vacancy.EndsOnUtc, department),
				CauseName = EnumText<VacancyCauses>("Cause", vacancy.Cause),
				SourceName = EnumText<VacancySources>("Source", vacancy.Source),
				StatusName = StatusText(vacancy.Status),
				StatusClass = StatusClass(vacancy.Status),
				ReasonName = vacancy.ReasonCode.HasValue ? EnumText<VacancyReasonCodes>("Reason", vacancy.ReasonCode.Value) : null,
				ReplacesName = NameFor(vacancy.ReplacesUserId),
				FilledByName = NameFor(vacancy.FilledByUserId),
				FilledVia = vacancy.FilledVia.HasValue ? EnumText<VacancyFillMethods>("FillMethod", vacancy.FilledVia.Value) : null,
				FilledOn = FormatInstant(vacancy.FilledOn, department),
				CreatedOn = FormatInstant(vacancy.CreatedOn, department),
				UnfilledNotifiedOn = FormatInstant(vacancy.UnfilledNotifiedOn, department),
				CanStart = vacancy.Status == (int)VacancyStatuses.Open && vacancy.StartsOnUtc > now,
				CanStop = vacancy.Status == (int)VacancyStatuses.Offering && detail.RunningCampaign != null,
				CanFill = vacancy.IsOpen,
				CanCancel = vacancy.IsOpen,
				CanVerify = _access.CanManageDepartment,
				CanStartRanked = CanRunRanked && vacancy.Status == (int)VacancyStatuses.Open && vacancy.StartsOnUtc > now,
				// An unfilled seat until it ends: open, or expired at its start by the sweep (then a holdover only).
				CanForceHire = CanForceHireAny && (vacancy.IsOpen || vacancy.Status == (int)VacancyStatuses.Expired) && vacancy.EndsOnUtc > now,
				TamperedCount = detail.TamperedSequences?.Count ?? 0,
				ChainVerified = detail.Chain?.Verified == true,
				ChainBroken = detail.Chain?.IsBroken == true,
				ChainSequence = detail.Chain?.Sequence ?? 0,
				ChainVerifiedOn = FormatInstant(detail.Chain?.VerifiedOn, department)
			};

			// Workforce Pro SM6: the replay link when the vacancy has ranking snapshots and the member may read lists.
			if (_hiringAccess?.CanView == true)
			{
				try
				{
					var snapshots = await _hiring.GetSnapshotsForVacancyAsync(DepartmentId, vacancy.StaffingVacancyId, UserId);
					model.HasSnapshots = snapshots.Succeeded && snapshots.Value != null && snapshots.Value.Count > 0;
				}
				catch (Exception ex)
				{
					Resgrid.Framework.Logging.LogException(ex, "Shifts callbacks: a vacancy's ranking snapshots could not be read.");
				}
			}
			if (detail.Campaigns.Any(c => c.CallbackListId.HasValue) || detail.Offers.Any(o => o.CallbackListId.HasValue))
				await ListNamesAsync();

			foreach (var c in detail.Campaigns)
			{
				var ranked = c.Mode == (int)VacancyCampaignModes.Ranked || c.Mode == (int)VacancyCampaignModes.Posting;
				model.Campaigns.Add(new CampaignRow
				{
					ModeName = Enum.IsDefined(typeof(VacancyCampaignModes), c.Mode) ? H("Mode." + (VacancyCampaignModes)c.Mode) : string.Empty,
					IsRanked = ranked,
					ListName = ranked ? ListName(c.CallbackListId) : string.Empty,
					FillKindName = ranked && Enum.IsDefined(typeof(CallbackFillKinds), c.FillKind) && c.FillKind != 0 ? H("FillKind." + (CallbackFillKinds)c.FillKind) : string.Empty,
					PostingCloses = c.Mode == (int)VacancyCampaignModes.Posting ? FormatInstant(c.PostingClosesOnUtc, department) : string.Empty,
					IsBatch = !string.IsNullOrWhiteSpace(c.BatchKey),
					Id = c.VacancyCampaignId,
					StatusName = EnumText<VacancyCampaignStatuses>("CampaignStatus", c.Status),
					StatusClass = CampaignStatusClass(c.Status),
					Channels = ChannelsText(c.Channels),
					Waves = L("WaveProgress", c.CurrentWave, c.WaveSize == 0 ? L("WaveSizeAll") : c.WaveSize.ToString(CultureInfo.CurrentCulture), c.WaveMinutes),
					OfferMinutes = c.OfferMinutes,
					RespectQuietHours = c.RespectQuietHours,
					Started = FormatInstant(c.StartedOn, department),
					StartedBy = NameFor(c.StartedByUserId),
					Ended = FormatInstant(c.EndedOn, department),
					EndReason = c.ReasonCode.HasValue ? EnumText<VacancyReasonCodes>("Reason", c.ReasonCode.Value) : null,
					PushesSent = c.PushesSent,
					SmsSent = c.SmsSent,
					VoiceCalls = c.VoiceCalls,
					EmailsSent = c.EmailsSent,
					SmsCap = c.SmsCap.HasValue && c.SmsCap.Value > 0 ? c.SmsCap.Value.ToString(CultureInfo.CurrentCulture) : L("NoCap"),
					VoiceCap = c.VoiceCap.HasValue && c.VoiceCap.Value > 0 ? c.VoiceCap.Value.ToString(CultureInfo.CurrentCulture) : L("NoCap"),
					NextWave = c.IsRunning ? FormatInstant(c.NextWaveOnUtc, department) : string.Empty
				});
			}

			foreach (var o in detail.Offers)
			{
				model.Offers.Add(new OfferRow
				{
					CampaignId = o.VacancyCampaignId,
					Member = NameFor(o.UserId),
					Wave = o.Wave,
					ListPosition = o.ListPosition,
					ListRank = o.ListRank.HasValue ? H("ListRankOn", o.ListRank.Value, ListName(o.CallbackListId)) : string.Empty,
					StatusName = EnumText<VacancyOfferStatuses>("OfferStatus", o.Status),
					StatusClass = OfferStatusClass(o.Status),
					SkipReason = o.SkipReason != (int)VacancySkipReasons.None ? EnumText<VacancySkipReasons>("Skip", o.SkipReason) : string.Empty,
					Channels = o.ChannelsSent != 0 ? ChannelsText(o.ChannelsSent) : string.Empty,
					Sent = FormatInstant(o.SentOn, department),
					Expires = FormatInstant(o.ExpiresOn, department),
					Responded = FormatInstant(o.RespondedOn, department),
					ResponseChannel = o.ResponseChannel.HasValue ? EnumText<OutreachResponseChannels>("Response", o.ResponseChannel.Value) : string.Empty
				});
			}

			var tampered = new HashSet<long>(detail.TamperedSequences ?? new List<long>());
			foreach (var e in detail.Log)
				model.Log.Add(LogRowFor(e, tampered.Contains(e.Sequence), department));
			return View(model);
		}

		private LogRow LogRowFor(VacancyOfferEvent e, bool tampered, Department department) => new LogRow
		{
			Sequence = e.Sequence,
			When = FormatInstant(e.OccurredUtc, department),
			Action = EnumText<VacancyOfferActions>("Action", e.Action),
			Member = NameFor(e.UserId),
			Channel = ChannelText(e),
			Wave = e.Wave.HasValue ? (e.ListPosition.HasValue ? L("WavePosition", e.Wave.Value, e.ListPosition.Value) : e.Wave.Value.ToString(CultureInfo.CurrentCulture)) : string.Empty,
			Reason = ReasonText(e),
			Actor = string.IsNullOrWhiteSpace(e.ActorUserId) ? L("SystemActor") : NameFor(e.ActorUserId),
			Hash = string.IsNullOrEmpty(e.Hash) ? string.Empty : e.Hash.Substring(0, Math.Min(12, e.Hash.Length)),
			Tampered = tampered
		};

		/// <summary>Offer and campaign rows carry <see cref="OutreachChannels"/> flags; answers carry the <see cref="OutreachResponseChannels"/> value.</summary>
		private string ChannelText(VacancyOfferEvent e)
		{
			if (!e.Channel.HasValue)
				return string.Empty;
			switch ((VacancyOfferActions)e.Action)
			{
				case VacancyOfferActions.Accepted:
				case VacancyOfferActions.Declined:
				case VacancyOfferActions.TooLate:
				case VacancyOfferActions.Bid:
					return EnumText<OutreachResponseChannels>("Response", e.Channel.Value);
				default:
					return ChannelsText(e.Channel.Value);
			}
		}

		/// <summary>The reason code of a log row: a skip reason, a campaign end status, or a vacancy reason code, by action.</summary>
		private string ReasonText(VacancyOfferEvent e)
		{
			if (!e.ReasonCode.HasValue)
				return string.Empty;
			switch ((VacancyOfferActions)e.Action)
			{
				case VacancyOfferActions.Skipped:
				case VacancyOfferActions.Bounced:
				case VacancyOfferActions.NotAwarded:
					return EnumText<VacancySkipReasons>("Skip", e.ReasonCode.Value);
				case VacancyOfferActions.CampaignEnded:
					return EnumText<VacancyCampaignStatuses>("CampaignStatus", e.ReasonCode.Value);
				case VacancyOfferActions.ForcedHire:
					return Enum.IsDefined(typeof(CallbackOverrideReasons), e.ReasonCode.Value) ? H("OverrideReason." + (CallbackOverrideReasons)e.ReasonCode.Value) : string.Empty;
				case VacancyOfferActions.Escalated:
					return Enum.IsDefined(typeof(CallbackEscalationModes), e.ReasonCode.Value) ? H("Escalation." + (CallbackEscalationModes)e.ReasonCode.Value) : string.Empty;
				default:
					return EnumText<VacancyReasonCodes>("Reason", e.ReasonCode.Value);
			}
		}

		/// <summary>The vacancy's offer log rows as CSV (read-only evidence: every row with its hashes and whether its own hash still matches).</summary>
		[HttpGet]
		public async Task<IActionResult> LogCsv(int id)
		{
			var detail = _access.CanManageAny ? await _vacancies.GetVacancyAsync(DepartmentId, id, UserId) : null;
			if (detail?.Vacancy == null)
				return NotFound();
			await NamesAsync();
			var tampered = new HashSet<long>(detail.TamperedSequences ?? new List<long>());
			var csv = new StringBuilder();
			csv.AppendLine(string.Join(",", new[] { "Sequence", "OccurredUtc", "Action", "Member", "Channel", "Wave", "ListPosition", "Reason", "Actor", "PreviousHash", "Hash", "RowHashValid" }));
			foreach (var e in detail.Log)
			{
				csv.AppendLine(string.Join(",", new[]
				{
					e.Sequence.ToString(CultureInfo.InvariantCulture),
					e.OccurredUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
					((VacancyOfferActions)e.Action).ToString(),
					NameFor(e.UserId),
					ChannelText(e),
					e.Wave?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
					e.ListPosition?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
					ReasonText(e),
					string.IsNullOrWhiteSpace(e.ActorUserId) ? L("SystemActor") : NameFor(e.ActorUserId),
					e.PreviousHash ?? string.Empty,
					e.Hash ?? string.Empty,
					tampered.Contains(e.Sequence) ? "false" : "true"
				}.Select(Csv)));
			}
			var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
			return File(bytes, "text/csv", string.Format(CultureInfo.InvariantCulture, "vacancy-{0}-offer-log.csv", id));
		}

		/// <summary>One CSV field: quoted when needed, and a leading formula character neutralized (spreadsheet injection).</summary>
		public static string Csv(string value)
		{
			var v = value ?? string.Empty;
			if (v.Length > 0 && "=+-@\t\r".IndexOf(v[0]) >= 0)
				v = "'" + v;
			return v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> VerifyChain(int? id, CancellationToken cancellationToken)
		{
			if (!_access.CanManageDepartment)
				return NotFound();
			var outcome = await _vacancies.VerifyChainAsync(DepartmentId, UserId, cancellationToken);
			if (!outcome.Succeeded)
				Flash(error: ErrorText(outcome.Error));
			else if (outcome.Value.IsBroken)
				Flash(error: L("ChainBrokenAt", outcome.Value.BrokenAtSequence ?? outcome.Value.Sequence));
			else
				Flash(L("ChainIntact", outcome.Value.RowsChecked));
			return id > 0 ? RedirectToAction(nameof(Details), new { id }) : RedirectToAction(nameof(Index));
		}

		// ---------------------------------------------------------------- campaigns

		/// <summary>The mode a start form asks for: <see cref="VacancyCampaignModes.Ranked"/>, Posting, or 0 (first come).</summary>
		private static int RequestedMode(CampaignForm form) =>
			form?.Mode == (int)VacancyCampaignModes.Ranked || form?.Mode == (int)VacancyCampaignModes.Posting ? form.Mode.Value : 0;

		private RankedCampaignRequest RankedRequest(List<int> ids, CampaignForm form, int mode)
		{
			var options = Options(form);
			// Switching modes on the page posts the previous mode's wave size; a ranked start then keeps its own default (one member per wave).
			if (form?.ModeShown != null && form.ModeShown.Value != mode)
				options.WaveSize = null;
			return new RankedCampaignRequest
			{
				DepartmentId = DepartmentId,
				StaffingVacancyIds = ids ?? new List<int>(),
				CallbackListId = form?.ListId > 0 ? form.ListId : null,
				Mode = mode,
				FillKind = form?.FillKind == (int)CallbackFillKinds.Mandatory ? (int)CallbackFillKinds.Mandatory : (int)CallbackFillKinds.Voluntary,
				PostingMinutes = mode == (int)VacancyCampaignModes.Posting ? form?.PostingMinutes : null,
				Options = options
			};
		}

		/// <summary>The delivery fields of the start page from a preview (candidates only when asked: a ranked page fills its own).</summary>
		private void FillDelivery(CampaignStartView model, CampaignPreview preview, Department department, bool candidates)
		{
			if (preview == null)
				return;
			model.Channels = preview.Channels;
			model.ChannelChoices = ChannelChoices(preview.Channels);
			model.WaveSize = preview.WaveSize;
			model.WaveMinutes = preview.WaveMinutes;
			model.OfferMinutes = preview.OfferMinutes;
			model.RespectQuietHours = preview.RespectQuietHours;
			model.Waves = preview.Waves;
			model.FirstWave = FormatInstant(preview.FirstWaveOnUtc, department);
			model.LastWave = FormatInstant(preview.LastWaveOnUtc, department);
			model.EstimatedPushes = preview.EstimatedPushes;
			model.EstimatedSms = preview.EstimatedSms;
			model.EstimatedVoice = preview.EstimatedVoice;
			model.EstimatedEmails = preview.EstimatedEmails;
			model.SmsCap = preview.SmsCap;
			model.VoiceCap = preview.VoiceCap;
			model.MonthlySmsRemaining = preview.MonthlySmsRemaining;
			model.MonthlyVoiceRemaining = preview.MonthlyVoiceRemaining;
			model.SmsCapped = preview.SmsCapped;
			model.VoiceCapped = preview.VoiceCapped;
			model.QuietNow = preview.QuietNow;
			if (!candidates)
				return;
			model.Candidates = preview.Candidates.Select(CandidateRowFor).ToList();
			model.Skipped = preview.Skipped.Select(CandidateRowFor).OrderBy(c => c.SkipReason).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		/// <summary>The delivery fields from the department's settings when there is no preview to show (a ranked start that cannot run).</summary>
		private async Task FillFromPolicyAsync(CampaignStartView model, CampaignForm form)
		{
			var policy = await _vacancies.GetDeliveryPolicyAsync(DepartmentId) ?? new VacancyDeliveryPolicy();
			var channels = form?.Channels != null && form.Channels.Length > 0 ? ChannelsValue(form.Channels) : policy.DefaultChannels;
			model.Channels = channels;
			model.ChannelChoices = ChannelChoices(channels);
			model.WaveSize = form?.WaveSize ?? policy.WaveSize;
			model.WaveMinutes = form?.WaveMinutes ?? policy.WaveMinutes;
			model.OfferMinutes = form?.OfferMinutes ?? policy.OfferMinutes;
			model.RespectQuietHours = form?.RespectQuietHours ?? policy.QuietHoursEnabled;
		}

		/// <summary>The ranked preview on the start page: the list's chain, the ordered members with their list place, skips and the posting close.</summary>
		private async Task FillRankedAsync(CampaignStartView model, CampaignForm form, int mode, RankedCampaignPreview preview, Department department)
		{
			await ListNamesAsync();
			foreach (var link in preview.Chain ?? new List<CallbackList>())
				if (link != null)
					_listNames[link.CallbackListId] = link.Name;
			if (preview.List != null)
				_listNames[preview.List.CallbackListId] = preview.List.Name;

			FillDelivery(model, preview.Delivery, department, false);
			model.Candidates = (preview.Candidates ?? new List<CampaignCandidate>()).Select(CandidateRowFor).ToList();
			model.Skipped = (preview.Skipped ?? new List<CampaignCandidate>()).Select(CandidateRowFor)
				.OrderBy(c => c.SkipReason).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			model.Chain = (preview.Chain ?? new List<CallbackList>()).Where(l => l != null).Select(l => l.Name).ToList();
			model.PostingCloses = preview.PostingClosesOnUtc.HasValue ? FormatInstant(preview.PostingClosesOnUtc, department) : string.Empty;
			model.Mode = preview.Mode == (int)VacancyCampaignModes.Posting ? (int)VacancyCampaignModes.Posting : mode;
			model.ListId = form?.ListId > 0 ? form.ListId : null;
			model.PostingMinutes = form?.PostingMinutes ?? (preview.List == null ? (int?)null : CallbackListPolicy.FromJson(preview.List.Policy).PostingMinutes);
			// A batch starts every seat that has a member to offer, so one empty seat (even the first) does not block the rest.
			model.CanStart = preview.CanStart;
			if (!preview.CanStart)
				model.Error = ErrorText(VacancyErrors.NoCandidates);
			if (model.IsBatch && preview.Seats != null && preview.Seats.Count == model.Seats.Count)
				for (var index = 0; index < model.Seats.Count; index++)
				{
					var offered = preview.Seats[index]?.Candidates?.Count ?? 0;
					model.Seats[index] += " · " + (offered > 0 ? L("TileCandidates") + ": " + offered.ToString(CultureInfo.CurrentCulture) : L("NoCandidatesText"));
				}
		}

		/// <summary>The mode, list and fill kind pickers of the start page (ranked modes only when licensed and seated).</summary>
		private async Task RankedChoicesAsync(CampaignStartView model, CampaignForm form, int mode)
		{
			model.CanRanked = CanRunRanked;
			model.RankedUnavailable = RankedUnavailableText();
			model.Mode = mode;
			model.FillKind = form?.FillKind == (int)CallbackFillKinds.Mandatory ? (int)CallbackFillKinds.Mandatory : (int)CallbackFillKinds.Voluntary;
			model.ListId = form?.ListId > 0 ? form.ListId : model.ListId;
			model.MinPostingMinutes = CallbackListPolicyRules.MinPostingMinutes;
			model.MaxPostingMinutes = CallbackListPolicyRules.MaxPostingMinutes;
			if (!model.IsBatch)
				model.ModeChoices.Add(new CallbackChoice("0", H("Mode.FirstValidAccept"), mode == 0));
			if (model.CanRanked)
			{
				model.ModeChoices.Add(new CallbackChoice(((int)VacancyCampaignModes.Ranked).ToString(CultureInfo.InvariantCulture), H("Mode.Ranked"), mode == (int)VacancyCampaignModes.Ranked));
				model.ModeChoices.Add(new CallbackChoice(((int)VacancyCampaignModes.Posting).ToString(CultureInfo.InvariantCulture), H("Mode.Posting"), mode == (int)VacancyCampaignModes.Posting));
			}
			model.FillKindChoices = new List<CallbackChoice>
			{
				new CallbackChoice(((int)CallbackFillKinds.Voluntary).ToString(CultureInfo.InvariantCulture), H("FillKind.Voluntary"), model.FillKind == (int)CallbackFillKinds.Voluntary),
				new CallbackChoice(((int)CallbackFillKinds.Mandatory).ToString(CultureInfo.InvariantCulture), H("FillKind.Mandatory"), model.FillKind == (int)CallbackFillKinds.Mandatory)
			};
			if (!model.CanRanked)
				return;
			model.ListChoices.Add(new CallbackChoice(string.Empty, H("FirstMatchingList"), !model.ListId.HasValue));
			foreach (var list in (await ListNamesAsync()).OrderBy(l => l.Value, StringComparer.CurrentCultureIgnoreCase))
				model.ListChoices.Add(new CallbackChoice(list.Key.ToString(CultureInfo.InvariantCulture), list.Value, model.ListId == list.Key));
		}

		[HttpGet]
		public async Task<IActionResult> Start(int id, CampaignForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var detail = await _vacancies.GetVacancyAsync(DepartmentId, id, UserId);
			if (detail?.Vacancy == null)
				return NotFound();

			var department = await DepartmentAsync();
			await NamesAsync();
			var (shift, seat) = await LabelAsync(detail.Vacancy);
			var model = new CampaignStartView
			{
				Id = id,
				ShiftName = shift,
				Seat = seat,
				When = FormatWindow(detail.Vacancy.StartsOnUtc, detail.Vacancy.EndsOnUtc, department),
				Ids = new List<int> { id }
			};

			var mode = RequestedMode(form);
			string rankedError = null;
			if (mode != 0 && !CanRunRanked)
			{
				rankedError = RankedUnavailableText();
				if (string.IsNullOrEmpty(rankedError))
					rankedError = HiringErrorText(HiringErrors.Unavailable);
				mode = 0;
			}

			if (mode != 0)
			{
				var ranked = await _vacancies.PreviewRankedCampaignAsync(RankedRequest(model.Ids, form, mode), UserId, cancellationToken);
				if (!ranked.Succeeded && ranked.Error == HiringErrors.Vacancy && ranked.VacancyError != VacancyErrors.NoCandidates &&
				    ranked.VacancyError != VacancyErrors.RosterUnavailable)
				{
					Flash(error: HiringErrorText(ranked));
					return RedirectToAction(nameof(Details), new { id });
				}
				if (ranked.Succeeded && ranked.Value != null)
					await FillRankedAsync(model, form, mode, ranked.Value, department);
				else
				{
					// Nothing to start ranked (no matching list, no candidates): the reason, the settings, no candidates.
					await FillFromPolicyAsync(model, form);
					model.Error = HiringErrorText(ranked);
				}
				await RankedChoicesAsync(model, form, mode);
				return View(model);
			}

			var outcome = await _vacancies.PreviewCampaignAsync(DepartmentId, id, Options(form), UserId, cancellationToken);
			if (!outcome.Succeeded)
			{
				Flash(error: ErrorText(outcome.Error));
				return RedirectToAction(nameof(Details), new { id });
			}

			FillDelivery(model, outcome.Value, department, true);
			model.CanStart = model.Candidates.Count > 0;
			if (model.Candidates.Count == 0)
				model.Error = ErrorText(VacancyErrors.NoCandidates);
			if (!string.IsNullOrEmpty(rankedError))
				model.Error = string.IsNullOrEmpty(model.Error) ? rankedError : rankedError + " " + model.Error;
			await RankedChoicesAsync(model, form, 0);
			return View(model);
		}

		private CandidateRow CandidateRowFor(CampaignCandidate c) => new CandidateRow
		{
			Name = string.IsNullOrWhiteSpace(c.Name) ? NameFor(c.UserId) : c.Name,
			ListPosition = c.ListPosition,
			Wave = c.Wave,
			Channels = c.IsSkipped ? string.Empty : ChannelsText(c.Channels),
			SkipReason = c.IsSkipped ? L("Skip." + c.SkipReason) : c.Bypassed ? H("BypassedLabel") : string.Empty,
			AvailableWholeWindow = c.AvailableWholeWindow,
			InVacancyGroup = c.InVacancyGroup,
			LaborWarning = c.LaborWarning,
			ListName = c.CallbackListId.HasValue ? ListName(c.CallbackListId) : string.Empty,
			ListRank = c.ListRank.HasValue ? c.ListRank.Value.ToString(CultureInfo.CurrentCulture) : string.Empty,
			Bypassed = c.Bypassed
		};

		private static CampaignOptions Options(CampaignForm form) => form == null ? new CampaignOptions() : new CampaignOptions
		{
			Channels = form.Channels == null || form.Channels.Length == 0 ? (int?)null : ChannelsValue(form.Channels),
			WaveSize = form.WaveSize,
			WaveMinutes = form.WaveMinutes,
			OfferMinutes = form.OfferMinutes,
			RespectQuietHours = form.RespectQuietHours
		};

		/// <summary>The query of a start page (single or batch) with the posted settings, to show it again after a refusal.</summary>
		private string StartUrl(string action, IEnumerable<int> ids, CampaignForm form, int mode)
		{
			var query = new List<string>();
			void Add(string name, object value)
			{
				if (value != null)
					query.Add(name + "=" + Uri.EscapeDataString(Convert.ToString(value, CultureInfo.InvariantCulture)));
			}
			foreach (var id in ids ?? Enumerable.Empty<int>())
				Add(action == nameof(Batch) ? "ids" : "id", id);
			Add("Mode", mode);
			Add("ListId", form?.ListId);
			Add("FillKind", form?.FillKind);
			Add("PostingMinutes", form?.PostingMinutes);
			Add("WaveSize", form?.WaveSize);
			Add("WaveMinutes", form?.WaveMinutes);
			Add("OfferMinutes", form?.OfferMinutes);
			if (form?.RespectQuietHours != null)
				Add("RespectQuietHours", form.RespectQuietHours.Value ? "true" : "false");
			foreach (var channel in form?.Channels ?? Array.Empty<int>())
				Add("Channels", channel);
			return Url.Action(action, "ShiftCallbacks", new { area = "User" }) + "?" + string.Join("&", query);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("Start")]
		public async Task<IActionResult> StartPost(int id, CampaignForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();

			var mode = RequestedMode(form);
			if (mode != 0)
			{
				if (!CanRunRanked)
				{
					var refusal = RankedUnavailableText();
					Flash(error: string.IsNullOrEmpty(refusal) ? HiringErrorText(HiringErrors.Unavailable) : refusal);
					return RedirectToAction(nameof(Start), new { id });
				}
				var ranked = await _vacancies.StartRankedCampaignAsync(RankedRequest(new List<int> { id }, form, mode), Actor, cancellationToken);
				if (!ranked.Succeeded)
				{
					Flash(error: HiringErrorText(ranked));
					return ranked.Error == HiringErrors.Vacancy && ranked.VacancyError != VacancyErrors.NoCandidates && ranked.VacancyError != VacancyErrors.RosterUnavailable
						? RedirectToAction(nameof(Details), new { id })
						: Redirect(StartUrl(nameof(Start), new[] { id }, form, mode));
				}
				Flash(mode == (int)VacancyCampaignModes.Posting ? H("PostingStarted") : H("RankedStarted"));
				return RedirectToAction(nameof(Details), new { id });
			}

			var outcome = await _vacancies.StartCampaignAsync(DepartmentId, id, Options(form), Actor, cancellationToken);
			if (!outcome.Succeeded)
			{
				Flash(error: ErrorText(outcome.Error));
				return outcome.Error == VacancyErrors.NoCandidates || outcome.Error == VacancyErrors.RosterUnavailable
					? RedirectToAction(nameof(Start), new { id, waveSize = form?.WaveSize, waveMinutes = form?.WaveMinutes, offerMinutes = form?.OfferMinutes, respectQuietHours = form?.RespectQuietHours })
					: RedirectToAction(nameof(Details), new { id });
			}
			Flash(L("CampaignStarted"));
			return RedirectToAction(nameof(Details), new { id });
		}

		// ---------------------------------------------------------------- multi-vacancy batches (Workforce Pro SM6)

		private static List<int> BatchIds(IEnumerable<int> ids) => (ids ?? Enumerable.Empty<int>()).Where(i => i > 0).Distinct().ToList();

		/// <summary>Several open vacancies offered together in list order: each member hears once and picks one seat.</summary>
		[HttpGet]
		public async Task<IActionResult> Batch(int[] ids, CampaignForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var chosen = BatchIds(ids);
			if (chosen.Count == 0)
			{
				Flash(error: H("BatchNoneSelected"));
				return RedirectToAction(nameof(Index));
			}
			if (chosen.Count > MaxBatchVacancies)
			{
				Flash(error: H("BatchTooMany", MaxBatchVacancies));
				return RedirectToAction(nameof(Index));
			}
			if (!CanRunRanked)
			{
				var refusal = RankedUnavailableText();
				Flash(error: string.IsNullOrEmpty(refusal) ? HiringErrorText(HiringErrors.Unavailable) : refusal);
				return RedirectToAction(nameof(Index));
			}
			if (chosen.Count == 1)
				return RedirectToAction(nameof(Start), new { id = chosen[0], mode = (int)VacancyCampaignModes.Ranked });

			var department = await DepartmentAsync();
			await NamesAsync();
			var model = new CampaignStartView { Id = chosen[0], Ids = chosen };
			foreach (var vacancyId in chosen)
			{
				var detail = await _vacancies.GetVacancyAsync(DepartmentId, vacancyId, UserId);
				if (detail?.Vacancy == null)
					return NotFound();
				var (shift, seat) = await LabelAsync(detail.Vacancy);
				model.Seats.Add(shift + " · " + seat + " · " + FormatWindow(detail.Vacancy.StartsOnUtc, detail.Vacancy.EndsOnUtc, department));
			}
			model.ShiftName = H("BatchSeats", chosen.Count);
			model.Seat = string.Empty;
			model.When = string.Empty;

			var mode = RequestedMode(form);
			if (mode == 0)
				mode = (int)VacancyCampaignModes.Ranked;
			var ranked = await _vacancies.PreviewRankedCampaignAsync(RankedRequest(chosen, form, mode), UserId, cancellationToken);
			if (ranked.Succeeded && ranked.Value != null)
				await FillRankedAsync(model, form, mode, ranked.Value, department);
			else
			{
				await FillFromPolicyAsync(model, form);
				model.Error = HiringErrorText(ranked);
			}
			await RankedChoicesAsync(model, form, mode);
			return View("Start", model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("Batch")]
		public async Task<IActionResult> BatchPost(int[] ids, CampaignForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var chosen = BatchIds(ids);
			var mode = RequestedMode(form);
			if (mode == 0)
				mode = (int)VacancyCampaignModes.Ranked;
			if (chosen.Count < 2 || chosen.Count > MaxBatchVacancies || !CanRunRanked)
			{
				Flash(error: chosen.Count == 0 ? H("BatchNoneSelected") : chosen.Count > MaxBatchVacancies ? H("BatchTooMany", MaxBatchVacancies)
					: !CanRunRanked ? (string.IsNullOrEmpty(RankedUnavailableText()) ? HiringErrorText(HiringErrors.Unavailable) : RankedUnavailableText())
					: H("BatchNoneSelected"));
				return RedirectToAction(nameof(Index));
			}

			var outcome = await _vacancies.StartRankedCampaignAsync(RankedRequest(chosen, form, mode), Actor, cancellationToken);
			if (!outcome.Succeeded)
			{
				Flash(error: HiringErrorText(outcome));
				return outcome.Error == HiringErrors.Vacancy && outcome.VacancyError != VacancyErrors.NoCandidates && outcome.VacancyError != VacancyErrors.RosterUnavailable
					? RedirectToAction(nameof(Index))
					: Redirect(StartUrl(nameof(Batch), chosen, form, mode));
			}
			Flash(H("BatchStarted", outcome.Value?.Count ?? 0));
			return RedirectToAction(nameof(Index));
		}

		// ---------------------------------------------------------------- forced hire (Workforce Pro SM6)

		private ForcedHireRequest ForcedRequest(int id, ForceHireForm form, string laborReason = null) => new ForcedHireRequest
		{
			DepartmentId = DepartmentId,
			StaffingVacancyId = id,
			CallbackListId = form?.ListId > 0 ? form.ListId : null,
			ChosenUserId = string.IsNullOrWhiteSpace(form?.ChosenUserId) ? null : form.ChosenUserId.Trim(),
			OverrideReason = form?.OverrideReason ?? 0,
			LaborRuleReason = string.IsNullOrWhiteSpace(laborReason) ? null : laborReason.Trim(),
			IsHoldover = form?.Holdover == true,
			ExpectedUserId = string.IsNullOrWhiteSpace(form?.ExpectedUserId) ? null : form.ExpectedUserId.Trim()
		};

		/// <summary>The forced hire confirmation: the mandatory list's next member, who is passed over and why, and an optional other member with a reason.</summary>
		[HttpGet]
		public async Task<IActionResult> ForceHire(int id, ForceHireForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			if (!CanForceHireAny)
			{
				var refusal = RankedUnavailableText();
				Flash(error: !string.IsNullOrEmpty(refusal) ? refusal
					: HiringErrorText(_hiringAccess?.Offered == true ? HiringErrors.NotAllowed : HiringErrors.Unavailable));
				return RedirectToAction(nameof(Details), new { id });
			}
			var detail = await _vacancies.GetVacancyAsync(DepartmentId, id, UserId);
			if (detail?.Vacancy == null)
				return NotFound();

			form ??= new ForceHireForm();
			// A seat the start-time sweep expired unfilled can still be held over until it ends: the page offers only that.
			var holdoverOnly = detail.Vacancy.Status == (int)VacancyStatuses.Expired;
			if (holdoverOnly)
				form.Holdover = true;
			var department = await DepartmentAsync();
			await NamesAsync();
			await ListNamesAsync();
			var next = await _vacancies.PreviewForcedHireAsync(ForcedRequest(id, new ForceHireForm { ListId = form.ListId, Holdover = form.Holdover }), UserId, cancellationToken);
			// The chosen (or first) list has nobody to assign, or does not cover the seat: the page stays with the list picker so another list can
			// be chosen, and confirmation is off. Access and seat-state refusals leave the page.
			var listRefusal = !next.Succeeded && (next.Error == HiringErrors.NoCandidates || next.Error == HiringErrors.NotFound || next.Error == HiringErrors.ListMismatch ||
			                                      (next.Error == HiringErrors.Vacancy && next.VacancyError == VacancyErrors.RosterUnavailable));
			if ((!next.Succeeded || next.Value == null) && !listRefusal)
			{
				Flash(error: HiringErrorText(next));
				return RedirectToAction(nameof(Details), new { id });
			}

			var (shift, seat) = await LabelAsync(detail.Vacancy);
			var preview = next.Succeeded ? next.Value : null;
			var listId = preview == null ? form.ListId
				: preview.CallbackListId > 0 ? preview.CallbackListId : preview.PassedOver.Select(p => p.CallbackListId).FirstOrDefault(l => l.HasValue) ?? form.ListId;
			var model = new ForceHireView
			{
				Id = id,
				ShiftName = shift,
				Seat = seat,
				When = FormatWindow(detail.Vacancy.StartsOnUtc, detail.Vacancy.EndsOnUtc, department),
				Form = form,
				ListName = listId.HasValue ? ListName(listId) : string.Empty,
				NextUserId = preview?.UserId,
				NextName = preview == null ? string.Empty : string.IsNullOrWhiteSpace(preview.Name) ? NameFor(preview.UserId) : preview.Name,
				NextPosition = preview?.ListPosition ?? 0,
				PassedOver = (preview?.PassedOver ?? new List<CampaignCandidate>()).Select(CandidateRowFor).ToList(),
				OverrideReasons = Enum.GetValues(typeof(CallbackOverrideReasons)).Cast<CallbackOverrideReasons>().Where(r => r != CallbackOverrideReasons.None)
					.Select(r => new CallbackChoice(((int)r).ToString(CultureInfo.InvariantCulture), H("OverrideReason." + r), form.OverrideReason == (int)r)).ToList(),
				Error = preview == null ? HiringErrorText(next) : null,
				HoldoverOnly = holdoverOnly
			};
			model.Lists.Add(new CallbackChoice(string.Empty, H("FirstMandatoryList"), !(form.ListId > 0)));
			foreach (var list in _listNames.OrderBy(l => l.Value, StringComparer.CurrentCultureIgnoreCase))
				model.Lists.Add(new CallbackChoice(list.Key.ToString(CultureInfo.InvariantCulture), list.Value, form.ListId == list.Key));
			foreach (var person in await _departments.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId) && !string.Equals(person.UserId, detail.Vacancy.ReplacesUserId, StringComparison.OrdinalIgnoreCase))
					model.Members.Add(new CallbackChoice(person.UserId, person.Name, string.Equals(person.UserId, form.ChosenUserId, StringComparison.OrdinalIgnoreCase)));

			var chosen = string.IsNullOrWhiteSpace(form.ChosenUserId) ? null : form.ChosenUserId.Trim();
			if (chosen != null && (preview == null || !string.Equals(chosen, preview.UserId, StringComparison.OrdinalIgnoreCase)))
			{
				// A preview only: a placeholder reason lets it show who would be bypassed; the reason is required when confirming.
				var probe = new ForceHireForm { ListId = form.ListId, ChosenUserId = chosen, Holdover = form.Holdover,
					OverrideReason = form.OverrideReason > 0 ? form.OverrideReason : (int)CallbackOverrideReasons.Other };
				var other = await _vacancies.PreviewForcedHireAsync(ForcedRequest(id, probe), UserId, cancellationToken);
				model.HasChosen = true;
				if (other.Succeeded && other.Value != null)
				{
					model.ChosenName = string.IsNullOrWhiteSpace(other.Value.Name) ? NameFor(other.Value.UserId) : other.Value.Name;
					model.ChosenPosition = other.Value.ListPosition;
					model.ChosenPassedOver = other.Value.PassedOver.Select(CandidateRowFor).ToList();
				}
				else
				{
					model.ChosenName = NameFor(chosen);
					model.ChosenError = HiringErrorText(other);
				}
			}
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("ForceHire")]
		public async Task<IActionResult> ForceHirePost(int id, ForceHireForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			if (!CanForceHireAny)
			{
				Flash(error: HiringErrorText(_hiringAccess?.Offered == true ? HiringErrors.NotAllowed : HiringErrors.Unavailable));
				return RedirectToAction(nameof(Details), new { id });
			}
			form ??= new ForceHireForm();
			if (!string.IsNullOrWhiteSpace(form.ChosenUserId) && form.OverrideReason <= 0)
			{
				// Choosing a member other than the next needs a reason; the service refuses without one when anyone is bypassed.
				var next = await _vacancies.PreviewForcedHireAsync(ForcedRequest(id, new ForceHireForm { ListId = form.ListId, Holdover = form.Holdover }), UserId, cancellationToken);
				if (!next.Succeeded || next.Value == null || !string.Equals(next.Value.UserId, form.ChosenUserId.Trim(), StringComparison.OrdinalIgnoreCase))
				{
					Flash(error: HiringErrorText(HiringErrors.InvalidReason));
					return RedirectToAction(nameof(ForceHire), new { id, form.ListId, form.ChosenUserId, form.Holdover });
				}
			}

			var laborReason = Request != null && Request.HasFormContentType ? Request.Form[LaborRuleFormat.ReasonField].ToString() : null;
			var outcome = await _vacancies.ForceHireAsync(ForcedRequest(id, form, laborReason), Actor, cancellationToken);
			if (outcome.Succeeded && outcome.Value != null)
			{
				await NamesAsync();
				Flash(H("ForceHired", string.IsNullOrWhiteSpace(outcome.Value.Name) ? NameFor(outcome.Value.UserId) : outcome.Value.Name));
				return RedirectToAction(nameof(Details), new { id });
			}

			if (outcome.Error == HiringErrors.Vacancy && (outcome.VacancyError == VacancyErrors.LaborRuleReasonRequired || outcome.VacancyError == VacancyErrors.LaborRuleBlocked) &&
			    outcome.LaborGate != null)
			{
				// The SM4 labor rule check page: the findings, then a reason that posts the forced hire again, or the refusal.
				var names = await NamesAsync();
				var clock = Resgrid.Model.LaborRules.LaborRuleClock.For(await DepartmentAsync());
				var gate = outcome.LaborGate;
				return View("LaborRuleConfirm", new LaborRuleConfirmView
				{
					Controller = "ShiftCallbacks",
					Action = "ForceHire",
					Fields = new List<KeyValuePair<string, string>>
					{
						new KeyValuePair<string, string>("id", id.ToString(CultureInfo.InvariantCulture)),
						new KeyValuePair<string, string>("ListId", form.ListId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
						new KeyValuePair<string, string>("ChosenUserId", form.ChosenUserId ?? string.Empty),
						new KeyValuePair<string, string>("OverrideReason", form.OverrideReason.ToString(CultureInfo.InvariantCulture)),
						new KeyValuePair<string, string>("Holdover", form.Holdover ? "true" : "false"),
						// The member this confirmation is for: the reposted hire still refuses if the list now picks someone else.
						new KeyValuePair<string, string>("ExpectedUserId", form.ExpectedUserId ?? string.Empty)
					},
					Findings = LaborRuleFormat.Findings(gate, u => names.TryGetValue(u ?? string.Empty, out var n) ? n : u, clock),
					Outcome = gate.Outcome,
					IsOverride = gate.Items.Any(i => i.Result != null && i.Result.IsBlocked && i.CanOverride),
					CancelUrl = Url.Action(nameof(ForceHire), new { id, form.ListId, form.ChosenUserId, form.OverrideReason, form.Holdover }),
					Reason = gate.Reason
				});
			}

			if (outcome.Error == HiringErrors.Conflict)
			{
				// The list now picks someone other than the member the confirmation showed: nobody was assigned; show the new pick to confirm.
				Flash(error: H("ForceHireNextChanged"));
				return RedirectToAction(nameof(ForceHire), new { id, form.ListId, form.ChosenUserId, form.OverrideReason, form.Holdover });
			}
			Flash(error: HiringErrorText(outcome));
			return outcome.Error == HiringErrors.InvalidReason || outcome.Error == HiringErrors.InvalidMember || outcome.Error == HiringErrors.ListMismatch ||
			       outcome.Error == HiringErrors.NoCandidates
				? RedirectToAction(nameof(ForceHire), new { id, form.ListId, form.ChosenUserId, form.OverrideReason, form.Holdover })
				: RedirectToAction(nameof(Details), new { id });
		}

		[HttpGet]
		public async Task<IActionResult> Stop(int id)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var detail = await _vacancies.GetVacancyAsync(DepartmentId, id, UserId);
			if (detail?.Vacancy == null || detail.RunningCampaign == null)
				return NotFound();
			return View("Reason", await ReasonViewAsync(detail.Vacancy, nameof(Stop), L("StopTitle"), L("StopPrompt"), false));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("Stop")]
		public async Task<IActionResult> StopPost(int id, int reason, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var outcome = await _vacancies.StopCampaignAsync(DepartmentId, id, (VacancyReasonCodes)reason, Actor, cancellationToken);
			if (outcome.Succeeded)
				Flash(L("CampaignStopped"));
			else
				Flash(error: ErrorText(outcome.Error));
			return RedirectToAction(nameof(Details), new { id });
		}

		// ---------------------------------------------------------------- cancel and fill by hand

		[HttpGet]
		public async Task<IActionResult> Cancel(int id)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var detail = await _vacancies.GetVacancyAsync(DepartmentId, id, UserId);
			if (detail?.Vacancy == null || !detail.Vacancy.IsOpen)
				return NotFound();
			return View("Reason", await ReasonViewAsync(detail.Vacancy, nameof(Cancel), L("CancelTitle"), L("CancelPrompt"), true));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("Cancel")]
		public async Task<IActionResult> CancelPost(int id, int reason, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var outcome = await _vacancies.CancelVacancyAsync(DepartmentId, id, (VacancyReasonCodes)reason, Actor, cancellationToken);
			if (outcome.Succeeded)
				Flash(L("VacancyCancelled"));
			else
				Flash(error: ErrorText(outcome.Error));
			return RedirectToAction(nameof(Details), new { id });
		}

		private async Task<ReasonView> ReasonViewAsync(StaffingVacancy vacancy, string action, string title, string prompt, bool required)
		{
			var department = await DepartmentAsync();
			var (shift, seat) = await LabelAsync(vacancy);
			return new ReasonView
			{
				Id = vacancy.StaffingVacancyId,
				Action = action,
				Title = title,
				Prompt = prompt,
				Summary = shift + " · " + seat + " · " + FormatWindow(vacancy.StartsOnUtc, vacancy.EndsOnUtc, department),
				ReasonRequired = required,
				Reasons = ReasonChoices(!required)
			};
		}

		[HttpGet]
		public async Task<IActionResult> Fill(int id)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var detail = await _vacancies.GetVacancyAsync(DepartmentId, id, UserId);
			if (detail?.Vacancy == null || !detail.Vacancy.IsOpen)
				return NotFound();

			var department = await DepartmentAsync();
			var (shift, seat) = await LabelAsync(detail.Vacancy);
			var model = new FillView
			{
				Id = id,
				ShiftName = shift,
				Seat = seat,
				When = FormatWindow(detail.Vacancy.StartsOnUtc, detail.Vacancy.EndsOnUtc, department),
				Reasons = ReasonChoices(false)
			};
			foreach (var person in await _departments.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId) &&
				    !string.Equals(person.UserId, detail.Vacancy.ReplacesUserId, StringComparison.OrdinalIgnoreCase))
					model.Members.Add(new CallbackChoice(person.UserId, person.Name));
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("Fill")]
		public async Task<IActionResult> FillPost(int id, string memberUserId, int reason, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
			var laborReason = Request != null && Request.HasFormContentType ? Request.Form[LaborRuleFormat.ReasonField].ToString() : null;
			var outcome = await _vacancies.FillVacancyAsync(DepartmentId, id, memberUserId, (VacancyReasonCodes)reason,
				string.IsNullOrWhiteSpace(laborReason) ? null : laborReason.Trim(), Actor, cancellationToken);
			if (outcome.Succeeded)
			{
				await NamesAsync();
				Flash(L("VacancyFilled", NameFor(outcome.Value.FilledByUserId ?? memberUserId)));
				return RedirectToAction(nameof(Details), new { id });
			}

			if ((outcome.Error == VacancyErrors.LaborRuleReasonRequired || outcome.Error == VacancyErrors.LaborRuleBlocked) && outcome.LaborGate != null)
			{
				// The SM4 labor rule check page: the findings, then a reason that posts the fill again, or the refusal.
				var names = await NamesAsync();
				var clock = Resgrid.Model.LaborRules.LaborRuleClock.For(await DepartmentAsync());
				var gate = outcome.LaborGate;
				return View("LaborRuleConfirm", new LaborRuleConfirmView
				{
					Controller = "ShiftCallbacks",
					Action = "Fill",
					Fields = new List<KeyValuePair<string, string>>
					{
						new KeyValuePair<string, string>("id", id.ToString(CultureInfo.InvariantCulture)),
						new KeyValuePair<string, string>("memberUserId", memberUserId ?? string.Empty),
						new KeyValuePair<string, string>("reason", reason.ToString(CultureInfo.InvariantCulture))
					},
					Findings = LaborRuleFormat.Findings(gate, u => names.TryGetValue(u ?? string.Empty, out var n) ? n : u, clock),
					Outcome = gate.Outcome,
					IsOverride = gate.Items.Any(i => i.Result != null && i.Result.IsBlocked && i.CanOverride),
					CancelUrl = Url.Action(nameof(Details), new { id }),
					Reason = gate.Reason
				});
			}

			Flash(error: ErrorText(outcome.Error));
			return outcome.Error == VacancyErrors.NotOpen || outcome.Error == VacancyErrors.NotFound
				? RedirectToAction(nameof(Details), new { id })
				: RedirectToAction(nameof(Fill), new { id });
		}

		// ---------------------------------------------------------------- my offers

		/// <summary>One of the member's offers (posting: the close and whether they already bid).</summary>
		private async Task<MyOfferRow> OfferRowAsync(MyVacancyOffer offer, VacancyCampaign campaign, Department department)
		{
			var (shift, seat) = await LabelAsync(offer.Vacancy);
			var posting = campaign?.Mode == (int)VacancyCampaignModes.Posting;
			return new MyOfferRow
			{
				OfferId = offer.Offer.VacancyOfferId,
				ShiftName = shift,
				Seat = seat,
				When = FormatWindow(offer.Vacancy.StartsOnUtc, offer.Vacancy.EndsOnUtc, department),
				Expires = FormatInstant(offer.Offer.ExpiresOn, department),
				IsPosting = posting,
				PostingCloses = posting && campaign.PostingClosesOnUtc.HasValue ? FormatInstant(campaign.PostingClosesOnUtc, department) : string.Empty,
				HasBid = offer.Offer.Status == (int)VacancyOfferStatuses.Bid
			};
		}

		[HttpGet]
		public async Task<IActionResult> MyOffers()
		{
			var department = await DepartmentAsync();
			var model = new MyOffersView { ListsOffered = _hiringAccess.Offered && _hiringAccess.IsMember };
			var seen = new HashSet<int>();
			var batches = new HashSet<string>(StringComparer.Ordinal);
			foreach (var offer in await _vacancies.GetMyOffersAsync(DepartmentId, UserId) ?? new List<MyVacancyOffer>())
			{
				if (offer?.Offer == null || offer.Vacancy == null || !seen.Add(offer.Offer.VacancyOfferId))
					continue;
				var campaign = offer.Campaign;
				if (string.IsNullOrWhiteSpace(campaign?.BatchKey))
				{
					model.Offers.Add(await OfferRowAsync(offer, campaign, department));
					continue;
				}

				// Workforce Pro SM6 multi-vacancy batch: every open seat of the batch together; the member picks one.
				if (!batches.Add(campaign.BatchKey))
					continue;
				var batch = new MyOfferBatch { IsPosting = campaign.Mode == (int)VacancyCampaignModes.Posting };
				foreach (var seatOffer in await _vacancies.GetBatchOffersAsync(DepartmentId, campaign.BatchKey, UserId) ?? new List<MyVacancyOffer>())
				{
					if (seatOffer?.Offer == null || seatOffer.Vacancy == null)
						continue;
					seen.Add(seatOffer.Offer.VacancyOfferId);
					batch.Seats.Add(await OfferRowAsync(seatOffer, seatOffer.Campaign, department));
				}
				if (batch.Seats.All(s => s.OfferId != offer.Offer.VacancyOfferId))
					batch.Seats.Insert(0, await OfferRowAsync(offer, campaign, department));
				// A decline answers the seats still unanswered and never withdraws a standing bid: it targets an unbid seat, and there is none to
				// decline when every seat holds a bid.
				batch.DeclineOfferId = batch.Seats.FirstOrDefault(s => !s.HasBid)?.OfferId ?? 0;
				batch.HasBid = batch.Seats.Any(s => s.HasBid);
				if (batch.Seats.Count == 1)
					model.Offers.Add(batch.Seats[0]);
				else
					model.Batches.Add(batch);
			}
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Respond(int id, bool accept, CancellationToken cancellationToken)
		{
			var result = await _vacancies.RespondAsync(DepartmentId, id, UserId, accept, OutreachResponseChannels.Web, cancellationToken)
			             ?? new OfferResponseResult { Outcome = OfferResponseOutcomes.NotFound };
			var text = Lookup("Outcome." + result.Outcome, L("Outcome.NotFound"));
			// Workforce Pro SM6 posting: an accept is a bid; list order awards the seat when bidding closes.
			if (result.Outcome == OfferResponseOutcomes.Filled || result.Outcome == OfferResponseOutcomes.Declined || result.Outcome == OfferResponseOutcomes.BidRecorded)
				Flash(text);
			else
				Flash(error: text);
			return RedirectToAction(nameof(MyOffers));
		}

		// ---------------------------------------------------------------- delivery settings (setting 157)

		[HttpGet]
		public async Task<IActionResult> Delivery()
		{
			if (!_access.CanManageDepartment)
				return NotFound();
			return View(await DeliveryViewAsync(null, null));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("Delivery")]
		public async Task<IActionResult> DeliveryPost(DeliveryForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageDepartment)
				return NotFound();
			form ??= new DeliveryForm();
			var errors = new List<string>();
			var quietStart = ParseMinute(form.QuietStartMinute);
			var quietEnd = ParseMinute(form.QuietEndMinute);
			if (form.QuietHoursEnabled && (!quietStart.HasValue || !quietEnd.HasValue))
				errors.Add(L("QuietHoursInvalid"));
			if (errors.Count > 0)
				return View(await DeliveryViewAsync(form, errors));

			var current = await _vacancies.GetDeliveryPolicyAsync(DepartmentId) ?? new VacancyDeliveryPolicy();
			var policy = new VacancyDeliveryPolicy
			{
				DefaultChannels = ChannelsValue(form.DefaultChannels) | (int)OutreachChannels.Push,
				AllowSms = form.AllowSms,
				AllowVoice = form.AllowVoice,
				WaveSize = form.WaveSize,
				WaveMinutes = form.WaveMinutes,
				OfferMinutes = form.OfferMinutes,
				QuietHoursEnabled = form.QuietHoursEnabled,
				QuietStartMinute = quietStart ?? current.QuietStartMinute,
				QuietEndMinute = quietEnd ?? current.QuietEndMinute,
				CampaignSmsCap = form.CampaignSmsCap,
				CampaignVoiceCap = form.CampaignVoiceCap,
				MonthlySmsCap = form.MonthlySmsCap,
				MonthlyVoiceCap = form.MonthlyVoiceCap,
				OpenFromTimeOff = form.OpenFromTimeOff,
				OpenFromAnalyzer = form.OpenFromAnalyzer,
				BackfillDeployments = form.BackfillDeployments,
				UnfilledAlertHours = form.UnfilledAlertHours
			};
			var outcome = await _vacancies.SaveDeliveryPolicyAsync(DepartmentId, policy, Actor, cancellationToken);
			if (!outcome.Succeeded)
				return View(await DeliveryViewAsync(form, new List<string> { ErrorText(outcome.Error) }));
			Flash(L("DeliverySaved"));
			return RedirectToAction(nameof(Delivery));
		}

		private async Task<DeliveryView> DeliveryViewAsync(DeliveryForm form, List<string> errors)
		{
			var budget = await _vacancies.GetBudgetAsync(DepartmentId, DateTime.UtcNow) ?? new OutreachBudget();
			var policy = budget.Policy ?? await _vacancies.GetDeliveryPolicyAsync(DepartmentId) ?? new VacancyDeliveryPolicy();
			form ??= new DeliveryForm
			{
				AllowSms = policy.AllowSms,
				AllowVoice = policy.AllowVoice,
				WaveSize = policy.WaveSize,
				WaveMinutes = policy.WaveMinutes,
				OfferMinutes = policy.OfferMinutes,
				QuietHoursEnabled = policy.QuietHoursEnabled,
				QuietStartMinute = FormatMinute(policy.QuietStartMinute),
				QuietEndMinute = FormatMinute(policy.QuietEndMinute),
				CampaignSmsCap = policy.CampaignSmsCap,
				CampaignVoiceCap = policy.CampaignVoiceCap,
				MonthlySmsCap = policy.MonthlySmsCap,
				MonthlyVoiceCap = policy.MonthlyVoiceCap,
				OpenFromTimeOff = policy.OpenFromTimeOff,
				OpenFromAnalyzer = policy.OpenFromAnalyzer,
				BackfillDeployments = policy.BackfillDeployments,
				UnfilledAlertHours = policy.UnfilledAlertHours
			};
			var channels = form.DefaultChannels == null ? policy.DefaultChannels : ChannelsValue(form.DefaultChannels) | (int)OutreachChannels.Push;
			return new DeliveryView
			{
				Form = form,
				ChannelChoices = ChannelChoices(channels),
				MonthlySmsUsed = budget.MonthlySmsUsed,
				MonthlyVoiceUsed = budget.MonthlyVoiceUsed,
				MonthlySmsRemaining = budget.MonthlySmsRemaining,
				MonthlyVoiceRemaining = budget.MonthlyVoiceRemaining,
				QuietNow = budget.QuietNow,
				Errors = errors ?? new List<string>()
			};
		}

		// ---------------------------------------------------------------- metrics

		[HttpGet]
		public async Task<IActionResult> Metrics(int days = 30)
		{
			if (!_access.CanManageAny)
				return NotFound();
			days = days == 90 ? 90 : 30;
			var metrics = await _vacancies.GetMetricsAsync(DepartmentId, UserId, days, DateTime.UtcNow) ?? new VacancyMetrics { Days = days };
			var model = new MetricsView
			{
				Days = days,
				Opened = metrics.Opened,
				Filled = metrics.Filled,
				FilledByOffer = metrics.FilledByOffer,
				FilledManually = metrics.FilledManually,
				Expired = metrics.Expired,
				Cancelled = metrics.Cancelled,
				StillOpen = metrics.StillOpen,
				FillRate = metrics.FillRate.HasValue ? metrics.FillRate.Value.ToString("P0", CultureInfo.CurrentCulture) : L("NotApplicable"),
				AverageHoursToFill = metrics.AverageHoursToFill.HasValue ? L("HoursValue", metrics.AverageHoursToFill.Value.ToString("0.#", CultureInfo.CurrentCulture)) : L("NotApplicable"),
				MedianHoursToFill = metrics.MedianHoursToFill.HasValue ? L("HoursValue", metrics.MedianHoursToFill.Value.ToString("0.#", CultureInfo.CurrentCulture)) : L("NotApplicable"),
				OffersPerFill = metrics.OffersPerFill.HasValue ? metrics.OffersPerFill.Value.ToString("0.#", CultureInfo.CurrentCulture) : L("NotApplicable"),
				OffersSent = metrics.OffersSent,
				Accepted = metrics.Accepted,
				Declined = metrics.Declined,
				NoAnswer = metrics.NoAnswer
			};
			foreach (var pair in (metrics.AnswersByChannel ?? new Dictionary<int, int>()).OrderByDescending(p => p.Value))
				model.AnswersByChannel.Add(new KeyValuePair<string, int>(EnumText<OutreachResponseChannels>("Response", pair.Key), pair.Value));
			return View(model);
		}
	}
}
