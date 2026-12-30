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
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.ShiftTradeLedger;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Shifts → Trade ledger (Shifts SM4, shifts plan §4.9, R06, VS37): My ledger (balances with each member, debts both ways with
	/// forgiving what one is owed, history), a member's ledger and the Department ledger for Manage Trade Ledger (146) holders and
	/// department admins (member totals, open debts, adjustments and their reversal, forgiving on a member's behalf), and the trade
	/// rules for department admins. The ledger is informational: FLSA 7(p)(3) does not require trade time to be paid back and a trade
	/// never changes timecard hours. Every page 404s while the Shifts.TradeLedger flag or the Shifts module is off.
	/// <see cref="IShiftTradeLedgerService"/> enforces every rule; this controller shapes pages and maps refusals to messages.
	/// </summary>
	[Area("User")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
	[DepartmentLocalTime]
	public sealed class ShiftTradeLedgerController : SecureBaseController
	{
		public const string ShellKey = "ShiftTradeLedgerShell";
		public const string MessageKey = "ShiftTradeLedgerMessage";
		public const string ErrorKey = "ShiftTradeLedgerError";

		/// <summary>History rows shown on a ledger page (newest first).</summary>
		public const int HistoryRows = 200;

		private readonly IShiftTradeLedgerService _ledger;
		private readonly IDepartmentsService _departments;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.ShiftTradeLedger.ShiftTradeLedger> _text;

		private ShiftTradeLedgerAccess _access;
		private Dictionary<string, string> _names;

		public ShiftTradeLedgerController(IShiftTradeLedgerService ledger, IDepartmentsService departments,
			IStringLocalizer<Resgrid.Localization.Areas.User.ShiftTradeLedger.ShiftTradeLedger> text)
		{
			_ledger = ledger;
			_departments = departments;
			_text = text;
		}

		// ---------------------------------------------------------------- request plumbing

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			// Shifts.TradeLedger and the department's Shifts module switch: the pages do not exist while either is off (the menu hides
			// the entry on the same two checks).
			if (!SettingsHelper.IsShiftsEnabled() || !await _ledger.IsEnabledAsync(DepartmentId))
			{
				context.Result = NotFound();
				return;
			}

			_access = await _ledger.GetAccessAsync(DepartmentId, UserId);
			var isGet = HttpMethods.IsGet(Request?.Method ?? "GET");
			ViewData[ShellKey] = new TradeLedgerShellView
			{
				IsDepartmentAdmin = _access.CanEditRules,
				CanManage = _access.Enabled && _access.CanManage,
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

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		/// <summary>An error code of the ledger calls as the member reads it ("Error.{code}").</summary>
		internal string ErrorText(string code) => Lookup("Error." + code, L("Error.not_allowed"));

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

		// ---------------------------------------------------------------- formatting

		private static string FormatDate(DateTime? date) =>
			date.HasValue ? date.Value.ToString("ddd", CultureInfo.CurrentUICulture) + " " + date.Value.ToString("d", CultureInfo.CurrentCulture) : string.Empty;

		private static string FormatInstant(DateTime utc, Department department)
		{
			if (utc == default)
				return string.Empty;
			var local = DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department);
			return FormatDate(local.Date) + " " + local.ToString(department?.Use24HourTime == true ? "HH:mm" : "h:mm tt", CultureInfo.CurrentCulture);
		}

		internal static bool TryHours(string value, out decimal hours) => TryHours(value, CultureInfo.CurrentCulture, out hours);

		/// <summary>
		/// Hours as typed, with one reading per input: first strictly in <paramref name="culture"/> (its decimal separator, and its group separator
		/// only between groups of three digits), then, when that culture's decimal separator is not ".", as a plain decimal with a "." point and
		/// no grouping. Under de-DE "1,5" and "1.5" are 1.5 and "1.500" is 1500 (never 15); under en-US "1,500" is 1500 and "1,5" is rejected.
		/// </summary>
		internal static bool TryHours(string value, CultureInfo culture, out decimal hours)
		{
			hours = 0m;
			var v = value?.Trim();
			if (string.IsNullOrEmpty(v))
				return false;

			var format = (culture ?? CultureInfo.InvariantCulture).NumberFormat;
			if (TryStrictHours(v, format.NumberDecimalSeparator, format.NumberGroupSeparator, format.NegativeSign, out hours))
				return true;
			if (format.NumberDecimalSeparator != "." && TryStrictHours(v, ".", null, "-", out hours))
				return true;

			hours = 0m;
			return false;
		}

		private static bool TryStrictHours(string value, string decimalSeparator, string groupSeparator, string negativeSign, out decimal hours)
		{
			hours = 0m;
			var negative = false;
			if (value.StartsWith("-", StringComparison.Ordinal) || (!string.IsNullOrEmpty(negativeSign) && value.StartsWith(negativeSign, StringComparison.Ordinal)))
			{
				negative = true;
				value = value.Substring(value.StartsWith("-", StringComparison.Ordinal) ? 1 : negativeSign.Length);
			}
			else if (value.StartsWith("+", StringComparison.Ordinal))
			{
				value = value.Substring(1);
			}

			// A culture grouping with a (no-break) space also takes a plain space.
			if (!string.IsNullOrEmpty(groupSeparator) && groupSeparator.Trim().Length == 0)
			{
				value = value.Replace(" ", groupSeparator).Replace("\u00A0", groupSeparator).Replace("\u202F", groupSeparator);
			}

			var point = string.IsNullOrEmpty(decimalSeparator) ? -1 : value.IndexOf(decimalSeparator, StringComparison.Ordinal);
			var whole = point < 0 ? value : value.Substring(0, point);
			var fraction = point < 0 ? string.Empty : value.Substring(point + decimalSeparator.Length);

			if (!string.IsNullOrEmpty(groupSeparator) && whole.Contains(groupSeparator))
			{
				var groups = whole.Split(new[] { groupSeparator }, StringSplitOptions.None);
				if (groups[0].Length < 1 || groups[0].Length > 3 || groups.Skip(1).Any(g => g.Length != 3))
					return false;
				whole = string.Concat(groups);
			}

			if ((point >= 0 && fraction.Length == 0) || whole.Length + fraction.Length == 0 || !whole.All(IsAsciiDigit) || !fraction.All(IsAsciiDigit))
				return false;
			if (!decimal.TryParse((whole.Length == 0 ? "0" : whole) + (fraction.Length == 0 ? string.Empty : "." + fraction), NumberStyles.AllowDecimalPoint,
				    CultureInfo.InvariantCulture, out hours))
				return false;

			if (negative)
				hours = -hours;
			return true;
		}

		private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

		private static string Number(decimal? value) => value.HasValue ? value.Value.ToString("0.##", CultureInfo.CurrentCulture) : string.Empty;

		private string KindText(int kind) =>
			Enum.IsDefined(typeof(ShiftTradeLedgerEntryKinds), kind) ? Lookup("Kind." + (ShiftTradeLedgerEntryKinds)kind, ((ShiftTradeLedgerEntryKinds)kind).ToString()) : kind.ToString(CultureInfo.InvariantCulture);

		private string StateText(ShiftTradeDebtStates state) => Lookup("State." + state, state.ToString());

		private static string StateCss(ShiftTradeDebtStates state) => state switch
		{
			ShiftTradeDebtStates.Overdue => "label-danger",
			ShiftTradeDebtStates.PartlyRepaid => "label-warning",
			ShiftTradeDebtStates.Repaid => "label-primary",
			ShiftTradeDebtStates.Forgiven => "label-default",
			_ => "label-info"
		};

		private string Detail(ShiftTradeLedgerEntry entry)
		{
			if (entry.Kind == (int)ShiftTradeLedgerEntryKinds.Adjusted && entry.ReasonCode.HasValue &&
			    Enum.IsDefined(typeof(ShiftTradeAdjustmentReasons), entry.ReasonCode.Value))
				return Lookup("Reason." + (ShiftTradeAdjustmentReasons)entry.ReasonCode.Value, string.Empty);
			if (entry.Kind == (int)ShiftTradeLedgerEntryKinds.Worked && Enum.IsDefined(typeof(ShiftTradeLedgerLegs), entry.Leg))
				return Lookup("Leg." + (ShiftTradeLedgerLegs)entry.Leg, string.Empty);
			return string.Empty;
		}

		/// <summary>The department's trade rules as sentences for the ledger pages.</summary>
		private List<string> RuleLines(ShiftTradePolicy policy)
		{
			var lines = new List<string>();
			if (policy == null)
				return lines;
			if (policy.ApprovalMode == (int)ShiftTradeApprovalModes.Always)
				lines.Add(L("Rule.ApprovalAlways"));
			if (policy.ApprovalAboveHoursOwed.HasValue)
				lines.Add(L("Rule.ApprovalAbove", Number(policy.ApprovalAboveHoursOwed)));
			if (policy.MaxOpenRequests.HasValue)
				lines.Add(L("Rule.MaxOpen", policy.MaxOpenRequests.Value));
			if (policy.MaxHoursOwed.HasValue)
				lines.Add(L("Rule.MaxHours", Number(policy.MaxHoursOwed)));
			if (policy.LeadTimeHours.HasValue)
				lines.Add(L("Rule.LeadTime", policy.LeadTimeHours.Value));
			lines.Add(policy.RepaymentDays.HasValue ? L("Rule.Repayment", policy.RepaymentDays.Value) : L("Rule.NoRepayment"));
			return lines;
		}

		private TradeLedgerDebtRow DebtRow(ShiftTradeDebt debt)
		{
			var canForgive = debt.RemainingHours > 0 &&
			                 ((_access.IsMember && Same(debt.OwedToUserId, UserId)) || _access.CanManagePair(debt.OwedByUserId, debt.OwedToUserId));
			return new TradeLedgerDebtRow
			{
				EntryId = debt.Entry.ShiftTradeLedgerEntryId,
				TradeId = debt.Entry.ShiftSignupTradeId,
				KindText = KindText(debt.Entry.Kind),
				OwedByUserId = debt.OwedByUserId,
				OwedByName = NameFor(debt.OwedByUserId),
				OwedToUserId = debt.OwedToUserId,
				OwedToName = NameFor(debt.OwedToUserId),
				WorkDate = FormatDate(debt.Entry.WorkDate),
				Hours = debt.Hours,
				RepaidHours = debt.RepaidHours,
				ForgivenHours = debt.ForgivenHours,
				RemainingHours = debt.RemainingHours,
				StateText = StateText(debt.State),
				StateCss = StateCss(debt.State),
				DueOn = FormatDate(debt.DueOn),
				DaysOverdue = debt.DaysOverdue,
				CanForgive = canForgive
			};
		}

		private async Task<TradeLedgerMemberView> MemberViewAsync(ShiftTradeMemberLedger ledger)
		{
			await NamesAsync();
			var department = await DepartmentAsync();
			var reversed = new HashSet<int>(ledger.History.Where(r => r.Kind == (int)ShiftTradeLedgerEntryKinds.Reversed && r.RelatedEntryId.HasValue)
				.Select(r => r.RelatedEntryId.Value));

			return new TradeLedgerMemberView
			{
				UserId = ledger.UserId,
				MemberName = NameFor(ledger.UserId),
				IsSelf = Same(ledger.UserId, UserId),
				HoursOwed = ledger.HoursOwed,
				HoursOwedToMember = ledger.HoursOwedToMember,
				OverdueHours = ledger.OverdueHours,
				Balances = ledger.Balances.Select(b => new TradeLedgerBalanceRow
				{
					OtherUserId = b.OtherUserId,
					OtherName = NameFor(b.OtherUserId),
					Owes = b.Owes,
					IsOwed = b.IsOwed,
					Net = b.Net,
					OverdueHours = b.OverdueHours,
					TradedHours = b.TradedHours
				}).OrderBy(b => b.OtherName, StringComparer.CurrentCultureIgnoreCase).ToList(),
				Debts = ledger.Debts.Select(DebtRow).ToList(),
				History = ledger.History
					.Where(r => r.Kind != (int)ShiftTradeLedgerEntryKinds.OverdueNotified)
					.Take(HistoryRows)
					.Select(r => new TradeLedgerHistoryRow
					{
						EntryId = r.ShiftTradeLedgerEntryId,
						When = FormatInstant(r.OccurredOn, department),
						KindText = KindText(r.Kind),
						Detail = Detail(r),
						TradeId = r.ShiftSignupTradeId,
						OwedByName = NameFor(r.OwedByUserId),
						OwedToName = NameFor(r.OwedToUserId),
						WorkDate = FormatDate(r.WorkDate),
						Hours = r.Hours,
						CanReverse = r.Kind == (int)ShiftTradeLedgerEntryKinds.Adjusted && !reversed.Contains(r.ShiftTradeLedgerEntryId) &&
						             _access.CanManagePair(r.OwedByUserId, r.OwedToUserId)
					}).ToList(),
				Rules = RuleLines(ledger.Policy)
			};
		}

		private IActionResult Back(string member)
		{
			if (string.Equals(member, "department", StringComparison.OrdinalIgnoreCase) && _access.CanManage)
				return RedirectToAction(nameof(Department));
			if (!string.IsNullOrWhiteSpace(member) && !Same(member, UserId) && _access.CanManageMember(member))
				return RedirectToAction(nameof(Member), new { id = member });
			return RedirectToAction(nameof(Index));
		}

		// ---------------------------------------------------------------- pages

		/// <summary>My ledger.</summary>
		[HttpGet]
		public async Task<IActionResult> Index()
		{
			var ledger = await _ledger.GetMemberLedgerAsync(DepartmentId, UserId, UserId);
			if (ledger == null)
				return NotFound();
			return View("Member", await MemberViewAsync(ledger));
		}

		/// <summary>A member's ledger (ledger managers with the member in scope).</summary>
		[HttpGet]
		public async Task<IActionResult> Member(string id)
		{
			if (string.IsNullOrWhiteSpace(id) || Same(id, UserId))
				return RedirectToAction(nameof(Index));
			if (!_access.CanManageMember(id))
				return NotFound();
			var ledger = await _ledger.GetMemberLedgerAsync(DepartmentId, id, UserId);
			if (ledger == null)
				return NotFound();
			return View("Member", await MemberViewAsync(ledger));
		}

		/// <summary>The department ledger (ledger managers).</summary>
		[HttpGet]
		public async Task<IActionResult> Department()
		{
			if (!_access.CanManage)
				return NotFound();
			var ledger = await _ledger.GetDepartmentLedgerAsync(DepartmentId, UserId);
			if (ledger == null)
				return NotFound();

			await NamesAsync();
			var department = await DepartmentAsync();
			var view = new TradeLedgerDepartmentView
			{
				Members = ledger.Members.Select(m => new TradeLedgerMemberTotalRow
				{
					UserId = m.UserId,
					Name = NameFor(m.UserId),
					Owes = m.Owes,
					IsOwed = m.IsOwed,
					OverdueHours = m.OverdueHours,
					OpenDebts = m.OpenDebts
				}).OrderByDescending(m => m.OverdueHours).ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
				OpenDebts = ledger.Debts.Where(d => d.RemainingHours > 0).Select(DebtRow).ToList(),
				Rules = RuleLines(ledger.Policy),
				Today = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Utc).TimeConverter(department).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
			};

			// Every selectable member: with the group lock an adjustment needs either member in the holder's group, which the service checks.
			foreach (var person in (await _departments.GetSelectablePersonnelNamesAsync(DepartmentId) ?? new List<PersonName>())
			         .Where(p => p != null && !string.IsNullOrWhiteSpace(p.UserId))
			         .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
				view.People.Add(new SelectListItem(person.Name, person.UserId));

			foreach (ShiftTradeAdjustmentReasons reason in Enum.GetValues(typeof(ShiftTradeAdjustmentReasons)))
				view.Reasons.Add(new SelectListItem(Lookup("Reason." + reason, reason.ToString()), ((int)reason).ToString(CultureInfo.InvariantCulture)));

			return View(view);
		}

		// ---------------------------------------------------------------- writes

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Forgive(int id, string hours, string member, CancellationToken cancellationToken)
		{
			decimal? amount = null;
			if (!string.IsNullOrWhiteSpace(hours))
			{
				if (!TryHours(hours, out var parsed))
				{
					Flash(error: ErrorText(ShiftTradeLedgerErrors.HoursInvalid));
					return Back(member);
				}
				amount = parsed;
			}

			var outcome = await _ledger.ForgiveAsync(DepartmentId, id, amount, UserId, cancellationToken);
			if (outcome.Succeeded)
				Flash(message: L("ForgivenMessage", Number(outcome.Value.Hours)));
			else
				Flash(error: ErrorText(outcome.Error));
			return Back(member);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Adjust(string owedByUserId, string owedToUserId, string hours, int reason, string workDate, CancellationToken cancellationToken)
		{
			if (!_access.CanManage)
				return NotFound();
			if (!TryHours(hours, out var amount))
			{
				Flash(error: ErrorText(ShiftTradeLedgerErrors.HoursInvalid));
				return RedirectToAction(nameof(Department));
			}

			DateTime? day = null;
			if (!string.IsNullOrWhiteSpace(workDate))
			{
				if (!DateTime.TryParseExact(workDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
				    parsed.Year < 2000 || parsed.Year > 2100)
				{
					Flash(error: L("Error.date_invalid"));
					return RedirectToAction(nameof(Department));
				}
				day = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Unspecified);
			}

			var outcome = await _ledger.AdjustAsync(DepartmentId, owedByUserId, owedToUserId, amount, (ShiftTradeAdjustmentReasons)reason, day, UserId, cancellationToken);
			if (outcome.Succeeded)
			{
				await NamesAsync();
				Flash(message: L("AdjustedMessage", NameFor(owedByUserId), Number(amount), NameFor(owedToUserId)));
			}
			else
				Flash(error: ErrorText(outcome.Error));
			return RedirectToAction(nameof(Department));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Reverse(int id, string member, CancellationToken cancellationToken)
		{
			if (!_access.CanManage)
				return NotFound();
			var outcome = await _ledger.ReverseAdjustmentAsync(DepartmentId, id, UserId, cancellationToken);
			if (outcome.Succeeded)
				Flash(message: L("ReversedMessage"));
			else
				Flash(error: ErrorText(outcome.Error));
			return Back(member);
		}

		// ---------------------------------------------------------------- trade rules (department admins)

		private TradeLedgerRulesView RulesView(ShiftTradePolicy policy)
		{
			var view = new TradeLedgerRulesView
			{
				ApprovalMode = policy.ApprovalMode,
				ApprovalAboveHoursOwed = Number(policy.ApprovalAboveHoursOwed),
				MaxOpenRequests = policy.MaxOpenRequests?.ToString(CultureInfo.CurrentCulture) ?? string.Empty,
				MaxHoursOwed = Number(policy.MaxHoursOwed),
				LeadTimeHours = policy.LeadTimeHours?.ToString(CultureInfo.CurrentCulture) ?? string.Empty,
				RepaymentDays = policy.RepaymentDays?.ToString(CultureInfo.CurrentCulture) ?? string.Empty,
				NotifyOverdue = policy.NotifyOverdue
			};
			FillModes(view);
			return view;
		}

		private void FillModes(TradeLedgerRulesView view)
		{
			view.ApprovalModes.Clear();
			foreach (ShiftTradeApprovalModes mode in Enum.GetValues(typeof(ShiftTradeApprovalModes)))
				view.ApprovalModes.Add(new SelectListItem(Lookup("ApprovalMode." + mode, mode.ToString()), ((int)mode).ToString(CultureInfo.InvariantCulture),
					(int)mode == view.ApprovalMode));
		}

		[HttpGet]
		public async Task<IActionResult> Rules()
		{
			if (!_access.CanEditRules)
				return NotFound();
			return View(RulesView(await _ledger.GetPolicyAsync(DepartmentId)));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		public async Task<IActionResult> Rules(TradeLedgerRulesView input, CancellationToken cancellationToken)
		{
			if (!_access.CanEditRules)
				return NotFound();
			input ??= new TradeLedgerRulesView();

			var errors = new List<string>();
			decimal? Hours(string value, string error)
			{
				if (string.IsNullOrWhiteSpace(value))
					return null;
				if (TryHours(value, out var parsed))
					return parsed;
				errors.Add(error);
				return null;
			}

			int? Whole(string value, string error)
			{
				if (string.IsNullOrWhiteSpace(value))
					return null;
				if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var parsed))
					return parsed;
				errors.Add(error);
				return null;
			}

			var current = await _ledger.GetPolicyAsync(DepartmentId);
			var policy = new ShiftTradePolicy
			{
				ShiftTradePolicyId = current.ShiftTradePolicyId,
				DepartmentId = DepartmentId,
				ApprovalMode = input.ApprovalMode,
				ApprovalAboveHoursOwed = Hours(input.ApprovalAboveHoursOwed, "approval_hours_invalid"),
				MaxOpenRequests = Whole(input.MaxOpenRequests, "max_open_invalid"),
				MaxHoursOwed = Hours(input.MaxHoursOwed, "max_hours_invalid"),
				LeadTimeHours = Whole(input.LeadTimeHours, "lead_time_invalid"),
				RepaymentDays = Whole(input.RepaymentDays, "repayment_days_invalid"),
				NotifyOverdue = input.NotifyOverdue,
				CreatedOn = current.CreatedOn
			};

			if (errors.Count == 0)
			{
				var outcome = await _ledger.SavePolicyAsync(policy, UserId, cancellationToken);
				if (outcome.Succeeded)
				{
					Flash(message: L("RulesSavedMessage"));
					return RedirectToAction(nameof(Rules));
				}
				errors.AddRange(outcome.Errors);
			}

			input.Errors = errors.Distinct().Select(ErrorText).ToList();
			FillModes(input);
			return View(input);
		}
	}
}
