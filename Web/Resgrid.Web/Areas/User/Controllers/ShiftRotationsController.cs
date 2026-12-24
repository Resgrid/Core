using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftRotations;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Rotations (Shifts SM3, shifts plan §4.3, D8, D28): rotation patterns and presets, a shift bound to a crew of a pattern with
	/// preview and apply, day exceptions, relief (Kelly day) rules (optionally granted as time off of a type), a shift's positions, the role coverage hierarchy and a shift day's seats
	/// (move-up and backfill suggestions, seat overrides in Block mode and a start-handover link to the Records handover template).
	/// Members see the overview and a day's seats; Manage Rotations (147) holders and department admins change them (patterns and coverage
	/// only when not locked to a group). Every page 404s while the Shifts.Rotations flag or the Shifts module is off.
	/// <see cref="IShiftRotationService"/> and <see cref="IShiftPositionsService"/> enforce every rule; this controller shapes pages.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftRotationsController : SecureBaseController
	{
		public const string ShellKey = "ShiftRotationsShell";
		public const string MessageKey = "ShiftRotationsMessage";
		public const string ErrorKey = "ShiftRotationsError";

		/// <summary>Days of relief and exceptions listed ahead on a shift's rotation page.</summary>
		public const int ListDaysAhead = 400;

		private readonly IShiftRotationService _rotations;
		private readonly IShiftPositionsService _positions;
		private readonly IShiftsService _shifts;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IUnitsService _units;
		private readonly ITimeOffService _timeOff;
		private readonly IRecordDefinitionsService _recordDefinitions;
		private readonly IRecordsCutoverService _records;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftRotations.ShiftRotations> _text;

		private RotationAccess _access;
		private Dictionary<string, string> _names;

		public ShiftRotationsController(IShiftRotationService rotations, IShiftPositionsService positions, IShiftsService shifts,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IUnitsService units,
			ITimeOffService timeOff, IRecordDefinitionsService recordDefinitions, IRecordsCutoverService records,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftRotations.ShiftRotations> text)
		{
			_rotations = rotations;
			_positions = positions;
			_shifts = shifts;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_units = units;
			_timeOff = timeOff;
			_recordDefinitions = recordDefinitions;
			_records = records;
			_text = text;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled() || !await _rotations.IsEnabledAsync(DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			_access = await _rotations.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.IsMember)
			{
				context.Result = NotFound();
				return;
			}

			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new RotationsShellView
			{
				CanManageDepartment = _access.CanManageDepartment,
				CanManage = _access.Enabled && (_access.CanManage || _access.IsDepartmentAdmin),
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

		/// <summary>A refusal as the member reads it ("Error.{name}", the grid's own reason for an invalid grid).</summary>
		internal string ErrorText(RotationErrors error, RotationGridErrors gridError = RotationGridErrors.None)
		{
			if (error == RotationErrors.InvalidGrid && gridError != RotationGridErrors.None)
				return Lookup("GridError." + gridError, L("Error.InvalidGrid"));
			return Lookup("Error." + error, L("Error.NotAllowed"));
		}

		private string ErrorText<T>(RotationOutcome<T> outcome) => ErrorText(outcome.Error, outcome.GridError);

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			if (_names != null)
				return _names;
			_names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
			{
				if (name != null && !string.IsNullOrWhiteSpace(name.UserId))
					_names.TryAdd(name.UserId, name.Name);
			}
			return _names;
		}

		private string NameFor(string userId) =>
			string.IsNullOrWhiteSpace(userId) ? string.Empty : _names != null && _names.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name) ? name : L("UnknownMember");

		private Task<Department> DepartmentAsync() => _departments.GetDepartmentByIdAsync(DepartmentId, false);

		private static DateTime LocalToday(Department department) => DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc).TimeConverter(department).Date;

		private static string FormatDate(DateTime? date) =>
			date.HasValue ? date.Value.ToString("ddd", CultureInfo.CurrentUICulture) + " " + date.Value.ToString("d", CultureInfo.CurrentCulture) : string.Empty;

		private static string FormatInstant(DateTime? utc, Department department)
		{
			if (!utc.HasValue || utc.Value == default)
				return string.Empty;
			var local = DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).TimeConverter(department);
			return FormatDate(local.Date) + " " + local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", CultureInfo.CurrentCulture);
		}

		public static bool TryDate(string value, out DateTime date) =>
			DateTime.TryParseExact((value ?? string.Empty).Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

		/// <summary>"HH:mm" as minutes from the shift day's start; blank is null; anything else is -1 (refused by the service).</summary>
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

		public static string FormatMinute(int? minute) =>
			minute.HasValue && minute.Value >= 0 ? (minute.Value / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (minute.Value % 60).ToString("00", CultureInfo.InvariantCulture) : string.Empty;

		private static readonly Regex TokenSeparators = new Regex(@"[\s,;]+", RegexOptions.Compiled);

		/// <summary>
		/// The editor's grid text as stored grid text: one line per crew; tokens split on spaces, commas or semicolons, or one character per
		/// day when a line has no separator (so "DDOO" and "D D O O" read the same; "D1," is the one token D1). Blank lines are dropped.
		/// </summary>
		public static string GridFromText(string text)
		{
			var rows = new List<List<string>>();
			foreach (var raw in (text ?? string.Empty).Replace("\r", string.Empty).Split('\n'))
			{
				var line = raw.Trim();
				if (line.Length == 0)
					continue;
				rows.Add(TokenSeparators.IsMatch(line)
					? TokenSeparators.Split(line).Where(t => t.Length > 0).ToList()
					: line.Select(c => c.ToString()).ToList());
			}
			return RotationGrid.Serialize(rows);
		}

		/// <summary>
		/// The stored grid as editor text: one line per crew, tokens separated by spaces. A row of one token longer than a character (a one-day
		/// cycle worked as "D1") gets a trailing comma, or <see cref="GridFromText"/> would read it back one character per day (CR134).
		/// </summary>
		public static string TextFromGrid(string grid) =>
			string.Join("\n", (grid ?? string.Empty).Split('|').Where(r => r.Length > 0).Select(r =>
			{
				var tokens = r.Split(',');
				return tokens.Length == 1 && tokens[0].Length > 1 ? tokens[0] + "," : string.Join(" ", tokens);
			}));

		private bool CanManageShift(Shift shift) => _access.CanManageShift((shift?.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId));

		private async Task<Shift> ShiftAsync(int shiftId)
		{
			var shift = await _shifts.GetShiftByIdAsync(shiftId);
			return shift == null || shift.DepartmentId != DepartmentId ? null : shift;
		}

		private string PresetName(string key) => string.IsNullOrWhiteSpace(key) ? string.Empty : Lookup("Preset." + key + ".Name", key);

		// ---------------------------------------------------------------- overview

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			var department = await DepartmentAsync();
			var patterns = await _rotations.GetPatternsAsync(DepartmentId) ?? new List<RotationPattern>();
			var rotations = await _rotations.GetRotationsAsync(DepartmentId) ?? new List<ShiftRotation>();
			var shifts = await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>();
			var shiftsById = shifts.GroupBy(s => s.ShiftId).ToDictionary(g => g.Key, g => g.First());
			var patternsById = patterns.ToDictionary(p => p.RotationPatternId);

			var model = new RotationsIndexView { CanManageDepartment = _access.CanManageDepartment };
			foreach (var p in patterns.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var grid = RotationGrid.Parse(p);
				model.Patterns.Add(new RotationPatternRow
				{
					Id = p.RotationPatternId, Name = p.Name, CycleDays = p.CycleDays, Crews = string.Join(", ", RotationGrid.SplitCrews(p.Crews)),
					Version = p.Version, PresetName = PresetName(p.PresetKey), BoundShifts = rotations.Count(r => r.RotationPatternId == p.RotationPatternId && r.IsActive),
					GapDays = grid?.GapDays().Count ?? 0
				});
			}

			foreach (var r in rotations)
			{
				shiftsById.TryGetValue(r.ShiftId, out var shift);
				patternsById.TryGetValue(r.RotationPatternId, out var pattern);
				var canManage = shift != null && CanManageShift(shift);
				model.CanManage |= canManage;
				model.Rotations.Add(new ShiftRotationRow
				{
					ShiftId = r.ShiftId, ShiftName = shift?.Name ?? L("UnknownShift"), PatternName = pattern?.Name ?? string.Empty, Crew = r.Crew,
					ShiftCode = r.ShiftCode, AnchorDate = FormatDate(r.AnchorDate), GeneratedThrough = FormatDate(r.GeneratedThrough), IsActive = r.IsActive,
					CanManage = canManage
				});
			}
			model.Rotations = model.Rotations.OrderBy(r => r.ShiftName, StringComparer.CurrentCultureIgnoreCase).ToList();

			var bound = new HashSet<int>(rotations.Select(r => r.ShiftId));
			foreach (var shift in shifts.Where(s => !bound.Contains(s.ShiftId)).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var full = shift.Groups == null ? await _shifts.GetShiftByIdAsync(shift.ShiftId) : shift;
				if (full != null && CanManageShift(full))
					model.UnboundShifts.Add(new ShiftChoice { Id = shift.ShiftId, Name = shift.Name });
			}
			model.CanManage |= model.UnboundShifts.Count > 0;

			foreach (var crew in await _rotations.GetCrewsAsync(DepartmentId, DateTime.UtcNow) ?? new List<CrewSummary>())
			{
				model.Crews.Add(new CrewRow
				{
					Crew = crew.Crew, ShiftName = crew.ShiftName, PatternName = crew.PatternName, OnDutyNow = crew.OnDutyNow, WorksToday = crew.WorksToday,
					NextWorkDay = FormatDate(crew.NextWorkDay), Members = crew.MemberUserIds?.Count ?? 0
				});
			}

			foreach (var preset in RotationPresets.All)
			{
				model.Presets.Add(new RotationPresetRow
				{
					Key = preset.Key, Name = PresetName(preset.Key), Description = Lookup("Preset." + preset.Key + ".Help", string.Empty),
					CycleDays = preset.CycleDays, Crews = preset.CrewsText
				});
			}

			return View(model);
		}

		// ---------------------------------------------------------------- patterns

		[HttpGet]
		public async Task<IActionResult> Pattern(int? id, string preset)
		{
			if (!_access.CanManageDepartment)
				return NotFound();

			var input = new RotationPatternInput { CycleDays = 3, Crews = "A,B,C" };
			var version = 0;
			if (id.GetValueOrDefault() > 0)
			{
				var pattern = await _rotations.GetPatternAsync(DepartmentId, id.Value);
				if (pattern == null)
					return NotFound();
				input = new RotationPatternInput
				{
					Id = pattern.RotationPatternId, Name = pattern.Name, CycleDays = pattern.CycleDays, Crews = pattern.Crews,
					GridText = TextFromGrid(pattern.Grid), PresetKey = pattern.PresetKey
				};
				version = pattern.Version;
			}
			else if (!string.IsNullOrWhiteSpace(preset) && RotationPresets.Find(preset) is RotationPreset found)
			{
				input = new RotationPatternInput
				{
					Name = PresetName(found.Key), CycleDays = found.CycleDays, Crews = found.CrewsText, GridText = TextFromGrid(found.Grid), PresetKey = found.Key
				};
			}
			else
			{
				input.GridText = "D O O\nO D O\nO O D";
			}

			return View(await PatternViewAsync(input, version));
		}

		private async Task<RotationPatternEditView> PatternViewAsync(RotationPatternInput input, int version, IEnumerable<string> errors = null)
		{
			var model = new RotationPatternEditView { Input = input, Version = version };
			if (errors != null)
				model.Errors.AddRange(errors);

			var gridText = GridFromText(input.GridText);
			var gridError = RotationGrid.TryParse(input.CycleDays, input.Crews, gridText, out var grid);
			if (grid != null)
			{
				for (var c = 0; c < grid.Crews.Count; c++)
					model.Grid.Add(new KeyValuePair<string, List<string>>(grid.Crews[c], Enumerable.Range(0, grid.CycleDays).Select(i => grid.TokenAt(c, i)).ToList()));
				model.GapDays = grid.GapDays().Select(i => i + 1).ToList();
				model.OverlapDays = grid.OverlapDays().Select(i => i + 1).ToList();
				model.Codes = grid.Codes();
			}
			else if (model.Errors.Count == 0 && !string.IsNullOrWhiteSpace(input.GridText))
			{
				model.Errors.Add(ErrorText(RotationErrors.InvalidGrid, gridError));
			}

			if (input.Id > 0)
				model.BoundShifts = (await _rotations.GetRotationsAsync(DepartmentId) ?? new List<ShiftRotation>()).Count(r => r.RotationPatternId == input.Id && r.IsActive);
			return model;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Pattern(RotationPatternInput input, string submit, CancellationToken cancellationToken)
		{
			if (!_access.CanManageDepartment)
				return NotFound();
			input ??= new RotationPatternInput();

			var existing = input.Id > 0 ? await _rotations.GetPatternAsync(DepartmentId, input.Id) : null;
			if (input.Id > 0 && existing == null)
				return NotFound();

			// "Check" re-renders the grid preview without saving.
			if (string.Equals(submit, "check", StringComparison.OrdinalIgnoreCase))
				return View(await PatternViewAsync(input, existing?.Version ?? 0));

			var pattern = new RotationPattern
			{
				RotationPatternId = input.Id, DepartmentId = DepartmentId, Name = input.Name?.Trim(), CycleDays = input.CycleDays,
				Crews = string.Join(",", RotationGrid.SplitCrews(input.Crews)), Grid = GridFromText(input.GridText), PresetKey = input.PresetKey,
				Version = existing?.Version ?? 1, CreatedOn = existing?.CreatedOn ?? default, CreatedByUserId = existing?.CreatedByUserId
			};
			var outcome = await _rotations.SavePatternAsync(pattern, UserId, cancellationToken);
			if (!outcome.Succeeded)
				return View(await PatternViewAsync(input, existing?.Version ?? 0, new[] { ErrorText(outcome) }));

			Flash(L("PatternSaved", outcome.Value.Name));
			return RedirectToAction(nameof(Index));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeletePattern(int id, CancellationToken cancellationToken)
		{
			var outcome = await _rotations.DeletePatternAsync(DepartmentId, id, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("PatternDeleted") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Index));
		}

		// ---------------------------------------------------------------- a shift's rotation, exceptions and relief

		[HttpGet]
		public async Task<IActionResult> Shift(int id)
		{
			var shift = await ShiftAsync(id);
			if (shift == null || !CanManageShift(shift))
				return NotFound();

			var department = await DepartmentAsync();
			var binding = await _rotations.GetRotationForShiftAsync(DepartmentId, id);
			var input = binding == null
				? new ShiftRotationInput { ShiftId = id, AnchorDate = LocalToday(department).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), GenerateDaysAhead = ShiftRotation.DefaultDaysAhead, RemoveOffPatternDays = true }
				: new ShiftRotationInput
				{
					ShiftId = id, RotationPatternId = binding.RotationPatternId, Crew = binding.Crew, ShiftCode = binding.ShiftCode,
					AnchorDate = binding.AnchorDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), GenerateDaysAhead = binding.GenerateDaysAhead,
					RemoveOffPatternDays = true
				};
			return View(await ShiftViewAsync(shift, department, binding, input));
		}

		private async Task<ShiftRotationView> ShiftViewAsync(Shift shift, Department department, ShiftRotation binding, ShiftRotationInput input,
			IEnumerable<string> errors = null, RotationApplyPreview preview = null)
		{
			await NamesAsync();
			var today = LocalToday(department);
			var patterns = await _rotations.GetPatternsAsync(DepartmentId) ?? new List<RotationPattern>();
			var model = new ShiftRotationView
			{
				ShiftId = shift.ShiftId, ShiftName = shift.Name, Input = input, IsBound = binding != null, IsActive = binding?.IsActive ?? false,
				GeneratedThrough = FormatDate(binding?.GeneratedThrough), Today = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
			};
			if (errors != null)
				model.Errors.AddRange(errors);

			foreach (var p in patterns.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				model.Patterns.Add(new SimpleChoice { Value = p.RotationPatternId.ToString(CultureInfo.InvariantCulture), Text = p.Name, Selected = p.RotationPatternId == input.RotationPatternId });
				foreach (var crew in RotationGrid.SplitCrews(p.Crews))
					if (!model.CrewLabels.Contains(crew, StringComparer.OrdinalIgnoreCase))
						model.CrewLabels.Add(crew);
				if (p.RotationPatternId == input.RotationPatternId)
					model.SuggestedEveryNthTour = RotationPresets.Find(p.PresetKey)?.SuggestedReliefEveryNthTour;
			}

			if (preview != null)
			{
				model.Preview = new RotationPreviewView
				{
					DaysToAdd = preview.DaysToAdd.Count, DaysToRemove = preview.DaysToRemove.Count, DaysKept = preview.DaysKept.Count,
					GenerateThrough = FormatDate(preview.GenerateThrough), FirstDays = preview.DaysToAdd.Take(10).Select(d => FormatDate(d)).ToList(),
					RemovedDays = preview.DaysToRemove.Take(10).Select(d => FormatDate(d)).ToList(), KeptDays = preview.DaysKept.Take(10).Select(d => FormatDate(d)).ToList()
				};
			}

			foreach (var kind in Enum.GetValues(typeof(ShiftDayExceptionKinds)).Cast<ShiftDayExceptionKinds>())
				model.ExceptionKinds.Add(new SimpleChoice { Value = ((int)kind).ToString(CultureInfo.InvariantCulture), Text = L("ExceptionKind." + kind) });

			foreach (var e in (await _rotations.GetExceptionsAsync(DepartmentId, shift.ShiftId, today, today.AddDays(ListDaysAhead)) ?? new List<ShiftDayException>()).OrderBy(e => e.Day))
			{
				model.Exceptions.Add(new DayExceptionRow
				{
					Id = e.ShiftDayExceptionId, Day = FormatDate(e.Day), Kind = L("ExceptionKind." + (ShiftDayExceptionKinds)e.Kind), MovedTo = FormatDate(e.MovedToDay), Note = e.Note
				});
			}

			// SM2 VS9: standing rows are effective-dated; members on the shift today or joining it later.
			var memberIds = Resgrid.Model.Roster.StandingRoster.OnOrAfter(shift.Personnel, today).Select(p => p.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			var rules = await _rotations.GetReliefRulesAsync(DepartmentId, shift.ShiftId) ?? new List<ReliefRule>();
			var editing = rules.FirstOrDefault(r => r.IsActive);
			// Relief days as time off (SM3, D45): the types are offered while Shifts time off is on; a rule's type name shows either way.
			model.TimeOffEnabled = await _timeOff.IsEnabledAsync(DepartmentId);
			var timeOffTypes = model.TimeOffEnabled || rules.Any(r => r.TimeOffTypeId.HasValue)
				? await _timeOff.GetTypesAsync(DepartmentId, true) ?? new List<TimeOffType>()
				: new List<TimeOffType>();
			var typeNames = timeOffTypes.GroupBy(t => t.TimeOffTypeId).ToDictionary(t => t.Key, t => t.First().Name);
			if (model.TimeOffEnabled)
				foreach (var type in timeOffTypes.Where(t => !t.IsArchived || t.TimeOffTypeId == editing?.TimeOffTypeId).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase))
					model.TimeOffTypes.Add(new SimpleChoice { Value = type.TimeOffTypeId.ToString(CultureInfo.InvariantCulture), Text = type.Name, Selected = type.TimeOffTypeId == editing?.TimeOffTypeId });
			var editingGroups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var rule in rules.OrderByDescending(r => r.IsActive).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var members = await _rotations.GetReliefMembersAsync(DepartmentId, rule.ReliefRuleId) ?? new List<ReliefRuleMember>();
				if (rule == editing)
					foreach (var m in members)
						editingGroups[m.UserId] = m.ReliefGroup;
				model.ReliefRules.Add(new ReliefRuleRow
				{
					Id = rule.ReliefRuleId, Name = rule.Name, EveryNthTour = rule.EveryNthTour, IsActive = rule.IsActive, AppliedThrough = FormatDate(rule.AppliedThrough),
					TimeOffType = rule.TimeOffTypeId.HasValue && typeNames.TryGetValue(rule.TimeOffTypeId.Value, out var typeName) ? typeName : null,
					Members = members.OrderBy(m => m.ReliefGroup).Select(m => L("ReliefMemberGroup", NameFor(m.UserId), m.ReliefGroup)).ToList()
				});
			}

			model.ReliefInput = new ReliefRuleInput
			{
				ShiftId = shift.ShiftId, ReliefRuleId = editing?.ReliefRuleId ?? 0, Name = editing?.Name ?? L("DefaultReliefName"),
				EveryNthTour = editing?.EveryNthTour ?? model.SuggestedEveryNthTour ?? 7, Groups = editingGroups, TimeOffTypeId = editing?.TimeOffTypeId
			};
			foreach (var userId in memberIds.OrderBy(u => NameFor(u), StringComparer.CurrentCultureIgnoreCase))
				model.Members.Add(new ShiftMemberRow { UserId = userId, Name = NameFor(userId), Group = editingGroups.TryGetValue(userId, out var g) ? g : 0 });

			foreach (var day in (await _rotations.GetReliefDaysAsync(DepartmentId, today.AddDays(-7), today.AddDays(90)) ?? new List<ShiftReliefDay>())
				         .Where(d => d.ShiftId == shift.ShiftId).OrderBy(d => d.Day).ThenBy(d => NameFor(d.UserId), StringComparer.CurrentCultureIgnoreCase))
			{
				model.ReliefDays.Add(new ReliefDayRow
				{
					Id = day.ShiftReliefDayId, Member = NameFor(day.UserId), Day = FormatDate(day.Day), Cancelled = day.CancelledOn.HasValue, Past = day.Day.Date <= today,
					AsTimeOff = day.TimeOffRequestId.HasValue
				});
			}

			return model;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Shift(ShiftRotationInput input, CancellationToken cancellationToken)
		{
			input ??= new ShiftRotationInput();
			var shift = await ShiftAsync(input.ShiftId);
			if (shift == null || !CanManageShift(shift))
				return NotFound();

			var department = await DepartmentAsync();
			var current = await _rotations.GetRotationForShiftAsync(DepartmentId, shift.ShiftId);
			if (!TryDate(input.AnchorDate, out var anchor))
				return View(await ShiftViewAsync(shift, department, current, input, new[] { L("Error.InvalidAnchor") }));

			var binding = new ShiftRotation
			{
				ShiftRotationId = current?.ShiftRotationId ?? 0, DepartmentId = DepartmentId, ShiftId = shift.ShiftId, RotationPatternId = input.RotationPatternId,
				Crew = input.Crew?.Trim(), ShiftCode = string.IsNullOrWhiteSpace(input.ShiftCode) ? null : input.ShiftCode.Trim(), AnchorDate = anchor,
				GenerateDaysAhead = input.GenerateDaysAhead, IsActive = true, CreatedOn = current?.CreatedOn ?? default, CreatedByUserId = current?.CreatedByUserId
			};

			if (!string.Equals(input.Submit, "apply", StringComparison.OrdinalIgnoreCase))
			{
				// The preview honours the removal option the apply will use: with it off nothing is listed for removal (CR135).
				var preview = await _rotations.PreviewAsync(binding, UserId, input.RemoveOffPatternDays);
				return View(await ShiftViewAsync(shift, department, current, input, preview.Succeeded ? null : new[] { ErrorText(preview) }, preview.Value));
			}

			var outcome = await _rotations.SaveRotationAsync(binding, input.RemoveOffPatternDays, UserId, cancellationToken);
			if (!outcome.Succeeded)
				return View(await ShiftViewAsync(shift, department, current, input, new[] { ErrorText(outcome) }));

			Flash(L("RotationApplied", outcome.Value.DaysToAdd.Count, outcome.Value.DaysToRemove.Count, outcome.Value.DaysKept.Count, outcome.Value.ReliefDaysWritten));
			return RedirectToAction(nameof(Shift), new { id = shift.ShiftId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RemoveRotation(int shiftId, CancellationToken cancellationToken)
		{
			var outcome = await _rotations.RemoveRotationAsync(DepartmentId, shiftId, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("RotationRemoved") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Shift), new { id = shiftId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveException(DayExceptionInput input, CancellationToken cancellationToken)
		{
			input ??= new DayExceptionInput();
			if (!TryDate(input.Day, out var day))
			{
				Flash(error: L("Error.InvalidException"));
				return RedirectToAction(nameof(Shift), new { id = input.ShiftId });
			}

			DateTime? movedTo = null;
			if (input.Kind == (int)ShiftDayExceptionKinds.Moved)
			{
				if (!TryDate(input.MovedToDay, out var target))
				{
					Flash(error: L("Error.InvalidException"));
					return RedirectToAction(nameof(Shift), new { id = input.ShiftId });
				}
				movedTo = target;
			}

			var outcome = await _rotations.SaveExceptionAsync(new ShiftDayException
			{
				DepartmentId = DepartmentId, ShiftId = input.ShiftId, Day = day, Kind = input.Kind, MovedToDay = movedTo,
				Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim()
			}, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("ExceptionSaved") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Shift), new { id = input.ShiftId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteException(int id, int shiftId, CancellationToken cancellationToken)
		{
			var outcome = await _rotations.DeleteExceptionAsync(DepartmentId, id, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("ExceptionDeleted") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Shift), new { id = shiftId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveReliefRule(ReliefRuleInput input, CancellationToken cancellationToken)
		{
			input ??= new ReliefRuleInput();
			var groups = (input.Groups ?? new Dictionary<string, int>()).Where(g => g.Value > 0 && !string.IsNullOrWhiteSpace(g.Key))
				.ToDictionary(g => g.Key, g => g.Value, StringComparer.OrdinalIgnoreCase);
			var outcome = await _rotations.SaveReliefRuleAsync(new ReliefRule
			{
				ReliefRuleId = input.ReliefRuleId, DepartmentId = DepartmentId, ShiftId = input.ShiftId, Name = input.Name?.Trim(), EveryNthTour = input.EveryNthTour,
				TimeOffTypeId = input.TimeOffTypeId > 0 ? input.TimeOffTypeId : null, IsActive = true
			}, groups, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("ReliefRuleSaved") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Shift), new { id = input.ShiftId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteReliefRule(int id, int shiftId, CancellationToken cancellationToken)
		{
			var outcome = await _rotations.DeleteReliefRuleAsync(DepartmentId, id, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("ReliefRuleDeleted") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Shift), new { id = shiftId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> CancelReliefDay(int id, int shiftId, CancellationToken cancellationToken)
		{
			var outcome = await _rotations.CancelReliefDayAsync(DepartmentId, id, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("ReliefDayCancelled") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Shift), new { id = shiftId });
		}

		// ---------------------------------------------------------------- positions

		[HttpGet]
		public async Task<IActionResult> Positions(int id, int? positionId)
		{
			var shift = await ShiftAsync(id);
			if (shift == null || !CanManageShift(shift))
				return NotFound();

			var input = new ShiftPositionInput { ShiftId = id };
			if (positionId.GetValueOrDefault() > 0)
			{
				var position = (await _positions.GetPositionsAsync(DepartmentId, id) ?? new List<ShiftPosition>()).FirstOrDefault(p => p.ShiftPositionId == positionId.Value);
				if (position == null)
					return NotFound();
				input = new ShiftPositionInput
				{
					ShiftId = id, ShiftPositionId = position.ShiftPositionId, Name = position.Name, DepartmentGroupId = position.DepartmentGroupId,
					RequiredRoleId = position.RequiredRoleId, UnitId = position.UnitId, MinimumCount = position.MinimumCount, IsRequired = position.IsRequired,
					QualificationMode = position.QualificationMode, ActiveFrom = FormatMinute(position.ActiveFromMinute), ActiveTo = FormatMinute(position.ActiveToMinute),
					SortOrder = position.SortOrder
				};
			}
			return View(await PositionsViewAsync(shift, input));
		}

		private async Task<ShiftPositionsView> PositionsViewAsync(Shift shift, ShiftPositionInput input, IEnumerable<string> errors = null)
		{
			var department = await DepartmentAsync();
			var groups = (await _groups.GetAllGroupsForDepartmentAsync(DepartmentId) ?? new List<DepartmentGroup>()).GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First().Name);
			var roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).GroupBy(r => r.PersonnelRoleId).ToDictionary(r => r.Key, r => r.First().Name);
			var units = (await _units.GetUnitsForDepartmentAsync(DepartmentId) ?? new List<Unit>()).GroupBy(u => u.UnitId).ToDictionary(u => u.Key, u => u.First().Name);

			var model = new ShiftPositionsView { ShiftId = shift.ShiftId, ShiftName = shift.Name, Input = input };
			if (errors != null)
				model.Errors.AddRange(errors);

			foreach (var p in (await _positions.GetPositionsAsync(DepartmentId, shift.ShiftId) ?? new List<ShiftPosition>()).OrderBy(p => p.SortOrder).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				model.Positions.Add(new ShiftPositionRow
				{
					Id = p.ShiftPositionId, Name = p.Name, MinimumCount = p.MinimumCount, IsRequired = p.IsRequired, SortOrder = p.SortOrder,
					Group = p.DepartmentGroupId.HasValue && groups.TryGetValue(p.DepartmentGroupId.Value, out var gn) ? gn : L("AnyGroup"),
					Role = p.RequiredRoleId.HasValue && roles.TryGetValue(p.RequiredRoleId.Value, out var rn) ? rn : L("AnyRole"),
					Unit = p.UnitId.HasValue && units.TryGetValue(p.UnitId.Value, out var un) ? un : string.Empty,
					Mode = L("Mode." + (SeatQualificationModes)p.QualificationMode),
					Window = p.ActiveFromMinute.HasValue && p.ActiveToMinute.HasValue ? FormatMinute(p.ActiveFromMinute) + "–" + FormatMinute(p.ActiveToMinute) : L("WholeDay")
				});
			}

			model.Groups.Add(new SimpleChoice { Value = string.Empty, Text = L("AnyGroup") });
			foreach (var g in (shift.Groups ?? new List<ShiftGroup>()).Select(g => g.DepartmentGroupId).Distinct())
				model.Groups.Add(new SimpleChoice { Value = g.ToString(CultureInfo.InvariantCulture), Text = groups.TryGetValue(g, out var n) ? n : g.ToString(CultureInfo.InvariantCulture), Selected = input.DepartmentGroupId == g });
			model.Roles.Add(new SimpleChoice { Value = string.Empty, Text = L("AnyRole") });
			foreach (var r in roles.OrderBy(r => r.Value, StringComparer.CurrentCultureIgnoreCase))
				model.Roles.Add(new SimpleChoice { Value = r.Key.ToString(CultureInfo.InvariantCulture), Text = r.Value, Selected = input.RequiredRoleId == r.Key });
			model.Units.Add(new SimpleChoice { Value = string.Empty, Text = L("NoUnit") });
			foreach (var u in units.OrderBy(u => u.Value, StringComparer.CurrentCultureIgnoreCase))
				model.Units.Add(new SimpleChoice { Value = u.Key.ToString(CultureInfo.InvariantCulture), Text = u.Value, Selected = input.UnitId == u.Key });
			foreach (var mode in Enum.GetValues(typeof(SeatQualificationModes)).Cast<SeatQualificationModes>())
				model.Modes.Add(new SimpleChoice { Value = ((int)mode).ToString(CultureInfo.InvariantCulture), Text = L("Mode." + mode), Selected = input.QualificationMode == (int)mode });

			var today = LocalToday(department);
			foreach (var day in (shift.Days ?? new List<ShiftDay>()).Where(d => d.Day.Date >= today).OrderBy(d => d.Day).Take(14))
				model.UpcomingDays.Add(new UpcomingDayRow { ShiftDayId = day.ShiftDayId, Day = FormatDate(day.Day) });
			return model;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Positions(ShiftPositionInput input, CancellationToken cancellationToken)
		{
			input ??= new ShiftPositionInput();
			var shift = await ShiftAsync(input.ShiftId);
			if (shift == null || !CanManageShift(shift))
				return NotFound();

			var from = ParseMinute(input.ActiveFrom);
			var to = ParseMinute(input.ActiveTo);
			if (from == -1 || to == -1 || from.HasValue != to.HasValue)
				return View(await PositionsViewAsync(shift, input, new[] { L("Error.InvalidWindow") }));

			var existing = input.ShiftPositionId > 0
				? (await _positions.GetPositionsAsync(DepartmentId, shift.ShiftId) ?? new List<ShiftPosition>()).FirstOrDefault(p => p.ShiftPositionId == input.ShiftPositionId)
				: null;
			if (input.ShiftPositionId > 0 && existing == null)
				return NotFound();

			var outcome = await _positions.SavePositionAsync(new ShiftPosition
			{
				ShiftPositionId = input.ShiftPositionId, DepartmentId = DepartmentId, ShiftId = shift.ShiftId, Name = input.Name?.Trim(),
				DepartmentGroupId = input.DepartmentGroupId, RequiredRoleId = input.RequiredRoleId, UnitId = input.UnitId, MinimumCount = input.MinimumCount,
				IsRequired = input.IsRequired, QualificationMode = input.QualificationMode, ActiveFromMinute = from, ActiveToMinute = to, SortOrder = input.SortOrder,
				CreatedOn = existing?.CreatedOn ?? default, CreatedByUserId = existing?.CreatedByUserId
			}, UserId, cancellationToken);
			if (!outcome.Succeeded)
				return View(await PositionsViewAsync(shift, input, new[] { ErrorText(outcome) }));

			Flash(L("PositionSaved", outcome.Value.Name));
			return RedirectToAction(nameof(Positions), new { id = shift.ShiftId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeletePosition(int id, int shiftId, CancellationToken cancellationToken)
		{
			var outcome = await _positions.DeletePositionAsync(DepartmentId, id, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("PositionDeleted") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Positions), new { id = shiftId });
		}

		// ---------------------------------------------------------------- role coverage

		[HttpGet]
		public async Task<IActionResult> Coverage()
		{
			if (!_access.CanManageDepartment)
				return NotFound();
			return View(await CoverageViewAsync(new RoleCoverageInput()));
		}

		private async Task<RoleCoverageView> CoverageViewAsync(RoleCoverageInput input, IEnumerable<string> errors = null)
		{
			var roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).GroupBy(r => r.PersonnelRoleId).ToDictionary(r => r.Key, r => r.First().Name);
			var model = new RoleCoverageView { Input = input };
			if (errors != null)
				model.Errors.AddRange(errors);
			foreach (var c in await _positions.GetCoveragesAsync(DepartmentId) ?? new List<PersonnelRoleCoverage>())
			{
				model.Rows.Add(new RoleCoverageRow
				{
					Id = c.PersonnelRoleCoverageId, Role = roles.TryGetValue(c.RoleId, out var r) ? r : L("UnknownRole"),
					CoversRole = roles.TryGetValue(c.CoversRoleId, out var cr) ? cr : L("UnknownRole"), IsActing = c.IsActing, PayCode = c.PayCode
				});
			}
			model.Rows = model.Rows.OrderBy(r => r.CoversRole, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.Role, StringComparer.CurrentCultureIgnoreCase).ToList();
			foreach (var r in roles.OrderBy(r => r.Value, StringComparer.CurrentCultureIgnoreCase))
				model.Roles.Add(new SimpleChoice { Value = r.Key.ToString(CultureInfo.InvariantCulture), Text = r.Value });
			return model;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Coverage(RoleCoverageInput input, CancellationToken cancellationToken)
		{
			if (!_access.CanManageDepartment)
				return NotFound();
			input ??= new RoleCoverageInput();
			var outcome = await _positions.SaveCoverageAsync(new PersonnelRoleCoverage
			{
				DepartmentId = DepartmentId, RoleId = input.RoleId, CoversRoleId = input.CoversRoleId, IsActing = input.IsActing,
				PayCode = string.IsNullOrWhiteSpace(input.PayCode) ? null : input.PayCode.Trim()
			}, UserId, cancellationToken);
			if (!outcome.Succeeded)
				return View(await CoverageViewAsync(input, new[] { ErrorText(outcome) }));

			Flash(L("CoverageSaved"));
			return RedirectToAction(nameof(Coverage));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeleteCoverage(int id, CancellationToken cancellationToken)
		{
			var outcome = await _positions.DeleteCoverageAsync(DepartmentId, id, UserId, cancellationToken);
			Flash(outcome.Succeeded ? L("CoverageDeleted") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Coverage));
		}

		// ---------------------------------------------------------------- a shift day's seats

		/// <summary>A shift day's seats at its start, or at <paramref name="at"/> (a UTC moment, "yyyy-MM-ddTHH:mm:ssZ": the coverage page's shortage time).</summary>
		[HttpGet]
		public async Task<IActionResult> Day(int id, string at = null)
		{
			var day = await _shifts.GetShiftDayByIdAsync(id);
			if (day == null)
				return NotFound();
			var shift = await ShiftAsync(day.ShiftId);
			if (shift == null)
				return NotFound();

			DateTime? atUtc = null;
			if (!string.IsNullOrWhiteSpace(at) &&
			    DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var moment))
				atUtc = DateTime.SpecifyKind(moment, DateTimeKind.Utc);
			// Suggestions read the department's off-duty members, availability and certifications: worked out for whoever can manage the shift.
			var canManage = CanManageShift(shift);
			var evaluation = await _positions.EvaluateDayAsync(DepartmentId, id, atUtc, canManage);
			if (evaluation == null)
				return NotFound();

			var department = await DepartmentAsync();
			await NamesAsync();
			var roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).GroupBy(r => r.PersonnelRoleId).ToDictionary(r => r.Key, r => r.First().Name);
			string RoleName(int? roleId) => roleId.HasValue && roles.TryGetValue(roleId.Value, out var rn) ? rn : string.Empty;
			var positionNames = evaluation.Positions.Where(f => f.Position != null).GroupBy(f => f.Position.ShiftPositionId).ToDictionary(f => f.Key, f => f.First().Position.Name);
			var model = new DayPositionsView
			{
				ShiftId = shift.ShiftId, ShiftDayId = id, ShiftName = shift.Name, Day = FormatDate(day.Day),
				Window = FormatInstant(evaluation.StartsOnUtc, department) + " – " + FormatInstant(evaluation.EndsOnUtc, department),
				CanManage = canManage, RequiredShortfall = evaluation.RequiredShortfall, HasSuggestions = evaluation.HasSuggestions, At = at
			};
			foreach (var fill in evaluation.Positions)
			{
				model.Positions.Add(new DayPositionRow
				{
					ShiftPositionId = fill.Position?.ShiftPositionId ?? 0,
					Name = fill.Position?.Name, IsRequired = fill.Position?.IsRequired ?? false, Active = fill.Active, MinimumCount = fill.Position?.MinimumCount ?? 0,
					Shortfall = fill.Shortfall,
					Seats = fill.Seats.Select(s => new DaySeatRow
					{
						Name = NameFor(s.UserId), Acting = s.Acting, PayCode = s.PayCode, QualificationWarning = s.QualificationWarning, ViaRole = RoleName(s.ViaRoleId),
						Overridden = s.Overridden, ShiftSeatOverrideId = s.ShiftSeatOverrideId
					}).ToList(),
					Blocked = (fill.BlockedUserIds ?? new List<string>()).Select(NameFor).ToList(),
					BlockedMembers = (fill.BlockedUserIds ?? new List<string>()).Select(u => new DayMemberRow { UserId = u, Name = NameFor(u) }).ToList(),
					Suggestions = (fill.Suggestions ?? new List<SeatSuggestion>()).Select(g => new DaySuggestionRow
					{
						MoveUp = g.Kind == SeatSuggestionKinds.MoveUp, Name = NameFor(g.UserId), ViaRole = RoleName(g.ViaRoleId), Acting = g.Acting, PayCode = g.PayCode,
						QualificationWarning = g.QualificationWarning, StandBy = g.StandBy,
						FromPosition = g.FromShiftPositionId.HasValue && positionNames.TryGetValue(g.FromShiftPositionId.Value, out var from) ? from : null,
						FromOptionalSeat = g.FromOptionalSeat, Backfill = string.IsNullOrWhiteSpace(g.BackfillUserId) ? null : NameFor(g.BackfillUserId),
						BackfillOnDuty = g.BackfillOnDuty
					}).ToList()
				});
			}

			await HandoverAsync(model);
			return View(model);
		}

		/// <summary>Template keys (any pack) whose department clone is a shift handover record (§4.4 handover from the roster day, free tier).</summary>
		public const string HandoverTemplateSuffix = ".shift-handover";

		/// <summary>
		/// The day's "Start handover" link: the department's published, not retired handover record (cloned from a shift-handover template) for a
		/// member who may create records; otherwise, for a member who may change record definitions, a link to the template catalog. Records off:
		/// neither. A failed read leaves both out.
		/// </summary>
		private async Task HandoverAsync(DayPositionsView model)
		{
			try
			{
				var state = await _records.GetModuleStateAsync(DepartmentId);
				if (state == null || !state.RecordsUsable)
					return;
				var handover = (await _recordDefinitions.ListAsync(DepartmentId) ?? new List<RecordDefinitionSummary>())
					.Where(d => !d.Retired && d.PublishedVersion.HasValue && !string.IsNullOrWhiteSpace(d.TemplateKey) &&
					            d.TemplateKey.EndsWith(HandoverTemplateSuffix, StringComparison.OrdinalIgnoreCase))
					.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).FirstOrDefault();
				if (handover != null && ClaimsAuthorizationHelper.CanCreateRecord())
					model.HandoverDefinitionKey = handover.Key;
				else if (handover == null && User.HasClaim(ResgridClaimTypes.Resources.RecordDefinition, ResgridClaimTypes.Actions.Update))
					model.CanInstallHandover = true;
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
			}
		}

		/// <summary>Seats a member the seat's Block mode keeps out, on this shift day only (audited with the request's IP and user agent).</summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> OverrideSeat(int shiftDayId, int shiftPositionId, string memberUserId, string at, CancellationToken cancellationToken)
		{
			var outcome = await _positions.OverrideSeatAsync(DepartmentId, shiftDayId, shiftPositionId, memberUserId, UserId,
				IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString(), cancellationToken);
			Flash(outcome.Succeeded ? L("SeatOverridden") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Day), new { id = shiftDayId, at = string.IsNullOrWhiteSpace(at) ? null : at });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> RemoveSeatOverride(int id, int shiftDayId, string at, CancellationToken cancellationToken)
		{
			var outcome = await _positions.RemoveSeatOverrideAsync(DepartmentId, id, UserId, IpAddressHelper.GetRequestIP(Request, true),
				Request.Headers["User-Agent"].ToString(), cancellationToken);
			Flash(outcome.Succeeded ? L("SeatOverrideRemoved") : null, outcome.Succeeded ? null : ErrorText(outcome));
			return RedirectToAction(nameof(Day), new { id = shiftDayId, at = string.IsNullOrWhiteSpace(at) ? null : at });
		}
	}
}
