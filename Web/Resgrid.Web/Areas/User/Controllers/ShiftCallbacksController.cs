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

		private VacancyAccess _access;
		private Department _department;
		private Dictionary<string, string> _names;
		private SeatNames _seats;

		public ShiftCallbacksController(IVacancyService vacancies, IRosterService roster, IShiftsService shifts, IShiftPositionsService positions,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftCallbacks.ShiftCallbacks> text)
		{
			_vacancies = vacancies;
			_roster = roster;
			_shifts = shifts;
			_positions = positions;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_text = text;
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

			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new CallbacksShellView
			{
				CanManage = _access.CanManageAny,
				CanManageDepartment = _access.CanManageDepartment,
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null
			};

			await next();
		}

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

		private static string FormatInstant(DateTime? utc, Department department)
		{
			if (!utc.HasValue || utc.Value == default)
				return string.Empty;
			var local = DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString("ddd", CultureInfo.CurrentCulture) + " " + local.ToString("d", CultureInfo.CurrentCulture) + " " +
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
				Causes = CauseChoices(cause)
			};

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
					IsOpen = vacancy.IsOpen
				});
			}
			return View(model);
		}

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
				TamperedCount = detail.TamperedSequences?.Count ?? 0,
				ChainVerified = detail.Chain?.Verified == true,
				ChainBroken = detail.Chain?.IsBroken == true,
				ChainSequence = detail.Chain?.Sequence ?? 0,
				ChainVerifiedOn = FormatInstant(detail.Chain?.VerifiedOn, department)
			};

			foreach (var c in detail.Campaigns)
			{
				model.Campaigns.Add(new CampaignRow
				{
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
					return EnumText<VacancySkipReasons>("Skip", e.ReasonCode.Value);
				case VacancyOfferActions.CampaignEnded:
					return EnumText<VacancyCampaignStatuses>("CampaignStatus", e.ReasonCode.Value);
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
				When = FormatWindow(detail.Vacancy.StartsOnUtc, detail.Vacancy.EndsOnUtc, department)
			};

			var outcome = await _vacancies.PreviewCampaignAsync(DepartmentId, id, Options(form), UserId, cancellationToken);
			if (!outcome.Succeeded)
			{
				Flash(error: ErrorText(outcome.Error));
				return RedirectToAction(nameof(Details), new { id });
			}

			var preview = outcome.Value;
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
			model.Candidates = preview.Candidates.Select(CandidateRowFor).ToList();
			model.Skipped = preview.Skipped.Select(CandidateRowFor).OrderBy(c => c.SkipReason).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			if (model.Candidates.Count == 0)
				model.Error = ErrorText(VacancyErrors.NoCandidates);
			return View(model);
		}

		private CandidateRow CandidateRowFor(CampaignCandidate c) => new CandidateRow
		{
			Name = string.IsNullOrWhiteSpace(c.Name) ? NameFor(c.UserId) : c.Name,
			ListPosition = c.ListPosition,
			Wave = c.Wave,
			Channels = c.IsSkipped ? string.Empty : ChannelsText(c.Channels),
			SkipReason = c.IsSkipped ? L("Skip." + c.SkipReason) : string.Empty,
			AvailableWholeWindow = c.AvailableWholeWindow,
			InVacancyGroup = c.InVacancyGroup,
			LaborWarning = c.LaborWarning
		};

		private static CampaignOptions Options(CampaignForm form) => form == null ? new CampaignOptions() : new CampaignOptions
		{
			Channels = form.Channels == null || form.Channels.Length == 0 ? (int?)null : ChannelsValue(form.Channels),
			WaveSize = form.WaveSize,
			WaveMinutes = form.WaveMinutes,
			OfferMinutes = form.OfferMinutes,
			RespectQuietHours = form.RespectQuietHours
		};

		[HttpPost]
		[ValidateAntiForgeryToken]
		[ActionName("Start")]
		public async Task<IActionResult> StartPost(int id, CampaignForm form, CancellationToken cancellationToken)
		{
			if (!_access.CanManageAny)
				return NotFound();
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

		[HttpGet]
		public async Task<IActionResult> MyOffers()
		{
			var department = await DepartmentAsync();
			var model = new MyOffersView();
			foreach (var offer in await _vacancies.GetMyOffersAsync(DepartmentId, UserId) ?? new List<MyVacancyOffer>())
			{
				if (offer?.Offer == null || offer.Vacancy == null)
					continue;
				var (shift, seat) = await LabelAsync(offer.Vacancy);
				model.Offers.Add(new MyOfferRow
				{
					OfferId = offer.Offer.VacancyOfferId,
					ShiftName = shift,
					Seat = seat,
					When = FormatWindow(offer.Vacancy.StartsOnUtc, offer.Vacancy.EndsOnUtc, department),
					Expires = FormatInstant(offer.Offer.ExpiresOn, department)
				});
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
			if (result.Outcome == OfferResponseOutcomes.Filled || result.Outcome == OfferResponseOutcomes.Declined)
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
