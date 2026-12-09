using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Workforce;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services.Workforce;

namespace Resgrid.Services
{
	/// <summary>
	/// The SM9 labor analytics facts feed (shifts plan §7.3, SM9 "Labor analytics (WP)", §12.5): SM7 pay lines as <see cref="LaborFact"/>s, leave
	/// balances and hourly rates. Hours, balances and shift days are operational; amounts and rates are money and resolve the way the labor cost
	/// report's do: the cards' sealed Content under the reader's own grant (never the costing workload lane), and only for View labor analytics
	/// and Manage pay setup holders. An hours-only caller never causes a reveal.
	/// </summary>
	public sealed partial class WorkforcePayService
	{
		/// <summary>The longest range the facts feed reads (the labor analytics filter's limit).</summary>
		public const int LaborFactsMaxRangeDays = 3660;

		/// <summary>View labor analytics (155): department-wide, no group lock; department admins always (the catalog's no-row default).</summary>
		private async Task<bool> HoldsViewLaborAnalyticsAsync(Ctx ctx)
		{
			if (ctx.IsAdmin) return true;
			var rule = await _permissions.GetPermissionByDepartmentTypeAsync(ctx.DepartmentId, PermissionTypes.ViewLaborAnalytics);
			var descriptor = LaborAnalyticsPermissionCatalog.Get(PermissionTypes.ViewLaborAnalytics);
			var roles = ((await _roles.GetRolesForUserAsync(ctx.UserId, ctx.DepartmentId)) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == ctx.DepartmentId).ToList();
			return RecordPermissionEvaluation.IsSatisfied(rule?.Action ?? (int)descriptor.NoRowDefault, rule?.Data, false, ctx.IsGroupAdmin, roles);
		}

		/// <summary>
		/// A pay line's estimated labor cost (shifts plan §8 "Hours and rate only", owner rule 2026-12-08): hours, or units for a per-unit pay code,
		/// times the line's rate, which is the member's base rate times the pay code's multiplier (or the code's flat amount per unit). Nothing else
		/// is added: no Business Ops pay or employer cost components, no load factor, no taxes, deductions or benefits; the payroll system
		/// calculates pay. A line the timecard did not rate (unpaid or comp time, or an approver's fixed amount) adds nothing, and the card's
		/// stored line amount is never read. The quantity is the one the line was priced on, kept with the line: a per-unit line (the engine's
		/// Flat kind, the only lines that carry units) counts its units, every other line its hours. The pay code as it is today is never read,
		/// so a setup edit (a flat code made hourly) never reinterprets a rate priced before it.
		/// </summary>
		private static decimal EstimatedLineCost(PayLine line, TimecardLineMoney money)
		{
			if (line == null || money?.Rate == null) return 0m;
			var perUnit = line.Kind == (int)PayLineKinds.Flat || line.Hours == 0m && line.Units.HasValue;
			return Money2((perUnit ? line.Units ?? 0m : line.Hours) * money.Rate.Value);
		}

		/// <summary>Every page of the rows whose [start, end] dates overlap [<paramref name="from"/>, <paramref name="to"/>] (the overlap runs in the
		/// database, a page of the repository's limit at a time).</summary>
		private async Task<List<T>> ListEveryOverlappingPageAsync<T>(int departmentId, string startColumn, string endColumn, DateTime from, DateTime to, bool newestFirst = false)
			where T : Resgrid.Model.DepartmentTasks.WorkforceRow
		{
			const int page = 5000;
			var rows = new List<T>();
			for (var skip = 0; ; skip += page)
			{
				var batch = await _rows.ListOverlappingAsync<T>(departmentId, startColumn, endColumn, from.Date, to.Date.AddDays(1), skip, page, newestFirst) ?? new List<T>();
				rows.AddRange(batch);
				if (batch.Count < page) return rows;
			}
		}

