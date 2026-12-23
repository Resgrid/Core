using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Reporting;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// Timecard lines from the operational facts beyond the roster, time off and punches (shifts plan §4.13, §4.15, SM7): SM4 segment
	/// adjustments (a partial narrows the rostered line; holdover and early relief become Holdover lines), SM5 filled vacancies and recall
	/// answers (Callback lines), call responses (per-call pay), and the R16 volunteer checks (nominal-fee ceiling, status guard) on the priced
	/// card. "Resgrid calculates; your department confirms": every line is a system line the approver sees with its source, and a recall
	/// answer that gives no worked time is a finding to confirm rather than hours.
	/// </summary>
	public sealed partial class WorkforcePayService
	{
		internal const string RecallCallbackFinding = "recall_callback";
		public const string NominalFeeFinding = "nominal_fee_ceiling";
		public const string StatusGuardFinding = "status_guard";
		internal const string OutsideGeofenceFinding = "outside_geofence";
		internal const string BalanceShortFinding = "balance_short";

		/// <summary>Per-call pay modes (<see cref="PayRuleKinds.PerCallPay"/>): any response (a status toward the call or a check-in on it), or check-ins only.</summary>
		internal const string PerCallResponded = "responded";
		internal const string PerCallCheckedIn = "checked_in";

		/// <summary>A period's operational facts, department-wide, read once per book (call activity only when a rule set pays per call).</summary>
		private sealed class PeriodFacts
		{
			public List<ShiftSegmentAdjustment> Segments { get; init; } = new List<ShiftSegmentAdjustment>();
			public List<StaffingVacancy> Filled { get; init; } = new List<StaffingVacancy>();
			public List<WorkforceRecallCallback> Recalls { get; init; } = new List<WorkforceRecallCallback>();
			public List<WorkforceCallActivity> Calls { get; set; }
		}

		/// <summary>One member's facts for one card, already resolved against their roster (local times).</summary>
		private sealed class CardFacts
		{
			/// <summary>Roster entries that are the member's fill of a vacancy (paid as Callback lines).</summary>
			public HashSet<OnShiftHoursEntry> Callbacks { get; } = new HashSet<OnShiftHoursEntry>(ReferenceEqualityComparer.Instance);
			/// <summary>Holdover and early relief recorded by a supervisor (SM4), with the shift day's work date.</summary>
			public List<(ShiftSegmentAdjustment Adjustment, DateTime WorkDate, DateTime Start, DateTime End)> Extensions { get; } =
				new List<(ShiftSegmentAdjustment, DateTime, DateTime, DateTime)>();
			/// <summary>Filled vacancies with no rostered occurrence to convert (the fill window is the line).</summary>
			public List<(StaffingVacancy Vacancy, DateTime Start, DateTime End)> Fills { get; } = new List<(StaffingVacancy, DateTime, DateTime)>();
			public List<WorkforceRecallCallback> Recalls { get; } = new List<WorkforceRecallCallback>();
			/// <summary>Windows (UTC) of the member's occurrences that start outside the period: the card of the period they start in pays them.</summary>
			public List<(DateTime Start, DateTime End)> PaidElsewhere { get; } = new List<(DateTime Start, DateTime End)>();
		}

		private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

		/// <summary>The period's facts. A read failure throws (503): building without them would remove the lines they built before.</summary>
		private async Task<PeriodFacts> FactsAsync(Book book, PayPeriod period, bool calls)
		{
			if (_sources == null) return new PeriodFacts { Calls = new List<WorkforceCallActivity>() };
			var fromUtc = book.ToUtc(period.Start.AddDays(-1));
			var toUtc = book.ToUtc(period.EndExclusive.AddDays(2));
			if (!book.Facts.TryGetValue(period, out var facts))
			{
				try
				{
					facts = new PeriodFacts
					{
						Segments = await _sources.GetSegmentAdjustmentsAsync(book.DepartmentId, fromUtc, toUtc) ?? new List<ShiftSegmentAdjustment>(),
						Filled = await _sources.GetFilledVacanciesAsync(book.DepartmentId, fromUtc, toUtc) ?? new List<StaffingVacancy>(),
						Recalls = await _sources.GetRecallCallbacksAsync(book.DepartmentId, fromUtc, toUtc) ?? new List<WorkforceRecallCallback>()
					};
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex);
					throw Fail(503, "PaySourcesUnavailable");
				}
				book.Facts[period] = facts;
			}
			if (calls && facts.Calls == null)
			{
				try { facts.Calls = await _sources.GetCallActivityAsync(book.DepartmentId, book.ToUtc(period.Start), book.ToUtc(period.EndExclusive)) ?? new List<WorkforceCallActivity>(); }
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex);
					throw Fail(503, "PaySourcesUnavailable");
				}
			}
			return facts;
		}

		private static OnShiftHoursEntry Copy(OnShiftHoursEntry entry) => new OnShiftHoursEntry
		{
			UserId = entry.UserId, Staffing = entry.Staffing, DepartmentGroupId = entry.DepartmentGroupId, UnitId = entry.UnitId, Start = entry.Start, End = entry.End,
			StartUtc = entry.StartUtc, EndUtc = entry.EndUtc,
			Hours = entry.Hours, RosterSource = entry.RosterSource, TradedFromUserId = entry.TradedFromUserId, ShiftSignupTradeId = entry.ShiftSignupTradeId
		};

		private static (DateTime Start, DateTime End) RosterInstants(Book book, OnShiftHoursEntry entry)
			=> (entry.StartUtc ?? book.ToUtc(entry.Start), entry.EndUtc ?? book.ToUtc(entry.End));

		private static void ClipRosterEntry(Book book, OnShiftHoursEntry entry, DateTime startUtc, DateTime endUtc)
		{
			var (start, end) = RosterInstants(book, entry);
			entry.StartUtc = start > startUtc ? start : startUtc;
			entry.EndUtc = end < endUtc ? end : endUtc;
			entry.Start = book.ToLocal(entry.StartUtc.Value);
			entry.End = book.ToLocal(entry.EndUtc.Value);
			entry.Hours = (entry.EndUtc.Value - entry.StartUtc.Value).TotalHours;
		}

		/// <summary>
		/// The member's roster with the period's facts applied (the book's cached roster is never changed): a Partial narrows the occurrence it
		/// names (the member's line in the adjustment's group, else their first line that day), as the SM4 resolver does; a filled vacancy turns
		/// the supervisor-assigned occurrence it filled into a Callback line clipped to the vacancy, and a fill with no such occurrence (and no
		/// rostered time over it, which already pays it) becomes its own Callback line; holdover and early relief are collected for their own
		/// lines. <paramref name="neighbours"/> (occurrences that start just outside the period) take part in the matching, so a fact on a tour that
		/// crosses the period's edge resolves the same way on both cards, but never become lines here.
		/// </summary>
		private static (List<OnShiftHoursEntry> Roster, CardFacts Facts) ApplyFacts(Book book, string userId, List<OnShiftHoursEntry> roster,
			List<OnShiftHoursEntry> neighbours, PeriodFacts period)
		{
			var facts = new CardFacts();
			var mine = roster.Select(Copy).ToList();
			if (period == null) return (mine, facts);
			var near = new HashSet<OnShiftHoursEntry>(neighbours.Select(Copy), ReferenceEqualityComparer.Instance);
			mine.AddRange(near);
			OnShiftHoursEntry Own(int shiftDayId, int? groupId, Func<OnShiftHoursEntry, bool> also = null)
			{
				var day = mine.Where(e => e.Staffing?.ShiftDayId == shiftDayId && (also == null || also(e))).ToList();
				return (groupId.HasValue ? day.FirstOrDefault(e => e.DepartmentGroupId == groupId) : null) ?? day.FirstOrDefault();
			}

			var adjustments = period.Segments.Where(a => a != null && !a.IsDeleted && Same(a.UserId, userId) && a.EndsOnUtc > a.StartsOnUtc)
				.OrderBy(a => a.ShiftDayId).ThenBy(a => a.ShiftSegmentAdjustmentId).ToList();
			foreach (var adjustment in adjustments.Where(a => a.Kind == (int)ShiftSegmentAdjustmentKinds.Partial))
			{
				var own = Own(adjustment.ShiftDayId, adjustment.DepartmentGroupId);
				if (own == null) continue;
				ClipRosterEntry(book, own, Utc(adjustment.StartsOnUtc), Utc(adjustment.EndsOnUtc));
				if (own.Hours <= 0) mine.Remove(own);
			}
			foreach (var adjustment in adjustments.Where(a => a.Kind == (int)ShiftSegmentAdjustmentKinds.Holdover || a.Kind == (int)ShiftSegmentAdjustmentKinds.EarlyRelief))
			{
				var start = book.ToLocal(Utc(adjustment.StartsOnUtc));
				var end = book.ToLocal(Utc(adjustment.EndsOnUtc));
				// The extension counts on its shift day's work date (a holdover past midnight still belongs to the tour it extends).
				var workDate = (Own(adjustment.ShiftDayId, adjustment.DepartmentGroupId)?.Staffing?.Start ?? (adjustment.Kind == (int)ShiftSegmentAdjustmentKinds.Holdover ? start.AddTicks(-1) : end)).Date;
				facts.Extensions.Add((adjustment, workDate, start, end));
			}

			foreach (var vacancy in period.Filled.Where(v => v != null && Same(v.FilledByUserId, userId) && v.EndsOnUtc > v.StartsOnUtc).OrderBy(v => v.StartsOnUtc).ThenBy(v => v.StaffingVacancyId))
			{
				var start = Utc(vacancy.StartsOnUtc);
				var end = Utc(vacancy.EndsOnUtc);
				bool Overlaps(OnShiftHoursEntry entry)
				{
					var (entryStart, entryEnd) = RosterInstants(book, entry);
					return Overlap(entryStart, entryEnd, start, end) > 0;
				}
				bool Covers(OnShiftHoursEntry entry)
				{
					var (entryStart, entryEnd) = RosterInstants(book, entry);
					return entryStart <= start && entryEnd >= end;
				}
				var assigned = vacancy.ShiftDayId.HasValue
					? Own(vacancy.ShiftDayId.Value, vacancy.DepartmentGroupId, e => e.RosterSource == ShiftRosterSources.SupervisorAssigned && !e.IsTrade && !facts.Callbacks.Contains(e)
						&& Overlaps(e))
					: null;
				if (assigned != null)
				{
					ClipRosterEntry(book, assigned, start, end);
					facts.Callbacks.Add(assigned);
					continue;
				}
				// Rostered time already over the fill pays it (the member was on duty); only uncovered fills get their own line. A tour of the period
				// next to this one only pays the part it covers, so it takes the fill's place only when it covers all of it.
				if (mine.Any(e => near.Contains(e) ? Covers(e) : Overlaps(e))) continue;
				facts.Fills.Add((vacancy, book.ToLocal(start), book.ToLocal(end)));
			}

			foreach (var recall in period.Recalls.Where(r => r != null && Same(r.UserId, userId)).GroupBy(r => r.RecallId).Select(g => g.OrderBy(r => r.RespondedOnUtc).First()))
				facts.Recalls.Add(recall);
			facts.PaidElsewhere.AddRange(mine.Where(near.Contains).Select(e => RosterInstants(book, e)).Where(w => w.End > w.Start).Select(w => (w.Start, w.End)));
			mine.RemoveAll(near.Contains);
			return (mine, facts);
		}

		/// <summary>
		/// The Holdover lines of supervisor-recorded holdover and early relief, and the Callback lines of uncovered vacancy fills (roster modes
		/// only: in punch-only mode the punches measure that time). Their windows are returned so punched time on them is not paid again as
		/// a punch holdover.
		/// </summary>
		private static List<(DateTime Start, DateTime End)> ExtensionEntries(Book book, PayPeriod period, CardFacts facts, List<WorkforceTimeEntry> desired)
		{
			var cover = new List<(DateTime Start, DateTime End)>();
			if (facts == null) return cover;
			var holdoverCode = SystemCodeId(book.Setup, "holdover");
			foreach (var extension in facts.Extensions.OrderBy(e => e.Start))
			{
				var startUtc = Utc(extension.Adjustment.StartsOnUtc);
				var endUtc = Utc(extension.Adjustment.EndsOnUtc);
				// An extension of a tour in the next or previous period is that card's line, but punched time on it is not paid here either.
				if (!period.Contains(extension.WorkDate))
				{
					cover.Add((startUtc, endUtc));
					continue;
				}
				var hours = Round((decimal)(endUtc - startUtc).TotalHours);
				if (hours <= 0m) continue;
				desired.Add(new WorkforceTimeEntry
				{
					WorkDate = extension.WorkDate, StartsOnUtc = startUtc, EndsOnUtc = endUtc, Hours = hours, PayCodeId = holdoverCode, Source = (int)TimeEntrySources.Holdover,
					SourceRef = "segment:" + extension.Adjustment.ShiftSegmentAdjustmentId.ToString(CultureInfo.InvariantCulture), IsSystem = true,
					ShiftId = extension.Adjustment.ShiftId, ShiftDayId = extension.Adjustment.ShiftDayId
				});
				cover.Add((startUtc, endUtc));
			}
			foreach (var fill in facts.Fills.OrderBy(f => f.Start))
			{
				var startUtc = Utc(fill.Vacancy.StartsOnUtc);
				var endUtc = Utc(fill.Vacancy.EndsOnUtc);
				if (!period.Contains(fill.Start))
				{
					cover.Add((startUtc, endUtc));
					continue;
				}
				var hours = Round((decimal)(endUtc - startUtc).TotalHours);
				if (hours <= 0m) continue;
				desired.Add(new WorkforceTimeEntry
				{
					WorkDate = fill.Start.Date, StartsOnUtc = startUtc, EndsOnUtc = endUtc, Hours = hours, Source = (int)TimeEntrySources.Callback,
					SourceRef = "vacancy:" + fill.Vacancy.StaffingVacancyId.ToString(CultureInfo.InvariantCulture), IsSystem = true, ShiftId = fill.Vacancy.ShiftId,
					ShiftDayId = fill.Vacancy.ShiftDayId
				});
				cover.Add((startUtc, endUtc));
			}
			return cover;
		}

		/// <summary>
		/// Recall answers (SM5 emergency recall, "coming"): the recall records no arrival or end, so with a callback minimum the line is the
		/// minimum from the answer (the approver confirms or corrects it), and every answer raises an Info finding to confirm the time. An
		/// answer while the member was already on duty (a rostered or recorded window over it) or punched in near it adds nothing: that time
		/// is paid where it is.
		/// </summary>
		private void RecallEntries(Book book, PayPeriod period, WorkforcePayRuleSet ruleSet, List<PayRuleDefinition> rules, CardFacts facts, List<(DateTime Start, DateTime End)> onDuty,
			List<(DateTime Start, DateTime End)> punched, List<WorkforceTimeEntry> desired, List<PayFinding> notes)
		{
			if (facts == null || facts.Recalls.Count == 0) return;
			var minimum = rules.FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.CallbackMinimum && r.Hours > 0);
			foreach (var recall in facts.Recalls.OrderBy(r => r.RespondedOnUtc))
			{
				var instant = Utc(recall.RespondedOnUtc);
				var at = book.ToLocal(instant);
				if (!period.Contains(at)) continue;
				if (onDuty.Any(w => w.Start <= instant && instant < w.End)) continue;
				if (punched.Any(p => Overlap(p.Start, p.End, instant.AddHours(-1), instant.AddHours(12)) > 0)) continue;
				var reference = "recall:" + recall.RecallId.ToString(CultureInfo.InvariantCulture);
				notes.Add(new PayFinding
				{
					Key = $"{RecallCallbackFinding}:{recall.RecallId.ToString(CultureInfo.InvariantCulture)}", Code = RecallCallbackFinding, Severity = (int)PayRuleSeverities.Info,
					Date = at.Date, RuleSetVersion = ruleSet?.Version ?? 0
				});
				if (minimum == null) continue;
				var startUtc = instant;
				desired.Add(new WorkforceTimeEntry
				{
					WorkDate = at.Date, StartsOnUtc = startUtc, EndsOnUtc = startUtc.AddHours((double)minimum.Hours.Value), Hours = Round(minimum.Hours.Value),
					Source = (int)TimeEntrySources.Callback, SourceRef = reference, IsSystem = true, CallId = recall.CallId
				});
			}
		}

		/// <summary>The rule set's per-call rule (enabled, with a pay code), or null.</summary>
		private static PayRuleDefinition PerCallRule(List<PayRuleDefinition> rules) =>
			rules.FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.PerCallPay && !string.IsNullOrWhiteSpace(r.PayCodeId));

		/// <summary>
		/// One CallResponse line (one unit of the rule's flat-per-unit pay code) per call the member responded to in the period, dated on the
		/// first response. A call the card already has a manual call-response line for is left to that line (not paid twice).
		/// </summary>
		private static List<WorkforceTimeEntry> PerCallEntries(Book book, WorkforceTimecard card, PayPeriod period, PayRuleDefinition rule, PeriodFacts facts,
			IEnumerable<WorkforceTimeEntry> existing)
		{
			var lines = new List<WorkforceTimeEntry>();
			if (rule == null || facts?.Calls == null) return lines;
			var checkedInOnly = string.Equals(rule.Mode?.Trim(), PerCallCheckedIn, StringComparison.OrdinalIgnoreCase);
			var manual = new HashSet<int>(existing.Where(e => !e.IsSystem && e.CallId.HasValue && e.Source == (int)TimeEntrySources.CallResponse).Select(e => e.CallId.Value));
			foreach (var call in facts.Calls.Where(c => c != null && Same(c.UserId, card.UserId)).OrderBy(c => c.FirstOnUtc))
			{
				if (checkedInOnly && !call.CheckedIn) continue;
				if (!checkedInOnly && !call.Responded && !call.CheckedIn) continue;
				if (manual.Contains(call.CallId)) continue;
				var local = book.ToLocal(Utc(call.FirstOnUtc));
				if (!period.Contains(local)) continue;
				lines.Add(new WorkforceTimeEntry
				{
					WorkDate = local.Date, Hours = 0m, Units = 1m, PayCodeId = rule.PayCodeId, Source = (int)TimeEntrySources.CallResponse,
					SourceRef = "call:" + call.CallId.ToString(CultureInfo.InvariantCulture), IsSystem = true, CallId = call.CallId
				});
			}
			return lines;
		}

		/// <summary>Volunteer-type pay (R15/R16): per-call and stipend lines, by source or by the code's category.</summary>
		private static bool IsVolunteerPay(PayLine line) =>
			line != null && (line.Source == (int)TimeEntrySources.CallResponse || line.Source == (int)TimeEntrySources.Stipend
				|| line.Category == (int)PayCodeCategories.PerCall || line.Category == (int)PayCodeCategories.Stipend);

		/// <summary>
		/// The R16 checks on a priced card. Nominal fee (29 CFR 553.106): the card's per-call and stipend pay above the rule's share (default
		/// 20 %) of the reference pay the department entered for the period. Status guard (29 CFR 553.102): a day with both volunteer-type pay
		/// and hourly paid work. Findings carry no amounts (the money is sealed); the department confirms with its own adviser.
		/// </summary>
		public static void VolunteerFindings(List<PayRuleDefinition> rules, IReadOnlyList<PayLine> lines, IReadOnlyList<(int Index, decimal Amount)> amounts, PayPeriod period,
			int ruleSetVersion, List<PayFinding> notes)
		{
			var fee = rules.FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.NominalFeeCeiling && r.ReferenceAmount > 0);
			if (fee != null)
			{
				var share = fee.Multiplier > 0m && fee.Multiplier <= 1m ? fee.Multiplier.Value : 0.20m;
				var paid = amounts.Where(a => a.Index >= 0 && a.Index < lines.Count && IsVolunteerPay(lines[a.Index])).Sum(a => a.Amount);
				if (paid > Money2(share * fee.ReferenceAmount.Value))
					notes.Add(new PayFinding
					{
						Key = $"{NominalFeeFinding}:{period.Start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}", RuleKind = (int)PayRuleKinds.NominalFeeCeiling,
						Code = NominalFeeFinding, Severity = fee.Severity, Date = period.Start.Date, Label = fee.Label, Citation = fee.Citation, RuleSetVersion = ruleSetVersion
					});
			}
			var guard = rules.FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.StatusGuard);
			if (guard == null) return;
			foreach (var day in lines.Where(l => l != null && period.Contains(l.Date)).GroupBy(l => l.Date.Date).OrderBy(g => g.Key))
			{
				if (!day.Any(IsVolunteerPay) || !day.Any(l => !IsVolunteerPay(l) && IsWork(l))) continue;
				notes.Add(new PayFinding
				{
					Key = $"{StatusGuardFinding}:{day.Key.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}", RuleKind = (int)PayRuleKinds.StatusGuard, Code = StatusGuardFinding,
					Severity = guard.Severity, Date = day.Key, Label = guard.Label, Citation = guard.Citation, RuleSetVersion = ruleSetVersion
				});
			}
		}

		/// <summary>
		/// Punches recorded outside the station geofence (Record mode keeps them and flags them; Require mode refused them at the clock). One
		/// Warn finding per punch in the period.
		/// </summary>
		private static void GeofenceFindings(Book book, PayPeriod period, WorkforcePayRuleSet ruleSet, List<WorkforceTimePunch> punches, List<PayFinding> notes)
		{
			if ((ruleSet?.GeofenceMode ?? 0) == (int)TimeClockGeofenceModes.Off) return;
			foreach (var punch in punches.Where(p => p.GeofenceResult == (int)PunchGeofenceResults.Outside))
			{
				var local = book.ToLocal(punch.PunchedOn);
				if (!period.Contains(local)) continue;
				notes.Add(new PayFinding
				{
					Key = $"{OutsideGeofenceFinding}:{punch.Id}", Code = OutsideGeofenceFinding, Severity = (int)PayRuleSeverities.Warn, Date = local.Date,
					RuleSetVersion = ruleSet?.Version ?? 0
				});
			}
		}

		/// <summary>
		/// Leave on the card beyond the bank's balance (a bank that does not allow a negative balance): the balance as of the period's end less
		/// the card's leave hours for that bank. A Warn finding per bank; the balance itself stays off the card.
		/// </summary>
		private async Task BalanceFindingsAsync(Book book, WorkforceTimecard card, PayPeriod period, int ruleSetVersion, IReadOnlyList<PayLine> lines, List<WorkforceTimeEntry> entries,
			List<PayFinding> notes)
		{
			if (!book.Accruals) return;
			var leave = lines.Where(l => l != null && l.Kind == (int)PayLineKinds.Leave && l.Hours > 0 && period.Contains(l.Date)).ToList();
			if (leave.Count == 0) return;
			var banks = book.Setup.Banks.Where(b => !b.IsArchived && !b.AllowNegative).ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
			if (banks.Count == 0) return;
			var codes = book.Setup.CodesById;
			var byId = entries.Where(e => e.Id != null).GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			Dictionary<int, int> typeOfRequest = null;
			var usage = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
			foreach (var line in leave)
			{
				codes.TryGetValue(line.PayCodeId ?? string.Empty, out var code);
				var bankId = code?.AccrualBankId;
				if (string.IsNullOrWhiteSpace(bankId) && line.EntryId != null && byId.TryGetValue(line.EntryId, out var entry) && entry.Source == (int)TimeEntrySources.TimeOff && entry.SourceRef != null)
				{
					var parts = entry.SourceRef.Split(':');
					if (parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var requestId))
					{
						typeOfRequest ??= (await TimeOffAsync(book, period)).GroupBy(r => r.TimeOffRequestId).ToDictionary(g => g.Key, g => g.First().TimeOffTypeId);
						if (typeOfRequest.TryGetValue(requestId, out var typeId) && book.TimeOffTypes.TryGetValue(typeId, out var type)) bankId = type.AccrualBankId;
					}
				}
				if (string.IsNullOrWhiteSpace(bankId) || !banks.ContainsKey(bankId)) continue;
				usage[bankId] = (usage.TryGetValue(bankId, out var sum) ? sum : 0m) + line.Hours;
			}
			if (usage.Count == 0) return;
			var ledger = await LedgerAsync(book.DepartmentId, card.UserId);
			// A locked card's usage is in the ledger already; an open one's is not, so only this card's hours are taken off the balance.
			var posted = new HashSet<string>(ledger.Where(e => e.SourceRef != null && e.SourceRef.StartsWith("use:" + card.Id + ":", StringComparison.Ordinal)).Select(e => e.BankId),
				StringComparer.OrdinalIgnoreCase);
			foreach (var pair in usage.OrderBy(p => banks[p.Key].SortOrder).ThenBy(p => p.Key, StringComparer.Ordinal))
			{
				if (posted.Contains(pair.Key)) continue;
				var balance = AccrualCalculator.Balance(ledger.Where(e => Same(e.BankId, pair.Key) && e.EffectiveOn.Date <= card.PeriodEnd.Date));
				if (balance - pair.Value >= 0m) continue;
				notes.Add(new PayFinding
				{
					Key = $"{BalanceShortFinding}:{pair.Key}", Code = BalanceShortFinding, Severity = (int)PayRuleSeverities.Warn, Date = period.Start.Date, RuleSetVersion = ruleSetVersion
				});
			}
		}
	}
}
