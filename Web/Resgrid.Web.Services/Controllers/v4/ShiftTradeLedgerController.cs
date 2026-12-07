using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
using Resgrid.Web.Services.Models.v4.ShiftTradeLedger;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM4 trade ledger for the apps (shifts plan §4.9, R06, VS37): the caller's rights, their own ledger (balances, debts both ways,
	/// history), a member's ledger and the department ledger for Manage Trade Ledger (146) holders and department admins, one trade's rows,
	/// forgiving, adjustments and their reversal, and the department's trade rules (read by every member, saved by department admins).
	/// Every action is 404 while the department's Shifts.TradeLedger flag is off. <see cref="IShiftTradeLedgerService"/> decides every
	/// right. The ledger is informational: FLSA 7(p)(3) does not require payback and a trade never changes timecard hours (the timecard
	/// side is the v4 TimePay API's lines with Source TradeCredit / TradeWorked).
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class ShiftTradeLedgerController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private const string DateFormat = "yyyy-MM-dd";

		private readonly IShiftTradeLedgerService _ledger;
		private readonly IDepartmentsService _departmentsService;

		/// <summary>Shifts trade ledger for the apps.</summary>
		public ShiftTradeLedgerController(IShiftTradeLedgerService ledger, IDepartmentsService departmentsService)
		{
			_ledger = ledger;
			_departmentsService = departmentsService;
		}
		#endregion Members and Constructors

		/// <summary>What the caller may do with the trade ledger.</summary>
		[HttpGet("GetTradeLedgerAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetTradeLedgerAccessResult>> GetTradeLedgerAccess()
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var access = await _ledger.GetAccessAsync(DepartmentId, UserId);
			return Reply(new GetTradeLedgerAccessResult
			{
				Data = new TradeLedgerAccessResultData
				{
					Enabled = access.Enabled,
					CanManage = access.Enabled && access.CanManage,
					LockedToGroup = access.LockedToGroup,
					CanEditRules = access.CanEditRules
				}
			});
		}

		/// <summary>The caller's own ledger: totals, balances with each member, debts both ways and the history.</summary>
		[HttpGet("GetMyTradeLedger")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetMemberTradeLedgerResult>> GetMyTradeLedger()
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var ledger = await _ledger.GetMemberLedgerAsync(DepartmentId, UserId, UserId);
			if (ledger == null)
				return NotFound();
			return Reply(new GetMemberTradeLedgerResult { Data = await MemberDataAsync(ledger) });
		}

		/// <summary>A member's ledger (ledger managers with the member in scope; 404 otherwise).</summary>
		[HttpGet("GetMemberTradeLedger")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetMemberTradeLedgerResult>> GetMemberTradeLedger(string userId)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (String.IsNullOrWhiteSpace(userId))
				return BadRequest("userId is required.");

			var ledger = await _ledger.GetMemberLedgerAsync(DepartmentId, userId, UserId);
			if (ledger == null)
				return NotFound();
			return Reply(new GetMemberTradeLedgerResult { Data = await MemberDataAsync(ledger) });
		}

		/// <summary>Every member's totals and the open debts in the caller's scope (ledger managers; 404 otherwise).</summary>
		[HttpGet("GetDepartmentTradeLedger")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetDepartmentTradeLedgerResult>> GetDepartmentTradeLedger()
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var ledger = await _ledger.GetDepartmentLedgerAsync(DepartmentId, UserId);
			if (ledger == null)
				return NotFound();

			var access = await _ledger.GetAccessAsync(DepartmentId, UserId);
			var names = await NamesAsync();
			var data = new DepartmentTradeLedgerResultData
			{
				Rules = RulesData(ledger.Policy),
				Members = ledger.Members.Select(m => new TradeLedgerMemberTotalResultData
				{
					UserId = m.UserId,
					Name = NameFor(names, m.UserId),
					Owes = m.Owes,
					IsOwed = m.IsOwed,
					OverdueHours = m.OverdueHours,
					OpenDebts = m.OpenDebts
				}).ToList(),
				OpenDebts = ledger.Debts.Where(d => d.RemainingHours > 0).Select(d => DebtData(d, access, names)).ToList()
			};
			return Reply(new GetDepartmentTradeLedgerResult { Data = data }, data.Members.Count);
		}

		/// <summary>The ledger rows of one trade (either party or a ledger manager in scope; empty otherwise).</summary>
		[HttpGet("GetTradeLedgerEntries")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetTradeLedgerEntriesResult>> GetTradeLedgerEntries(int shiftSignupTradeId)
		{
			if (!await IsEnabledAsync())
				return NotFound();

			var rows = await _ledger.GetTradeEntriesAsync(DepartmentId, shiftSignupTradeId, UserId) ?? new List<ShiftTradeLedgerEntry>();
			var names = await NamesAsync();
			var result = new GetTradeLedgerEntriesResult
			{
				Data = rows.Where(r => r.Kind != (int)ShiftTradeLedgerEntryKinds.OverdueNotified).Select(r => EntryData(r, names)).ToList()
			};
			return Reply(result, result.Data.Count);
		}

		/// <summary>The department's trade rules (every member sees them; defaults when none were saved).</summary>
		[HttpGet("GetTradeRules")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetTradeRulesResult>> GetTradeRules()
		{
			if (!await IsEnabledAsync())
				return NotFound();
			return Reply(new GetTradeRulesResult { Data = RulesData(await _ledger.GetPolicyAsync(DepartmentId)) });
		}

		/// <summary>Saves the department's trade rules (department admins; audited). Validation errors come back with Success false.</summary>
		[HttpPost("SaveTradeRules")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TradeLedgerActionResult>> SaveTradeRules([FromBody] TradeRulesData input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");

			var current = await _ledger.GetPolicyAsync(DepartmentId);
			var policy = new ShiftTradePolicy
			{
				ShiftTradePolicyId = current.ShiftTradePolicyId,
				DepartmentId = DepartmentId,
				ApprovalMode = input.ApprovalMode,
				ApprovalAboveHoursOwed = input.ApprovalAboveHoursOwed,
				MaxOpenRequests = input.MaxOpenRequests,
				MaxHoursOwed = input.MaxHoursOwed,
				LeadTimeHours = input.LeadTimeHours,
				RepaymentDays = input.RepaymentDays,
				NotifyOverdue = input.NotifyOverdue,
				CreatedOn = current.CreatedOn
			};

			var outcome = await _ledger.SavePolicyAsync(policy, UserId, cancellationToken);
			return ActionReply(outcome.Succeeded, outcome.Error, outcome.Errors, null, outcome.Succeeded ? RulesData(outcome.Value) : null);
		}

		/// <summary>Forgives hours still owed on one debt (the member owed, or a ledger manager on their behalf, audited).</summary>
		[HttpPost("ForgiveTradeHours")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TradeLedgerActionResult>> ForgiveTradeHours([FromBody] ForgiveTradeHoursInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null || input.EntryId <= 0)
				return BadRequest("EntryId is required.");

			var outcome = await _ledger.ForgiveAsync(DepartmentId, input.EntryId, input.Hours, UserId, cancellationToken);
			return await EntryReplyAsync(outcome);
		}

		/// <summary>Records hours owed directly, with a reason code (ledger managers; audited).</summary>
		[HttpPost("AdjustTradeLedger")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TradeLedgerActionResult>> AdjustTradeLedger([FromBody] AdjustTradeLedgerInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null)
				return BadRequest("A body is required.");

			DateTime? workDate = null;
			if (!String.IsNullOrWhiteSpace(input.WorkDate))
			{
				if (!DateTime.TryParseExact(input.WorkDate.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
				    parsed.Year < 2000 || parsed.Year > 2100)
					return ActionReply(false, "date_invalid", null, null, null);
				workDate = DateTime.SpecifyKind(parsed.Date, DateTimeKind.Unspecified);
			}

			var outcome = await _ledger.AdjustAsync(DepartmentId, input.OwedByUserId, input.OwedToUserId, input.Hours, (ShiftTradeAdjustmentReasons)input.Reason,
				workDate, UserId, cancellationToken);
			return await EntryReplyAsync(outcome);
		}

		/// <summary>Reverses an adjustment recorded in error (ledger managers; audited). Worked rows follow their trade.</summary>
		[HttpPost("ReverseTradeAdjustment")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<TradeLedgerActionResult>> ReverseTradeAdjustment([FromBody] ReverseTradeAdjustmentInput input, CancellationToken cancellationToken)
		{
			if (!await IsEnabledAsync())
				return NotFound();
			if (input == null || input.EntryId <= 0)
				return BadRequest("EntryId is required.");

			var outcome = await _ledger.ReverseAdjustmentAsync(DepartmentId, input.EntryId, UserId, cancellationToken);
			return await EntryReplyAsync(outcome);
		}

		#region Helpers
		private async Task<bool> IsEnabledAsync() => await _ledger.IsEnabledAsync(DepartmentId);

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId) ?? new List<PersonName>())
			{
				if (name != null && !String.IsNullOrWhiteSpace(name.UserId))
					names.TryAdd(name.UserId, name.Name);
			}
			return names;
		}

		private static string NameFor(Dictionary<string, string> names, string userId) =>
			String.IsNullOrWhiteSpace(userId) ? null : names != null && names.TryGetValue(userId, out var name) ? name : null;

		private static string Date(DateTime? date) => date?.ToString(DateFormat, CultureInfo.InvariantCulture);

		private static string EnumName<T>(int value) where T : struct, Enum =>
			Enum.IsDefined(typeof(T), value) ? ((T)Enum.ToObject(typeof(T), value)).ToString() : null;

		private static TradeRulesData RulesData(ShiftTradePolicy policy)
		{
			policy ??= ShiftTradePolicy.Default(0);
			return new TradeRulesData
			{
				ApprovalMode = policy.ApprovalMode,
				ApprovalAboveHoursOwed = policy.ApprovalAboveHoursOwed,
				MaxOpenRequests = policy.MaxOpenRequests,
				MaxHoursOwed = policy.MaxHoursOwed,
				LeadTimeHours = policy.LeadTimeHours,
				RepaymentDays = policy.RepaymentDays,
				NotifyOverdue = policy.NotifyOverdue
			};
		}

		private static TradeLedgerEntryResultData EntryData(ShiftTradeLedgerEntry entry, Dictionary<string, string> names) => new TradeLedgerEntryResultData
		{
			EntryId = entry.ShiftTradeLedgerEntryId,
			Kind = entry.Kind,
			KindName = EnumName<ShiftTradeLedgerEntryKinds>(entry.Kind),
			ShiftSignupTradeId = entry.ShiftSignupTradeId,
			Leg = entry.Leg,
			LegName = EnumName<ShiftTradeLedgerLegs>(entry.Leg),
			OwedByUserId = entry.OwedByUserId,
			OwedByName = NameFor(names, entry.OwedByUserId),
			OwedToUserId = entry.OwedToUserId,
			OwedToName = NameFor(names, entry.OwedToUserId),
			ShiftId = entry.ShiftId,
			ShiftSignupId = entry.ShiftSignupId,
			WorkshiftDayId = entry.WorkshiftDayId,
			WorkDate = Date(entry.WorkDate),
			StartsOnUtc = entry.StartsOnUtc.HasValue ? DateTime.SpecifyKind(entry.StartsOnUtc.Value, DateTimeKind.Utc) : null,
			EndsOnUtc = entry.EndsOnUtc.HasValue ? DateTime.SpecifyKind(entry.EndsOnUtc.Value, DateTimeKind.Utc) : null,
			Hours = entry.Hours,
			RelatedEntryId = entry.RelatedEntryId,
			DueOn = Date(entry.DueOn),
			ReasonCode = entry.ReasonCode,
			ReasonName = entry.ReasonCode.HasValue ? EnumName<ShiftTradeAdjustmentReasons>(entry.ReasonCode.Value) : null,
			OccurredOnUtc = DateTime.SpecifyKind(entry.OccurredOn, DateTimeKind.Utc)
		};

		private TradeLedgerDebtResultData DebtData(ShiftTradeDebt debt, ShiftTradeLedgerAccess access, Dictionary<string, string> names) => new TradeLedgerDebtResultData
		{
			Entry = EntryData(debt.Entry, names),
			RepaidHours = debt.RepaidHours,
			ForgivenHours = debt.ForgivenHours,
			RemainingHours = debt.RemainingHours,
			State = (int)debt.State,
			StateName = debt.State.ToString(),
			DaysOverdue = debt.DaysOverdue,
			CanForgive = debt.RemainingHours > 0 && access != null &&
			             ((access.IsMember && String.Equals(debt.OwedToUserId, UserId, StringComparison.OrdinalIgnoreCase)) ||
			              access.CanManagePair(debt.OwedByUserId, debt.OwedToUserId))
		};

		private async Task<MemberTradeLedgerResultData> MemberDataAsync(ShiftTradeMemberLedger ledger)
		{
			var access = await _ledger.GetAccessAsync(DepartmentId, UserId);
			var names = await NamesAsync();
			return new MemberTradeLedgerResultData
			{
				UserId = ledger.UserId,
				Name = NameFor(names, ledger.UserId),
				HoursOwed = ledger.HoursOwed,
				HoursOwedToMember = ledger.HoursOwedToMember,
				OverdueHours = ledger.OverdueHours,
				Rules = RulesData(ledger.Policy),
				Balances = ledger.Balances.Select(b => new TradeLedgerBalanceResultData
				{
					OtherUserId = b.OtherUserId,
					OtherName = NameFor(names, b.OtherUserId),
					Owes = b.Owes,
					IsOwed = b.IsOwed,
					Net = b.Net,
					OverdueHours = b.OverdueHours,
					TradedHours = b.TradedHours
				}).ToList(),
				Debts = ledger.Debts.Select(d => DebtData(d, access, names)).ToList(),
				History = ledger.History.Where(r => r.Kind != (int)ShiftTradeLedgerEntryKinds.OverdueNotified).Select(r => EntryData(r, names)).ToList()
			};
		}

		private async Task<ActionResult<TradeLedgerActionResult>> EntryReplyAsync(ShiftTradeLedgerOutcome<ShiftTradeLedgerEntry> outcome)
		{
			if (outcome == null)
				return ActionReply(false, ShiftTradeLedgerErrors.NotAllowed, null, null, null);
			var entry = outcome.Succeeded && outcome.Value != null ? EntryData(outcome.Value, await NamesAsync()) : null;
			return ActionReply(outcome.Succeeded, outcome.Error, outcome.Errors, entry, null);
		}

		private ActionResult<TradeLedgerActionResult> ActionReply(bool success, string error, List<string> errors, TradeLedgerEntryResultData entry, TradeRulesData rules)
		{
			var data = new TradeLedgerActionResultData
			{
				Success = success,
				Error = success ? null : error ?? ShiftTradeLedgerErrors.NotAllowed,
				Errors = success ? new List<string>() : (errors != null && errors.Count > 0 ? errors : new List<string> { error ?? ShiftTradeLedgerErrors.NotAllowed }),
				Entry = entry,
				Rules = rules
			};
			var result = new TradeLedgerActionResult { Data = data, PageSize = 1, Status = success ? ResponseHelper.Success : ResponseHelper.Failure };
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