		public async Task<LaborFactsResult> GetLaborAnalyticsFactsAsync(WorkforcePayActor actor, DateTime from, DateTime to, bool includeMoney, bool includeBalances = false)
		{
			var ctx = await ReadGateAsync(actor);
			if (!await FlagAsync(FeatureFlagKeys.WorkforceLaborAnalytics, ctx.DepartmentId)) throw Fail(404, "LaborAnalyticsUnavailable");
			var analytics = await HoldsViewLaborAnalyticsAsync(ctx);
			if (!analytics && !ctx.HoldsManagePay && !ctx.HoldsExport && !ctx.HoldsApprove) throw Fail(403, "PermissionRequired");
			from = from.Date; to = to.Date;
			if (to < from || (to - from).TotalDays > LaborFactsMaxRangeDays) throw Fail(400, "InvalidRange");

			// Scope: 155, pay setup managers and payroll exporters see every member; an approver locked to their group sees that group only.
			var wide = analytics || ctx.HoldsManagePay || ctx.HoldsExport || !ctx.ApproveLockedToGroup;
			var moneyAllowed = analytics || ctx.HoldsManagePay;
			var groups = wide ? null : await GroupsByUserAsync(ctx.DepartmentId);
			bool InScope(string userId) => !string.IsNullOrWhiteSpace(userId) && (wide || ctx.GroupId.HasValue && groups.TryGetValue(userId, out var group) && group.Id == ctx.GroupId.Value);

			var result = new LaborFactsResult
			{
				From = from, To = to, DepartmentWide = wide, ScopeGroupId = wide ? null : ctx.GroupId, MoneyRequested = includeMoney && moneyAllowed
			};

			// The cards overlapping the range (the overlap runs in the database, every page of it), then the scope filter.
			var cards = (await ListEveryOverlappingPageAsync<WorkforceTimecard>(ctx.DepartmentId, nameof(WorkforceTimecard.PeriodStart), nameof(WorkforceTimecard.PeriodEnd), from, to, true))
				.Where(c => c.PeriodStart.Date <= to && c.PeriodEnd.Date >= from && InScope(c.UserId)).ToList();
			result.TimecardCount = cards.Count;
			result.MemberUserIds = cards.Select(c => c.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

			// Money: a person reading pay, so the cards resolve under the reader's own grant; any card left sealed leaves every amount out, and
			// amounts priced in more than one currency are never added into one figure.
			var moneyByCard = new Dictionary<string, TimecardContent>(StringComparer.OrdinalIgnoreCase);
			if (result.MoneyRequested)
			{
				var withheld = await RevealAsync(ctx.Actor, cards.Where(c => !string.IsNullOrEmpty(c.Content)).ToList());
				if (withheld.Count > 0) result.MoneyWithheld = true;
				else
				{
					foreach (var card in cards)
					{
						var content = Decode<TimecardContent>(card.Content);
						if (content != null) moneyByCard[card.Id] = content;
					}
					var currencies = moneyByCard.Values.Select(m => m.Money?.Currency).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
					if (currencies.Count > 1)
					{
						result.MixedCurrencies = true;
						moneyByCard.Clear();
					}
					else
					{
						result.MoneyIncluded = true;
						result.Currency = currencies.FirstOrDefault();
					}
				}
			}
			foreach (var card in cards) card.Content = null; // the revealed money never leaves this method on the card

			// The time entries give each line its SM3 shift day (roster, holdover and callback lines); their sealed Content is never read.
			var entries = new Dictionary<string, WorkforceTimeEntry>(StringComparer.OrdinalIgnoreCase);
			foreach (var ids in cards.Select(c => c.Id).Chunk(LaborReportIdChunk))
				foreach (var entry in await ListEveryPageAsync<WorkforceTimeEntry>(ctx.DepartmentId, new { TimecardId = ids }))
				{
					entry.Content = null;
					entries[entry.Id] = entry;
				}

			// Per-unit lines are priced on units, every other line on hours (the shifts plan §8 "Hours and rate only" rule), as the line was priced.
			foreach (var card in cards)
			{
				var money = moneyByCard.TryGetValue(card.Id, out var found) ? found : null;
				var priced = money?.Lines?.GroupBy(l => l.Index).ToDictionary(g => g.Key, g => g.First()) ?? new Dictionary<int, TimecardLineMoney>();
				var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
				for (var index = 0; index < lines.Count; index++)
				{
					var line = lines[index];
					if (line == null || line.Date.Date < from || line.Date.Date > to) continue;
					var entry = !string.IsNullOrWhiteSpace(line.EntryId) && entries.TryGetValue(line.EntryId, out var e) ? e : null;
					result.Facts.Add(new LaborFact
					{
						UserId = card.UserId, TimecardId = card.Id, EntryId = line.EntryId, Date = line.Date.Date, Kind = line.Kind, Category = line.Category,
						PayCodeId = line.PayCodeId, Hours = line.Hours,
						Amount = result.MoneyIncluded ? EstimatedLineCost(line, priced.TryGetValue(index, out var lineMoney) ? lineMoney : null) : (decimal?)null,
						ShiftDayId = entry?.ShiftDayId?.ToString(CultureInfo.InvariantCulture)
					});
				}
			}

			// Balances and rates are leave liability's: a view that does not use them never reads the department's whole ledger or its rates.
			if (!includeBalances) return result;

			// Leave balances in hours (operational) as of the range's end, per member and bank; the ledger's sealed reasons are never read. Every
			// bank (every page), so an archived bank's balance is never mistaken for an unknown bank's.
			var banks = (await ListEveryPageAsync<WorkforceAccrualBank>(ctx.DepartmentId, null)).GroupBy(b => b.Id, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			var ledger = (await ListEveryPageAsync<WorkforceAccrualEntry>(ctx.DepartmentId, null)).Where(e => e.EffectiveOn.Date <= to && InScope(e.UserId)).ToList();
			foreach (var entry in ledger) entry.Content = null;
			foreach (var balance in ledger.Where(e => !string.IsNullOrWhiteSpace(e.BankId)).GroupBy(e => (User: e.UserId.ToUpperInvariant(), Bank: e.BankId.ToUpperInvariant())))
			{
				var first = balance.First();
				banks.TryGetValue(first.BankId, out var bank);
				if (bank?.IsArchived == true) continue;
				result.Balances.Add(new LaborBalanceFact
				{
					UserId = first.UserId, BankId = first.BankId, BankName = bank?.Name ?? first.BankId, BankKind = bank?.Kind ?? (int)AccrualBankKinds.Custom,
					BalanceHours = AccrualCalculator.Balance(balance)
				});
			}

			// Rates (money): the shared compensation store under the reader's grant, as the members page reads them. A Workforce Pro rate is a
			// member profile written with this module's source; any other profile (member, role or department default) is Business Ops'.
			if (result.MoneyIncluded)
			{
				var userIds = result.MemberUserIds.Concat(result.Balances.Select(b => b.UserId)).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				if (userIds.Count > 0)
				{
					var roles = await RoleIdsByUserAsync(ctx.DepartmentId);
					Dictionary<string, MemberCompensation> rates;
					try
					{
						rates = await _compensation.ResolveMemberProfilesForReadAsync(ctx.DepartmentId,
							userIds.Select(u => (u, roles.TryGetValue(u, out var r) ? r : (IReadOnlyCollection<int>)Array.Empty<int>())), to) ?? new Dictionary<string, MemberCompensation>();
					}
					catch (Exception ex)
					{
						Framework.Logging.LogException(ex);
						rates = new Dictionary<string, MemberCompensation>();
						result.RatesWithheld = true;
					}
					foreach (var userId in userIds)
					{
						if (!rates.TryGetValue(userId, out var rate) || rate?.Profile == null) continue;
						if (WorkforceProtectionSeam.IsUnavailable(rate.Profile.BaseAmount) || WorkforceProtectionSeam.IsUnavailable(rate.Profile.RegularHourlyEquivalent))
						{
							result.RatesWithheld = true;
							continue;
						}
						var hourly = FieldCostCalculator.HourlyRate(rate.Profile);
						if (!hourly.HasValue) continue;
						result.Rates.Add(new LaborRateFact
						{
							UserId = userId, HourlyRate = Math.Round(hourly.Value, 4), Currency = rate.Profile.Currency,
							RateSource = Same(rate.Profile.Source, BusinessOpsSource) ? LeaveRateSources.WorkforcePro : LeaveRateSources.BusinessOps
						});
					}
				}
			}
			return result;
		}
	}
}
