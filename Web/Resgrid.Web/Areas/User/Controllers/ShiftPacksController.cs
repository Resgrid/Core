using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Models.ShiftPacks;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Packs (Shifts SM9, shifts plan SM9; free segment packs): the packs hub (a card per pack the member may use: activity points,
	/// response objectives, ECC, EMS demand, EOC, deployment alerts, and where the Canada / Ontario ESA labor rule packs and the pay presets live),
	/// and the four operational packs department admins configure: ECC (console position presets → SM3 positions, CTO/trainee pairing and its
	/// findings, the RETAINS-style net-available-hours / FTE calculator), EMS demand (hour-of-week demand curve and unit hour utilization with CSV),
	/// EOC (activation levels → positions, depth targets, operational-period templates, and the planner) and SAR/WL deployment rotation alerts
	/// (settings and who is deployed with their day count). Every page 404s while the Shifts module or the pack's flag is off, or for a member
	/// who may not use it. The pack services enforce every rule; this controller shapes pages.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftPacksController : SecureBaseController
	{
		public const string ShellKey = "ShiftPacksShell";
		public const string MessageKey = "ShiftPacksMessage";
		public const string ErrorKey = "ShiftPacksError";
		public const string ErrorDetailsKey = "ShiftPacksErrorDetails";
		public const string PositionsKey = "ShiftPacksPositions";

		private readonly IShiftPacksService _packs;
		private readonly IEccPackService _ecc;
		private readonly IEmsDemandService _ems;
		private readonly IEocPackService _eoc;
		private readonly IDeploymentAlertsService _alerts;
		private readonly IShiftsService _shifts;
		private readonly IPersonnelRolesService _roles;
		private readonly IDepartmentsService _departments;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftPacks.ShiftPacks> _text;

		private ShiftPackAccess _access;

		public ShiftPacksController(IShiftPacksService packs, IEccPackService ecc, IEmsDemandService ems, IEocPackService eoc, IDeploymentAlertsService alerts,
			IShiftsService shifts, IPersonnelRolesService roles, IDepartmentsService departments,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftPacks.ShiftPacks> text)
		{
			_packs = packs;
			_ecc = ecc;
			_ems = ems;
			_eoc = eoc;
			_alerts = alerts;
			_shifts = shifts;
			_roles = roles;
			_departments = departments;
			_text = text;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			if (!SettingsHelper.IsShiftsEnabled())
			{
				context.Result = NotFound();
				return;
			}
			_access = await _packs.GetAccessAsync(DepartmentId, UserId);
			if (_access == null || !_access.IsMember || !_access.Any)
			{
				context.Result = NotFound();
				return;
			}

			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new ShiftPacksShellView
			{
				Access = _access,
				Message = isGet ? TempData?[MessageKey] as string : null,
				Error = isGet ? TempData?[ErrorKey] as string : null,
				ErrorDetails = isGet && TempData?[ErrorDetailsKey] is string details && !string.IsNullOrEmpty(details)
					? details.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList()
					: new List<string>()
			};

			var executed = await next();
			if (executed.Exception is ShiftPackException refused && !executed.ExceptionHandled)
			{
				// A refusal the action did not turn into a message: 404 for a pack turned off, otherwise the hub with the reason.
				executed.ExceptionHandled = true;
				if (refused.StatusCode == 404)
				{
					executed.Result = NotFound();
				}
				else
				{
					Flash(error: ErrorText(refused), details: ErrorDetails(refused));
					executed.Result = RedirectToAction(nameof(Index));
				}
			}
		}

		private string L(string key) => _text[key].Value;

		private string L(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, _text[key].Value, args);

		private string Lookup(string key, string fallback)
		{
			var text = _text[key];
			return text == null || text.ResourceNotFound ? fallback : text.Value;
		}

		private void Flash(string message = null, string error = null, IEnumerable<string> details = null)
		{
			if (TempData == null)
				return;
			if (!string.IsNullOrWhiteSpace(message))
				TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error))
				TempData[ErrorKey] = error;
			var list = (details ?? Enumerable.Empty<string>()).Where(d => !string.IsNullOrWhiteSpace(d)).ToList();
			if (list.Count > 0)
				TempData[ErrorDetailsKey] = string.Join("\n", list);
		}

		/// <summary>A refusal as the admin reads it ("Error.{code}").</summary>
		internal string ErrorText(ShiftPackException ex) => Lookup("Error." + ex.Code, L("Error.Generic"));

		/// <summary>Each validation code as a sentence ("Invalid.{code}"; a level- or row-scoped code "Position:2" reads its prefix).</summary>
		internal List<string> ErrorDetails(ShiftPackException ex) =>
			(ex.Errors ?? Array.Empty<string>()).Select(code =>
			{
				var name = code.Split(':')[0];
				return Lookup("Invalid." + name, code);
			}).Distinct().ToList();

		private string IpAddress()
		{
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; }
		}

		private string UserAgent => Request?.Headers["User-Agent"].ToString();

		private bool Can(string packKey) => _access.CanConfigure && OperationalPackGate.IsOn(_access, packKey);

		// ---------------------------------------------------------------- hub

		[HttpGet]
		public IActionResult Index()
		{
			return View(BuildHub(_access, L));
		}

		/// <summary>The hub's cards in order, each only when the member may open it.</summary>
		public static PacksHubView BuildHub(ShiftPackAccess access, Func<string, string> text)
		{
			var hub = new PacksHubView { IsDepartmentAdmin = access?.IsDepartmentAdmin == true };
			if (access == null)
				return hub;
			void Add(string key, string icon, string controller, string action, string note = null) => hub.Cards.Add(new PackCardView
			{
				Key = key, Title = text("Pack." + key + ".Title"), Description = text("Pack." + key + ".Description"), Icon = icon, Controller = controller,
				Action = action, Note = note
			});

			if (access.ActivityPoints)
				Add(ShiftPackKeys.ActivityPoints, "fa-star", "ActivityPoints", "Index");
			if (access.CanConfigure && access.ResponseObjectives)
				Add(ShiftPackKeys.ResponseObjectives, "fa-clock-o", "ResponseObjectives", "Index");
			if (access.CanConfigure && access.Ecc)
				Add(ShiftPackKeys.Ecc, "fa-headphones", "ShiftPacks", "Ecc", text("Pack.ecc.Note"));
			if (access.CanConfigure && access.EmsDemand)
				Add(ShiftPackKeys.EmsDemand, "fa-ambulance", "ShiftPacks", "EmsDemand");
			if (access.CanConfigure && access.Eoc)
				Add(ShiftPackKeys.Eoc, "fa-sitemap", "ShiftPacks", "Eoc", text("Pack.eoc.Note"));
			if (access.CanConfigure && access.DeploymentAlerts)
				Add(ShiftPackKeys.DeploymentAlerts, "fa-plane", "ShiftPacks", "Deployments", text("Pack.deployment-alerts.Note"));
			return hub;
		}

		// ---------------------------------------------------------------- ECC

		[HttpGet]
		public async Task<IActionResult> Ecc()
		{
			if (!Can(ShiftPackKeys.Ecc))
				return NotFound();
			var model = new EccPageView
			{
				Pack = await _ecc.GetAsync(DepartmentId, UserId),
				Shifts = await ShiftOptionsAsync(),
				Roles = await RoleOptionsAsync()
			};
			if (TempData?[PositionsKey] is string positions && !string.IsNullOrEmpty(positions))
				model.LastPositions = JsonConvert.DeserializeObject<EccPositionsResult>(positions);
			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EccPositions(int shiftId, List<string> presetKeys, CancellationToken cancellationToken)
		{
			if (!Can(ShiftPackKeys.Ecc))
				return NotFound();
			try
			{
				var result = await _ecc.AddConsolePositionsAsync(DepartmentId, UserId, shiftId, presetKeys ?? new List<string>(), cancellationToken);
				if (TempData != null)
					TempData[PositionsKey] = JsonConvert.SerializeObject(result);
				var added = result.Positions.Count(p => p.Outcome == EccPositionOutcomes.Added);
				if (result.Positions.Any(p => p.Outcome == EccPositionOutcomes.Failed))
					Flash(error: L("Ecc.PositionsFailed"));
				else
					Flash(L("Ecc.PositionsAdded", added));
			}
			catch (ShiftPackException ex) when (ex.StatusCode != 404 || ex.Code == "ShiftNotFound")
			{
				Flash(error: ErrorText(ex), details: ErrorDetails(ex));
			}
			return RedirectToAction(nameof(Ecc));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EccPairing(EccPairingInput input)
		{
			if (!Can(ShiftPackKeys.Ecc))
				return NotFound();
			input ??= new EccPairingInput();
			var pack = await _ecc.GetAsync(DepartmentId, UserId);
			var settings = pack.Settings;
			settings.PairingEnabled = input.PairingEnabled;
			settings.TraineeRoleIds = input.TraineeRoleIds ?? new List<int>();
			settings.CtoRoleIds = input.CtoRoleIds ?? new List<int>();
			settings.SamePosition = input.SamePosition;
			settings.ShiftIds = input.ShiftIds ?? new List<int>();
			if (await SaveAsync(() => _ecc.SaveSettingsAsync(DepartmentId, UserId, settings, input.Revision, IpAddress(), UserAgent)))
				Flash(L("Saved"));
			return RedirectToAction(nameof(Ecc));
		}

		[HttpGet]
		public async Task<IActionResult> EccCalculator()
		{
			if (!Can(ShiftPackKeys.Ecc))
				return NotFound();
			var pack = await _ecc.GetAsync(DepartmentId, UserId);
			return View(new EccCalculatorView { Revision = pack.Revision, Input = pack.Settings.Calculator, Result = pack.Calculator, Source = pack.Source });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EccCalculator(EccCalculatorInput input)
		{
			if (!Can(ShiftPackKeys.Ecc))
				return NotFound();
			input ??= new EccCalculatorInput();
			var calculator = ToCalculator(input);
			var view = new EccCalculatorView { Revision = input.Revision, Input = calculator, Source = EccPresets.RetainsSource, Unsaved = true };
			try
			{
				view.Result = _ecc.Calculate(calculator);
			}
			catch (ShiftPackException ex)
			{
				ShowNow(ex);
				return View(view);
			}

			if (!string.Equals(input.Command, "save", StringComparison.OrdinalIgnoreCase))
				return View(view);

			var pack = await _ecc.GetAsync(DepartmentId, UserId);
			var settings = pack.Settings;
			settings.Calculator = calculator;
			if (await SaveAsync(() => _ecc.SaveSettingsAsync(DepartmentId, UserId, settings, input.Revision, IpAddress(), UserAgent)))
			{
				Flash(L("Saved"));
				return RedirectToAction(nameof(EccCalculator));
			}
			// The refusal is flashed for the next GET; show it now and keep the figures entered.
			ShowFlashedNow();
			return View(view);
		}

		/// <summary>
		/// The form's figures as calculator input (blank rows dropped). Numbers are read with the invariant culture; one that cannot be read becomes
		/// -1 so the calculator's validation refuses it rather than a silent 0.
		/// </summary>
		public static NetAvailableHoursInput ToCalculator(EccCalculatorInput input) => new NetAvailableHoursInput
		{
			ScheduledHoursPerYear = Number(input?.ScheduledHoursPerYear),
			WeeksPerYear = Number(input?.WeeksPerYear),
			TurnoverPercent = string.IsNullOrWhiteSpace(input?.TurnoverPercent) ? 0m : Number(input.TurnoverPercent),
			Deductions = (input?.Deductions ?? new List<DeductionInput>()).Where(d => d != null && (!string.IsNullOrWhiteSpace(d.Name) || !string.IsNullOrWhiteSpace(d.Hours)))
				.Select(d => new NetHoursDeduction { Name = d.Name?.Trim(), Hours = string.IsNullOrWhiteSpace(d.Hours) ? 0m : Number(d.Hours) }).ToList(),
			Positions = (input?.Positions ?? new List<CoveragePositionInput>()).Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name))
				.Select(p => new CoveragePosition { Name = p.Name.Trim(), HoursPerDay = Number(p.HoursPerDay), DaysPerWeek = Number(p.DaysPerWeek), Staff = p.Staff }).ToList()
		};

		/// <summary>A posted number read with the invariant culture; -1 when blank or unreadable.</summary>
		public static decimal Number(string value) =>
			decimal.TryParse((value ?? string.Empty).Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : -1m;

		[HttpGet]
		public async Task<IActionResult> EccFindings(int? days, CancellationToken cancellationToken)
		{
			if (!Can(ShiftPackKeys.Ecc))
				return NotFound();
			var span = EccPackService.ClampDays(days ?? EccPackService.DefaultPairingDays);
			var pack = await _ecc.GetAsync(DepartmentId, UserId);
			var model = new EccPairingPageView
			{
				Settings = pack.Settings,
				DayOptions = new[] { 7, 14, 21, 28 }.Append(span).Distinct().OrderBy(d => d).ToList(),
				Roles = (await RoleOptionsAsync()).ToDictionary(r => r.Id, r => r.Name)
			};
			try
			{
				model.Pairing = await _ecc.GetPairingFindingsAsync(DepartmentId, UserId, span, cancellationToken);
			}
			catch (Resgrid.Model.Roster.RosterUnavailableException)
			{
				// Nothing was checked: the page shows its own roster notice in place of a checked range or "no findings".
				model.Pairing = new EccPairingView { Days = span, Configured = true };
				model.RosterUnavailable = true;
			}
			return View(model);
		}

		// ---------------------------------------------------------------- EMS demand

		[HttpGet]
		public async Task<IActionResult> EmsDemand(CancellationToken cancellationToken)
		{
			if (!Can(ShiftPackKeys.EmsDemand))
				return NotFound();
			var curve = await _ems.BuildCurveAsync(DepartmentId, UserId, cancellationToken);
			return View(BuildDemandPage(curve, CultureInfo.CurrentCulture));
		}

		public static EmsDemandPageView BuildDemandPage(EmsDemandCurveView curve, CultureInfo culture)
		{
			culture ??= CultureInfo.CurrentCulture;
			var days = CultureInfo.CurrentUICulture.DateTimeFormat.AbbreviatedDayNames.ToList();
			var page = new EmsDemandPageView { Curve = curve, DayNames = days };
			foreach (var hour in curve?.Curve?.Hours ?? new List<DemandHour>())
				page.Labels.Add(days[hour.DayOfWeek] + " " + hour.Hour.ToString("00", CultureInfo.InvariantCulture));
			var hours = curve?.Curve?.Hours ?? new List<DemandHour>();
			page.PeakHour = hours.Where(h => h.AverageCalls > 0).OrderByDescending(h => h.AverageCalls).ThenBy(h => h.HourOfWeek).FirstOrDefault();
			page.HoursOverHighWater = hours.Count(h => h.OverHighWater);
			return page;
		}

		[HttpGet]
		public async Task<IActionResult> EmsDemandCsv(CancellationToken cancellationToken)
		{
			if (!Can(ShiftPackKeys.EmsDemand))
				return NotFound();
			var curve = await _ems.BuildCurveAsync(DepartmentId, UserId, cancellationToken);
			var csv = DemandCsv(curve, CultureInfo.CurrentCulture, L);
			return File(new UTF8Encoding(true).GetBytes(csv), "text/csv", "ems-demand-" + DateTime.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv");
		}

		/// <summary>One row per hour of the week; numbers in invariant culture so a spreadsheet reads them the same everywhere.</summary>
		public static string DemandCsv(EmsDemandCurveView curve, CultureInfo culture, Func<string, string> text)
		{
			culture ??= CultureInfo.CurrentCulture;
			var days = CultureInfo.CurrentUICulture.DateTimeFormat.DayNames;
			var csv = new StringBuilder();
			csv.AppendLine(string.Join(",", new[]
			{
				"Csv.HourOfWeek", "Csv.Day", "Csv.Hour", "Csv.AverageCalls", "Csv.PeakCalls", "Csv.CommittedUnitHours", "Csv.PlannedUnits", "Csv.Uhu", "Csv.OverHighWater",
				"Csv.SuggestedUnits"
			}.Select(k => Quote(text(k)))));
			foreach (var hour in curve?.Curve?.Hours ?? new List<DemandHour>())
			{
				csv.AppendLine(string.Join(",", new[]
				{
					hour.HourOfWeek.ToString(CultureInfo.InvariantCulture), Quote(days[hour.DayOfWeek]), hour.Hour.ToString("00", CultureInfo.InvariantCulture) + ":00",
					hour.AverageCalls.ToString("0.##", CultureInfo.InvariantCulture), hour.PeakCalls.ToString(CultureInfo.InvariantCulture),
					hour.CommittedUnitHours.ToString("0.###", CultureInfo.InvariantCulture), hour.PlannedUnits?.ToString(CultureInfo.InvariantCulture) ?? "",
					hour.Uhu?.ToString("0.###", CultureInfo.InvariantCulture) ?? "", hour.OverHighWater ? "1" : "0",
					hour.SuggestedUnits?.ToString(CultureInfo.InvariantCulture) ?? ""
				}));
			}
			return csv.ToString();
		}

		/// <summary>A CSV cell, quoted; a cell a spreadsheet would run as a formula starts with an apostrophe.</summary>
		public static string Quote(string value)
		{
			var text = value ?? string.Empty;
			// A cell a spreadsheet would run as a formula is kept as text.
			if (text.Length > 0 && "=+-@\t\r".IndexOf(text[0]) >= 0)
				text = "'" + text;
			return "\"" + text.Replace("\"", "\"\"") + "\"";
		}

		[HttpGet]
		public async Task<IActionResult> EmsDemandSettings()
		{
			if (!Can(ShiftPackKeys.EmsDemand))
				return NotFound();
			var pack = await _ems.GetAsync(DepartmentId, UserId);
			return View(SettingsView(pack, null));
		}

		public static EmsDemandSettingsView SettingsView(EmsDemandView pack, List<int?> grid)
		{
			var settings = pack.Settings;
			var view = new EmsDemandSettingsView
			{
				Pack = pack, DayNames = CultureInfo.CurrentUICulture.DateTimeFormat.AbbreviatedDayNames.ToList(),
				// Unrounded: the field posts the stored threshold back unchanged when the admin leaves it alone.
				UhuHighWaterPercent = settings.UhuHighWater * 100m
			};
			view.Grid = grid ?? (settings.PlannedUnits != null && settings.PlannedUnits.Count == ShiftPackMath.HoursPerWeek
				? settings.PlannedUnits.Select(u => (int?)u).ToList()
				: Enumerable.Repeat((int?)null, ShiftPackMath.HoursPerWeek).ToList());
			return view;
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EmsDemandSettings(EmsDemandSettingsInput input)
		{
			if (!Can(ShiftPackKeys.EmsDemand))
				return NotFound();
			input ??= new EmsDemandSettingsInput();
			var pack = await _ems.GetAsync(DepartmentId, UserId);
			// A cell or number MVC could not read leaves the grid cut short (an emptied grid would save as "no plan"): nothing is saved, and the
			// stored settings are shown again with the reason.
			var unreadable = BindingErrorCodes(ModelState);
			if (unreadable.Count > 0)
			{
				ShowNow(new ShiftPackException(400, "InvalidSettings", unreadable));
				return View(SettingsView(pack, null));
			}
			var settings = new Resgrid.Model.ShiftPacks.EmsDemandSettings
			{
				Weeks = input.Weeks, CallTypes = input.CallTypes ?? new List<string>(), UnitTypes = input.UnitTypes ?? new List<string>(),
				UhuHighWater = Number(input.UhuHighWaterPercent) / 100m, PlannedUnits = ToPlan(input.PlannedUnits)
			};

			if (string.Equals(input.Command, "fill", StringComparison.OrdinalIgnoreCase))
			{
				pack.Settings = settings;
				pack.Revision = input.Revision;
				var plan = Resgrid.Model.ShiftPacks.EmsDemandSettings.FlatPlan(Math.Max(0, Math.Min(500, input.FillUnits)), Math.Max(0, Math.Min(500, input.FillPeakUnits)),
					Math.Max(0, Math.Min(24, input.FillPeakStart)), Math.Max(0, Math.Min(24, input.FillPeakEnd)));
				var view = SettingsView(pack, plan.Select(u => (int?)u).ToList());
				view.UhuHighWaterPercent = Number(input.UhuHighWaterPercent);
				view.Filled = true;
				view.FillUnits = input.FillUnits;
				view.FillPeakUnits = input.FillPeakUnits;
				view.FillPeakStart = input.FillPeakStart;
				view.FillPeakEnd = input.FillPeakEnd;
				return View(view);
			}

			if (await SaveAsync(() => _ems.SaveSettingsAsync(DepartmentId, UserId, settings, input.Revision, IpAddress(), UserAgent)))
			{
				Flash(L("Saved"));
				return RedirectToAction(nameof(EmsDemand));
			}
			ShowFlashedNow();
			pack.Settings = settings;
			pack.Revision = input.Revision;
			var again = SettingsView(pack, (input.PlannedUnits ?? new List<int?>()).Concat(Enumerable.Repeat((int?)null, ShiftPackMath.HoursPerWeek))
				.Take(ShiftPackMath.HoursPerWeek).ToList());
			again.UhuHighWaterPercent = Number(input.UhuHighWaterPercent);
			return View(again);
		}

		/// <summary>The grid as a plan: every cell blank is no plan; otherwise a blank cell is 0 units.</summary>
		public static List<int> ToPlan(IReadOnlyList<int?> cells)
		{
			var list = (cells ?? new List<int?>()).Take(ShiftPackMath.HoursPerWeek).ToList();
			if (list.All(c => !c.HasValue))
				return new List<int>();
			while (list.Count < ShiftPackMath.HoursPerWeek)
				list.Add(null);
			return list.Select(c => c ?? 0).ToList();
		}

		/// <summary>The posted fields MVC could not bind, as the pack's validation codes ("Invalid.{code}"); empty when every field bound.</summary>
		public static List<string> BindingErrorCodes(ModelStateDictionary modelState)
		{
			if (modelState == null || modelState.IsValid)
				return new List<string>();
			return modelState.Where(e => e.Value != null && e.Value.ValidationState == ModelValidationState.Invalid)
				.Select(e => BindingErrorCode(e.Key)).Distinct().ToList();
		}

		/// <summary>A form field's validation code: "Levels[2].Positions[0].Count" → "Position", "PlannedUnits[5]" → "PlannedUnits".</summary>
		public static string BindingErrorCode(string key)
		{
			var path = Regex.Replace(key ?? string.Empty, @"\[\d+\]", string.Empty);
			if (path.StartsWith("input.", StringComparison.OrdinalIgnoreCase))
				path = path.Substring("input.".Length);
			if (path.StartsWith("PlannedUnits", StringComparison.OrdinalIgnoreCase) || path.StartsWith("Fill", StringComparison.OrdinalIgnoreCase))
				return "PlannedUnits";
			if (string.Equals(path, "Weeks", StringComparison.OrdinalIgnoreCase))
				return "Weeks";
			if (path.StartsWith("Levels.Positions", StringComparison.OrdinalIgnoreCase))
				return "Position";
			if (string.Equals(path, "Levels.Level", StringComparison.OrdinalIgnoreCase))
				return "LevelNumber";
			if (path.StartsWith("Templates", StringComparison.OrdinalIgnoreCase))
				return "PeriodTemplate";
			return "Unreadable";
		}

		// ---------------------------------------------------------------- EOC

		[HttpGet]
		public async Task<IActionResult> Eoc(int? level, string templateKey, string startDay, int? periods)
		{
			if (!Can(ShiftPackKeys.Eoc))
				return NotFound();
			var pack = await _eoc.GetAsync(DepartmentId, UserId);
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			var today = DateTime.UtcNow.TimeConverter(department).Date;
			var model = new EocPlannerView
			{
				Pack = pack, Level = level, TemplateKey = templateKey ?? pack.Settings.PeriodTemplates?.FirstOrDefault()?.Key,
				StartDay = string.IsNullOrWhiteSpace(startDay) ? today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : startDay,
				Periods = Math.Max(1, Math.Min(EocPackService.MaxPeriods, periods ?? 4))
			};
			if (level.HasValue)
			{
				if (!DateTime.TryParseExact(model.StartDay, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
					start = today;
				try
				{
					model.Plan = await _eoc.PlanAsync(DepartmentId, UserId, level.Value, model.TemplateKey, start, model.Periods);
				}
				catch (ShiftPackException ex) when (ex.StatusCode == 400)
				{
					ShowNow(ex);
				}
			}
			return View(model);
		}

		[HttpGet]
		public async Task<IActionResult> EocSettings()
		{
			if (!Can(ShiftPackKeys.Eoc))
				return NotFound();
			var pack = await _eoc.GetAsync(DepartmentId, UserId);
			return View(new EocSettingsView { Pack = pack, Input = ToInput(pack.Settings, pack.Revision) });
		}

		/// <summary>
		/// Form entries the EOC editor posts for the largest pack <see cref="EocPackSettings.Validate"/> accepts: per level its number and name and
		/// four per position, four per period template, and the revision and antiforgery token (with room to spare). ASP.NET Core's default of 1,024
		/// would refuse a valid pack before validation could.
		/// </summary>
		public const int EocSettingsFormValueLimit = EocPackSettings.MaxLevels * (2 + EocPackSettings.MaxPositionsPerLevel * 4) + EocPackSettings.MaxPeriodTemplates * 4 + 32;

		[HttpPost]
		[ValidateAntiForgeryToken]
		[RequestFormLimits(ValueCountLimit = EocSettingsFormValueLimit)]
		public async Task<IActionResult> EocSettings(EocSettingsInput input)
		{
			if (!Can(ShiftPackKeys.Eoc))
				return NotFound();
			input ??= new EocSettingsInput();
			// A number MVC could not read (a cleared seat count binds as its default of 1) is refused, not saved: the stored settings are shown again.
			var unreadable = BindingErrorCodes(ModelState);
			if (unreadable.Count > 0)
			{
				ShowNow(new ShiftPackException(400, "InvalidSettings", unreadable));
				var stored = await _eoc.GetAsync(DepartmentId, UserId);
				return View(new EocSettingsView { Pack = stored, Input = ToInput(stored.Settings, stored.Revision) });
			}
			var settings = ToSettings(input);
			if (await SaveAsync(() => _eoc.SaveSettingsAsync(DepartmentId, UserId, settings, input.Revision, IpAddress(), UserAgent)))
			{
				Flash(L("Saved"));
				return RedirectToAction(nameof(Eoc));
			}
			ShowFlashedNow();
			var pack = await _eoc.GetAsync(DepartmentId, UserId);
			return View(new EocSettingsView { Pack = pack, Input = input });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> EocReset(int revision)
		{
			if (!Can(ShiftPackKeys.Eoc))
				return NotFound();
			if (await SaveAsync(() => _eoc.SaveSettingsAsync(DepartmentId, UserId, EocPresets.NimsStyle(), revision, IpAddress(), UserAgent)))
				Flash(L("Eoc.ResetDone"));
			return RedirectToAction(nameof(EocSettings));
		}

		public static EocSettingsInput ToInput(EocPackSettings settings, int revision) => new EocSettingsInput
		{
			Revision = revision,
			Levels = (settings?.Levels ?? new List<EocActivationLevel>()).Where(l => l != null).Select(l => new EocLevelInput
			{
				Level = l.Level, Name = l.Name,
				Positions = (l.Positions ?? new List<EocPositionRequirement>()).Where(p => p != null)
					.Select(p => new EocPositionInput { Name = p.Name, RoleId = p.RoleId, Count = p.Count, DepthTarget = p.DepthTarget }).ToList()
			}).ToList(),
			Templates = (settings?.PeriodTemplates ?? new List<EocPeriodTemplate>()).Where(t => t != null).Select(t => new EocTemplateInput
			{
				Key = t.Key, Name = t.Name, Hours = t.Hours, Start = (t.StartMinute / 60).ToString("00", CultureInfo.InvariantCulture) + ":" +
				                                                    (t.StartMinute % 60).ToString("00", CultureInfo.InvariantCulture)
			}).ToList()
		};

		/// <summary>The editor's rows as settings (blank rows dropped; a start that cannot be read is -1, which validation refuses).</summary>
		public static EocPackSettings ToSettings(EocSettingsInput input) => new EocPackSettings
		{
			Levels = (input?.Levels ?? new List<EocLevelInput>()).Where(l => l != null && (!string.IsNullOrWhiteSpace(l.Name) || (l.Positions?.Count ?? 0) > 0))
				.Select(l => new EocActivationLevel
				{
					Level = l.Level, Name = l.Name?.Trim(),
					Positions = (l.Positions ?? new List<EocPositionInput>()).Where(p => p != null && !string.IsNullOrWhiteSpace(p.Name)).Select(p => new EocPositionRequirement
					{
						Name = p.Name.Trim(), RoleId = p.RoleId.HasValue && p.RoleId.Value > 0 ? p.RoleId : null, Count = p.Count, DepthTarget = p.DepthTarget
					}).ToList()
				}).ToList(),
			PeriodTemplates = (input?.Templates ?? new List<EocTemplateInput>()).Where(t => t != null && !string.IsNullOrWhiteSpace(t.Name)).Select(t => new EocPeriodTemplate
			{
				Key = string.IsNullOrWhiteSpace(t.Key) ? null : t.Key.Trim(), Name = t.Name.Trim(), Hours = t.Hours, StartMinute = ParseMinute(t.Start)
			}).ToList()
		};

		public static int ParseMinute(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return -1;
			return TimeSpan.TryParseExact(value.Trim(), new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out var time) && time.TotalMinutes < 1440
				? (int)time.TotalMinutes
				: -1;
		}

		// ---------------------------------------------------------------- deployment alerts

		[HttpGet]
		public async Task<IActionResult> Deployments(CancellationToken cancellationToken)
		{
			if (!Can(ShiftPackKeys.DeploymentAlerts))
				return NotFound();
			var pack = await _alerts.GetAsync(DepartmentId, UserId, cancellationToken);
			return View(new DeploymentAlertsPageView
			{
				Pack = pack, AlertDaysText = string.Join(", ", pack.Settings.Days()), TodayText = pack.TodayLocal.ToString("D", CultureInfo.CurrentUICulture)
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> DeploymentAlerts(DeploymentAlertsInput input)
		{
			if (!Can(ShiftPackKeys.DeploymentAlerts))
				return NotFound();
			input ??= new DeploymentAlertsInput();
			var settings = ToAlertSettings(input, out var unreadable);
			if (unreadable)
			{
				Flash(error: L("Error.InvalidSettings"), details: new[] { L("Invalid.AlertDays") });
				return RedirectToAction(nameof(Deployments));
			}
			if (await SaveAsync(() => _alerts.SaveSettingsAsync(DepartmentId, UserId, settings, input.Revision, IpAddress(), UserAgent)))
				Flash(L("Saved"));
			return RedirectToAction(nameof(Deployments));
		}

		/// <summary>The NWCG preset's days, or the custom days typed ("14, 21 28"); <paramref name="unreadable"/> when a custom day is not a number.</summary>
		public static DeploymentAlertSettings ToAlertSettings(DeploymentAlertsInput input, out bool unreadable)
		{
			unreadable = false;
			var key = string.Equals(input?.PresetKey, DeploymentAlertPresets.Nwcg, StringComparison.OrdinalIgnoreCase) ? DeploymentAlertPresets.Nwcg : DeploymentAlertPresets.Custom;
			var settings = DeploymentAlertPresets.Build(key);
			if (key == DeploymentAlertPresets.Custom)
			{
				settings.AlertDays = new List<int>();
				foreach (var part in (input?.AlertDays ?? string.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
				{
					if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var day))
						settings.AlertDays.Add(day);
					else
						unreadable = true;
				}
			}
			settings.NotifyMember = input?.NotifyMember == true;
			settings.NotifyManagers = input?.NotifyManagers == true;
			return settings;
		}

		// ---------------------------------------------------------------- shared

		/// <summary>Runs a save; a refusal is flashed (with its validation codes) and false returned.</summary>
		private async Task<bool> SaveAsync(Func<Task<int>> save)
		{
			try
			{
				await save();
				return true;
			}
			catch (ShiftPackException ex) when (ex.StatusCode != 404)
			{
				Flash(error: ex.StatusCode == 409 ? L("Error.Conflict") : ErrorText(ex), details: ErrorDetails(ex));
				return false;
			}
		}

		private ShiftPacksShellView Shell(string message = null, string error = null, IEnumerable<string> details = null) => new ShiftPacksShellView
		{
			Access = _access, Message = message, Error = error, ErrorDetails = (details ?? Enumerable.Empty<string>()).ToList()
		};

		/// <summary>Shows a refusal on the page being rendered (no redirect).</summary>
		private void ShowNow(ShiftPackException ex) => ViewData[ShellKey] = Shell(error: ErrorText(ex), details: ErrorDetails(ex));

		/// <summary>Moves what <see cref="Flash"/> put in TempData onto the page being rendered.</summary>
		private void ShowFlashedNow()
		{
			var error = TempData?[ErrorKey] as string;
			var details = TempData?[ErrorDetailsKey] as string;
			ViewData[ShellKey] = Shell(error: error, details: string.IsNullOrEmpty(details) ? null : details.Split('\n', StringSplitOptions.RemoveEmptyEntries));
		}

		private async Task<List<OptionView>> ShiftOptionsAsync() =>
			(await _shifts.GetAllShiftsByDepartmentAsync(DepartmentId) ?? new List<Shift>()).Where(s => s != null && s.DepartmentId == DepartmentId)
			.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).Select(s => new OptionView(s.ShiftId, s.Name)).ToList();

		private async Task<List<OptionView>> RoleOptionsAsync() =>
			(await _roles.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == DepartmentId)
			.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).Select(r => new OptionView(r.PersonnelRoleId, r.Name)).ToList();
	}
}
