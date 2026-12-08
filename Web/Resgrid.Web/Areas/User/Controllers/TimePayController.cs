using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Web.Areas.User.Models.TimePay;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Workforce Pro SM7 Time and pay (shifts-scheduling-modernization-plan.md §4.7-§4.17): my timecard, a member's timecard (lines, pay,
	/// compliance findings, sign-off and approval), the period board (generate and lock), the web time clock and supervisor corrections, leave
	/// and comp-time balances (adjust, payout and opening-balance import), members' pay rates and rule sets, pay setup (quick start, pay codes,
	/// calendars, rule sets, banks, accrual rules, export profiles), payroll export batches and the labor cost report. The pages 404 while
	/// Workforce.Pro or Workforce.Timecards is off; a lapsed add-on leaves them read-only. Plain forms with post-redirect-get; a refused command
	/// comes back as a message on the page it was sent from. IWorkforcePayService enforces every rule (gate, seat, permissions, group scope,
	/// own-card approval); this controller only shapes pages and maps refusals. Sealed notes and amounts read withheld on a page load; the ADP
	/// step-up posts the grant to the *Revealed actions, which render the values and carry the grant on in the page's forms.
	/// "Resgrid calculates; your department confirms": the pages show calculations for review, never a compliance claim.
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None), RequestSizeLimit(4 * 1024 * 1024)]
	[DepartmentLocalTime]
	public sealed class TimePayController : SecureBaseController
	{
		public const string ErrorKey = "TimePayError";
		public const string MessageKey = "TimePayMessage";
		public const string ShellKey = "TimePayShell";

		private static readonly JsonSerializerSettings IndentedJson = new JsonSerializerSettings { Formatting = Formatting.Indented, NullValueHandling = NullValueHandling.Ignore };

		private readonly IWorkforcePayService _pay;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IProtectedGrantContext _grant;
		private readonly IPersonnelRolesService _roles;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.TimePay.TimePay> _strings;
		private readonly IDepartmentGroupsService _groups;

		private WorkforcePayModuleAccess _access;

		public TimePayController(IWorkforcePayService pay, IWorkforceProAccessService workforcePro, IProtectedGrantContext grant, IPersonnelRolesService roles,
			IStringLocalizer<Resgrid.Localization.Areas.User.TimePay.TimePay> strings, IDepartmentGroupsService groups)
		{
			_pay = pay; _workforcePro = workforcePro; _grant = grant; _roles = roles; _strings = strings; _groups = groups;
		}

		// ---------------------------------------------------------------- request plumbing

		internal WorkforcePayActor Actor => new WorkforcePayActor
		{
			DepartmentId = DepartmentId, UserId = UserId, GrantToken = _grant?.GrantToken, IpAddress = RequestIp(),
			UserAgent = Request?.Headers["User-Agent"].ToString() is { Length: > 0 } agent ? (agent.Length > 500 ? agent.Substring(0, 500) : agent) : null
		};

		private string RequestIp()
		{
			if (Request == null) return null;
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; }
		}

		private WorkforcePayModuleAccess Access => _access ?? new WorkforcePayModuleAccess();
		private DepartmentTime Time => DepartmentTime.From(ViewData);
		private DateTime Today => Time?.Now.Date ?? DateTime.UtcNow.Date;

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";

			// Workforce Pro (§11.3): invisible while the Workforce.Pro flag is off; the service adds the Workforce.Timecards child flag.
			var workforcePro = await WorkforceProRequestGate.GetAccessAsync(HttpContext, _workforcePro, DepartmentId);
			if (workforcePro == null || !workforcePro.Offered)
			{
				context.Result = NotFound();
				return;
			}
			_access = await _pay.GetAccessAsync(Actor);
			if (_access == null || !_access.Offered || !_access.TimecardsEnabled)
			{
				context.Result = NotFound();
				return;
			}

			ViewData[ShellKey] = new TimePayShellView
			{
				Access = _access,
				GraceEndsUtc = _access.IsDepartmentAdmin && _access.InDunningGrace ? workforcePro.GraceEndsUtc : null,
				Message = TempData?[MessageKey] as string,
				Error = TempData?[ErrorKey] as string
			};

			var executed = await next();
			if (executed?.Exception is not WorkforcePayException ex || executed.ExceptionHandled)
				return;

			executed.ExceptionHandled = true;
			var action = context.RouteData?.Values["action"]?.ToString();
			if (IsGet && (ex.StatusCode == 404 || string.Equals(action, "Index", StringComparison.OrdinalIgnoreCase)))
			{
				// A refused landing page answers with its status (never a redirect back to itself).
				executed.Result = ex.StatusCode == 404 ? NotFound() : StatusCode(ex.StatusCode);
				return;
			}
			Flash(error: Message(ex));
			executed.Result = IsGet ? RedirectToAction("Index") : BackOrIndex();
		}

		private bool IsGet => string.Equals(Request?.Method, "GET", StringComparison.OrdinalIgnoreCase);

		/// <summary>A refusal's localized message ("Error{code}", with the validation codes appended when the service named them), or the generic one.</summary>
		internal string Message(WorkforcePayException ex)
		{
			var text = Message(ex?.Code);
			if (ex?.Errors != null && ex.Errors.Count > 0)
				text += " (" + string.Join(", ", ex.Errors.Take(10)) + ")";
			return text;
		}

		internal string Message(string code)
		{
			if (!string.IsNullOrWhiteSpace(code))
			{
				var text = _strings["Error" + code];
				if (text != null && !text.ResourceNotFound)
					return text.Value;
			}
			return _strings["ErrorGeneric"].Value;
		}

		private string L(string key) => _strings[key].Value;

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null) return;
			if (!string.IsNullOrWhiteSpace(message)) TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error)) TempData[ErrorKey] = error;
		}

		/// <summary>Back to the page the form was posted from (same host, time and pay pages only), else my timecard.</summary>
		private IActionResult BackOrIndex()
		{
			var back = Request?.Headers.Referer.ToString();
			if (!string.IsNullOrEmpty(back) && Uri.TryCreate(back, UriKind.Absolute, out var uri) && string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase)
				&& uri.AbsolutePath.StartsWith("/User/TimePay", StringComparison.OrdinalIgnoreCase)
				&& !uri.AbsolutePath.EndsWith("Revealed", StringComparison.OrdinalIgnoreCase))
				return Redirect(uri.PathAndQuery);
			return RedirectToAction("Index");
		}

		private void Section(string section, string title = null)
		{
			ViewData["TimePaySection"] = section;
			if (title != null) ViewData["Title"] = title;
		}

		private (string Grant, DateTime? ExpiresOn) PostedGrant()
		{
			var grant = Request.HasFormContentType ? Request.Form[HttpProtectedGrantContext.FormFieldName].ToString() : null;
			grant = string.IsNullOrWhiteSpace(grant) ? null : grant.Trim();
			return (grant, grant == null ? null : HttpProtectedGrantContext.ReadExpiry(Request));
		}

		/// <summary>A posted date, or null when it is blank, unreadable or outside 1900-2200: the defaults and range arithmetic that follow
		/// (the clock's two-week window, a range's end of day, the pay period around a date) cannot overflow DateTime.</summary>
		private static DateTime? ParseDate(string value) => TimePayForm.Date(value)?.Date is { Year: >= 1900 and <= 2200 } date ? date : null;

		/// <summary>The members the acting supervisor may pick (their scope on the board), for the clock and balances pickers.</summary>
		private async Task<List<SelectListItem>> MemberItemsAsync(string selected)
		{
			var items = new List<SelectListItem>();
			if (!Access.CanManagePay && !Access.CanApproveTimecards && !Access.CanExportPayroll)
				return items;
			try
			{
				// The scope's names only: no period cards are read and no pay total is unsealed for a picker.
				var members = await _pay.GetScopedMembersAsync(Actor);
				items.AddRange(members.OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)
					.Select(m => new SelectListItem(m.Name, m.UserId, string.Equals(m.UserId, selected, StringComparison.Ordinal))));
			}
			catch (WorkforcePayException) { } // the picker is optional: a refused read (module off, no permission) leaves the page on the caller's own data
			return items;
		}

		// ---------------------------------------------------------------- my timecard and a member's timecard

		[HttpGet]
		public async Task<IActionResult> Index(string date = null)
		{
			Section("Mine", L("MyTimecard"));
			var periodDate = ParseDate(date) ?? Today;
			var view = new TimePayHomeView { PeriodDate = periodDate };
			// No seat check here: the service still returns a card the member already has (a seat is needed to build one, not to read it)
			// and answers SeatRequired only when there is none.
			try
			{
				view.Card = new TimecardPageView { Detail = await _pay.GetMyTimecardAsync(Actor, periodDate) };
			}
			catch (WorkforcePayException ex) when (ex.Code is "PayNotConfigured" or "SeatRequired")
			{
				view.Notice = ex.Code;
			}
			return View(view);
		}

		[HttpGet]
		public async Task<IActionResult> Timecard(string id, string edit = null)
		{
			var detail = await _pay.GetTimecardAsync(Actor, id);
			return TimecardView(detail, edit, null, null);
		}

		/// <summary>ADP reveal: the reveal module posts the grant here after step-up and the card renders with its notes and amounts; the line
		/// form carries the same grant on. Without a valid grant the page renders as Timecard does (withheld).</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> TimecardRevealed(string id, string edit = null)
		{
			var detail = await _pay.GetTimecardAsync(Actor, id);
			string grant = null; DateTime? expires = null;
			if (!detail.Withheld) (grant, expires) = PostedGrant();
			return TimecardView(detail, edit, grant, expires);
		}

		private IActionResult TimecardView(WorkforceTimecardDetailView detail, string edit, string grant, DateTime? expiresOn)
		{
			Section(detail.IsOwn ? "Mine" : "Board", detail.IsOwn ? L("MyTimecard") : string.Format(CultureInfo.CurrentCulture, L("TimecardOf"), detail.MemberName));
			var page = new TimecardPageView { Detail = detail, ProtectedGrant = grant, ProtectedGrantExpiresOnUtc = expiresOn };
			var line = string.IsNullOrWhiteSpace(edit) ? null : detail.Entries.FirstOrDefault(e => e.Entry.Id == edit);
			if (line != null && !line.Entry.IsSystem)
			{
				page.EntryForm = new TimeEntryForm
				{
					Id = line.Entry.Id, WorkDate = TimePayForm.DateInput(line.Entry.WorkDate), StartsOn = TimePayForm.DateTimeInput(line.StartsOnLocal),
					EndsOn = TimePayForm.DateTimeInput(line.EndsOnLocal), Hours = TimePayForm.Number(line.Entry.Hours, 4), Units = TimePayForm.Number(line.Entry.Units, 4),
					PayCodeId = line.Entry.PayCodeId, Source = line.Entry.Source, SleepInterrupted = line.Entry.SleepInterrupted, CallId = line.Entry.CallId,
					Note = line.Note, Amount = TimePayForm.Number(line.Amount), Revision = line.Entry.Revision
				};
			}
			else
			{
				page.EntryForm.WorkDate = TimePayForm.DateInput(detail.Timecard.PeriodStart <= Today && Today <= detail.Timecard.PeriodEnd ? Today : detail.Timecard.PeriodStart);
			}
			return View("Timecard", page);
		}

		private IActionResult ToCard(string id, string message = null)
		{
			Flash(message);
			return RedirectToAction("Timecard", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Refresh(string id)
		{
			await _pay.RefreshTimecardAsync(Actor, id);
			return ToCard(id, L("Refreshed"));
		}

		/// <summary>The card comes from the route only: the line form posts its own entry <c>Id</c>, which form binding would otherwise
		/// read first.</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveEntry([FromRoute] string id, TimeEntryForm form)
		{
			form ??= new TimeEntryForm();
			var workDate = ParseDate(form.WorkDate);
			if (!workDate.HasValue)
			{
				Flash(error: Message("InvalidInput"));
				return RedirectToAction("Timecard", new { id });
			}
			var input = new WorkforceTimeEntryInput
			{
				Id = string.IsNullOrWhiteSpace(form.Id) ? null : form.Id, WorkDate = workDate.Value, StartsOnLocal = TimePayForm.Date(form.StartsOn), EndsOnLocal = TimePayForm.Date(form.EndsOn),
				Hours = TimePayForm.Decimal(form.Hours) ?? 0m, Units = TimePayForm.Decimal(form.Units), PayCodeId = form.PayCodeId, Source = form.Source,
				SleepInterrupted = form.SleepInterrupted, CallId = form.CallId, Note = form.Note, Amount = TimePayForm.Decimal(form.Amount), Revision = form.Revision
			};
			await _pay.SaveEntryAsync(Actor, id, input);
			return ToCard(id, L("LineSaved"));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> ExcludeEntry(string id, string entryId, bool excluded, string reason)
		{
			await _pay.ExcludeEntryAsync(Actor, id, entryId, excluded, reason);
			return ToCard(id, excluded ? L("LineExcluded") : L("LineRestored"));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> CompElection(string id, string hours)
		{
			// A blank or unreadable field is not an election of zero; an explicit 0 still clears the election.
			var elected = TimePayForm.Decimal(hours);
			if (!elected.HasValue)
			{
				Flash(error: Message("InvalidInput"));
				return RedirectToAction("Timecard", new { id });
			}
			await _pay.SetCompElectionAsync(Actor, id, elected.Value);
			return ToCard(id, L("CompElectionSaved"));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> OverrideFinding(string id, string findingKey, string reason)
		{
			await _pay.OverrideFindingAsync(Actor, id, findingKey, reason);
			return ToCard(id, L("FindingOverridden"));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Submit(string id, int revision)
		{
			await _pay.SubmitTimecardAsync(Actor, id, revision);
			return ToCard(id, L("Submitted"));
		}

		// Shifts plan §12.4: the L2 timecard approval asks for the department's signatures step-up (HeldSubmissionReplayFilter replays the post).
		[HttpPost, ValidateAntiForgeryToken]
		[Resgrid.Web.Attributes.RequiresRecentTwoFactor(RequireForOperation = true, StepUpArea = Resgrid.Model.Security.StepUpArea.Signatures)]
		public async Task<IActionResult> Approve(string id, int revision)
		{
			await _pay.ApproveTimecardAsync(Actor, id, revision);
			return ToCard(id, L("Approved"));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Return(string id, string reason, int revision)
		{
			await _pay.ReturnTimecardAsync(Actor, id, reason, revision);
			return ToCard(id, L("Returned"));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Reopen(string id, string reason)
		{
			await _pay.ReopenTimecardAsync(Actor, id, reason);
			return ToCard(id, L("Reopened"));
		}

		// ---------------------------------------------------------------- the period board

		[HttpGet]
		public async Task<IActionResult> Board(string calendarId = null, string date = null)
		{
			Section("Board", L("Board"));
			var board = await _pay.GetBoardAsync(Actor, calendarId, ParseDate(date));
			return View(board);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Generate(string calendarId, string date)
		{
			var periodDate = ParseDate(date) ?? Today;
			var count = await _pay.GenerateTimecardsAsync(Actor, calendarId, periodDate);
			Flash(string.Format(CultureInfo.CurrentCulture, L("Generated"), count));
			return RedirectToAction("Board", new { calendarId, date = TimePayForm.DateInput(periodDate) });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Lock(string calendarId, string date)
		{
			var periodDate = ParseDate(date) ?? Today;
			var count = await _pay.LockPeriodAsync(Actor, calendarId, periodDate);
			Flash(string.Format(CultureInfo.CurrentCulture, L("Locked"), count));
			return RedirectToAction("Board", new { calendarId, date = TimePayForm.DateInput(periodDate) });
		}

		// ---------------------------------------------------------------- time clock

		[HttpGet]
		public async Task<IActionResult> Clock(string userId = null, string from = null, string to = null, string kiosk = null, string code = null)
		{
			Section("Clock", L("TimeClock"));
			if (!Access.TimeClockEnabled) return NotFound();
			// A kiosk screen's scanned link carries the kiosk and its current code: the member's own punch form opens with them filled in.
			var view = new TimePayClockView { To = ParseDate(to) ?? Today, KioskId = string.IsNullOrWhiteSpace(kiosk) ? null : kiosk.Trim(), KioskCode = string.IsNullOrWhiteSpace(code) ? null : code.Trim(),
				CanOpenKiosk = Access.CanManagePay || Access.CanApproveTimecards };
			view.From = ParseDate(from) ?? view.To.AddDays(-13);
			if (Access.HoldsSeat)
				view.Status = await _pay.GetPunchStatusAsync(Actor);
			view.Members = await MemberItemsAsync(userId);
			view.UserId = string.IsNullOrWhiteSpace(userId) ? null : userId;
			// As the service decides: approvers and pay setup managers correct a selected member, never themselves unless a department admin.
			view.CanCorrect = Access.Writable && (Access.CanApproveTimecards || Access.CanManagePay) && view.UserId != null
				&& (!string.Equals(view.UserId, UserId, StringComparison.OrdinalIgnoreCase) || Access.IsDepartmentAdmin);
			view.MemberName = view.UserId == null ? null : view.Members.FirstOrDefault(m => m.Value == view.UserId)?.Text;
			if (view.UserId != null || Access.HoldsSeat)
				view.Punches = await _pay.GetPunchesAsync(Actor, view.UserId ?? UserId, view.From, view.To.AddDays(1).AddTicks(-1));
			return View(view);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Punch(int kind, string latitude = null, string longitude = null, string accuracy = null, string kioskCode = null, string kioskId = null)
		{
			await _pay.PunchAsync(Actor, new WorkforcePunchInput
			{
				Kind = kind, Source = (int)TimePunchSources.Web,
				Latitude = TimePayForm.Decimal(latitude), Longitude = TimePayForm.Decimal(longitude), AccuracyMeters = TimePayForm.Decimal(accuracy),
				KioskCode = string.IsNullOrWhiteSpace(kioskCode) ? null : kioskCode.Trim(), KioskId = string.IsNullOrWhiteSpace(kioskId) ? null : kioskId.Trim()
			});
			Flash(kind == (int)TimePunchKinds.In ? L("ClockedIn") : L("ClockedOut"));
			return RedirectToAction("Clock");
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> CorrectPunch(string userId, int kind, string punchedOn, string replacesPunchId, bool voidPunch, string reason)
		{
			// A correction or an added punch needs its time: without one the service would stamp it now. Only a void stands without a time.
			var punchedOnLocal = TimePayForm.Date(punchedOn);
			if (!voidPunch && !punchedOnLocal.HasValue)
			{
				Flash(error: Message("InvalidInput"));
				return RedirectToAction("Clock", new { userId });
			}
			await _pay.PunchAsync(Actor, new WorkforcePunchInput
			{
				UserId = userId, Kind = kind, PunchedOnLocal = punchedOnLocal, Source = (int)TimePunchSources.Supervisor,
				ReplacesPunchId = string.IsNullOrWhiteSpace(replacesPunchId) ? null : replacesPunchId, Void = voidPunch, Reason = reason
			});
			Flash(L("PunchCorrected"));
			return RedirectToAction("Clock", new { userId });
		}

		// ---------------------------------------------------------------- station kiosks

		[HttpGet]
		public async Task<IActionResult> Kiosks()
		{
			Section("Clock", L("StationKiosks"));
			if (!Access.TimeClockEnabled || !(Access.CanManagePay || Access.CanApproveTimecards)) return NotFound();
			var view = new TimePayKiosksView { Kiosks = await _pay.GetKiosksAsync(Actor), CanEdit = Access.Writable && Access.CanManagePay };
			var stations = (await _groups.GetAllStationGroupsForDepartmentAsync(DepartmentId)) ?? new List<Resgrid.Model.DepartmentGroup>();
			view.Stations = stations.Where(g => g != null && g.DepartmentId == DepartmentId).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
				.Select(g => new SelectListItem(g.Name, g.DepartmentGroupId.ToString(CultureInfo.InvariantCulture))).ToList();
			view.StationNames = stations.Where(g => g != null).GroupBy(g => g.DepartmentGroupId).ToDictionary(g => g.Key, g => g.First().Name);
			return View(view);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveKiosk(string id, string name, int? departmentGroupId, bool isArchived = false, int revision = 0)
		{
			await _pay.SaveKioskAsync(Actor, new WorkforceTimeClockKiosk
			{
				Id = string.IsNullOrWhiteSpace(id) ? null : id, Name = name, DepartmentGroupId = departmentGroupId > 0 ? departmentGroupId : null, IsArchived = isArchived, Revision = revision
			});
			Flash(L("KioskSaved"));
			return RedirectToAction("Kiosks");
		}

		/// <summary>The station screen (a supervisor's session on the station device): the rotating code and a link members scan to punch.</summary>
		[HttpGet]
		public async Task<IActionResult> Kiosk(string id)
		{
			Section("Clock", L("StationKiosk"));
			if (!Access.TimeClockEnabled || !(Access.CanManagePay || Access.CanApproveTimecards)) return NotFound();
			var screen = await _pay.GetKioskScreenAsync(Actor, id);
			return View(new TimePayKioskView { Screen = screen, PunchUrl = KioskPunchUrl(screen) });
		}

		/// <summary>The kiosk screen's refresh: the current code, its seconds left and the scan link (JSON; the page polls it).</summary>
		[HttpGet]
		public async Task<IActionResult> KioskCode(string id)
		{
			if (!Access.TimeClockEnabled || !(Access.CanManagePay || Access.CanApproveTimecards)) return NotFound();
			var screen = await _pay.GetKioskScreenAsync(Actor, id);
			var url = KioskPunchUrl(screen);
			return Json(new { code = screen.Code, secondsLeft = screen.SecondsLeft, url, qr = WebQrCode.DataUrl(url) });
		}

		private string KioskPunchUrl(WorkforceKioskScreen screen) =>
			Url.Action("Clock", "TimePay", new { area = "User", kiosk = screen.KioskId, code = screen.Code }, Request?.Scheme ?? "https");

		// ---------------------------------------------------------------- leave and comp-time balances

		[HttpGet]
		public async Task<IActionResult> Balances(string userId = null, string bankId = null)
		{
			Section("Balances", L("Balances"));
			if (!Access.AccrualsEnabled) return NotFound();
			var subject = string.IsNullOrWhiteSpace(userId) ? UserId : userId;
			var view = new TimePayBalancesView
			{
				UserId = subject, BankId = bankId, CanAdjust = Access.Writable && Access.CanManagePay,
				Members = await MemberItemsAsync(subject),
				Ledger = await _pay.GetLedgerAsync(Actor, subject, string.IsNullOrWhiteSpace(bankId) ? null : bankId)
			};
			view.Banks = view.Ledger.Balances.Select(b => new SelectListItem(b.BankName, b.BankId, b.BankId == bankId)).ToList();
			return View(view);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Adjust(string userId, string bankId, int kind, string hours, string effectiveOn, string reason, string payoutAmount)
		{
			await _pay.AdjustAccrualAsync(Actor, new WorkforceAccrualAdjustInput
			{
				UserId = userId, BankId = bankId, Kind = kind, Hours = TimePayForm.Decimal(hours) ?? 0m, EffectiveOn = ParseDate(effectiveOn),
				Reason = reason, PayoutAmount = TimePayForm.Decimal(payoutAmount)
			});
			Flash(L("BalanceAdjusted"));
			return RedirectToAction("Balances", new { userId, bankId });
		}

		[HttpGet]
		public IActionResult ImportBalances()
		{
			Section("Balances", L("ImportBalances"));
			if (!Access.AccrualsEnabled) return NotFound();
			return View(new TimePayImportView());
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> ImportBalances(string csv, bool dryRun)
		{
			Section("Balances", L("ImportBalances"));
			if (!Access.AccrualsEnabled) return NotFound();
			var view = new TimePayImportView { Csv = csv };
			try
			{
				view.Result = await _pay.ImportBalancesAsync(Actor, csv, dryRun);
			}
			catch (WorkforcePayException ex) when (ex.StatusCode == 400)
			{
				((TimePayShellView)ViewData[ShellKey]).Error = Message(ex);
			}
			return View(view);
		}

		// ---------------------------------------------------------------- members and pay rates

		[HttpGet]
		public async Task<IActionResult> Members()
		{
			Section("Members", L("Members"));
			return View(await _pay.GetMembersAsync(Actor));
		}

		[HttpGet]
		public async Task<IActionResult> Member(string userId)
		{
			return await MemberView(userId, null, null);
		}

		/// <summary>ADP reveal for a member's employee id and pay rate (as <see cref="TimecardRevealed"/>).</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> MemberRevealed(string userId)
		{
			var (grant, expires) = PostedGrant();
			return await MemberView(userId, grant, expires);
		}

		private async Task<IActionResult> MemberView(string userId, string grant, DateTime? expires)
		{
			var member = await _pay.GetMemberAsync(Actor, userId);
			var setup = await _pay.GetSetupAsync(Actor);
			Section("Members", member.Name);
			var view = new TimePayMemberView
			{
				Member = member, ProtectedGrant = member.Withheld ? null : grant, ProtectedGrantExpiresOnUtc = member.Withheld || grant == null ? null : expires,
				RuleSets = setup.RuleSets.Where(r => !r.IsArchived).Select(r => new SelectListItem(r.Name, r.Id, r.Id == member.RuleSetId)).ToList()
			};
			return View("Member", view);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveMember(TimePayMemberForm form)
		{
			form ??= new TimePayMemberForm();
			var amount = TimePayForm.Decimal(form.BaseAmount);
			await _pay.SaveMemberAsync(Actor, new WorkforcePayMemberInput
			{
				UserId = form.UserId, RuleSetId = string.IsNullOrWhiteSpace(form.RuleSetId) ? null : form.RuleSetId, CostCenter = form.CostCenter,
				ServiceStartDate = ParseDate(form.ServiceStartDate), ExternalEmployeeId = PostedEmployeeId(form),
				PayBasis = amount.HasValue ? form.PayBasis : null, BaseAmount = amount, Currency = form.Currency, RateEffectiveOn = ParseDate(form.RateEffectiveOn),
				Revision = form.Revision
			});
			Flash(L("MemberSaved"));
			return RedirectToAction("Member", new { userId = form.UserId });
		}

		/// <summary>The posted employee id: null when the field was not posted (shown withheld, so left as it is), "" when it was emptied (cleared).</summary>
		private string PostedEmployeeId(TimePayMemberForm form) =>
			Request.HasFormContentType && Request.Form.ContainsKey(nameof(TimePayMemberForm.ExternalEmployeeId)) ? form.ExternalEmployeeId ?? "" : null;

		// ---------------------------------------------------------------- pay setup

		[HttpGet]
		public async Task<IActionResult> Setup()
		{
			Section("Setup", L("PaySetup"));
			return View(await _pay.GetSetupAsync(Actor));
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> QuickStart(string presetKey, int frequency, string anchorDate, string workPeriodAnchor, int? workPeriodDays, bool createCompBank, string exportPresetKey)
		{
			await _pay.QuickStartAsync(Actor, new WorkforcePayQuickStartInput
			{
				PresetKey = presetKey, Frequency = frequency, AnchorDate = ParseDate(anchorDate) ?? Today, WorkPeriodAnchor = ParseDate(workPeriodAnchor),
				// The rule set is named as the setup page lists the preset (Setup.cshtml), in the administrator's language.
				RuleSetName = PayRulePresets.All.Contains(presetKey ?? string.Empty) ? L("Preset_" + presetKey.Replace('-', '_')) : null,
				WorkPeriodDays = workPeriodDays, CreateCompBank = createCompBank, ExportPresetKey = string.IsNullOrWhiteSpace(exportPresetKey) ? PayrollExportPresets.CsvPerDay : exportPresetKey
			});
			Flash(L("QuickStartDone"));
			return RedirectToAction("Setup");
		}

		private async Task<IActionResult> SetupEdit<T>(string view, string title, Func<WorkforcePaySetupView, T> find, Func<WorkforcePaySetupView, T> create, Func<T, string> json = null, Func<T, string> json2 = null)
			where T : class
		{
			var setup = await _pay.GetSetupAsync(Actor);
			var item = find(setup);
			var isNew = item == null;
			item ??= create(setup);
			Section("Setup", title);
			var roles = (await _roles.GetRolesForDepartmentAsync(DepartmentId)) ?? new List<Resgrid.Model.PersonnelRole>();
			return View(view, new TimePaySetupEditView<T>
			{
				Item = item, Setup = setup, IsNew = isNew, Json = json?.Invoke(item), Json2 = json2?.Invoke(item),
				Roles = roles.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).Select(r => new SelectListItem(r.Name, r.PersonnelRoleId.ToString(CultureInfo.InvariantCulture))).ToList()
			});
		}

		private IActionResult Saved()
		{
			Flash(L("SetupSaved"));
			return RedirectToAction("Setup");
		}

		[HttpGet]
		public Task<IActionResult> PayCode(string id = null) =>
			SetupEdit("PayCode", L("PayCode"), s => s.PayCodes.FirstOrDefault(c => c.Id == id), _ => new WorkforcePayCode { Multiplier = 1m, CountsAsHoursWorked = true, IsPaid = true });

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SavePayCode(WorkforcePayCode item, string multiplier, string flatAmount)
		{
			item.Multiplier = TimePayForm.Decimal(multiplier) ?? 1m;
			item.FlatAmount = TimePayForm.Decimal(flatAmount);
			await _pay.SavePayCodeAsync(Actor, Blank(item));
			return Saved();
		}

		[HttpGet]
		public Task<IActionResult> Calendar(string id = null) =>
			SetupEdit("Calendar", L("PayCalendar"), s => s.Calendars.FirstOrDefault(c => c.Id == id), _ => new WorkforcePayCalendar { Frequency = (int)PayFrequencies.Biweekly, AnchorDate = Today, SecondPeriodStartDay = 16 });

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveCalendar(WorkforcePayCalendar item, string anchorDate)
		{
			item.AnchorDate = ParseDate(anchorDate) ?? item.AnchorDate;
			await _pay.SavePayCalendarAsync(Actor, Blank(item));
			return Saved();
		}

		[HttpGet]
		public Task<IActionResult> RuleSet(string id = null, string preset = null) =>
			SetupEdit("RuleSet", L("RuleSet"), s => s.RuleSets.FirstOrDefault(r => r.Id == id), s =>
			{
				// A new rule set starts from the chosen preset's rules (the department edits them; the labels and citations are theirs to set).
				var source = s.RulePresets.FirstOrDefault(p => p.Key == preset);
				return new WorkforcePayRuleSet
				{
					EffectiveFrom = Today, WorkPeriodAnchor = Today, WorkPeriodDays = source?.WorkPeriodDays ?? 7, PresetKey = source?.Key ?? PayRulePresets.Custom,
					PayCalendarId = (s.Calendars.FirstOrDefault(c => c.IsDefault) ?? s.Calendars.FirstOrDefault())?.Id,
					RulesJson = source == null ? "[]" : PayRuleJson.Write(source.Rules)
				};
			}, r => PrettyJson(r.RulesJson, "[]"));

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveRuleSet(WorkforcePayRuleSet item, string effectiveFrom, string workPeriodAnchor, string rulesJson, int[] roleIds)
		{
			item.RoleIdsCsv = RoleCsv(roleIds);
			item.EffectiveFrom = ParseDate(effectiveFrom) ?? item.EffectiveFrom;
			item.WorkPeriodAnchor = ParseDate(workPeriodAnchor) ?? item.WorkPeriodAnchor;
			item.RulesJson = string.IsNullOrWhiteSpace(rulesJson) ? "[]" : rulesJson.Trim();
			await _pay.SaveRuleSetAsync(Actor, Blank(item));
			return Saved();
		}

		[HttpGet]
		public Task<IActionResult> Bank(string id = null) =>
			SetupEdit("Bank", L("LeaveBank"), s => s.Banks.FirstOrDefault(b => b.Id == id), _ => new WorkforceAccrualBank { FiscalYearStartMonth = 1 });

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveBank(WorkforceAccrualBank item, string maxBalanceHours, string carryoverMaxHours)
		{
			item.MaxBalanceHours = TimePayForm.Decimal(maxBalanceHours);
			item.CarryoverMaxHours = TimePayForm.Decimal(carryoverMaxHours);
			await _pay.SaveAccrualBankAsync(Actor, Blank(item));
			return Saved();
		}

		[HttpGet]
		public Task<IActionResult> AccrualRule(string id = null) =>
			SetupEdit("AccrualRule", L("AccrualRule"), s => s.AccrualRules.FirstOrDefault(r => r.Id == id), _ => new WorkforceAccrualRule { Method = (int)AccrualMethods.PerPayPeriod });

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveAccrualRule(WorkforceAccrualRule item, string rateHours, int[] roleIds)
		{
			item.RoleIdsCsv = RoleCsv(roleIds);
			item.RateHours = TimePayForm.Decimal(rateHours) ?? 0m;
			await _pay.SaveAccrualRuleAsync(Actor, Blank(item));
			return Saved();
		}

		[HttpGet]
		public Task<IActionResult> ExportProfile(string id = null, string preset = null) =>
			SetupEdit("ExportProfile", L("ExportProfile"), s => s.ExportProfiles.FirstOrDefault(p => p.Id == id),
				_ => PayrollExportPresets.Create(PayrollExportPresets.All.Contains(preset) ? preset : PayrollExportPresets.CsvPerDay, L("ExportProfileDefaultName")),
				p => PrettyJson(p.ColumnsJson, "[]"), p => PrettyJson(p.PayCodeMapJson, "{}"));

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveExportProfile(WorkforcePayrollExportProfile item, string columnsJson, string payCodeMapJson)
		{
			item.ColumnsJson = string.IsNullOrWhiteSpace(columnsJson) ? null : columnsJson.Trim();
			item.PayCodeMapJson = string.IsNullOrWhiteSpace(payCodeMapJson) ? null : payCodeMapJson.Trim();
			await _pay.SaveExportProfileAsync(Actor, Blank(item));
			return Saved();
		}

		/// <summary>Export payroll: acknowledge (or withdraw) that workflow steps may send this profile's files out of Resgrid (shifts plan §12.5).</summary>
		[HttpPost, ValidateAntiForgeryToken]
		[Resgrid.Web.Attributes.RequiresRecentTwoFactor(RequireForOperation = true, StepUpArea = Resgrid.Model.Security.StepUpArea.ProtectedData)]
		public async Task<IActionResult> ExportEgress(string id, bool acknowledged, int revision)
		{
			await _pay.SetExportEgressAcknowledgementAsync(Actor, id, acknowledged, revision);
			Flash(L(acknowledged ? "EgressAcknowledged" : "EgressWithdrawn"));
			return RedirectToAction("ExportProfile", new { id });
		}

		/// <summary>A posted setup row: an empty id is a new row (the service assigns ids, the department and the audit fields).</summary>
		private T Blank<T>(T item) where T : Resgrid.Model.DepartmentTasks.WorkforceRow
		{
			if (string.IsNullOrWhiteSpace(item.Id)) item.Id = null;
			item.DepartmentId = DepartmentId;
			return item;
		}

		private static string RoleCsv(int[] roleIds) =>
			roleIds == null || roleIds.Length == 0 ? null : string.Join(",", roleIds.Where(id => id > 0).Distinct().Select(id => id.ToString(CultureInfo.InvariantCulture)));

		private static string PrettyJson(string value, string empty)
		{
			if (string.IsNullOrWhiteSpace(value)) return empty;
			try { return JsonConvert.SerializeObject(JsonConvert.DeserializeObject(value), IndentedJson); }
			catch (JsonException) { return value; }
		}

		// ---------------------------------------------------------------- payroll export

		[HttpGet]
		public async Task<IActionResult> Export(string calendarId = null, string profileId = null, string date = null, bool preview = false)
		{
			Section("Export", L("PayrollExport"));
			if (!Access.PayrollExportEnabled) return NotFound();
			var setup = await _pay.GetSetupAsync(Actor);
			var calendars = setup.Calendars.Where(c => !c.IsArchived).ToList();
			var profiles = setup.ExportProfiles.Where(p => !p.IsArchived).ToList();
			var view = new TimePayExportView
			{
				Calendars = calendars, Profiles = profiles,
				CalendarId = calendars.Any(c => c.Id == calendarId) ? calendarId : (calendars.FirstOrDefault(c => c.IsDefault) ?? calendars.FirstOrDefault())?.Id,
				ProfileId = profiles.Any(p => p.Id == profileId) ? profileId : profiles.FirstOrDefault()?.Id,
				PeriodDate = ParseDate(date) ?? Today
			};
			if (preview && view.CalendarId != null && view.ProfileId != null)
				view.Preview = await _pay.PreviewExportAsync(Actor, view.ProfileId, view.CalendarId, view.PeriodDate);
			view.Batches = (await _pay.GetExportBatchesAsync(Actor, view.CalendarId)).OrderByDescending(b => b.CreatedOn).Take(50).ToList();
			return View(view);
		}

		// Shifts plan §12.4-§12.5: building a payroll export and downloading it ask for the protected-data step-up.
		[HttpPost, ValidateAntiForgeryToken]
		[Resgrid.Web.Attributes.RequiresRecentTwoFactor(RequireForOperation = true, StepUpArea = Resgrid.Model.Security.StepUpArea.ProtectedData)]
		public async Task<IActionResult> CreateBatch(string calendarId, string profileId, string date)
		{
			var periodDate = ParseDate(date) ?? Today;
			var batch = await _pay.CreateExportBatchAsync(Actor, profileId, calendarId, periodDate);
			Flash(string.Format(CultureInfo.CurrentCulture, L("BatchCreated"), batch.TimecardCount, batch.FileName));
			return RedirectToAction("Export", new { calendarId, profileId, date = TimePayForm.DateInput(periodDate) });
		}

		/// <summary>A batch's file (POST: every download is audited and the file holds pay data, so it is never a link a page can prefetch).</summary>
		[HttpPost, ValidateAntiForgeryToken]
		[Resgrid.Web.Attributes.RequiresRecentTwoFactor(RequireForOperation = true, StepUpArea = Resgrid.Model.Security.StepUpArea.ProtectedData)]
		public async Task<IActionResult> Download(string batchId)
		{
			var file = await _pay.DownloadExportBatchAsync(Actor, batchId);
			return File(file.Content, string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType, file.FileName);
		}

		// ---------------------------------------------------------------- labor cost report

		[HttpGet]
		public async Task<IActionResult> Report(string from = null, string to = null, string groupBy = "member")
		{
			return await ReportView(from, to, groupBy, null, null);
		}

		/// <summary>ADP reveal for the report's pay amounts, which resolve under the reader's grant (as <see cref="MemberRevealed"/>).</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> ReportRevealed(string from = null, string to = null, string groupBy = "member")
		{
			var (grant, expires) = PostedGrant();
			return await ReportView(from, to, groupBy, grant, expires);
		}

		private async Task<IActionResult> ReportView(string from, string to, string groupBy, string grant, DateTime? expires)
		{
			Section("Report", L("LaborCostReport"));
			var toDate = ParseDate(to) ?? Today;
			var fromDate = ParseDate(from) ?? new DateTime(toDate.Year, toDate.Month, 1);
			var group = groupBy is "member" or "group" or "paycode" or "costcenter" ? groupBy : "member";
			var report = await _pay.GetLaborCostReportAsync(Actor, fromDate, toDate, group);
			var revealed = grant != null && report.CostsIncluded;
			return View("Report", new TimePayReportView
			{
				Report = report, From = fromDate, To = toDate, GroupBy = group, ProtectedGrant = revealed ? grant : null, ProtectedGrantExpiresOnUtc = revealed ? expires : null
			});
		}
	}
}
