using System;
using System.Collections.Generic;
using System.Globalization;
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
using Resgrid.Model.Availability;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftAvailability;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Availability (Shifts SM4, shifts plan §4.3, §4.6, SF-35; free): my availability and stand-by windows with an optional staffing
	/// level and the conversion of my Staffing Schedules; a member's windows for their supervisor (department admin, or group admin of a group
	/// the member is in); the team view; member labor classes (department admins); a shift day's partial, holdover and early-relief segments.
	/// Every page 404s while the Shifts module or the Shifts.Availability flag is off. <see cref="IMemberAvailabilityService"/> enforces every
	/// rule; this controller shapes pages and turns department-local form text into the service's values.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftAvailabilityController : SecureBaseController
	{
		public const string ShellKey = "ShiftAvailabilityShell";
		public const string MessageKey = "ShiftAvailabilityMessage";
		public const string ErrorKey = "ShiftAvailabilityError";

		/// <summary>The team view's default length.</summary>
		public const int TeamDefaultDays = 14;

		private const string DateFormat = "yyyy-MM-dd";
		private const string LocalFormat = "yyyy-MM-ddTHH:mm";

		private readonly IMemberAvailabilityService _availability;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly ICustomStateService _customStates;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftAvailability.ShiftAvailability> _text;

		private AvailabilityAccess _access;
		private Dictionary<string, string> _names;
		private Department _department;

		public ShiftAvailabilityController(IMemberAvailabilityService availability, IDepartmentsService departments, IDepartmentGroupsService groups,
			ICustomStateService customStates, IStringLocalizer<Resgrid.Localization.Areas.User.ShiftAvailability.ShiftAvailability> text)
		{
			_availability = availability;
			_departments = departments;
			_groups = groups;
			_customStates = customStates;
			_text = text;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled() || !await _availability.IsEnabledAsync(DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			_access = await _availability.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.IsMember)
			{
				context.Result = NotFound();
				return;
			}

			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new AvailabilityShellView
			{
				CanSupervise = _access.CanSupervise,
				CanManageLaborClasses = _access.CanManageLaborClasses,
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

		private string ErrorText(AvailabilityErrors error) => Lookup("Error." + error, L("Error.NotAllowed"));

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null)
				return;
			if (!string.IsNullOrWhiteSpace(message))
				TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error))
				TempData[ErrorKey] = error;
		}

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

		private string KindName(int kind) => Lookup("Kind." + (Enum.IsDefined(typeof(MemberAvailabilityKinds), kind) ? ((MemberAvailabilityKinds)kind).ToString() : "Unknown"), kind.ToString(CultureInfo.InvariantCulture));

		private List<SelectListItem> KindChoices(int? selected = null) =>
			Enum.GetValues(typeof(MemberAvailabilityKinds)).Cast<MemberAvailabilityKinds>()
				.Select(k => new SelectListItem(KindName((int)k), ((int)k).ToString(CultureInfo.InvariantCulture), selected == (int)k)).ToList();

		/// <summary>The department's staffing levels: its active custom levels, else the built-in ones.</summary>
		private async Task<List<SelectListItem>> StaffingLevelChoicesAsync()
		{
			var set = await _customStates.GetActiveStaffingLevelsForDepartmentAsync(DepartmentId);
			if (set != null)
				return set.GetActiveDetails().Select(d => new SelectListItem(d.ButtonText, d.CustomStateDetailId.ToString(CultureInfo.InvariantCulture))).ToList();
			return Enum.GetValues(typeof(UserStateTypes)).Cast<UserStateTypes>()
				.Select(s => new SelectListItem(Lookup("Staffing." + s, s.ToString()), ((int)s).ToString(CultureInfo.InvariantCulture))).ToList();
		}

		// ---------------------------------------------------------------- pure helpers (tests reach them)

		public static bool TryDate(string value, out DateTime date) =>
			DateTime.TryParseExact((value ?? string.Empty).Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

		/// <summary>"yyyy-MM-ddTHH:mm" (an HTML datetime-local value, seconds optional) as a department-local wall clock.</summary>
		public static bool TryLocal(string value, out DateTime local) =>
			DateTime.TryParseExact((value ?? string.Empty).Trim(), new[] { LocalFormat, "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm" }, CultureInfo.InvariantCulture,
				DateTimeStyles.None, out local);

		/// <summary>"HH:mm" as minutes from midnight; blank is null; anything else is -1 (refused by the service).</summary>
		public static int? ParseMinute(string value)
		{
			var v = (value ?? string.Empty).Trim();
			if (v.Length == 0)
				return null;
			var parts = v.Split(':');
			if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h) &&
			    int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m) && h >= 0 && h < 24 && m >= 0 && m < 60)
				return h * 60 + m;
			return -1;
		}

		public static string FormatMinute(int minute)
		{
			minute = ((minute % AvailabilityExpander.MinutesPerDay) + AvailabilityExpander.MinutesPerDay) % AvailabilityExpander.MinutesPerDay;
			return (minute / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (minute % 60).ToString("00", CultureInfo.InvariantCulture);
		}

		/// <summary>A weekly window's length from its start and end times: an end at or before the start is the next day (a 24-hour window when equal).</summary>
		public static int DurationBetween(int startMinute, int endMinute) =>
			endMinute > startMinute ? endMinute - startMinute : endMinute + AvailabilityExpander.MinutesPerDay - startMinute;

		/// <summary>The most whole days a weekly window can run past its end time (the 14-day limit: a same start and end is a day, plus 13).</summary>
		public const int MaxExtraDays = MemberAvailability.MaxDurationMinutes / AvailabilityExpander.MinutesPerDay - 1;

		/// <summary>The whole days a weekly window runs past the end time its start and length give (0 for a window of a day or less).</summary>
		public static int ExtraDaysOf(int startMinute, int durationMinutes)
		{
			var end = (startMinute + durationMinutes) % AvailabilityExpander.MinutesPerDay;
			return Math.Max(0, (durationMinutes - DurationBetween(startMinute, end)) / AvailabilityExpander.MinutesPerDay);
		}

		/// <summary>
		/// The posted form as a window for the service, department-local text converted (one-off ends to UTC with the department's zone).
		/// Unreadable text becomes a value the service refuses (start minute -1, missing instants); unreadable effective dates are reported here.
		/// </summary>
		public static (MemberAvailability Window, AvailabilityErrors Error) BuildWindow(AvailabilityInput input, int departmentId, string userId, Department department)
		{
			input ??= new AvailabilityInput();
			var window = new MemberAvailability
			{
				MemberAvailabilityId = Math.Max(0, input.Id),
				DepartmentId = departmentId,
				UserId = userId,
				Kind = input.Kind,
				StaffingLevel = input.StaffingLevel,
				ResponseMinutes = input.Kind == (int)MemberAvailabilityKinds.Standby ? input.ResponseMinutes : null
			};

			if (input.OneOff)
			{
				window.DaysOfWeek = 0;
				if (TryLocal(input.StartsOn, out var start))
					window.StartsOnUtc = AvailabilityExpander.ToUtc(start, department);
				if (TryLocal(input.EndsOn, out var end))
					window.EndsOnUtc = AvailabilityExpander.ToUtc(end, department);
				return (window, AvailabilityErrors.None);
			}

			window.DaysOfWeek = AvailabilityExpander.DaysOf((input.Days ?? new List<int>()).Where(d => d >= 0 && d <= 6).Select(d => (DayOfWeek)d));
			if (window.DaysOfWeek == 0)
				return (window, AvailabilityErrors.InvalidDays);
			var startMinute = ParseMinute(input.StartTime);
			var endMinute = ParseMinute(input.EndTime);
			window.StartMinuteOfDay = startMinute ?? -1;
			// The extra days keep a window longer than a day (36 hours, a whole week) as long as it was: the times alone give at most a day.
			window.DurationMinutes = startMinute.HasValue && startMinute.Value >= 0 && endMinute.HasValue && endMinute.Value >= 0
				? DurationBetween(startMinute.Value, endMinute.Value) + Math.Max(0, input.ExtraDays) * AvailabilityExpander.MinutesPerDay
				: (int?)null;

			if (!string.IsNullOrWhiteSpace(input.EffectiveFrom))
			{
				if (!TryDate(input.EffectiveFrom, out var from))
					return (window, AvailabilityErrors.InvalidEffectiveDates);
				window.EffectiveFrom = from;
			}
			if (!string.IsNullOrWhiteSpace(input.EffectiveTo))
			{
				if (!TryDate(input.EffectiveTo, out var to))
					return (window, AvailabilityErrors.InvalidEffectiveDates);
				window.EffectiveTo = to;
			}
			return (window, AvailabilityErrors.None);
		}

		/// <summary>A saved window as the form's fields (department-local).</summary>
		public static AvailabilityInput InputFor(MemberAvailability row, Department department)
		{
			var input = new AvailabilityInput
			{
				Id = row.MemberAvailabilityId,
				UserId = row.UserId,
				Kind = row.Kind,
				OneOff = row.DaysOfWeek == 0,
				ResponseMinutes = row.ResponseMinutes,
				StaffingLevel = row.StaffingLevel
			};
			if (row.DaysOfWeek == 0)
			{
				input.StartsOn = row.StartsOnUtc.HasValue ? LocalValue(row.StartsOnUtc.Value, department) : null;
				input.EndsOn = row.EndsOnUtc.HasValue ? LocalValue(row.EndsOnUtc.Value, department) : null;
			}
			else
			{
				input.Days = AvailabilityExpander.DaysIn(row.DaysOfWeek).Select(d => (int)d).ToList();
				input.StartTime = FormatMinute(row.StartMinuteOfDay ?? 0);
				input.EndTime = FormatMinute((row.StartMinuteOfDay ?? 0) + (row.DurationMinutes ?? 0));
				input.ExtraDays = ExtraDaysOf(row.StartMinuteOfDay ?? 0, row.DurationMinutes ?? 0);
				input.EffectiveFrom = row.EffectiveFrom?.ToString(DateFormat, CultureInfo.InvariantCulture);
				input.EffectiveTo = row.EffectiveTo?.ToString(DateFormat, CultureInfo.InvariantCulture);
			}
			return input;
		}

		/// <summary>An instant as an HTML datetime-local value in the department's zone.</summary>
		public static string LocalValue(DateTime utc, Department department) =>
			DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department).ToString(LocalFormat, CultureInfo.InvariantCulture);

		/// <summary>Day bits as the culture's abbreviated day names, in the culture's week order ("Mon, Wed, Fri").</summary>
		public static string DescribeDays(int daysOfWeek, CultureInfo culture)
		{
			culture ??= CultureInfo.CurrentUICulture;
			var first = (int)culture.DateTimeFormat.FirstDayOfWeek;
			var names = new List<string>();
			for (var i = 0; i < 7; i++)
			{
				var day = (DayOfWeek)((first + i) % 7);
				if (AvailabilityExpander.RunsOn(daysOfWeek, day))
					names.Add(culture.DateTimeFormat.GetAbbreviatedDayName(day));
			}
			return string.Join(", ", names);
		}

		private static string FormatInstant(DateTime utc, Department department)
		{
			var local = DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);
			return local.ToString("ddd", CultureInfo.CurrentUICulture) + " " + local.ToString("d", CultureInfo.CurrentCulture) + " " +
			       local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", CultureInfo.CurrentCulture);
		}

		private static string FormatTime(int minute, Department department) =>
			new DateTime(2000, 1, 1).AddMinutes(((minute % 1440) + 1440) % 1440).ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", CultureInfo.CurrentCulture);

		private string Describe(MemberAvailability row, Department department)
		{
			if (row.DaysOfWeek == 0)
				return row.StartsOnUtc.HasValue && row.EndsOnUtc.HasValue
					? L("RangeFormat", FormatInstant(row.StartsOnUtc.Value, department), FormatInstant(row.EndsOnUtc.Value, department))
					: string.Empty;
			var start = row.StartMinuteOfDay ?? 0;
			var duration = row.DurationMinutes ?? 0;
			var endDays = (start + duration) / AvailabilityExpander.MinutesPerDay;
			var range = L("RangeFormat", FormatTime(start, department), FormatTime(start + duration, department));
			if (endDays == 1)
				range += " " + L("NextDay");
			else if (endDays > 1)
				range += " " + L("PlusDays", endDays);
			return DescribeDays(row.DaysOfWeek, CultureInfo.CurrentUICulture) + " " + range;
		}

		private string DescribeEffective(MemberAvailability row)
		{
			if (row.DaysOfWeek == 0 || (!row.EffectiveFrom.HasValue && !row.EffectiveTo.HasValue))
				return string.Empty;
			if (row.EffectiveFrom.HasValue && row.EffectiveTo.HasValue)
				return L("EffectiveBetween", row.EffectiveFrom.Value.ToString("d", CultureInfo.CurrentCulture), row.EffectiveTo.Value.ToString("d", CultureInfo.CurrentCulture));
			return row.EffectiveFrom.HasValue
				? L("EffectiveFrom", row.EffectiveFrom.Value.ToString("d", CultureInfo.CurrentCulture))
				: L("EffectiveUntil", row.EffectiveTo.Value.ToString("d", CultureInfo.CurrentCulture));
		}

		// ---------------------------------------------------------------- my availability, a member's availability

		[HttpGet]
		public async Task<IActionResult> Index(string userId = null, int? edit = null)
		{
			var model = await IndexViewAsync(userId, null, null, edit);
			return model == null ? NotFound() : View("Index", model);
		}

		private async Task<AvailabilityIndexView> IndexViewAsync(string userId, AvailabilityInput input, IEnumerable<string> errors, int? editId = null)
		{
			var subject = string.IsNullOrWhiteSpace(userId) ? UserId : userId.Trim();
			var self = string.Equals(subject, UserId, StringComparison.OrdinalIgnoreCase);
			List<MemberAvailability> rows;
			if (self)
			{
				rows = await _availability.GetMyAvailabilityAsync(DepartmentId, UserId);
			}
			else
			{
				var outcome = await _availability.GetMemberAvailabilityAsync(DepartmentId, subject, UserId);
				if (!outcome.Succeeded)
					return null;
				rows = outcome.Value;
			}

			var department = await DepartmentAsync();
			await NamesAsync();
			var levels = await StaffingLevelChoicesAsync();
			var levelNames = levels.ToDictionary(l => l.Value, l => l.Text);
			var editing = input == null && editId > 0 ? rows.FirstOrDefault(r => r.MemberAvailabilityId == editId.Value) : null;
			input ??= editing != null
				? InputFor(editing, department)
				: new AvailabilityInput { Kind = (int)MemberAvailabilityKinds.Available, StartTime = "08:00", EndTime = "17:00" };
			var model = new AvailabilityIndexView
			{
				SubjectUserId = self ? null : subject,
				SubjectName = NameFor(subject),
				IsSelf = self,
				Kinds = KindChoices(input.Kind),
				StaffingLevels = levels,
				CanConvert = self || _access.IsDepartmentAdmin,
				Input = input
			};
			var culture = CultureInfo.CurrentUICulture;
			for (var i = 0; i < 7; i++)
			{
				var day = (DayOfWeek)(((int)culture.DateTimeFormat.FirstDayOfWeek + i) % 7);
				model.Days.Add(new SelectListItem(culture.DateTimeFormat.GetAbbreviatedDayName(day), ((int)day).ToString(CultureInfo.InvariantCulture),
					model.Input.Days?.Contains((int)day) == true));
			}
			if (errors != null)
				model.Errors.AddRange(errors);

			foreach (var row in rows)
			{
				model.Windows.Add(new AvailabilityRow
				{
					Id = row.MemberAvailabilityId,
					Kind = row.Kind,
					KindName = KindName(row.Kind),
					IsRecurring = row.DaysOfWeek != 0,
					When = Describe(row, department),
					Effective = DescribeEffective(row),
					ResponseMinutes = row.Kind == (int)MemberAvailabilityKinds.Standby ? row.ResponseMinutes : null,
					StaffingLevelName = row.StaffingLevel.HasValue
						? levelNames.TryGetValue(row.StaffingLevel.Value.ToString(CultureInfo.InvariantCulture), out var levelName) ? levelName : L("UnknownLevel")
						: string.Empty,
					SourceName = Lookup("Source." + (MemberAvailabilitySources)row.Source, string.Empty),
					Input = InputFor(row, department)
				});
			}

			if (model.CanConvert)
				model.StaffingScheduleCount = (await _availability.GetStaffingSchedulesAsync(DepartmentId, subject)).Count;
			return model;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Save(AvailabilityInput input, CancellationToken cancellationToken)
		{
			input ??= new AvailabilityInput();
			var subject = string.IsNullOrWhiteSpace(input.UserId) ? UserId : input.UserId.Trim();
			var self = string.Equals(subject, UserId, StringComparison.OrdinalIgnoreCase);
			var (window, parseError) = BuildWindow(input, DepartmentId, subject, await DepartmentAsync());

			AvailabilityErrors error;
			if (parseError != AvailabilityErrors.None)
			{
				error = parseError;
			}
			else
			{
				var outcome = self
					? await _availability.SaveMyAvailabilityAsync(window, UserId, cancellationToken)
					: await _availability.SaveMemberAvailabilityAsync(window, UserId, cancellationToken);
				error = outcome.Error;
			}

			if (error == AvailabilityErrors.None)
			{
				Flash(L(input.Id > 0 ? "WindowSaved" : "WindowAdded"));
				return RedirectToAction("Index", new { userId = self ? null : subject });
			}
			if (error == AvailabilityErrors.NotAllowed || error == AvailabilityErrors.Disabled)
				return NotFound();

			var model = await IndexViewAsync(self ? null : subject, input, new[] { ErrorText(error) });
			return model == null ? NotFound() : View("Index", model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Delete(int id, string userId, CancellationToken cancellationToken)
		{
			var self = string.IsNullOrWhiteSpace(userId) || string.Equals(userId, UserId, StringComparison.OrdinalIgnoreCase);
			var outcome = self
				? await _availability.DeleteMyAvailabilityAsync(DepartmentId, id, UserId, cancellationToken)
				: await _availability.DeleteMemberAvailabilityAsync(DepartmentId, id, UserId, userId, cancellationToken);
			if (outcome.Succeeded)
				Flash(L("WindowRemoved"));
			else
				Flash(error: ErrorText(outcome.Error));
			return RedirectToAction("Index", new { userId = self ? null : userId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Convert(string userId, CancellationToken cancellationToken)
		{
			var self = string.IsNullOrWhiteSpace(userId) || string.Equals(userId, UserId, StringComparison.OrdinalIgnoreCase);
			var outcome = await _availability.ConvertStaffingSchedulesAsync(DepartmentId, self ? UserId : userId, UserId, cancellationToken);
			if (outcome.Succeeded)
				Flash(L("Converted", outcome.Value.Count));
			else
				Flash(error: ErrorText(outcome.Error));
			return RedirectToAction("Index", new { userId = self ? null : userId });
		}

		// ---------------------------------------------------------------- team

		[HttpGet]
		public async Task<IActionResult> Team(string from, string to, int? groupId)
		{
			if (!_access.CanSupervise)
				return NotFound();

			var department = await DepartmentAsync();
			var today = AvailabilityExpander.LocalDate(DateTime.UtcNow, department);
			var start = TryDate(from, out var f) ? f.Date : today;
			var end = TryDate(to, out var t) ? t.Date : start.AddDays(TeamDefaultDays - 1);
			var model = new TeamAvailabilityView
			{
				From = start.ToString(DateFormat, CultureInfo.InvariantCulture),
				To = end.ToString(DateFormat, CultureInfo.InvariantCulture),
				GroupId = groupId > 0 ? groupId : null,
				Kinds = KindChoices()
			};

			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>())
				.Where(g => g != null && (_access.IsDepartmentAdmin || _access.AdminOfGroupIds.Contains(g.DepartmentGroupId)))
				.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			model.Groups = groups.Select(g => new SelectListItem(g.Name, g.DepartmentGroupId.ToString(CultureInfo.InvariantCulture), g.DepartmentGroupId == model.GroupId)).ToList();

			var names = await NamesAsync();
			var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (_access.IsDepartmentAdmin && !model.GroupId.HasValue)
				people.UnionWith(names.Keys);
			else
				foreach (var g in groups.Where(g => !model.GroupId.HasValue || g.DepartmentGroupId == model.GroupId))
					foreach (var m in await _groups.GetAllMembersForGroupAsync(g.DepartmentGroupId) ?? new List<DepartmentGroupMember>())
						if (m?.UserId != null)
							people.Add(m.UserId);
			model.Members = people.Where(p => names.ContainsKey(p)).Select(p => new SelectListItem(NameFor(p), p))
				.OrderBy(i => i.Text, StringComparer.CurrentCultureIgnoreCase).ToList();

			var outcome = await _availability.GetTeamAvailabilityAsync(DepartmentId, UserId, start, end, model.GroupId);
			if (!outcome.Succeeded)
			{
				model.Errors.Add(ErrorText(outcome.Error));
				return View(model);
			}

			foreach (var day in outcome.Value)
			{
				var row = new TeamDayRow
				{
					Date = day.Date.ToString("ddd", CultureInfo.CurrentUICulture) + " " + day.Date.ToString("d", CultureInfo.CurrentCulture),
					IsToday = day.Date == today,
					Counts = day.Counts
				};
				foreach (var w in day.Windows.OrderBy(w => w.Kind).ThenBy(w => NameFor(w.UserId), StringComparer.CurrentCultureIgnoreCase))
				{
					row.Windows.Add(new TeamMemberWindow
					{
						UserId = w.UserId,
						Name = NameFor(w.UserId),
						Kind = w.Kind,
						KindName = KindName(w.Kind),
						When = L("RangeFormat", FormatInstant(w.StartsOnUtc, department), FormatInstant(w.EndsOnUtc, department)),
						ResponseMinutes = w.ResponseMinutes
					});
				}
				model.Days.Add(row);
			}
			return View(model);
		}

		// ---------------------------------------------------------------- labor classes

		private string LaborClassName(MemberLaborClass c) =>
			c.ClassKind == (int)MemberLaborClassKinds.Custom && !string.IsNullOrWhiteSpace(c.CustomName)
				? c.CustomName
				: Lookup("LaborClass." + (Enum.IsDefined(typeof(MemberLaborClassKinds), c.ClassKind) ? ((MemberLaborClassKinds)c.ClassKind).ToString() : "Custom"), c.ClassKind.ToString(CultureInfo.InvariantCulture));

		[HttpGet]
		public async Task<IActionResult> LaborClasses(string userId = null)
		{
			if (!_access.CanManageLaborClasses)
				return NotFound();
			return View(await LaborClassesViewAsync(new LaborClassInput { UserId = userId }, null));
		}

		private async Task<LaborClassesView> LaborClassesViewAsync(LaborClassInput input, IEnumerable<string> errors)
		{
			var names = await NamesAsync();
			var department = await DepartmentAsync();
			var today = AvailabilityExpander.LocalDate(DateTime.UtcNow, department);
			var model = new LaborClassesView { Input = input ?? new LaborClassInput() };
			if (errors != null)
				model.Errors.AddRange(errors);
			model.Members = names.Select(n => new SelectListItem(NameFor(n.Key), n.Key, string.Equals(n.Key, model.Input.UserId, StringComparison.OrdinalIgnoreCase)))
				.OrderBy(i => i.Text, StringComparer.CurrentCultureIgnoreCase).ToList();
			model.Kinds = Enum.GetValues(typeof(MemberLaborClassKinds)).Cast<MemberLaborClassKinds>()
				.Select(k => new SelectListItem(Lookup("LaborClass." + k, k.ToString()), ((int)k).ToString(CultureInfo.InvariantCulture), model.Input.ClassKind == (int)k)).ToList();

			foreach (var c in (await _availability.GetLaborClassesAsync(DepartmentId)).Where(c => c.UserId != null && names.ContainsKey(c.UserId)))
			{
				model.Rows.Add(new LaborClassRow
				{
					Id = c.MemberLaborClassId,
					UserId = c.UserId,
					MemberName = NameFor(c.UserId),
					ClassName = LaborClassName(c),
					EffectiveFrom = c.EffectiveFrom?.ToString("d", CultureInfo.CurrentCulture) ?? string.Empty,
					EffectiveTo = c.EffectiveTo?.ToString("d", CultureInfo.CurrentCulture) ?? string.Empty,
					InEffect = AvailabilityRules.LaborClassAppliesOn(c, today)
				});
			}
			model.Rows = model.Rows.OrderBy(r => r.MemberName, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.ClassName, StringComparer.CurrentCultureIgnoreCase).ToList();
			return model;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveLaborClass(LaborClassInput input, CancellationToken cancellationToken)
		{
			if (!_access.CanManageLaborClasses)
				return NotFound();
			input ??= new LaborClassInput();
			var laborClass = new MemberLaborClass
			{
				MemberLaborClassId = Math.Max(0, input.Id),
				DepartmentId = DepartmentId,
				UserId = input.UserId,
				ClassKind = input.ClassKind,
				CustomName = input.CustomName
			};
			var error = AvailabilityErrors.None;
			if (!string.IsNullOrWhiteSpace(input.EffectiveFrom))
			{
				if (TryDate(input.EffectiveFrom, out var from))
					laborClass.EffectiveFrom = from;
				else
					error = AvailabilityErrors.InvalidLaborClass;
			}
			if (!string.IsNullOrWhiteSpace(input.EffectiveTo))
			{
				if (TryDate(input.EffectiveTo, out var to))
					laborClass.EffectiveTo = to;
				else
					error = AvailabilityErrors.InvalidLaborClass;
			}
			if (error == AvailabilityErrors.None)
				error = (await _availability.SaveLaborClassAsync(laborClass, UserId, cancellationToken)).Error;

			if (error == AvailabilityErrors.None)
			{
				Flash(L("LaborClassSaved"));
				return RedirectToAction("LaborClasses");
			}
			return View("LaborClasses", await LaborClassesViewAsync(input, new[] { ErrorText(error) }));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteLaborClass(int id, CancellationToken cancellationToken)
		{
			if (!_access.CanManageLaborClasses)
				return NotFound();
			var outcome = await _availability.DeleteLaborClassAsync(DepartmentId, id, UserId, cancellationToken);
			if (outcome.Succeeded)
				Flash(L("LaborClassRemoved"));
			else
				Flash(error: ErrorText(outcome.Error));
			return RedirectToAction("LaborClasses");
		}

		// ---------------------------------------------------------------- segments of a shift day

		/// <summary>"userId|groupId" for a roster slot (group blank when the slot has none).</summary>
		public static string SlotValue(string userId, int? groupId) => (userId ?? string.Empty) + "|" + (groupId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

		public static bool TrySlot(string value, out string userId, out int? groupId)
		{
			userId = null;
			groupId = null;
			var parts = (value ?? string.Empty).Split('|');
			if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]))
				return false;
			userId = parts[0].Trim();
			if (parts[1].Trim().Length == 0)
				return true;
			if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var g) || g <= 0)
				return false;
			groupId = g;
			return true;
		}

		/// <summary>
		/// The posted segment as an adjustment (department-local text to UTC): a partial uses both ends, a holdover its end (the service starts
		/// it at the day's end), an early relief its start (the service ends it at the day's start).
		/// </summary>
		public static ShiftSegmentAdjustment BuildSegment(SegmentInput input, int departmentId, Department department)
		{
			input ??= new SegmentInput();
			// An unreadable slot names no member (refused as not on the shift day), never the member with its group dropped.
			if (!TrySlot(input.Slot, out var userId, out var groupId))
			{
				userId = null;
				groupId = null;
			}
			var adjustment = new ShiftSegmentAdjustment
			{
				ShiftSegmentAdjustmentId = Math.Max(0, input.Id),
				DepartmentId = departmentId,
				ShiftDayId = input.ShiftDayId,
				UserId = userId,
				DepartmentGroupId = groupId,
				Kind = input.Kind
			};
			if (TryLocal(input.StartsOn, out var start))
				adjustment.StartsOnUtc = AvailabilityExpander.ToUtc(start, department);
			if (TryLocal(input.EndsOn, out var end))
				adjustment.EndsOnUtc = AvailabilityExpander.ToUtc(end, department);
			return adjustment;
		}

		[HttpGet]
		public async Task<IActionResult> Segments(int id)
		{
			var model = await SegmentsViewAsync(id, null, null);
			return model == null ? NotFound() : View("Segments", model);
		}

		private async Task<SegmentsView> SegmentsViewAsync(int shiftDayId, SegmentInput input, IEnumerable<string> errors)
		{
			var outcome = await _availability.GetSegmentDayAsync(DepartmentId, shiftDayId, UserId);
			if (!outcome.Succeeded)
				return null;
			var day = outcome.Value;
			var department = await DepartmentAsync();
			await NamesAsync();
			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).Where(g => g != null)
				.GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First().Name);
			string GroupName(int? id) => id.HasValue && groups.TryGetValue(id.Value, out var name) ? name : string.Empty;

			var model = new SegmentsView
			{
				ShiftDayId = day.ShiftDayId,
				ShiftName = day.ShiftName,
				Day = day.Day.ToString("ddd", CultureInfo.CurrentUICulture) + " " + day.Day.ToString("d", CultureInfo.CurrentCulture),
				DayStarts = FormatInstant(day.StartsOnUtc, department),
				DayEnds = FormatInstant(day.EndsOnUtc, department),
				DayStartsValue = LocalValue(day.StartsOnUtc, department),
				DayEndsValue = LocalValue(day.EndsOnUtc, department),
				CanAdjust = day.CanAdjust,
				Input = input ?? new SegmentInput { ShiftDayId = day.ShiftDayId, Kind = (int)ShiftSegmentAdjustmentKinds.Partial,
					StartsOn = LocalValue(day.StartsOnUtc, department), EndsOn = LocalValue(day.EndsOnUtc, department) }
			};
			if (errors != null)
				model.Errors.AddRange(errors);
			model.Kinds = Enum.GetValues(typeof(ShiftSegmentAdjustmentKinds)).Cast<ShiftSegmentAdjustmentKinds>()
				.Select(k => new SelectListItem(Lookup("Segment." + k, k.ToString()), ((int)k).ToString(CultureInfo.InvariantCulture), model.Input.Kind == (int)k)).ToList();
			model.Slots = day.Members.Where(m => m.CanAdjust)
				.Select(m => new SelectListItem(m.GroupId.HasValue ? L("SlotFormat", NameFor(m.UserId), GroupName(m.GroupId)) : NameFor(m.UserId), SlotValue(m.UserId, m.GroupId),
					SlotValue(m.UserId, m.GroupId) == model.Input.Slot))
				.OrderBy(i => i.Text, StringComparer.CurrentCultureIgnoreCase).ToList();

			foreach (var a in day.Adjustments)
			{
				model.Rows.Add(new SegmentRow
				{
					Id = a.ShiftSegmentAdjustmentId,
					MemberName = NameFor(a.UserId),
					Kind = a.Kind,
					KindName = Lookup("Segment." + (Enum.IsDefined(typeof(ShiftSegmentAdjustmentKinds), a.Kind) ? ((ShiftSegmentAdjustmentKinds)a.Kind).ToString() : "Partial"), string.Empty),
					GroupName = GroupName(a.DepartmentGroupId),
					From = FormatInstant(a.StartsOnUtc, department),
					To = FormatInstant(a.EndsOnUtc, department),
					Length = L("HoursFormat", Resgrid.Model.Roster.ShiftTimes.ElapsedHours(a.StartsOnUtc, a.EndsOnUtc).ToString("0.##", CultureInfo.CurrentCulture)),
					CanDelete = day.DeletableAdjustmentIds.Contains(a.ShiftSegmentAdjustmentId) || _access.IsDepartmentAdmin
				});
			}
			return model;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveSegment(SegmentInput input, CancellationToken cancellationToken)
		{
			input ??= new SegmentInput();
			var adjustment = BuildSegment(input, DepartmentId, await DepartmentAsync());
			var error = string.IsNullOrWhiteSpace(adjustment.UserId)
				? AvailabilityErrors.NotOnShiftDay
				: (await _availability.SaveSegmentAdjustmentAsync(adjustment, UserId, cancellationToken)).Error;
			if (error == AvailabilityErrors.None)
			{
				Flash(L("SegmentSaved"));
				return RedirectToAction("Segments", new { id = input.ShiftDayId });
			}
			if (error == AvailabilityErrors.Disabled)
				return NotFound();
			var model = await SegmentsViewAsync(input.ShiftDayId, input, new[] { ErrorText(error) });
			return model == null ? NotFound() : View("Segments", model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteSegment(int id, int shiftDayId, CancellationToken cancellationToken)
		{
			var outcome = await _availability.DeleteSegmentAdjustmentAsync(DepartmentId, id, UserId, cancellationToken);
			if (outcome.Succeeded)
				Flash(L("SegmentRemoved"));
			else
				Flash(error: ErrorText(outcome.Error));
			return RedirectToAction("Segments", new { id = shiftDayId });
		}
	}
}
