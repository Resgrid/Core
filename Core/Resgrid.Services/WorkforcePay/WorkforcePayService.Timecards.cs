using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Reporting;
using Resgrid.Model.Workforce;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services.Workforce;

namespace Resgrid.Services
{
	public sealed partial class WorkforcePayService
	{
		private const string MissingPunch = "missing_punch";
		/// <summary>An In punch older than this without an Out is a missing punch (not someone still on the clock).</summary>
		private static readonly TimeSpan OpenPunchLimit = TimeSpan.FromHours(18);
		/// <summary>A card opened again within this time is not rebuilt (the roster query is not free).</summary>
		private static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(5);

		/// <summary>The private Content of a timecard: the rates and the estimated labor cost as calculated (frozen once the card leaves Open), per
		/// pay line by index. Content stored before 2026-12-08 still reads (see <see cref="WorkforceTimecardMoney"/>).</summary>
		private sealed class TimecardContent
		{
			public WorkforceTimecardMoney Money { get; set; }
			public List<TimecardLineMoney> Lines { get; set; } = new List<TimecardLineMoney>();
		}

		private sealed class TimecardLineMoney
		{
			public int Index { get; set; }
			/// <summary>Base rate × the pay code's multiplier (hourly codes) or the unit rate (flat codes); null when the line has none.</summary>
			public decimal? Rate { get; set; }
			/// <summary>The line's estimated cost: hours (or units) × <see cref="Rate"/>, or the entry's amount override. Never pay.</summary>
			public decimal Amount { get; set; }
		}

		private sealed class NoteContent
		{
			public string Note { get; set; }
		}

		/// <summary>What building cards needs about a department, loaded once per command or sweep pass.</summary>
		private sealed class Book
		{
			public Department Department { get; init; }
			public WorkforceProAccess Access { get; init; }
			public Setup Setup { get; init; }
			public Dictionary<string, IReadOnlyCollection<int>> Roles { get; init; }
			public Dictionary<string, WorkforcePayMember> PayMembers { get; init; }
			public Dictionary<int, LeaveType> TimeOffTypes { get; init; }
			public bool Accruals { get; init; }
			public Dictionary<PayPeriod, Dictionary<string, List<OnShiftHoursEntry>>> Roster { get; } = new Dictionary<PayPeriod, Dictionary<string, List<OnShiftHoursEntry>>>();
			/// <summary>Traded slots by the member they were traded away from (SM4 trade ledger): the scheduled member's trade credits.</summary>
			public Dictionary<PayPeriod, Dictionary<string, List<OnShiftHoursEntry>>> TradedAway { get; } = new Dictionary<PayPeriod, Dictionary<string, List<OnShiftHoursEntry>>>();
			public Dictionary<PayPeriod, List<TimeOffRequest>> TimeOff { get; } = new Dictionary<PayPeriod, List<TimeOffRequest>>();
			/// <summary>Occurrences that start outside the period but near its edges, by member: another card pays them (see <see cref="RosterAsync"/>).</summary>
			public Dictionary<PayPeriod, Dictionary<string, List<OnShiftHoursEntry>>> Neighbours { get; } = new Dictionary<PayPeriod, Dictionary<string, List<OnShiftHoursEntry>>>();
			/// <summary>Segment adjustments, filled vacancies, recall answers and call activity by period (<see cref="FactsAsync"/>).</summary>
			public Dictionary<PayPeriod, PeriodFacts> Facts { get; } = new Dictionary<PayPeriod, PeriodFacts>();
			public int DepartmentId => Department.DepartmentId;
			public DateTime ToLocal(DateTime utc) => utc.TimeConverter(Department);
			public DateTime ToUtc(DateTime local) => local.DepartmentLocalToUtc(Department);
			public IReadOnlyCollection<int> RolesOf(string userId) => userId != null && Roles.TryGetValue(userId, out var ids) ? ids : Array.Empty<int>();
			public WorkforcePayMember PayOf(string userId) => userId != null && PayMembers.TryGetValue(userId, out var pay) ? pay : null;
		}

		/// <summary>The time-off type fields SM7 reads (kept small so the book does not hold whole entities).</summary>
		private sealed class LeaveType
		{
			public bool IsPaid { get; init; }
			public string PayCodeId { get; init; }
			public string AccrualBankId { get; init; }
		}

		private async Task<Book> BookAsync(int departmentId, WorkforceProAccess access = null, Department department = null, Setup setup = null)
		{
			department ??= await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null) throw Fail(404, "PayUnavailable");
			access ??= await WorkforceProAsync(departmentId);
			setup ??= await SetupAsync(departmentId);
			var payMembers = await _rows.ListAsync<WorkforcePayMember>(departmentId, null, 0, 5000);
			var types = new Dictionary<int, LeaveType>();
			try
			{
				foreach (var type in (await _timeOff.Value.GetTypesAsync(departmentId, true)) ?? new List<TimeOffType>())
					types[type.TimeOffTypeId] = new LeaveType { IsPaid = type.IsPaid, PayCodeId = type.PayCodeId, AccrualBankId = type.AccrualBankTypeId };
			}
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			return new Book
			{
				Department = department, Access = access, Setup = setup, Roles = await RoleIdsByUserAsync(departmentId),
				PayMembers = payMembers.GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase),
				TimeOffTypes = types, Accruals = await FlagAsync(FeatureFlagKeys.WorkforceAccruals, departmentId)
			};
		}

		private DateTime TodayLocal(Department department) => Now.TimeConverter(department).Date;

		private static decimal Round(decimal value) => TimecardPayEngine.Round(value);

		private static decimal Money2(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

		private static bool SameCode(string a, string b) => string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.OrdinalIgnoreCase);

		private static double Overlap(DateTime aStart, DateTime aEnd, DateTime bStart, DateTime bEnd)
		{
			var start = aStart > bStart ? aStart : bStart;
			var end = aEnd < bEnd ? aEnd : bEnd;
			return end > start ? (end - start).TotalHours : 0d;
		}

		// ---------------------------------------------------------------- sources: roster, time off, punches

		/// <summary>The roster of a pay period by member: shift occurrences that start in the period (a tour crossing the period end counts
		/// whole on its start day). A roster failure throws: building without it would remove every rostered line.</summary>
		private async Task<List<OnShiftHoursEntry>> RosterAsync(Book book, PayPeriod period, string userId)
		{
			if (!book.Roster.TryGetValue(period, out var byUser))
			{
				byUser = new Dictionary<string, List<OnShiftHoursEntry>>(StringComparer.OrdinalIgnoreCase);
				var tradedAway = new Dictionary<string, List<OnShiftHoursEntry>>(StringComparer.OrdinalIgnoreCase);
				var neighbours = new Dictionary<string, List<OnShiftHoursEntry>>(StringComparer.OrdinalIgnoreCase);
				OnShiftHoursReport report;
				try { report = await _staffing.GetOnShiftHoursAsync(book.DepartmentId, period.Start.AddDays(-1), period.EndExclusive.AddDays(2)); }
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex);
					throw Fail(503, "RosterUnavailable");
				}
				foreach (var person in report?.People ?? new List<OnShiftHoursPerson>())
					foreach (var entry in person?.Entries ?? new List<OnShiftHoursEntry>())
					{
						var uid = entry.UserId ?? person.UserId;
						if (string.IsNullOrWhiteSpace(uid)) continue;
						if (!period.Contains(entry.Staffing?.Start ?? entry.Start))
						{
							if (!neighbours.TryGetValue(uid, out var near)) neighbours[uid] = near = new List<OnShiftHoursEntry>();
							near.Add(entry);
							continue;
						}
						if (!byUser.TryGetValue(uid, out var list)) byUser[uid] = list = new List<OnShiftHoursEntry>();
						list.Add(entry);
						if (entry.IsTrade && !string.Equals(entry.TradedFromUserId, uid, StringComparison.OrdinalIgnoreCase))
						{
							if (!tradedAway.TryGetValue(entry.TradedFromUserId, out var away)) tradedAway[entry.TradedFromUserId] = away = new List<OnShiftHoursEntry>();
							away.Add(entry);
						}
					}
				book.Roster[period] = byUser;
				book.TradedAway[period] = tradedAway;
				book.Neighbours[period] = neighbours;
			}
			return byUser.TryGetValue(userId, out var entries) ? entries : new List<OnShiftHoursEntry>();
		}

		/// <summary>The period's slots the member was scheduled for and traded to someone else (worked by the other member).</summary>
		private async Task<List<OnShiftHoursEntry>> TradedAwayAsync(Book book, PayPeriod period, string userId)
		{
			await RosterAsync(book, period, userId);
			return book.TradedAway.TryGetValue(period, out var byUser) && userId != null && byUser.TryGetValue(userId, out var entries)
				? entries : new List<OnShiftHoursEntry>();
		}

		/// <summary>The member's occurrences around the period's edges that another period's card pays: only used to date and cover the facts next to them.</summary>
		private async Task<List<OnShiftHoursEntry>> NeighboursAsync(Book book, PayPeriod period, string userId)
		{
			await RosterAsync(book, period, userId);
			return book.Neighbours.TryGetValue(period, out var byUser) && userId != null && byUser.TryGetValue(userId, out var entries)
				? entries : new List<OnShiftHoursEntry>();
		}

		private async Task<List<TimeOffRequest>> TimeOffAsync(Book book, PayPeriod period)
		{
			if (!book.TimeOff.TryGetValue(period, out var requests))
			{
				try { requests = (await _timeOff.Value.GetApprovedInRangeAsync(book.DepartmentId, book.ToUtc(period.Start.AddDays(-1)), book.ToUtc(period.EndExclusive.AddDays(1)))) ?? new List<TimeOffRequest>(); }
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex);
					throw Fail(503, "TimeOffUnavailable");
				}
				book.TimeOff[period] = requests;
			}
			return requests;
		}

		/// <summary>The member's punches in force with a punched time in the window. Every punch of the member is read (page by page, oldest
		/// first, so a punch recorded meanwhile cannot shift a page) and corrections are resolved over all of them before the window filter: an
		/// older period is never cut off by a page of newer punches, and a punch moved out of (or into) the window replaces its original instead
		/// of leaving it to pair. The store filters by equality only, so the window cannot be sent to it.</summary>
		private async Task<List<WorkforceTimePunch>> PunchesAsync(Book book, string userId, DateTime fromLocal, DateTime toLocalExclusive)
		{
			var from = book.ToUtc(fromLocal);
			var until = book.ToUtc(toLocalExclusive);
			var rows = await _rows.EffectivePunchesAsync(book.DepartmentId, userId, from, until);
			// Pairing consumes adjacent effective punches. Only the nearest neighbor on either side
			// can complete a pair crossing the window, even for a multi-day shift.
			if (rows.Count > 0 && rows[0].Kind == (int)TimePunchKinds.Out)
				rows.InsertRange(0, await _rows.EffectivePunchesAsync(book.DepartmentId, userId, null, from, single: true, newestFirst: true));
			if (rows.Count > 0 && rows[^1].Kind == (int)TimePunchKinds.In)
				rows.AddRange(await _rows.EffectivePunchesAsync(book.DepartmentId, userId, until, null, single: true));
			return rows;
		}

		/// <summary>In/Out pairs (UTC); an In without an Out is open.</summary>
		private static (List<(WorkforceTimePunch In, DateTime Start, DateTime End)> Pairs, List<WorkforceTimePunch> Open) PairPunches(List<WorkforceTimePunch> punches)
		{
			var pairs = new List<(WorkforceTimePunch, DateTime, DateTime)>();
			var open = new List<WorkforceTimePunch>();
			WorkforceTimePunch pending = null;
			foreach (var punch in punches)
			{
				if (punch.Kind == (int)TimePunchKinds.In)
				{
					if (pending != null) open.Add(pending);
					pending = punch;
				}
				else if (pending != null)
				{
					if (punch.PunchedOn > pending.PunchedOn) pairs.Add((pending, pending.PunchedOn, punch.PunchedOn));
					pending = null;
				}
			}
			if (pending != null) open.Add(pending);
			return (pairs, open);
		}

		private static string SystemCodeId(Setup setup, string key) => setup.PayCodes.FirstOrDefault(c => Same(c.SystemKey, key) && !c.IsArchived)?.Id;

		private static string LeaveCodeId(Setup setup, LeaveType type)
		{
			if (type == null) return null;
			if (!string.IsNullOrWhiteSpace(type.PayCodeId) && setup.PayCodes.Any(c => Same(c.Id, type.PayCodeId) && !c.IsArchived)) return type.PayCodeId;
			return type.IsPaid ? SystemCodeId(setup, "leave") : null;
		}

		/// <summary>
		/// The system lines a card should have: rostered time less approved time off (roster modes), paid leave on the rostered hours it covers
		/// (or, for members with no roster in the period, the request's hours), and punched time by the rule set's time clock mode. Traded shifts
		/// (SM4 trade ledger): a slot the member worked for someone else is a TradeWorked line; under the "scheduled" traded-time mode a slot the
		/// member traded away is a TradeCredit line (paid as if worked, never matched to punches). <paramref name="facts"/> (SM4/SM5): a vacancy fill
		/// is a Callback line, recorded holdover and early relief are Holdover lines (roster modes; punched time on them is not paid again), and a
		/// recall answer is a Callback line at the callback minimum with an Info finding to confirm it. Pure apart from the inputs; <paramref name="notes"/>
		/// collects missing-punch and recall findings.
		/// </summary>
		private List<WorkforceTimeEntry> DesiredEntries(Book book, WorkforceTimecard card, PayPeriod period, WorkforcePayRuleSet ruleSet, List<PayRuleDefinition> rules,
			List<OnShiftHoursEntry> roster, List<TimeOffRequest> timeOff, List<WorkforceTimePunch> punches, List<PayFinding> notes, List<OnShiftHoursEntry> tradedAway = null,
			CardFacts facts = null)
		{
			var desired = new List<WorkforceTimeEntry>();
			var mode = (TimeClockModes)(ruleSet?.TimeClockMode ?? (int)TimeClockModes.RosterOnly);
			var offs = timeOff.Where(r => Same(r.UserId, card.UserId))
				.Select(r => (Request: r, Start: book.ToLocal(r.StartsOnUtc), End: book.ToLocal(r.EndsOnUtc))).Where(o => o.End > o.Start).ToList();

			// Match leave, trades and punches on the UTC timeline. Local dates still determine the pay period and work date.
			var slots = new List<(string Ref, DateTime WorkDate, DateTime StartUtc, DateTime EndUtc)>();
			var tradeSlots = new List<(string Ref, DateTime Start, DateTime End)>();
			foreach (var shift in roster.OrderBy(e => e.StartUtc ?? book.ToUtc(e.Start)))
			{
				var (startUtc, endUtc) = RosterInstants(book, shift);
				if (endUtc <= startUtc) continue;
				var staffing = shift.Staffing;
				var occurrence = staffing?.ShiftDayId?.ToString(CultureInfo.InvariantCulture) ?? staffing?.WorkshiftDayId ?? "x";
				var source = staffing?.ShiftId?.ToString(CultureInfo.InvariantCulture) ?? staffing?.WorkshiftId ?? "x";
				var reference = $"roster:{source}:{occurrence}:{shift.Start.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}";
				if (shift.StartUtc.HasValue && (book.ToUtc(shift.Start) != startUtc || startUtc.Ticks % TimeSpan.TicksPerMinute != 0))
					reference += $":utc{startUtc.Ticks.ToString(CultureInfo.InvariantCulture)}";
				if (mode == TimeClockModes.PunchesOnly)
				{
					if (shift.IsTrade) tradeSlots.Add((reference, startUtc, endUtc));
					continue;
				}
				var workDate = (staffing?.Start ?? shift.Start).Date;
				slots.Add((reference, workDate, startUtc, endUtc));
				var hours = Round((decimal)(endUtc - startUtc).TotalHours);
				var off = Round((decimal)Math.Min((double)hours, offs.Sum(o => Overlap(startUtc, endUtc, o.Request.StartsOnUtc, o.Request.EndsOnUtc))));
				var paid = hours - off;
				if (paid <= 0.01m) continue;
				// Worked for someone else in a trade: the reference stays the slot's, so a line already built keeps its id and only its source moves.
				desired.Add(new WorkforceTimeEntry
				{
					WorkDate = workDate, StartsOnUtc = startUtc, EndsOnUtc = endUtc, Hours = paid,
					Source = (int)(shift.IsTrade ? TimeEntrySources.TradeWorked : facts?.Callbacks.Contains(shift) == true ? TimeEntrySources.Callback : TimeEntrySources.Roster),
					SourceRef = reference, IsSystem = true, ShiftId = staffing?.ShiftId, ShiftDayId = staffing?.ShiftDayId
				});
			}

			// Traded away under the "scheduled" mode, in every time clock mode: the scheduled member is paid as if they worked the slot (less their
			// own approved leave). Not a slot for punches or leave pay: the member was not there, so there is nothing to measure.
			if (TradedTimeModes.CreditsScheduledMember(rules))
			{
				foreach (var shift in (tradedAway ?? new List<OnShiftHoursEntry>()).OrderBy(e => e.StartUtc ?? book.ToUtc(e.Start)))
				{
					var (startUtc, endUtc) = RosterInstants(book, shift);
					if (endUtc <= startUtc) continue;
					var staffing = shift.Staffing;
					var occurrence = staffing?.ShiftDayId?.ToString(CultureInfo.InvariantCulture) ?? staffing?.WorkshiftDayId ?? "x";
					var source = staffing?.ShiftId?.ToString(CultureInfo.InvariantCulture) ?? staffing?.WorkshiftId ?? "x";
					var trade = shift.ShiftSignupTradeId?.ToString(CultureInfo.InvariantCulture) ?? "x";
					var reference = $"trade:{trade}:{source}:{occurrence}:{shift.Start.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}";
					var hours = Round((decimal)(endUtc - startUtc).TotalHours);
					var off = Round((decimal)Math.Min((double)hours, offs.Sum(o => Overlap(startUtc, endUtc, o.Request.StartsOnUtc, o.Request.EndsOnUtc))));
					var credited = hours - off;
					if (credited <= 0.01m) continue;
					desired.Add(new WorkforceTimeEntry
					{
						WorkDate = (staffing?.Start ?? shift.Start).Date, StartsOnUtc = startUtc, EndsOnUtc = endUtc, Hours = credited,
						Source = (int)TimeEntrySources.TradeCredit, SourceRef = reference, IsSystem = true, ShiftId = staffing?.ShiftId, ShiftDayId = staffing?.ShiftDayId
					});
				}
			}

			foreach (var off in offs)
			{
				book.TimeOffTypes.TryGetValue(off.Request.TimeOffTypeId, out var type);
				var codeId = LeaveCodeId(book.Setup, type);
				if (codeId == null) continue; // unpaid leave: the roster is reduced, nothing is paid
				if (slots.Count > 0)
				{
					foreach (var slot in slots)
					{
						var hours = Round((decimal)Overlap(slot.StartUtc, slot.EndUtc, off.Request.StartsOnUtc, off.Request.EndsOnUtc));
						if (hours <= 0.01m) continue;
						desired.Add(new WorkforceTimeEntry
						{
							WorkDate = slot.WorkDate, Hours = hours, PayCodeId = codeId, Source = (int)TimeEntrySources.TimeOff,
							SourceRef = $"timeoff:{off.Request.TimeOffRequestId.ToString(CultureInfo.InvariantCulture)}:{slot.Ref}", IsSystem = true
						});
					}
				}
				else
				{
					var start = off.Start > period.Start ? off.Start : period.Start;
					var end = off.End < period.EndExclusive ? off.End : period.EndExclusive;
					if (end <= start) continue;
					decimal hours;
					var total = (off.End - off.Start).TotalHours;
					if (off.Request.Hours > 0 && total > 0) hours = off.Request.Hours * (decimal)((end - start).TotalHours / total);
					else if (off.Request.IsPartial) hours = (decimal)(end - start).TotalHours;
					else hours = 8m * (decimal)((end.AddTicks(-1).Date - start.Date).TotalDays + 1);
					hours = Round(hours);
					if (hours <= 0.01m) continue;
					desired.Add(new WorkforceTimeEntry
					{
						WorkDate = start.Date, Hours = hours, PayCodeId = codeId, Source = (int)TimeEntrySources.TimeOff,
						SourceRef = $"timeoff:{off.Request.TimeOffRequestId.ToString(CultureInfo.InvariantCulture)}:{period.Start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}", IsSystem = true
					});
				}
			}

			// Recorded holdover / early relief and uncovered vacancy fills (roster modes): their own lines, and windows punched time is not paid on again.
			var cover = mode == TimeClockModes.PunchesOnly ? new List<(DateTime Start, DateTime End)>() : ExtensionEntries(book, period, facts, desired);

			var (pairs, open) = PairPunches(punches);
			foreach (var stale in open.Where(p => Now - p.PunchedOn > OpenPunchLimit && period.Contains(book.ToLocal(p.PunchedOn))))
				notes.Add(new PayFinding
				{
					Key = $"{MissingPunch}:{stale.Id}", Code = MissingPunch, Severity = (int)PayRuleSeverities.Warn, Date = book.ToLocal(stale.PunchedOn).Date,
					RuleSetVersion = ruleSet?.Version ?? 0, Label = "Clocked in without clocking out"
				});
			// A tour that starts in the period before or after is paid on that card: its hours are neither unrostered punched time nor a recall here.
			var elsewhere = mode == TimeClockModes.PunchesOnly || facts == null ? new List<(DateTime Start, DateTime End)>() : facts.PaidElsewhere;
			var coveredUtc = slots.Select(s => (Start: s.StartUtc, End: s.EndUtc)).Concat(cover).Concat(elsewhere).ToList();
			var onDuty = coveredUtc.Concat(tradeSlots.Select(s => (s.Start, s.End))).ToList();
			var punched = mode == TimeClockModes.RosterOnly ? new List<(DateTime Start, DateTime End)>() : pairs.Select(p => (p.Start, p.End)).ToList();
			RecallEntries(book, period, ruleSet, rules, facts, onDuty, punched, desired, notes);
			if (mode == TimeClockModes.RosterOnly) return desired;

			var rounding = rules.FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.Rounding);
			// Apply the wall-clock rounding delta to the original instant. Converting an ambiguous
			// local time back to UTC would lose which occurrence of the repeated hour was punched.
			DateTime RoundedUtc(DateTime utc)
			{
				if (!(rounding?.Minutes > 0)) return utc;
				var local = book.ToLocal(utc);
				return utc + (TimecardPayEngine.RoundPunch(local, rounding.Minutes.Value, rounding.Mode) - local);
			}
			var holdoverCode = SystemCodeId(book.Setup, "holdover");
			foreach (var pair in pairs)
			{
				var start = RoundedUtc(pair.Start);
				var end = RoundedUtc(pair.End);
				if (end <= start || !period.Contains(book.ToLocal(start))) continue;
				if (mode == TimeClockModes.PunchesOnly)
				{
					var traded = tradeSlots.Where(s => Overlap(s.Start, s.End, start, end) > 0).OrderBy(s => s.Start).ToList();
					if (traded.Count == 0)
					{
						desired.Add(Punched(book, start, end, null, TimeEntrySources.TimeClock, $"punch:{pair.In.Id}"));
						continue;
					}
					// The punched time on a slot worked for someone else is traded time; the rest is the member's own time clock time.
					var cursor = start;
					foreach (var slot in traded)
					{
						var from = slot.Start > cursor ? slot.Start : cursor;
						var to = slot.End < end ? slot.End : end;
						// Every piece of a valid punch is kept, however short (only a piece too short to carry any hours is dropped).
						if (to > from && Round((decimal)(to - from).TotalHours) > 0m)
							desired.Add(Punched(book, from, to, null, TimeEntrySources.TradeWorked, $"punch:{pair.In.Id}:trade:{slot.Ref}"));
						if (to > cursor) cursor = to;
					}
					foreach (var gap in PunchCoverage.Uncovered(start, end, traded.Select(s => (s.Start, s.End))))
					{
						if (Round((decimal)(gap.End - gap.Start).TotalHours) <= 0m) continue;
						desired.Add(Punched(book, gap.Start, gap.End, null, TimeEntrySources.TimeClock, $"punch:{pair.In.Id}:utc{gap.Start.Ticks.ToString(CultureInfo.InvariantCulture)}"));
					}
					continue;
				}
				var covering = coveredUtc.Where(s => Overlap(s.Start, s.End, start, end) > 0).ToList();
				if (covering.Count == 0)
				{
					desired.Add(Punched(book, start, end, null, TimeEntrySources.TimeClock, $"punch:{pair.In.Id}"));
					continue;
				}
				// Holdover is only the punched time no rostered slot covers: before the first, after the last, and between split slots.
				var firstStart = covering.Min(s => s.Start);
				var lastEnd = covering.Max(s => s.End);
				foreach (var gap in PunchCoverage.Uncovered(start, end, covering))
				{
					if ((gap.End - gap.Start).TotalMinutes < 1) continue;
					var part = gap.End <= firstStart ? "early" : gap.Start >= lastEnd ? "late" : "gapUtc" + gap.Start.Ticks.ToString(CultureInfo.InvariantCulture);
					desired.Add(Punched(book, gap.Start, gap.End, holdoverCode, TimeEntrySources.Holdover, $"holdover:{pair.In.Id}:{part}"));
				}
			}
			return desired;
		}

		private static WorkforceTimeEntry Punched(Book book, DateTime startUtc, DateTime endUtc, string payCodeId, TimeEntrySources source, string reference)
		{
			return new WorkforceTimeEntry
			{
				WorkDate = book.ToLocal(startUtc).Date, StartsOnUtc = startUtc, EndsOnUtc = endUtc, Hours = Round((decimal)(endUtc - startUtc).TotalHours), PayCodeId = payCodeId,
				Source = (int)source, SourceRef = reference, IsSystem = true
			};
		}

		/// <summary>Brings a card's system lines to <paramref name="desired"/> by SourceRef: unchanged lines stay (with their exclusion and sleep
		/// flags), changed ones update, new ones insert, vanished ones go. Manual lines are never touched. A punch split differently than before (a
		/// trade added to or taken off the punched time) comes back under new references: a new piece of a punch whose overlapping old pieces were
		/// all excluded is inserted excluded, so a rebuild does not put back hours someone took off the card.</summary>
		private async Task ReconcileAsync(Book book, WorkforceTimecard card, List<WorkforceTimeEntry> existing, List<WorkforceTimeEntry> desired, string actorUserId)
		{
			var punchPieces = existing.Where(e => e.IsSystem && PunchOf(e.SourceRef) != null).ToList();
			var current = new Dictionary<string, WorkforceTimeEntry>(StringComparer.Ordinal);
			foreach (var row in existing.Where(e => e.IsSystem))
			{
				if (row.SourceRef != null && !current.ContainsKey(row.SourceRef)) current[row.SourceRef] = row;
				else
				{
					// A deleted line takes its labor-analytics funding tags with it (same transaction), so no tag outlives its entry.
					await LaborAnalyticsService.RemoveFundingTagsForEntryAsync(_rows, card.DepartmentId, row.Id);
					await _rows.DeleteAsync<WorkforceTimeEntry>(card.DepartmentId, row.Id);
				}
			}
			var desiredByRef = desired.GroupBy(d => d.SourceRef, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
			var rosterAliases = LegacyRosterAliases(book, current, desiredByRef);
			foreach (var want in desiredByRef.Values)
			{
				if (!current.Remove(want.SourceRef, out var have))
				{
					if (rosterAliases.TryGetValue(want.SourceRef, out var legacyRoster))
						current.Remove(legacyRoster, out have);
					else
					{
						var legacyRef = LegacyPunchGapReference(book, want);
						// During the repeated hour the old key can name two gaps. The stored instant identifies which row kept the flags.
						if (legacyRef != null && current.TryGetValue(legacyRef, out var old) && old.StartsOnUtc == want.StartsOnUtc)
							current.Remove(legacyRef, out have);
					}
				}
				if (have != null)
				{
					if (have.WorkDate.Date == want.WorkDate.Date && have.StartsOnUtc == want.StartsOnUtc && have.EndsOnUtc == want.EndsOnUtc && have.Hours == want.Hours
						&& have.Units == want.Units && SameCode(have.PayCodeId, want.PayCodeId) && have.Source == want.Source && have.CallId == want.CallId
						&& have.ShiftDayId == want.ShiftDayId && have.SourceRef == want.SourceRef)
						continue;
					var revision = have.Revision;
					have.WorkDate = want.WorkDate.Date; have.StartsOnUtc = want.StartsOnUtc; have.EndsOnUtc = want.EndsOnUtc; have.Hours = want.Hours; have.PayCodeId = want.PayCodeId;
					have.Source = want.Source; have.ShiftId = want.ShiftId; have.Units = want.Units; have.CallId = want.CallId; have.ShiftDayId = want.ShiftDayId;
					have.SourceRef = want.SourceRef;
					Stamp(have, actorUserId, revision);
					await _rows.UpdateAsync(have, revision);
				}
				else
				{
					want.Id = NewId(); want.DepartmentId = card.DepartmentId; want.TimecardId = card.Id; want.UserId = card.UserId; want.CreatedOn = Now;
					want.CreatedBy = actorUserId; want.WorkDate = want.WorkDate.Date;
					if (ExcludedBefore(punchPieces, want)) want.IsExcluded = true;
					Stamp(want, actorUserId, null);
					await _rows.InsertAsync(want);
				}
			}
			foreach (var stale in current.Values)
			{
				await LaborAnalyticsService.RemoveFundingTagsForEntryAsync(_rows, card.DepartmentId, stale.Id);
				await _rows.DeleteAsync<WorkforceTimeEntry>(card.DepartmentId, stale.Id);
			}
		}

		private static Dictionary<string, string> LegacyRosterAliases(Book book, Dictionary<string, WorkforceTimeEntry> current,
			Dictionary<string, WorkforceTimeEntry> desired)
		{
			var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
			var newEntries = desired.Values.Where(entry => !current.ContainsKey(entry.SourceRef));
			var candidates = newEntries.Select(entry => (Entry: entry, Legacy: LegacyRosterReference(entry.SourceRef)))
				.Where(candidate => candidate.Legacy != null && !desired.ContainsKey(candidate.Legacy))
				.GroupBy(candidate => candidate.Legacy, candidate => candidate.Entry, StringComparer.Ordinal)
				.OrderBy(group => group.Key, StringComparer.Ordinal); // Roster keys precede time-off keys that depend on them.

			foreach (var group in candidates)
			{
				if (!current.TryGetValue(group.Key, out var old))
					continue;

				var options = group.ToList();
				WorkforceTimeEntry match;
				if (group.Key.StartsWith("roster:", StringComparison.Ordinal))
				{
					match = options.FirstOrDefault(entry => entry.StartsOnUtc == old.StartsOnUtc);
					// An older card may have converted the wall-clock start to the first instant of a repeated hour.
					if (match == null && options.Count == 1 && options[0].StartsOnUtc is DateTime start
						&& book.ToUtc(book.ToLocal(start)) == old.StartsOnUtc)
						match = options[0];
				}
				else
				{
					match = options.Count == 1 ? options[0] : options.FirstOrDefault(entry =>
						aliases.ContainsKey(entry.SourceRef[(entry.SourceRef.IndexOf(":roster:", StringComparison.Ordinal) + 1)..]));
				}

				if (match != null)
					aliases.Add(match.SourceRef, group.Key);
			}
			return aliases;
		}

		private static string LegacyRosterReference(string reference)
		{
			var isRoster = reference.StartsWith("roster:", StringComparison.Ordinal);
			var isRosterTimeOff = reference.StartsWith("timeoff:", StringComparison.Ordinal)
				&& reference.Contains(":roster:", StringComparison.Ordinal);
			if (!isRoster && !isRosterTimeOff)
				return null;
			var suffix = reference.LastIndexOf(':');
			return suffix >= 0 && reference.AsSpan(suffix + 1).StartsWith("utc", StringComparison.Ordinal)
				? reference[..suffix] : null;
		}

		private static string LegacyPunchGapReference(Book book, WorkforceTimeEntry entry)
		{
			if (!entry.StartsOnUtc.HasValue) return null;
			var reference = entry.SourceRef;
			var part = reference.LastIndexOf(':') + 1;
			var prefix = reference.StartsWith("holdover:", StringComparison.Ordinal) && reference.AsSpan(part).StartsWith("gapUtc", StringComparison.Ordinal) ? "gap"
				: reference.StartsWith("punch:", StringComparison.Ordinal) && reference.AsSpan(part).StartsWith("utc", StringComparison.Ordinal) ? ""
				: null;
			return prefix == null ? null : reference[..part] + prefix + book.ToLocal(entry.StartsOnUtc.Value).ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
		}

		/// <summary>The punch a system line was built from ("punch:{id}", "punch:{id}:trade:{slot}", "punch:{id}:{start}"); null for other lines.</summary>
		private static string PunchOf(string sourceRef)
		{
			const string prefix = "punch:";
			if (sourceRef == null || !sourceRef.StartsWith(prefix, StringComparison.Ordinal)) return null;
			var end = sourceRef.IndexOf(':', prefix.Length);
			var id = end < 0 ? sourceRef.Substring(prefix.Length) : sourceRef.Substring(prefix.Length, end - prefix.Length);
			return id.Length == 0 ? null : id;
		}

		/// <summary>A new piece of a punch was excluded before: the same punch's old pieces it overlaps were all taken off the card.</summary>
		private static bool ExcludedBefore(List<WorkforceTimeEntry> punchPieces, WorkforceTimeEntry want)
		{
			var punch = PunchOf(want.SourceRef);
			if (punch == null || !want.StartsOnUtc.HasValue || !want.EndsOnUtc.HasValue) return false;
			var overlapping = punchPieces.Where(p => string.Equals(PunchOf(p.SourceRef), punch, StringComparison.Ordinal) && p.StartsOnUtc.HasValue && p.EndsOnUtc.HasValue
				&& p.StartsOnUtc.Value < want.EndsOnUtc.Value && want.StartsOnUtc.Value < p.EndsOnUtc.Value).ToList();
			return overlapping.Count > 0 && overlapping.All(p => p.IsExcluded);
		}

		/// <summary>How far before the pay period the engine needs earlier lines: the work period start and the compliance windows.</summary>
		private static DateTime LookbackStart(List<PayRuleDefinition> rules, DateTime anchor, int workPeriodDays, PayPeriod period)
		{
			var workPeriodStart = PayPeriodCalculator.Cycle(anchor, Math.Max(1, workPeriodDays), period.Start).Start;
			var back = rules.Where(r => r.Enabled).Select(r => (PayRuleKinds)r.Kind switch
			{
				PayRuleKinds.MaxHoursInRollingDays => r.Days ?? 0,
				PayRuleKinds.MaxConsecutiveDays => (r.Days ?? 0) + 1,
				PayRuleKinds.RollingAverageWeeklyHours => (r.Weeks ?? 0) * 7,
				PayRuleKinds.MinRestBetweenShifts => 2,
				PayRuleKinds.MaxContinuousHours => 3,
				_ => 0
			}).DefaultIfEmpty(0).Max();
			var compliance = period.Start.AddDays(-Math.Min(366, back));
			return workPeriodStart < compliance ? workPeriodStart : compliance;
		}

		private async Task<List<WorkforceTimeEntry>> EarlierEntriesAsync(int departmentId, WorkforceTimecard card, DateTime from)
		{
			if (from >= card.PeriodStart.Date) return new List<WorkforceTimeEntry>();
			var cards = (await _rows.ListAsync<WorkforceTimecard>(departmentId, new { UserId = card.UserId }, 0, 200, true))
				.Where(c => !Same(c.Id, card.Id) && c.PeriodEnd.Date >= from && c.PeriodStart.Date < card.PeriodStart.Date).Select(c => c.Id).ToArray();
			if (cards.Length == 0) return new List<WorkforceTimeEntry>();
			return (await _rows.ListAsync<WorkforceTimeEntry>(departmentId, new { TimecardId = cards }, 0, 5000))
				.Where(e => e.WorkDate.Date >= from && e.WorkDate.Date < card.PeriodStart.Date).ToList();
		}

		/// <summary>A member's whole leave ledger, oldest first. Balances, caps, duplicate checks and reopen reversals decide on it, so it is read
		/// to the end rather than one page.</summary>
		private Task<List<WorkforceAccrualEntry>> LedgerAsync(int departmentId, string userId) =>
			ListEveryPageAsync<WorkforceAccrualEntry>(departmentId, new { UserId = userId });

		/// <summary>Every row matching <paramref name="filter"/>, read one page (the store's largest) at a time until a short page.</summary>
		private async Task<List<T>> ListEveryPageAsync<T>(int departmentId, object filter, bool newestFirst = false) where T : Resgrid.Model.DepartmentTasks.WorkforceRow
		{
			const int page = 5000;
			var rows = new List<T>();
			for (var skip = 0; ; skip += page)
			{
				var batch = await _rows.ListAsync<T>(departmentId, filter, skip, page, newestFirst) ?? new List<T>();
				rows.AddRange(batch);
				if (batch.Count < page) return rows;
			}
		}

		/// <summary>
		/// Rebuilds (Open cards, when asked) and prices a card: system lines from the sources, the pay engine over the card and the earlier lines
		/// its work period and compliance windows reach, supervisor overrides kept, and the money (rates from the shared compensation store through
		/// the workload lane) sealed into Content. Mutates <paramref name="card"/>; the caller stamps and updates it in its transaction. Returns the
		/// money as calculated (plaintext; the card holds it sealed).
		/// </summary>
		private async Task<TimecardContent> RecalculateAsync(Book book, WorkforceTimecard card, string actorUserId, bool rebuild)
		{
			var departmentId = book.DepartmentId;
			var period = new PayPeriod(card.PeriodStart, card.PeriodEnd);
			var roles = book.RolesOf(card.UserId);
			// The set in force by the period's end prices the period: a set dated later is not in force yet and takes no part.
			var ruleSet = RuleSetFor(book.Setup, book.PayOf(card.UserId), roles, card.PeriodEnd);
			if (ruleSet == null) throw Fail(409, "PayNotConfigured");
			var rules = PayRuleJson.Parse(ruleSet.RulesJson);
			var previous = Decode<List<PayFinding>>(card.FindingsJson) ?? new List<PayFinding>();
			var notes = new List<PayFinding>();
			var entries = await _rows.ListAsync<WorkforceTimeEntry>(departmentId, new { TimecardId = card.Id }, 0, 5000);
			if (rebuild && card.State == (int)TimecardStates.Open)
			{
				var punches = await PunchesAsync(book, card.UserId, period.Start.AddDays(-1), period.EndExclusive.AddDays(1));
				var perCall = PerCallRule(rules);
				var facts = await FactsAsync(book, period, perCall != null);
				var (roster, cardFacts) = ApplyFacts(book, card.UserId, await RosterAsync(book, period, card.UserId),
					await NeighboursAsync(book, period, card.UserId), facts);
				var desired = DesiredEntries(book, card, period, ruleSet, rules, roster, await TimeOffAsync(book, period), punches, notes,
					await TradedAwayAsync(book, period, card.UserId), cardFacts);
				desired.AddRange(PerCallEntries(book, card, period, perCall, facts, entries));
				GeofenceFindings(book, period, ruleSet, punches, notes);
				// A work date is paid on one card: a date that belongs to another of the member's cards (another pay calendar) builds no system lines here.
				var foreign = await ForeignDatesAsync(book, card, period);
				if (foreign.Count > 0)
				{
					foreach (var date in desired.Where(d => foreign.Contains(d.WorkDate.Date)).Select(d => d.WorkDate.Date).Distinct().OrderBy(d => d))
						notes.Add(new PayFinding
						{
							Key = $"{OtherCard}:{date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}", Code = OtherCard, Severity = (int)PayRuleSeverities.Info, Date = date,
							RuleSetVersion = ruleSet.Version
						});
					desired = desired.Where(d => !foreign.Contains(d.WorkDate.Date)).ToList();
				}
				await ReconcileAsync(book, card, entries, desired, actorUserId);
				entries = await _rows.ListAsync<WorkforceTimeEntry>(departmentId, new { TimecardId = card.Id }, 0, 5000);
			}
			else notes.AddRange(previous.Where(f => f.Code == MissingPunch || f.Code == OtherCard || f.Code == RecallCallbackFinding || f.Code == OutsideGeofenceFinding));

			// The lines' private amounts, read before the engine runs: a line with no hours that carries an amount (or whose amount cannot be read)
			// still needs a pay line, or the amount would be dropped without a trace.
			var (overrides, unreadable) = await EntryAmountsAsync(departmentId, entries);

			var anchor = ruleSet.WorkPeriodAnchor == default ? CalendarFor(book.Setup, ruleSet)?.AnchorDate ?? period.Start : ruleSet.WorkPeriodAnchor;
			var earlier = await EarlierEntriesAsync(departmentId, card, LookbackStart(rules, anchor, ruleSet.WorkPeriodDays, period));
			var compRule = rules.FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.CompTime);
			var compBank = compRule == null ? null : book.Setup.Banks.FirstOrDefault(b => Same(b.Id, compRule.BankId));
			var pendingComp = compBank?.MaxBalanceHours == null || card.CompElectionHours <= 0 ? 0m : await PendingCompAsync(card, compBank, compRule.Multiplier);
			var overridden = previous.Where(f => f.Overridden && f.Key != null).GroupBy(f => f.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
			var input = new PayEngineInput
			{
				Period = period, WorkPeriodAnchor = anchor, WorkPeriodDays = ruleSet.WorkPeriodDays, RuleSetVersion = ruleSet.Version, Rules = rules,
				RegularPayCodeId = ruleSet.RegularPayCodeId, OvertimePayCodeId = ruleSet.OvertimePayCodeId, DoubleTimePayCodeId = ruleSet.DoubleTimePayCodeId,
				PayCodes = book.Setup.PayCodes.ToDictionary(c => c.Id, PayEngineCode.From, StringComparer.OrdinalIgnoreCase),
				Entries = entries.Select(e =>
				{
					var line = PayEngineEntry.From(e, book.ToLocal);
					line.AmountOnly = e.Hours <= 0 && !(e.Units > 0) && (overrides.ContainsKey(e.Id) || unreadable.Contains(e.Id));
					return line;
				}).Concat(earlier.Select(e => PayEngineEntry.From(e, book.ToLocal))).ToList(),
				CompElectionHours = card.CompElectionHours,
				// As of the period's end, the date the comp it earns takes effect: a later-dated entry is not part of the balance yet.
				CompBalanceHours = compBank == null ? 0m : AccrualCalculator.Balance((await LedgerAsync(departmentId, card.UserId))
					.Where(e => Same(e.BankId, compBank.Id) && e.EffectiveOn.Date <= card.PeriodEnd.Date)) + pendingComp,
				CompCapHours = compBank?.MaxBalanceHours, OverriddenFindingKeys = new HashSet<string>(overridden.Keys, StringComparer.Ordinal)
			};
			var result = TimecardPayEngine.Calculate(input);
			// What the Business Ops copy needs rides on each line as priced (paid, hours type), so a pay code edited after approval never changes
			// the copy of the hours that were approved.
			var codes = book.Setup.CodesById;
			foreach (var line in result.Lines)
			{
				codes.TryGetValue(line.PayCodeId ?? string.Empty, out var code);
				var facts = CopyFacts(code, line.Kind);
				line.Paid = facts.Paid; line.HoursType = (int)facts.Type;
			}
			var content = await PriceAsync(book, card, result.Lines, overrides, unreadable, roles, period, ruleSet.Version, notes);
			// R16 (nominal fee, status guard) and leave beyond a bank's balance, on the card as priced: advisory, so a failed read only logs.
			VolunteerFindings(rules, result.Lines, content.Lines.Select(l => (l.Index, l.Amount)).ToList(), period, ruleSet.Version, notes);
			try { await BalanceFindingsAsync(book, card, period, ruleSet.Version, result.Lines, entries, notes); }
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			var findings = result.Findings.Concat(notes).ToList();
			foreach (var finding in findings)
				if (finding.Key != null && overridden.TryGetValue(finding.Key, out var was))
				{
					finding.Overridden = true; finding.OverriddenByUserId = was.OverriddenByUserId; finding.OverriddenOn = was.OverriddenOn;
				}

			card.RuleSetId = ruleSet.Id; card.RuleSetVersion = ruleSet.Version;
			card.TotalHours = result.TotalHours; card.RegularHours = result.RegularHours; card.OvertimeHours = result.OvertimeHours; card.DoubleTimeHours = result.DoubleTimeHours;
			card.LeaveHours = result.LeaveHours; card.OtherHours = result.OtherHours; card.CompEarnedHours = result.CompEarnedHours;
			card.FindingCount = findings.Count; card.BlockingCount = findings.Count(f => f.Blocks);
			card.PayLinesJson = JsonConvert.SerializeObject(result.Lines);
			card.FindingsJson = JsonConvert.SerializeObject(findings);
			card.CalculatedOn = Now;
			card.Content = Encode(content);
			card.IsProtected = false;
			await SealAsync<WorkforceTimecard>(null, card, true);
			return content;
		}

		/// <summary>The Business Ops copy facts of a pay line: paid (the code's IsPaid; comp lines always) and the hours type (comp is overtime,
		/// else the code's costing pay code, else regular).</summary>
		private static (bool Paid, Resgrid.Model.Workforce.PayCodes Type) CopyFacts(WorkforcePayCode code, int kind)
		{
			if (kind == (int)PayLineKinds.Comp) return (true, Resgrid.Model.Workforce.PayCodes.Overtime);
			var type = code != null && Enum.IsDefined(typeof(Resgrid.Model.Workforce.PayCodes), code.CostingPayCode) ? (Resgrid.Model.Workforce.PayCodes)code.CostingPayCode : Resgrid.Model.Workforce.PayCodes.Regular;
			return (code?.IsPaid != false, type);
		}

		/// <summary>
		/// The work dates of <paramref name="card"/>'s period that belong to another of the member's cards: a date whose rule set in force puts the
		/// member on another pay calendar (a rule set or calendar change inside the period), or a date with lines on an overlapping card of another
		/// calendar that has already left Open (its time is frozen there). Without this both cards would rebuild the shared dates and pay them twice.
		/// </summary>
		private async Task<HashSet<DateTime>> ForeignDatesAsync(Book book, WorkforceTimecard card, PayPeriod period)
		{
			var foreign = new HashSet<DateTime>();
			var pay = book.PayOf(card.UserId);
			var roles = book.RolesOf(card.UserId);
			for (var date = period.Start.Date; date <= period.End.Date; date = date.AddDays(1))
			{
				var calendarId = CalendarFor(book.Setup, RuleSetFor(book.Setup, pay, roles, date))?.Id;
				if (calendarId != null && !Same(calendarId, card.PayCalendarId)) foreign.Add(date);
			}
			var others = (await _rows.ListAsync<WorkforceTimecard>(book.DepartmentId, new { UserId = card.UserId }, 0, 200, true))
				.Where(c => !Same(c.Id, card.Id) && !Same(c.PayCalendarId, card.PayCalendarId) && c.State != (int)TimecardStates.Open
					&& c.PeriodStart.Date <= period.End.Date && c.PeriodEnd.Date >= period.Start.Date);
			// Only work the frozen card pays for a date makes the date its own: an amount-only line, a stipend, an adjustment or a payout on that card
			// does not take the day's worked time off this card.
			foreach (var other in others)
				foreach (var line in Decode<List<PayLine>>(other.PayLinesJson) ?? new List<PayLine>())
					if (period.Contains(line.Date) && IsWork(line)) foreign.Add(line.Date.Date);
			return foreign;
		}

		private static bool IsWork(PayLine line) =>
			line != null && line.Hours != 0m && line.Source != (int)TimeEntrySources.Payout && line.Source != (int)TimeEntrySources.Adjustment
			&& line.Source != (int)TimeEntrySources.Stipend;

		/// <summary>The private amounts of a card's lines (workload lane) and the lines whose sealed amount could not be read (unknown, not absent).</summary>
		private async Task<(Dictionary<string, decimal> Overrides, HashSet<string> Unreadable)> EntryAmountsAsync(int departmentId, List<WorkforceTimeEntry> entries)
		{
			var overrides = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
			var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var priced = entries.Where(e => !string.IsNullOrEmpty(e.Content)).ToList();
			if (priced.Count == 0) return (overrides, unreadable);
			// A failed workload read blanks the sealed values it could not resolve; those entries' amounts are unknown, not absent.
			await RevealForWorkloadAsync(departmentId, priced);
			foreach (var entry in priced)
			{
				if (string.IsNullOrEmpty(entry.Content)) { unreadable.Add(entry.Id); continue; }
				var amount = Decode<TimeEntryContent>(entry.Content)?.Amount;
				if (amount.HasValue) overrides[entry.Id] = amount.Value;
			}
			return (overrides, unreadable);
		}

		private const string AmountUnreadable = "amount_unreadable";
		private const string CurrencyMismatch = "currency_mismatch";
		private const string OtherCard = "other_card";

		/// <summary>The member's compensation in force on <paramref name="asOf"/> (null when none resolves or the store fails, logged).</summary>
		private async Task<MemberCompensation> CompensationOnAsync(int departmentId, string userId, IReadOnlyCollection<int> roles, DateTime asOf)
		{
			try
			{
				var resolved = await _compensation.ResolveMemberProfilesAsync(departmentId, new[] { (userId, roles) }, asOf);
				return resolved != null && resolved.TryGetValue(userId, out var found) ? found : null;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return null;
			}
		}

		/// <summary>
		/// The dates inside <paramref name="period"/> (after its first day) on which a compensation profile that can price the member starts or
		/// stops: the member's own profiles and the department's defaults (role and department scope). Between two such dates the set of profiles
		/// in force is the same, so the resolution on a change date holds until the next one. Null when the dates cannot be read (then every work
		/// date is resolved on its own). Reads dates only (plaintext), never rates.
		/// </summary>
		private async Task<List<DateTime>> RateChangeDatesAsync(int departmentId, string userId, PayPeriod period)
		{
			try
			{
				var candidates = ((await _profileRows.GetMemberProfilesAsync(departmentId, userId)) ?? Enumerable.Empty<EmployeeCompensationProfile>())
					.Where(p => string.Equals(p.UserId, userId, StringComparison.OrdinalIgnoreCase))
					.Concat((await _profileRows.GetDefaultsForDepartmentAsync(departmentId)) ?? Enumerable.Empty<EmployeeCompensationProfile>())
					.Where(p => p != null && !p.IsDeleted && p.DepartmentId == departmentId);
				var dates = new SortedSet<DateTime>();
				foreach (var profile in candidates)
				{
					dates.Add(profile.EffectiveOn.Date);
					if (profile.ExpiresOn.HasValue && profile.ExpiresOn.Value.Date < DateTime.MaxValue.Date) dates.Add(profile.ExpiresOn.Value.Date.AddDays(1));
				}
				return dates.Where(d => d > period.Start.Date && d <= period.End.Date).ToList();
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return null;
			}
		}

		/// <summary>
		/// The estimated labor cost of a card's pay lines, for planning (Workforce Pro never calculates pay; the payroll system takes the hours,
		/// units and rates): hourly codes at hours × rate, the rate being the member's base rate in force on the line's work date × the code's
		/// multiplier; flat codes at units × the unit rate; an entry's amount override in place of either; comp and unpaid lines at zero. No pay
		/// component, employer cost or loaded cost is calculated. A line whose entry's private amount cannot be read is not silently priced as if it
		/// had none: it raises a blocking finding in <paramref name="notes"/>. A line whose rate is in another currency than the card's is not
		/// added into the card's totals (there is no conversion policy): it is priced at zero with a blocking finding.
		/// </summary>
		private async Task<TimecardContent> PriceAsync(Book book, WorkforceTimecard card, List<PayLine> lines, Dictionary<string, decimal> overrides, HashSet<string> unreadable,
			IReadOnlyCollection<int> roles, PayPeriod period, int ruleSetVersion, List<PayFinding> notes)
		{
			var codes = book.Setup.CodesById;
			// The rate of each work date is the one in force on it. A profile can start or end inside the period (a raise, a member rate for two
			// days), and one that covers neither the period's start nor its end still wins on its own days, so the endpoints alone are not enough:
			// each date resolves at the latest rate change on or before it (one resolution per change, not per date).
			var compensation = await CompensationOnAsync(book.DepartmentId, card.UserId, roles, period.End);
			var atStart = await CompensationOnAsync(book.DepartmentId, card.UserId, roles, period.Start);
			var dates = lines.Where(l => codes.TryGetValue(l.PayCodeId ?? string.Empty, out var c) && c.IsPaid && c.Basis != (int)PayCodeBases.FlatPerUnit && l.Kind != (int)PayLineKinds.Comp)
				.Select(l => l.Date.Date).Distinct().OrderBy(d => d).ToList();
			var changes = dates.Count == 0 ? new List<DateTime>() : await RateChangeDatesAsync(book.DepartmentId, card.UserId, period);
			var resolved = new Dictionary<DateTime, MemberCompensation> { [period.Start.Date] = atStart };
			var byDate = new Dictionary<DateTime, MemberCompensation>();
			foreach (var date in dates)
			{
				var point = changes == null ? date : changes.Where(d => d <= date).DefaultIfEmpty(period.Start.Date).Max();
				if (point < period.Start.Date) point = period.Start.Date;
				if (!resolved.TryGetValue(point, out var found))
					resolved[point] = found = point == period.End.Date ? compensation : await CompensationOnAsync(book.DepartmentId, card.UserId, roles, point);
				byDate[date] = found;
			}
			MemberCompensation CompensationFor(DateTime date) => byDate.TryGetValue(date.Date, out var found) ? found : compensation;

			var header = compensation ?? byDate.Values.FirstOrDefault(c => c?.Profile != null);
			var profile = header?.Profile;
			var money = new WorkforceTimecardMoney
			{
				Currency = profile?.Currency ?? "USD", BaseRate = profile == null ? null : FieldCostCalculator.HourlyRate(profile), RateSource = header?.Source
			};
			var missingProfile = profile == null;
			var content = new TimecardContent { Money = money };
			var usedOverride = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var flaggedUnreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (var index = 0; index < lines.Count; index++)
			{
				var line = lines[index];
				codes.TryGetValue(line.PayCodeId ?? string.Empty, out var code);
				decimal? rate = null;
				var amount = 0m;
				if (line.EntryId != null && unreadable.Contains(line.EntryId) && flaggedUnreadable.Add(line.EntryId))
					notes.Add(new PayFinding
					{
						Key = $"{AmountUnreadable}:{line.EntryId}", Code = AmountUnreadable, Severity = (int)PayRuleSeverities.Block, Date = line.Date.Date, RuleSetVersion = ruleSetVersion
					});
				var lineCompensation = CompensationFor(line.Date);
				if (line.EntryId != null && overrides.TryGetValue(line.EntryId, out var fixedAmount))
					amount = usedOverride.Add(line.EntryId) ? Money2(fixedAmount) : 0m;
				else if (code == null || !code.IsPaid || line.Kind == (int)PayLineKinds.Comp)
					amount = 0m;
				else if (code.Basis == (int)PayCodeBases.FlatPerUnit)
				{
					rate = code.FlatAmount ?? 0m;
					amount = Money2((line.Units ?? 0m) * rate.Value);
				}
				else if (lineCompensation?.Profile == null)
					missingProfile = true;
				else if (!string.IsNullOrWhiteSpace(lineCompensation.Profile.Currency) && !string.Equals(lineCompensation.Profile.Currency, money.Currency, StringComparison.OrdinalIgnoreCase))
				{
					// The rate is in another currency than the card (a profile change inside the period). No conversion policy exists, so the amount
					// is not added into totals labelled in the card's currency: the line stays unpriced and blocks approval until the rates agree.
					var key = $"{CurrencyMismatch}:{line.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";
					if (notes.All(f => f.Key != key))
						notes.Add(new PayFinding { Key = key, Code = CurrencyMismatch, Severity = (int)PayRuleSeverities.Block, Date = line.Date.Date, RuleSetVersion = ruleSetVersion });
					money.NeedsReview = true;
					if (!money.ReviewReasons.Contains(LaborReviewReasons.CurrencyMismatch)) money.ReviewReasons.Add(LaborReviewReasons.CurrencyMismatch);
				}
				else
				{
					// The rate of an hour is the member's base rate × the pay code's multiplier, and the line's estimate is hours × that rate.
					// Nothing else is calculated: pay components, employer costs, taxes and deductions are the payroll system's (owner rule 2026-12-08).
					var baseRate = FieldCostCalculator.HourlyRate(lineCompensation.Profile);
					RateReview(money, lineCompensation, baseRate.HasValue);
					if (baseRate.HasValue)
					{
						rate = Math.Round(baseRate.Value * code.Multiplier, 4, MidpointRounding.AwayFromZero);
						amount = Money2(line.Hours * baseRate.Value * code.Multiplier);
					}
				}
				money.EstimatedLaborCost += amount;
				content.Lines.Add(new TimecardLineMoney { Index = index, Rate = rate, Amount = amount });
			}
			if (missingProfile)
			{
				money.NeedsReview = true;
				if (!money.ReviewReasons.Contains(LaborReviewReasons.NoProfile)) money.ReviewReasons.Insert(0, LaborReviewReasons.NoProfile);
			}
			money.EstimatedLaborCost = Money2(money.EstimatedLaborCost);
			return content;
		}

		/// <summary>The review reasons about a line's rate itself: a role or department default stands in for the member's own rate, the rate's
		/// profile is not approved, or the profile has no rate for its pay basis.</summary>
		private static void RateReview(WorkforceTimecardMoney money, MemberCompensation compensation, bool hasRate)
		{
			void Add(string reason)
			{
				money.NeedsReview = true;
				if (!money.ReviewReasons.Contains(reason)) money.ReviewReasons.Add(reason);
			}
			if (compensation.IsFallback) Add(compensation.Profile.Scope == (int)CompensationScopes.DepartmentDefault ? LaborReviewReasons.DepartmentFallback : LaborReviewReasons.RoleFallback);
			if (!compensation.Profile.IsApproved) Add(LaborReviewReasons.UnapprovedProfile);
			if (!hasRate) Add(LaborReviewReasons.NoRate);
		}

		// ---------------------------------------------------------------- cards

		private async Task<WorkforceTimecard> FindCardAsync(int departmentId, string userId, string calendarId, DateTime periodStart) =>
			(await _rows.ListAsync<WorkforceTimecard>(departmentId, new { UserId = userId, PayCalendarId = calendarId, PeriodStart = periodStart.Date })).FirstOrDefault();

		private async Task EventAsync(WorkforcePayActor actor, WorkforceTimecard card, TimecardEventKinds kind, string actorUserId, int? from = null, int? to = null, string entryId = null, string note = null)
		{
			var row = new WorkforceTimecardEvent
			{
				Id = NewId(), DepartmentId = card.DepartmentId, CreatedOn = Now, CreatedBy = actorUserId ?? SystemUserId, TimecardId = card.Id, UserId = actorUserId ?? SystemUserId,
				Kind = (int)kind, FromState = from, ToState = to, EntryId = entryId, Content = string.IsNullOrWhiteSpace(note) ? null : Encode(new NoteContent { Note = note })
			};
			await SealAsync(actor, row, actor == null);
			await _rows.InsertAsync(row);
		}

		/// <summary>Finds or creates a member's card for a period and, while it is Open and due, rebuilds and prices it. Runs in the caller's
		/// transaction. Returns the card and whether this pass raised its first blocking finding.</summary>
		private async Task<(WorkforceTimecard Card, bool Flagged)> EnsureCardAsync(Book book, string userId, WorkforcePayCalendar calendar, PayPeriod period, string actorUserId, bool force,
			TimeSpan? staleAfter = null, bool create = true)
		{
			var card = await FindCardAsync(book.DepartmentId, userId, calendar.Id, period.Start);
			var created = card == null;
			if (created && !create) return (null, false);
			if (created)
			{
				// Under the lock that card insertion and the calendar's in-use check share: the caller read the calendar and cut the period before
				// it. A calendar edit that committed in between saw no card and was allowed, so a card cut to the old boundaries is refused here;
				// the caller's next attempt reads the calendar as it now is (and an edit after this insert sees the card: CalendarInUse).
				var stored = await _rows.GetAsync<WorkforcePayCalendar>(book.DepartmentId, calendar.Id);
				if (stored == null || stored.IsArchived || !PayPeriodCalculator.For(stored, period.Start).Equals(period)) throw Fail(409, "Conflict");
				card = new WorkforceTimecard
				{
					Id = NewId(), DepartmentId = book.DepartmentId, CreatedOn = Now, CreatedBy = actorUserId ?? SystemUserId, UserId = userId, PayCalendarId = calendar.Id,
					PeriodStart = period.Start, PeriodEnd = period.End, State = (int)TimecardStates.Open, UpdatedOn = Now, UpdatedBy = actorUserId ?? SystemUserId, Revision = 1
				};
				await _rows.InsertAsync(card);
				await EventAsync(null, card, TimecardEventKinds.Generated, actorUserId);
			}
			if (card.State != (int)TimecardStates.Open) return (card, false);
			if (!created && !force && card.CalculatedOn.HasValue && Now - card.CalculatedOn.Value < (staleAfter ?? RefreshAfter)) return (card, false);
			var before = card.BlockingCount;
			var revision = card.Revision;
			await RecalculateAsync(book, card, actorUserId ?? SystemUserId, true);
			Stamp(card, actorUserId ?? SystemUserId, revision);
			if (!await _rows.UpdateAsync(card, revision)) throw Fail(409, "Conflict");
			return (card, before == 0 && card.BlockingCount > 0);
		}

		private void PublishFlagged(WorkforceProAccess access, WorkforceTimecard card, string actorUserId, List<Func<Task>> after) =>
			after.Add(async () => Publish(access, Workflow(card, TimecardWorkflowChanges.ComplianceFlagged, actorUserId, await GroupIdOfAsync(card.DepartmentId, card.UserId))));

		/// <summary>Whether the member's rule set puts any date of <paramref name="period"/> on <paramref name="calendarId"/>.</summary>
		private static bool GovernsAnyDate(Book book, string userId, string calendarId, PayPeriod period)
		{
			var pay = book.PayOf(userId);
			var roles = book.RolesOf(userId);
			for (var date = period.Start.Date; date <= period.End.Date; date = date.AddDays(1))
				if (Same(CalendarFor(book.Setup, RuleSetFor(book.Setup, pay, roles, date))?.Id, calendarId)) return true;
			return false;
		}

		/// <summary>The member's calendar and period for a date (their rule set's calendar, else the default).</summary>
		private static (WorkforcePayCalendar Calendar, PayPeriod Period, WorkforcePayRuleSet RuleSet) PeriodFor(Book book, string userId, DateTime date)
		{
			var ruleSet = RuleSetFor(book.Setup, book.PayOf(userId), book.RolesOf(userId), date);
			var calendar = CalendarFor(book.Setup, ruleSet);
			if (calendar == null) throw Fail(409, "PayNotConfigured");
			return (calendar, PayPeriodCalculator.For(calendar, date), ruleSet);
		}

		public async Task<WorkforceTimecardDetailView> GetMyTimecardAsync(WorkforcePayActor actor, DateTime? periodDate)
		{
			var ctx = await ReadGateAsync(actor);
			var setup = await SetupAsync(ctx.DepartmentId);
			if (!IsConfigured(setup)) throw Fail(404, "PayNotConfigured");
			var book = await BookAsync(ctx.DepartmentId, ctx.Access, ctx.Department, setup);
			var (calendar, period, _) = PeriodFor(book, ctx.UserId, (periodDate ?? TodayLocal(ctx.Department)).Date);
			var card = await FindCardAsync(ctx.DepartmentId, ctx.UserId, calendar.Id, period.Start);
			// Seated members only have a card; a lapsed add-on or a removed seat shows the cards that exist, read-only.
			if (ctx.Licensed && ctx.Seated && (card == null || card.State == (int)TimecardStates.Open))
				card = await WriteAsync(ctx.DepartmentId, async after =>
				{
					var built = await EnsureCardAsync(book, ctx.UserId, calendar, period, ctx.UserId, false);
					if (built.Flagged) PublishFlagged(ctx.Access, built.Card, ctx.UserId, after);
					return built.Card;
				});
			if (card == null) throw Fail(404, ctx.Seated ? "TimecardNotFound" : "SeatRequired");
			return await DetailAsync(ctx, card.Id);
		}

		public async Task<WorkforceTimecardDetailView> GetTimecardAsync(WorkforcePayActor actor, string timecardId)
		{
			var ctx = await ReadGateAsync(actor);
			var card = await CardInScopeAsync(ctx, timecardId);
			return await DetailAsync(ctx, card.Id);
		}

		private async Task<WorkforceTimecard> CardInScopeAsync(Ctx ctx, string timecardId)
		{
			if (string.IsNullOrWhiteSpace(timecardId)) throw Fail(404, "TimecardNotFound");
			var card = await _rows.GetAsync<WorkforceTimecard>(ctx.DepartmentId, timecardId);
			if (card == null || card.DepartmentId != ctx.DepartmentId || !await CanViewMemberAsync(ctx, card.UserId)) throw Fail(404, "TimecardNotFound");
			return card;
		}

		/// <summary>Supervisors may act on a member's card in their approval scope; never their own unless they are a department admin.</summary>
		private async Task<bool> IsApproverOfAsync(Ctx ctx, WorkforceTimecard card) =>
			(!Same(card.UserId, ctx.UserId) || ctx.IsAdmin) && await CanApproveForAsync(ctx, card.UserId);

		/// <summary>
		/// Separation of duties (shifts plan §12.4): an approver never approves a card whose lines they added, changed or removed. The card's
		/// events are append-only, so a line the approver added and later removed still counts. A department administrator is excepted, the same
		/// exception as the own-card rule (a one-admin department must still be able to approve); that approval is audited like any other.
		/// </summary>
		private static bool ApproverHasLines(Ctx ctx, IEnumerable<WorkforceTimecardEvent> events) =>
			!ctx.IsAdmin && events.Any(e => Same(e.UserId, ctx.UserId) &&
				(e.Kind == (int)TimecardEventKinds.EntryAdded || e.Kind == (int)TimecardEventKinds.EntryChanged || e.Kind == (int)TimecardEventKinds.EntryRemoved));

		private async Task<bool> CanEditAsync(Ctx ctx, WorkforceTimecard card)
		{
			if (!ctx.Licensed) return false;
			var own = Same(card.UserId, ctx.UserId);
			if (card.State == (int)TimecardStates.Open && own && ctx.Seated) return true;
			if (card.State != (int)TimecardStates.Open && card.State != (int)TimecardStates.Submitted) return false;
			if (HeldByChain(card)) return false;
			return ctx.Seated && (ctx.HoldsManagePay || await IsApproverOfAsync(ctx, card));
		}

		private async Task<WorkforceTimecardDetailView> DetailAsync(Ctx ctx, string timecardId)
		{
			var card = await _rows.GetAsync<WorkforceTimecard>(ctx.DepartmentId, timecardId);
			if (card == null) throw Fail(404, "TimecardNotFound");
			var setup = await SetupAsync(ctx.DepartmentId);
			var codes = setup.CodesById;
			var names = await NamesAsync(ctx.DepartmentId);
			var own = Same(card.UserId, ctx.UserId);
			var showMoney = CanViewMoney(ctx, card.UserId);

			var entries = (await _rows.ListAsync<WorkforceTimeEntry>(ctx.DepartmentId, new { TimecardId = card.Id }, 0, 5000))
				.OrderBy(e => e.WorkDate).ThenBy(e => e.StartsOnUtc ?? DateTime.MaxValue).ThenBy(e => e.CreatedOn).ToList();
			var withheld = (await RevealAsync(ctx.Actor, entries)).Count > 0;
			var events = (await _rows.ListAsync<WorkforceTimecardEvent>(ctx.DepartmentId, new { TimecardId = card.Id }, 0, 1000)).OrderBy(e => e.CreatedOn).ToList();
			withheld |= (await RevealAsync(ctx.Actor, events)).Count > 0;

			TimecardContent money = null;
			if (showMoney && !string.IsNullOrEmpty(card.Content))
			{
				withheld |= (await RevealAsync(ctx.Actor, new[] { card })).Count > 0;
				money = Decode<TimecardContent>(card.Content);
			}
			card.Content = null;

			var lineMoney = money?.Lines?.ToDictionary(l => l.Index) ?? new Dictionary<int, TimecardLineMoney>();
			var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
			var isApprover = await IsApproverOfAsync(ctx, card);
			var hasLines = isApprover && ApproverHasLines(ctx, events);
			var canEdit = await CanEditAsync(ctx, card);
			var decidable = card.State == (int)TimecardStates.Open || card.State == (int)TimecardStates.Submitted;
			var chainDecides = isApprover && decidable && (HeldByChain(card) || await UsesChainAsync(ctx.DepartmentId));
			var view = new WorkforceTimecardDetailView
			{
				Access = AccessView(ctx), Timecard = card, MemberName = NameOf(names, card.UserId), IsOwn = own, Withheld = withheld,
				RuleSetName = setup.RuleSets.FirstOrDefault(r => Same(r.Id, card.RuleSetId))?.Name, PayCodes = setup.PayCodes.Where(c => !c.IsArchived).ToList(),
				Findings = Decode<List<PayFinding>>(card.FindingsJson) ?? new List<PayFinding>(), Money = money?.Money,
				CanEdit = canEdit,
				CanSubmit = ctx.Licensed && own && ctx.Seated && card.State == (int)TimecardStates.Open,
				CanApprove = ctx.Licensed && ctx.Seated && isApprover && !hasLines && !chainDecides && decidable && card.BlockingCount == 0,
				ApproveBlockedReason = chainDecides ? WorkforceTimecardDetailView.ApprovalChainReason
					: hasLines && decidable ? WorkforceTimecardDetailView.ApproverHasLinesReason : null,
				CanReturn = ctx.Licensed && ctx.Seated && isApprover && (card.State == (int)TimecardStates.Submitted || card.State == (int)TimecardStates.Approved),
				CanLock = ctx.Licensed && ctx.Seated && ctx.HoldsExport && card.State == (int)TimecardStates.Approved,
				CanReopen = ctx.Licensed && ctx.Seated && ctx.HoldsExport && card.State == (int)TimecardStates.Locked,
				CanOverride = ctx.Licensed && ctx.Seated && isApprover && (card.State == (int)TimecardStates.Open || card.State == (int)TimecardStates.Submitted)
			};
			foreach (var entry in entries)
			{
				var content = Decode<TimeEntryContent>(entry.Content);
				entry.Content = null;
				codes.TryGetValue(entry.PayCodeId ?? string.Empty, out var code);
				view.Entries.Add(new WorkforceTimeEntryView
				{
					Entry = entry, PayCodeCode = code?.Code, PayCodeName = code?.Name, Note = content?.Note, Amount = showMoney ? content?.Amount : null,
					StartsOnLocal = entry.StartsOnUtc?.TimeConverter(ctx.Department), EndsOnLocal = entry.EndsOnUtc?.TimeConverter(ctx.Department)
				});
			}
			for (var index = 0; index < lines.Count; index++)
			{
				var line = lines[index];
				codes.TryGetValue(line.PayCodeId ?? string.Empty, out var code);
				lineMoney.TryGetValue(index, out var priced);
				view.Lines.Add(new WorkforcePayLineView
				{
					Date = line.Date, PayCodeId = line.PayCodeId, PayCodeCode = code?.Code, PayCodeName = code?.Name, Category = line.Category, Kind = line.Kind, Hours = line.Hours,
					Units = line.Units, EntryId = line.EntryId, Rate = showMoney ? priced?.Rate : null, EstimatedCost = showMoney ? priced?.Amount : null
				});
			}
			foreach (var ev in events)
			{
				var note = Decode<NoteContent>(ev.Content)?.Note;
				ev.Content = null;
				view.Events.Add(new WorkforceTimecardEventView { Event = ev, ActorName = Same(ev.UserId, SystemUserId) ? null : NameOf(names, ev.UserId), Reason = note });
			}
			if (ctx.Accruals) view.Balances = await GetBalancesAsync(ctx.DepartmentId, card.UserId, TodayLocal(ctx.Department));
			return view;
		}

		public async Task<WorkforceTimecardBoardView> GetBoardAsync(WorkforcePayActor actor, string payCalendarId, DateTime? periodDate)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.HoldsApprove && !ctx.HoldsManagePay && !ctx.HoldsExport) throw Fail(403, "PermissionRequired");
			var setup = await SetupAsync(ctx.DepartmentId);
			var view = new WorkforceTimecardBoardView { Access = AccessView(ctx), Calendars = setup.Calendars.Where(c => !c.IsArchived).ToList(), IsConfigured = IsConfigured(setup), MoneyVisible = ctx.HoldsManagePay };
			var calendar = (string.IsNullOrWhiteSpace(payCalendarId) ? null : setup.Calendars.FirstOrDefault(c => Same(c.Id, payCalendarId))) ?? setup.DefaultCalendar;
			if (calendar == null) return view;
			var period = PayPeriodCalculator.For(calendar, (periodDate ?? TodayLocal(ctx.Department)).Date);
			view.Calendar = calendar; view.PeriodStart = period.Start; view.PeriodEnd = period.End;
			view.PreviousPeriodStart = PayPeriodCalculator.Previous(calendar, period).Start; view.NextPeriodStart = PayPeriodCalculator.Next(calendar, period).Start;

			var cards = await _rows.ListAsync<WorkforceTimecard>(ctx.DepartmentId, new { PayCalendarId = calendar.Id, PeriodStart = period.Start }, 0, 5000);
			var members = await ActiveMembersAsync(ctx.DepartmentId);
			var seated = members.Where(m => ctx.Access.HoldsSeat(m.UserId)).Select(m => m.UserId);
			var userIds = new HashSet<string>(seated.Concat(cards.Select(c => c.UserId)), StringComparer.OrdinalIgnoreCase);
			var names = await NamesAsync(ctx.DepartmentId);
			var groups = await GroupsByUserAsync(ctx.DepartmentId);
			var wide = ctx.HoldsManagePay || ctx.HoldsExport || !ctx.ApproveLockedToGroup;
			// The estimated labor cost is read under the viewer's own grant, as the card detail reads it; a card it does not open shows none.
			if (view.MoneyVisible) await RevealAsync(ctx.Actor, cards.Where(c => !string.IsNullOrEmpty(c.Content)).ToList());
			foreach (var userId in userIds)
			{
				var group = groups.TryGetValue(userId, out var g) ? g : (0, null);
				if (!wide && (!ctx.GroupId.HasValue || group.Item1 != ctx.GroupId.Value)) continue;
				var card = cards.FirstOrDefault(c => Same(c.UserId, userId));
				view.Rows.Add(new WorkforceTimecardBoardRow
				{
					UserId = userId, Name = NameOf(names, userId), GroupName = group.Item2, TimecardId = card?.Id, State = card?.State, TotalHours = card?.TotalHours ?? 0m,
					RegularHours = card?.RegularHours ?? 0m, OvertimeHours = card?.OvertimeHours ?? 0m, DoubleTimeHours = card?.DoubleTimeHours ?? 0m, LeaveHours = card?.LeaveHours ?? 0m,
					OtherHours = card?.OtherHours ?? 0m, FindingCount = card?.FindingCount ?? 0, BlockingCount = card?.BlockingCount ?? 0, Revision = card?.Revision ?? 0,
					EstimatedLaborCost = view.MoneyVisible && card != null && !WorkforceProtectionSeam.IsUnavailable(card.Content) ? Decode<TimecardContent>(card.Content)?.Money?.EstimatedLaborCost : null
				});
				if (card != null) card.Content = null;
			}
			view.Rows = view.Rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
			return view;
		}

		public async Task<List<WorkforcePayScopedMember>> GetScopedMembersAsync(WorkforcePayActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.HoldsApprove && !ctx.HoldsManagePay && !ctx.HoldsExport) throw Fail(403, "PermissionRequired");
			var names = await NamesAsync(ctx.DepartmentId);
			var groups = await GroupsByUserAsync(ctx.DepartmentId);
			// The board's scope rule: pay managers, export holders and approvers not locked to a group see every member; others their group.
			var wide = ctx.HoldsManagePay || ctx.HoldsExport || !ctx.ApproveLockedToGroup;
			var scoped = new List<WorkforcePayScopedMember>();
			foreach (var member in await ActiveMembersAsync(ctx.DepartmentId))
			{
				if (!ctx.Access.HoldsSeat(member.UserId)) continue;
				var group = groups.TryGetValue(member.UserId, out var g) ? g : (0, null);
				if (!wide && (!ctx.GroupId.HasValue || group.Item1 != ctx.GroupId.Value)) continue;
				scoped.Add(new WorkforcePayScopedMember { UserId = member.UserId, Name = NameOf(names, member.UserId), GroupName = group.Item2 });
			}
			return scoped.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
		}

		public async Task<int> GenerateTimecardsAsync(WorkforcePayActor actor, string payCalendarId, DateTime periodDate)
		{
			var ctx = await WriteGateAsync(actor);
			RequireSeat(ctx);
			if (!ctx.HoldsApprove && !ctx.HoldsManagePay && !ctx.HoldsExport) throw Fail(403, "PermissionRequired");
			var setup = await SetupAsync(ctx.DepartmentId);
			if (!IsConfigured(setup)) throw Fail(409, "PayNotConfigured");
			var calendar = (string.IsNullOrWhiteSpace(payCalendarId) ? null : setup.Calendars.FirstOrDefault(c => Same(c.Id, payCalendarId))) ?? setup.DefaultCalendar;
			if (calendar == null) throw Fail(404, "CalendarNotFound");
			var book = await BookAsync(ctx.DepartmentId, ctx.Access, ctx.Department, setup);
			var period = PayPeriodCalculator.For(calendar, periodDate.Date);
			var wide = ctx.HoldsManagePay || ctx.HoldsExport || !ctx.ApproveLockedToGroup;
			var groups = wide ? null : await GroupsByUserAsync(ctx.DepartmentId);
			var count = 0;
			foreach (var member in await ActiveMembersAsync(ctx.DepartmentId))
			{
				if (!ctx.Access.HoldsSeat(member.UserId)) continue;
				if (!wide && (!ctx.GroupId.HasValue || !groups.TryGetValue(member.UserId, out var group) || group.Id != ctx.GroupId.Value)) continue;
				// A calendar owns the member's card for the period when it governs any of the period's dates (a rule set change part way through
				// still gets the new calendar's card); the dates another calendar governs stay off it (ForeignDatesAsync).
				if (!GovernsAnyDate(book, member.UserId, calendar.Id, period)) continue;
				await WriteAsync(ctx.DepartmentId, async after =>
				{
					var built = await EnsureCardAsync(book, member.UserId, calendar, period, ctx.UserId, true);
					if (built.Flagged) PublishFlagged(ctx.Access, built.Card, ctx.UserId, after);
					return built.Card;
				});
				count++;
			}
			return count;
		}

		/// <summary>Runs <paramref name="command"/> on a fresh copy of the card under the department lock, then returns the card's view.</summary>
		private async Task<WorkforceTimecardDetailView> CardCommandAsync(WorkforcePayActor actor, string timecardId, Func<Ctx, WorkforceTimecard, List<Func<Task>>, Task> command)
		{
			var ctx = await WriteGateAsync(actor);
			RequireSeat(ctx);
			await CardInScopeAsync(ctx, timecardId);
			await WriteAsync(ctx.DepartmentId, async after =>
			{
				var card = await _rows.GetAsync<WorkforceTimecard>(ctx.DepartmentId, timecardId);
				if (card == null) throw Fail(404, "TimecardNotFound");
				await command(ctx, card, after);
				return true;
			});
			return await DetailAsync(ctx, timecardId);
		}

		/// <summary>Reprices a card in place (no rebuild) after a manual change and saves it.</summary>
		private async Task SaveRepricedAsync(Ctx ctx, WorkforceTimecard card, List<Func<Task>> after, Book book = null)
		{
			book ??= await BookAsync(ctx.DepartmentId, ctx.Access, ctx.Department);
			var before = card.BlockingCount;
			var revision = card.Revision;
			await RecalculateAsync(book, card, ctx.UserId, false);
			Stamp(card, ctx.UserId, revision);
			if (!await _rows.UpdateAsync(card, revision)) throw Fail(409, "Conflict");
			if (before == 0 && card.BlockingCount > 0) PublishFlagged(ctx.Access, card, ctx.UserId, after);
		}

		public Task<WorkforceTimecardDetailView> RefreshTimecardAsync(WorkforcePayActor actor, string timecardId) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (card.State != (int)TimecardStates.Open) throw Fail(409, "TimecardNotOpen");
				if (!await CanEditAsync(ctx, card)) throw Fail(403, "PermissionRequired");
				var book = await BookAsync(ctx.DepartmentId, ctx.Access, ctx.Department);
				var calendar = book.Setup.Calendars.FirstOrDefault(c => Same(c.Id, card.PayCalendarId)) ?? throw Fail(409, "PayNotConfigured");
				var built = await EnsureCardAsync(book, card.UserId, calendar, new PayPeriod(card.PeriodStart, card.PeriodEnd), ctx.UserId, true);
				if (built.Flagged) PublishFlagged(ctx.Access, built.Card, ctx.UserId, after);
				await EventAsync(ctx.Actor, card, TimecardEventKinds.Refreshed, ctx.UserId);
			});

		private static readonly HashSet<int> ManualSources = new HashSet<int>
		{
			(int)TimeEntrySources.Manual, (int)TimeEntrySources.Callback, (int)TimeEntrySources.Holdover, (int)TimeEntrySources.Stipend, (int)TimeEntrySources.Training,
			(int)TimeEntrySources.CallResponse, (int)TimeEntrySources.Adjustment
		};

		public Task<WorkforceTimecardDetailView> SaveEntryAsync(WorkforcePayActor actor, string timecardId, WorkforceTimeEntryInput input) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (input == null) throw Fail(400, "InvalidInput");
				RequireNotHeldByChain(card);
				if (!await CanEditAsync(ctx, card)) throw Fail(card.State == (int)TimecardStates.Open || card.State == (int)TimecardStates.Submitted ? 403 : 409, card.State <= (int)TimecardStates.Submitted ? "PermissionRequired" : "TimecardNotOpen");
				if (input.Amount.HasValue && !ctx.HoldsManagePay) throw Fail(403, "PermissionRequired");
				var note = Text(input.Note, MaxText);
				var setup = await SetupAsync(ctx.DepartmentId);
				var period = new PayPeriod(card.PeriodStart, card.PeriodEnd);
				WorkforceTimeEntry row = null;
				if (!string.IsNullOrWhiteSpace(input.Id))
				{
					row = await _rows.GetAsync<WorkforceTimeEntry>(ctx.DepartmentId, input.Id);
					if (row == null || !Same(row.TimecardId, card.Id)) throw Fail(404, "EntryNotFound");
					if (input.Revision > 0 && input.Revision != row.Revision) throw Fail(409, "Conflict");
				}
				var revision = row?.Revision ?? 0;
				// The line's current private note and amount, under the reader's grant (kept sealed when they cannot see it).
				string sealedContent = row?.Content;
				TimeEntryContent existing = null;
				var existingWithheld = false;
				if (!string.IsNullOrEmpty(sealedContent))
				{
					existingWithheld = (await RevealAsync(ctx.Actor, new[] { row })).Count > 0;
					existing = existingWithheld ? null : Decode<TimeEntryContent>(row.Content);
					row.Content = sealedContent;
				}
				if (row != null && (row.IsSystem || row.Source == (int)TimeEntrySources.Payout))
				{
					// System lines come from the roster, time off or punches, and a payout line matches its bank debit: only the sleep flag and the
					// note change here. (Payout lines are not system lines, which a refresh would remove.)
					row.SleepInterrupted = input.SleepInterrupted;
				}
				else
				{
					if (!ManualSources.Contains(input.Source) || !period.Contains(input.WorkDate)) throw Fail(400, "InvalidInput");
					WorkforcePayCode code = null;
					if (!string.IsNullOrWhiteSpace(input.PayCodeId))
					{
						code = TimeEntryPayCodes.Selectable(setup.PayCodes, input.PayCodeId, row?.PayCodeId);
						if (code == null) throw Fail(400, "PayCodeNotFound");
					}
					DateTime? startUtc = null, endUtc = null;
					var hours = input.Hours;
					if (input.StartsOnLocal.HasValue || input.EndsOnLocal.HasValue)
					{
						if (!input.StartsOnLocal.HasValue || !input.EndsOnLocal.HasValue || input.EndsOnLocal <= input.StartsOnLocal) throw Fail(400, "InvalidTimes");
						startUtc = input.StartsOnLocal.Value.DepartmentLocalToUtc(ctx.Department);
						endUtc = input.EndsOnLocal.Value.DepartmentLocalToUtc(ctx.Department);
						hours = Round((decimal)(endUtc.Value - startUtc.Value).TotalHours);
					}
					var flat = code?.Basis == (int)PayCodeBases.FlatPerUnit;
					if (hours < 0 || hours > 48 || input.Units < 0 || input.Units > 1000) throw Fail(400, "InvalidInput");
					if (flat ? (input.Units ?? 0m) <= 0 : hours <= 0 && input.Source != (int)TimeEntrySources.Adjustment) throw Fail(400, flat ? "UnitsRequired" : "HoursRequired");
					row ??= new WorkforceTimeEntry { Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = Now, CreatedBy = ctx.UserId, TimecardId = card.Id, UserId = card.UserId };
					row.WorkDate = input.WorkDate.Date; row.StartsOnUtc = startUtc; row.EndsOnUtc = endUtc; row.Hours = flat ? 0m : hours; row.Units = flat ? input.Units : null;
					row.PayCodeId = code?.Id; row.Source = input.Source; row.SleepInterrupted = input.SleepInterrupted; row.CallId = input.CallId; row.IsSystem = false;
				}
				// Private note and amount. A sealed value the reader cannot see is kept as it is, and cannot be half-replaced. Only pay setup
				// managers set the amount; anyone else's edit keeps the amount already there.
				if (existingWithheld && (note != null || input.Amount.HasValue)) throw Fail(403, "ProtectedDataRequired");
				// A payout line's amount is its bank debit's: a note edit keeps it, and a different amount is refused here (the line is excluded, which
				// reverses the debit, and a new payout posted), so the card and the ledger cannot disagree.
				var payout = row != null && row.Source == (int)TimeEntrySources.Payout;
				if (payout && input.Amount.HasValue && input.Amount != existing?.Amount) throw Fail(409, "PayoutAmountFixed");
				if (!existingWithheld)
				{
					var amount = payout || !ctx.HoldsManagePay ? existing?.Amount : input.Amount;
					row.Content = note == null && !amount.HasValue ? null : Encode(new TimeEntryContent { Note = note, Amount = amount });
					row.IsProtected = false;
					await SealAsync(ctx.Actor, row);
				}
				Stamp(row, ctx.UserId, revision == 0 ? (int?)null : revision);
				if (revision == 0) await _rows.InsertAsync(row);
				else if (!await _rows.UpdateAsync(row, revision)) throw Fail(409, "Conflict");
				await EventAsync(ctx.Actor, card, revision == 0 ? TimecardEventKinds.EntryAdded : TimecardEventKinds.EntryChanged, ctx.UserId, entryId: row.Id, note: note);
				await AuditLineEditAsync(ctx, card, row, revision == 0 ? "Added" : "Changed");
				await SaveRepricedAsync(ctx, card, after);
			});

		/// <summary>§12.3 TimecardLineEdited: a line edited on a member's card by someone else (a supervisor or pay setup manager). The member's own
		/// edits are on the card's events only. Ids, date, source and hours; never the note or an amount.</summary>
		private Task AuditLineEditAsync(Ctx ctx, WorkforceTimecard card, WorkforceTimeEntry row, string action) =>
			Same(card.UserId, ctx.UserId) ? Task.CompletedTask :
			AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforceTimecardLineEdited, row.Id,
				new { TimecardId = card.Id, card.UserId, EntryId = row.Id, Action = action, row.WorkDate, Source = ((TimeEntrySources)row.Source).ToString(), row.Hours, row.Units, row.PayCodeId, row.IsExcluded });

		public Task<WorkforceTimecardDetailView> ExcludeEntryAsync(WorkforcePayActor actor, string timecardId, string entryId, bool excluded, string reason) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				RequireNotHeldByChain(card);
				if (!await CanEditAsync(ctx, card)) throw Fail(403, "PermissionRequired");
				var note = Text(reason, MaxText, excluded);
				var row = string.IsNullOrWhiteSpace(entryId) ? null : await _rows.GetAsync<WorkforceTimeEntry>(ctx.DepartmentId, entryId);
				if (row == null || !Same(row.TimecardId, card.Id)) throw Fail(404, "EntryNotFound");
				if (row.IsExcluded == excluded) return;
				// A payout line pays a leave bank debit: removing it reverses the debit in this transaction (a pay setup manager's change, as the
				// payout was), so the hours are not taken from the bank without being paid. A reversed payout is not put back (post a new one).
				if (row.Source == (int)TimeEntrySources.Payout)
				{
					if (!ctx.HoldsManagePay) throw Fail(403, "PermissionRequired");
					await ReversePayoutDebitAsync(ctx, row, excluded);
				}
				var revision = row.Revision;
				row.IsExcluded = excluded;
				Stamp(row, ctx.UserId, revision);
				if (!await _rows.UpdateAsync(row, revision)) throw Fail(409, "Conflict");
				await EventAsync(ctx.Actor, card, excluded ? TimecardEventKinds.EntryRemoved : TimecardEventKinds.EntryChanged, ctx.UserId, entryId: row.Id, note: note);
				await AuditLineEditAsync(ctx, card, row, excluded ? "Removed" : "Restored");
				await SaveRepricedAsync(ctx, card, after);
			});

		/// <summary>
		/// The leave bank side of excluding (or restoring) a payout line, in the caller's transaction. Excluding reverses the line's debit
		/// ("payout:{debit}") unless it is reversed already, with an audit record; restoring is refused once the debit is reversed (409 PayoutReversed),
		/// since the line would pay hours the bank no longer gave up. A line whose debit is missing changes the card only.
		/// </summary>
		private async Task ReversePayoutDebitAsync(Ctx ctx, WorkforceTimeEntry row, bool excluding)
		{
			const string prefix = "payout:";
			var debitId = row.SourceRef != null && row.SourceRef.StartsWith(prefix, StringComparison.Ordinal) ? row.SourceRef.Substring(prefix.Length) : null;
			if (string.IsNullOrWhiteSpace(debitId)) return;
			var ledger = await LedgerAsync(ctx.DepartmentId, row.UserId);
			var debit = ledger.FirstOrDefault(e => Same(e.Id, debitId) && e.Kind == (int)AccrualEntryKinds.Payout);
			if (debit == null) return;
			var reversed = ledger.Any(e => Same(e.ReversesEntryId, debit.Id));
			if (!excluding)
			{
				if (reversed) throw Fail(409, "PayoutReversed");
				return;
			}
			if (reversed) return;
			var reversal = new WorkforceAccrualEntry
			{
				Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = Now, CreatedBy = ctx.UserId, BankId = debit.BankId, UserId = debit.UserId, Kind = (int)AccrualEntryKinds.Reversal,
				Hours = -debit.Hours, EffectiveOn = debit.EffectiveOn, SourceKind = (int)AccrualSourceKinds.Manual, SourceRef = $"rev:{debit.Id}", ReversesEntryId = debit.Id
			};
			await _rows.InsertAsync(reversal);
			await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforceAccrualAdjusted, reversal.Id,
				new { debit.UserId, debit.BankId, Kind = AccrualEntryKinds.Reversal.ToString(), reversal.Hours, reversal.EffectiveOn, ReversesEntryId = debit.Id, TimeEntryId = row.Id });
		}

		public Task<WorkforceTimecardDetailView> SetCompElectionAsync(WorkforcePayActor actor, string timecardId, decimal hours) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				RequireNotHeldByChain(card);
				if (!await CanEditAsync(ctx, card)) throw Fail(403, "PermissionRequired");
				var setup = await SetupAsync(ctx.DepartmentId);
				var ruleSet = setup.RuleSets.FirstOrDefault(r => Same(r.Id, card.RuleSetId));
				if (!PayRuleJson.Parse(ruleSet?.RulesJson).Any(r => r.Enabled && r.Kind == (int)PayRuleKinds.CompTime)) throw Fail(409, "CompTimeUnavailable");
				if (hours < 0 || hours > card.OvertimeHours + card.DoubleTimeHours + card.CompEarnedHours) throw Fail(400, "InvalidInput");
				card.CompElectionHours = Round(hours);
				await EventAsync(ctx.Actor, card, TimecardEventKinds.CompElected, ctx.UserId, note: card.CompElectionHours.ToString("0.##", CultureInfo.InvariantCulture));
				await SaveRepricedAsync(ctx, card, after);
			});

		public Task<WorkforceTimecardDetailView> OverrideFindingAsync(WorkforcePayActor actor, string timecardId, string findingKey, string reason) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (!await IsApproverOfAsync(ctx, card)) throw Fail(403, "PermissionRequired");
				if (card.State != (int)TimecardStates.Open && card.State != (int)TimecardStates.Submitted) throw Fail(409, "TimecardNotOpen");
				var note = Text(reason, MaxText, true);
				var findings = Decode<List<PayFinding>>(card.FindingsJson) ?? new List<PayFinding>();
				var finding = findings.FirstOrDefault(f => string.Equals(f.Key, findingKey, StringComparison.Ordinal));
				if (finding == null) throw Fail(404, "FindingNotFound");
				// A finding whose line would be paid wrongly (a rate in another currency) is corrected, not overridden.
				if (!finding.Overridable) throw Fail(409, "FindingNeedsCorrection");
				if (finding.Overridden) return;
				finding.Overridden = true; finding.OverriddenByUserId = ctx.UserId; finding.OverriddenOn = Now;
				var revision = card.Revision;
				card.FindingsJson = JsonConvert.SerializeObject(findings);
				card.BlockingCount = findings.Count(f => f.Blocks);
				Stamp(card, ctx.UserId, revision);
				if (!await _rows.UpdateAsync(card, revision)) throw Fail(409, "Conflict");
				await EventAsync(ctx.Actor, card, TimecardEventKinds.FindingOverridden, ctx.UserId, note: note);
				await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforceTimecardDecided, card.Id, new { card.Id, card.UserId, Override = finding.Key, finding.RuleKind, finding.Code });
			});

		/// <summary>The §12.3 audit type of a card transition (the member's own submit is not audited; the card's events record it).</summary>
		internal static AuditLogTypes TransitionAuditType(TimecardEventKinds kind) => kind switch
		{
			TimecardEventKinds.Approved => AuditLogTypes.WorkforceTimecardApproved,
			TimecardEventKinds.Returned => AuditLogTypes.WorkforceTimecardReturned,
			TimecardEventKinds.Locked => AuditLogTypes.WorkforceTimecardLocked,
			TimecardEventKinds.Reopened => AuditLogTypes.WorkforceTimecardReopened,
			_ => AuditLogTypes.WorkforceTimecardDecided
		};

		private async Task TransitionAsync(Ctx ctx, WorkforceTimecard card, int revision, TimecardStates to, TimecardEventKinds kind, TimecardWorkflowChanges change, string note,
			List<Func<Task>> after, Action<WorkforceTimecard> apply = null, bool workload = false)
		{
			if (revision > 0 && revision != card.Revision) throw Fail(409, "Conflict");
			var from = card.State;
			var expected = card.Revision;
			card.State = (int)to;
			apply?.Invoke(card);
			Stamp(card, ctx.UserId, expected);
			if (!await _rows.UpdateAsync(card, expected)) throw Fail(409, "Conflict");
			// A chain decision has no member grant: its note is sealed through the workload lane.
			await EventAsync(workload ? null : ctx.Actor, card, kind, ctx.UserId, from, (int)to, note: note);
			if (kind != TimecardEventKinds.Submitted)
				await AuditAsync(ctx.Actor, ctx.DepartmentId, TransitionAuditType(kind), card.Id,
					new { card.Id, card.UserId, From = ((TimecardStates)from).ToString(), To = to.ToString(), card.PeriodStart, card.PeriodEnd, card.TotalHours, card.RegularHours, card.OvertimeHours });
			var snapshot = card;
			after.Add(async () => Publish(ctx.Access, Workflow(snapshot, change, ctx.UserId, await GroupIdOfAsync(snapshot.DepartmentId, snapshot.UserId))));
		}

		/// <summary>What a member or approver reviewed on an Open card: its lines, findings and totals. The lines are compared on what they pay
		/// (the Business Ops copy facts priced with them are left out, so a card priced before they were kept does not read as changed); the money
		/// is compared on its own (<see cref="SameMoney"/>).</summary>
		private static string ReviewedFingerprint(WorkforceTimecard card)
		{
			var lines = Decode<List<PayLine>>(card.PayLinesJson);
			var linesJson = card.PayLinesJson ?? string.Empty;
			if (lines != null)
			{
				foreach (var line in lines) { line.Paid = null; line.HoursType = null; }
				linesJson = JsonConvert.SerializeObject(lines);
			}
			return string.Join("\u001f", linesJson, card.FindingsJson ?? string.Empty, card.TotalHours.ToString(CultureInfo.InvariantCulture), card.BlockingCount.ToString(CultureInfo.InvariantCulture));
		}

		/// <summary>The money a card showed when it was reviewed (its Content decrypted through the workload lane, on a copy so the card keeps its
		/// sealed value). Null when it cannot be read: the freeze then fails as retryable (503 ReviewedPayUnreadable) rather than skip the comparison.</summary>
		private async Task<TimecardContent> ReviewedMoneyAsync(WorkforceTimecard card)
		{
			if (string.IsNullOrEmpty(card.Content)) return new TimecardContent();
			var copy = new WorkforceTimecard { Id = card.Id, DepartmentId = card.DepartmentId, UserId = card.UserId, Content = card.Content };
			if (!await RevealForWorkloadAsync(card.DepartmentId, new[] { copy }) || string.IsNullOrEmpty(copy.Content))
			{
				Framework.Logging.LogError($"The reviewed money of timecard {card.Id} could not be read; the card is not frozen until it can be compared.");
				return null;
			}
			return Decode<TimecardContent>(copy.Content) ?? new TimecardContent();
		}

		/// <summary>Whether two calculations are the same (decoded values, never ciphertext): currency, the estimate, and each line's rate and
		/// estimated cost.</summary>
		private static bool SameMoney(TimecardContent a, TimecardContent b)
		{
			var x = a?.Money; var y = b?.Money;
			if (x == null || y == null) return x == null && y == null;
			if (!string.Equals(x.Currency, y.Currency, StringComparison.OrdinalIgnoreCase) || x.EstimatedLaborCost != y.EstimatedLaborCost)
				return false;
			var left = (a.Lines ?? new List<TimecardLineMoney>()).OrderBy(l => l.Index).ToList();
			var right = (b.Lines ?? new List<TimecardLineMoney>()).OrderBy(l => l.Index).ToList();
			if (left.Count != right.Count) return false;
			for (var i = 0; i < left.Count; i++)
				if (left[i].Index != right[i].Index || left[i].Rate != right[i].Rate || left[i].Amount != right[i].Amount) return false;
			return true;
		}

		/// <summary>
		/// Before an Open card is frozen (submit, direct approval): checks the caller's revision, then rebuilds the card from its sources under the
		/// department lock (a punch recorded since the last rebuild does not move the card's revision) and saves it. True when the rebuild changed
		/// what was reviewed: the caller then lets the rebuilt card commit without the transition and answers 409 TimecardChanged, so the card is
		/// reviewed again before it is frozen.
		/// </summary>
		private async Task<bool> RebuiltBeforeFreezeAsync(Ctx ctx, WorkforceTimecard card, int revision, List<Func<Task>> after)
		{
			if (card.State != (int)TimecardStates.Open) return false;
			if (revision > 0 && revision != card.Revision) throw Fail(409, "Conflict");
			var book = await BookAsync(ctx.DepartmentId, ctx.Access, ctx.Department);
			var reviewed = ReviewedFingerprint(card);
			// A rate change moves the money without moving the lines, findings or hours: the money reviewed is compared too. When the reviewed
			// amounts cannot be read the comparison cannot be made, so the card is not frozen on its fingerprint alone: the command fails before
			// anything is written (retryable) and the card stays open.
			var reviewedMoney = await ReviewedMoneyAsync(card);
			if (reviewedMoney == null) throw Fail(503, "ReviewedPayUnreadable");
			var before = card.BlockingCount;
			var expected = card.Revision;
			var money = await RecalculateAsync(book, card, ctx.UserId, true);
			Stamp(card, ctx.UserId, expected);
			if (!await _rows.UpdateAsync(card, expected)) throw Fail(409, "Conflict");
			if (before == 0 && card.BlockingCount > 0) PublishFlagged(ctx.Access, card, ctx.UserId, after);
			return !string.Equals(reviewed, ReviewedFingerprint(card), StringComparison.Ordinal) || !SameMoney(reviewedMoney, money);
		}

		public async Task<WorkforceTimecardDetailView> SubmitTimecardAsync(WorkforcePayActor actor, string timecardId, int revision)
		{
			var changed = false;
			var view = await CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (!Same(card.UserId, ctx.UserId)) throw Fail(403, "PermissionRequired");
				if (card.State != (int)TimecardStates.Open) throw Fail(409, "TimecardNotOpen");
				changed = await RebuiltBeforeFreezeAsync(ctx, card, revision, after);
				if (changed) return;
				await TransitionAsync(ctx, card, 0, TimecardStates.Submitted, TimecardEventKinds.Submitted, TimecardWorkflowChanges.Submitted, null, after,
					c => { c.SubmittedOn = Now; c.SubmittedByUserId = ctx.UserId; c.ApprovalRequestId = null; });
			});
			if (changed) throw Fail(409, "TimecardChanged");
			// The department's approval chain for timecards decides the submitted card (§12.4 rule 5). A submission the chain did not take stays
			// submitted and unlinked; the sweep sends it again.
			if (await UsesChainAsync(actor.DepartmentId) && await SendToChainAsync(actor.DepartmentId, timecardId, actor.UserId))
				return await GetTimecardAsync(actor, timecardId);
			return view;
		}

		public async Task<WorkforceTimecardDetailView> ApproveTimecardAsync(WorkforcePayActor actor, string timecardId, int revision)
		{
			var changed = false;
			// Read outside the pay transaction: while the department routes timecards through its approval chain, the chain approves them.
			var usesChain = actor != null && await UsesChainAsync(actor.DepartmentId);
			var view = await CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (!await IsApproverOfAsync(ctx, card)) throw Fail(403, "PermissionRequired");
				if (card.State != (int)TimecardStates.Open && card.State != (int)TimecardStates.Submitted) throw Fail(409, "TimecardNotOpen");
				if (usesChain || HeldByChain(card)) throw Fail(409, "ApprovalChainDecides");
				if (revision > 0 && revision != card.Revision) throw Fail(409, "Conflict");
				if (ApproverHasLines(ctx, await _rows.ListAsync<WorkforceTimecardEvent>(ctx.DepartmentId, new { TimecardId = card.Id }, 0, 5000)))
					throw Fail(403, "ApproverHasLines");
				// A direct approval of an Open card first rebuilds it; a Submitted card is the one the member submitted.
				changed = await RebuiltBeforeFreezeAsync(ctx, card, revision, after);
				if (changed) return;
				if (card.BlockingCount > 0) throw Fail(409, "FindingsBlockApproval");
				await TransitionAsync(ctx, card, 0, TimecardStates.Approved, TimecardEventKinds.Approved, TimecardWorkflowChanges.Approved, null, after,
					c => { c.ApprovedOn = Now; c.ApprovedByUserId = ctx.UserId; });
			});
			if (changed) throw Fail(409, "TimecardChanged");
			return view;
		}

		public Task<WorkforceTimecardDetailView> ReturnTimecardAsync(WorkforcePayActor actor, string timecardId, string reason, int revision) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (!await IsApproverOfAsync(ctx, card)) throw Fail(403, "PermissionRequired");
				if (card.State != (int)TimecardStates.Submitted && card.State != (int)TimecardStates.Approved) throw Fail(409, "TimecardNotSubmitted");
				var note = Text(reason, MaxText, true);
				// A card the chain holds is taken back from it: its pending request is withdrawn once the return commits.
				var chainRequest = card.State == (int)TimecardStates.Submitted ? card.ApprovalRequestId : null;
				await TransitionAsync(ctx, card, revision, TimecardStates.Open, TimecardEventKinds.Returned, TimecardWorkflowChanges.Returned, note, after,
					c => { c.ApprovedOn = null; c.ApprovedByUserId = null; c.ApprovalRequestId = null; });
				if (chainRequest.HasValue) after.Add(() => WithdrawChainAsync(ctx.DepartmentId, chainRequest.Value));
			});

		public async Task<int> LockPeriodAsync(WorkforcePayActor actor, string payCalendarId, DateTime periodDate)
		{
			var ctx = await WriteGateAsync(actor);
			RequireSeat(ctx);
			if (!ctx.HoldsExport) throw Fail(403, "PermissionRequired");
			var setup = await SetupAsync(ctx.DepartmentId);
			var calendar = (string.IsNullOrWhiteSpace(payCalendarId) ? null : setup.Calendars.FirstOrDefault(c => Same(c.Id, payCalendarId))) ?? setup.DefaultCalendar;
			if (calendar == null) throw Fail(404, "CalendarNotFound");
			var period = PayPeriodCalculator.For(calendar, periodDate.Date);
			var book = await BookAsync(ctx.DepartmentId, ctx.Access, ctx.Department, setup);
			var candidates = (await _rows.ListAsync<WorkforceTimecard>(ctx.DepartmentId, new { PayCalendarId = calendar.Id, PeriodStart = period.Start, State = (int)TimecardStates.Approved }, 0, 5000)).Select(c => c.Id).ToList();
			var locked = 0;
			foreach (var id in candidates)
			{
				var done = await WriteAsync(ctx.DepartmentId, async after =>
				{
					var card = await _rows.GetAsync<WorkforceTimecard>(ctx.DepartmentId, id);
					if (card == null || card.State != (int)TimecardStates.Approved) return false;
					await TransitionAsync(ctx, card, 0, TimecardStates.Locked, TimecardEventKinds.Locked, TimecardWorkflowChanges.Locked, null, after,
						c => { c.LockedOn = Now; c.LockedByUserId = ctx.UserId; });
					// The ledger key is this lock's own card revision: a retry of the lock posts nothing twice, and a later lock (after a reopen,
					// however soon) posts afresh.
					var posted = await PostTimecardLedgerAsync(book, card, "r" + card.Revision.ToString(CultureInfo.InvariantCulture), ctx.UserId);
					PublishAccrualPosted(ctx.Access, ctx.DepartmentId, card.UserId, card.Id, ctx.UserId, posted, after);
					await QueueBusinessOpsSyncAsync(card, ctx.UserId, after);
					return true;
				});
				if (done) locked++;
			}
			return locked;
		}

		public Task<WorkforceTimecardDetailView> ReopenTimecardAsync(WorkforcePayActor actor, string timecardId, string reason) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (!ctx.HoldsExport) throw Fail(403, "PermissionRequired");
				if (card.State == (int)TimecardStates.Exported) throw Fail(409, "TimecardExported");
				if (card.State != (int)TimecardStates.Locked) throw Fail(409, "TimecardNotLocked");
				var note = Text(reason, MaxText, true);
				await ReverseTimecardLedgerAsync(card, ctx.UserId);
				await TransitionAsync(ctx, card, 0, TimecardStates.Open, TimecardEventKinds.Reopened, TimecardWorkflowChanges.Reopened, note, after,
					c => { c.LockedOn = null; c.LockedByUserId = null; c.ApprovedOn = null; c.ApprovedByUserId = null; });
				await QueueBusinessOpsSyncAsync(card, ctx.UserId, after);
			});

		// ---------------------------------------------------------------- Business Ops costing (no double entry)

		/// <summary>
		/// The Business Ops copy of a card's paid hours: one work entry per day and hours type (split at 24 hours), keyed
		/// "{timecard}:{yyyyMMdd}:{type}[:n]" under source "workforce-pro". The copy carries hours only; none of Business Ops' pricing paths read
		/// these rows (field cost prices work entries by call or deployment, which the copy never sets), so it is never the pay record.
		/// </summary>
		/// <summary>
		/// The Business Ops copy of a frozen card (shifts plan §4.13 export fact row): one work entry per timecard line, date and hours type,
		/// carrying the line's id (TimecardLineId) and shift day, so field costing and pay data read the same facts as the card. Keyed
		/// "{card}:{line}:{yyyyMMdd}:{type}" (pieces of more than 24 hours split ":1", ":2"); copies written before M0458 (keyed by date and type
		/// only) are zeroed by the sync as stale and replaced by these. Pay lines with no line id (none today) share the "-" key.
		/// </summary>
		private static List<WorkforceWorkEntry> BusinessOpsCopy(Setup setup, WorkforceTimecard card, IReadOnlyDictionary<string, WorkforceTimeEntry> entries = null)
		{
			var codes = setup.CodesById;
			var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
			var buckets = lines.Where(l => l.Hours > 0 && l.Kind != (int)PayLineKinds.Premium)
				.Select(l =>
				{
					// The facts the line was priced (and approved) with; a line priced before they were kept falls back to its code as it is now.
					codes.TryGetValue(l.PayCodeId ?? string.Empty, out var code);
					var now = CopyFacts(code, l.Kind);
					var type = l.HoursType.HasValue && Enum.IsDefined(typeof(Resgrid.Model.Workforce.PayCodes), l.HoursType.Value) ? (Resgrid.Model.Workforce.PayCodes)l.HoursType.Value : now.Type;
					return (Line: string.IsNullOrWhiteSpace(l.EntryId) ? null : l.EntryId, Date: l.Date.Date, Type: type, Hours: l.Hours, Paid: l.Paid ?? now.Paid);
				})
				.Where(b => b.Paid)
				.GroupBy(b => (b.Line, b.Date, b.Type))
				.OrderBy(g => g.Key.Date).ThenBy(g => g.Key.Line ?? string.Empty, StringComparer.Ordinal).ThenBy(g => g.Key.Type)
				.ToList();
			var copy = new List<WorkforceWorkEntry>();
			foreach (var bucket in buckets)
			{
				WorkforceTimeEntry entry = null;
				if (bucket.Key.Line != null) entries?.TryGetValue(bucket.Key.Line, out entry);
				var remaining = Round(bucket.Sum(b => b.Hours));
				for (var part = 0; remaining > 0; part++)
				{
					var hours = Math.Min(24m, remaining);
					copy.Add(new WorkforceWorkEntry
					{
						WorkDate = bucket.Key.Date, Hours = hours, HoursType = (int)bucket.Key.Type, IsApproved = true, TimecardLineId = bucket.Key.Line, ShiftDayId = entry?.ShiftDayId,
						CallId = entry?.CallId,
						ExternalId = $"{card.Id}:{bucket.Key.Line ?? "-"}:{bucket.Key.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:{(int)bucket.Key.Type}"
							+ (part == 0 ? string.Empty : ":" + part.ToString(CultureInfo.InvariantCulture))
					});
					remaining -= hours;
				}
			}
			return copy;
		}

		/// <summary>
		/// Records, in the lock's or reopen's own transaction, that the card's Business Ops copy must be brought to the card: a domain event
		/// outbox row (<see cref="WorkforcePayOutboxListener"/>), dispatched once the transaction commits and, when that dispatch does not happen
		/// or the sync throws, again by the outbox sweep with backoff, up to DomainEventOutboxService.MaximumAttempts deliveries (then the row is
		/// parked as Failed, and the copy waits for the card's next lock or reopen).
		/// </summary>
		private async Task QueueBusinessOpsSyncAsync(WorkforceTimecard card, string actorUserId, List<Func<Task>> after)
		{
			var entry = await _outbox.EnqueueAsync(card.DepartmentId, WorkforcePayOutboxListener.ProducerSubsystem, new DomainEventEnvelope
			{
				EventName = WorkforcePayOutboxListener.BusinessOpsSyncEventName, AggregateType = WorkforcePayOutboxListener.TimecardAggregateType, AggregateId = card.Id,
				AggregateVersion = card.Revision, Payload = new WorkforcePayOutboxListener.SyncPayload { TimecardId = card.Id, ActorUserId = actorUserId },
				OriginClient = RmsOriginClient.System, OccurredOn = Now
			}, CancellationToken.None);
			if (entry != null) after.Add(() => _outbox.DispatchAfterCommitAsync(new[] { entry.DomainEventOutboxId }, CancellationToken.None));
		}

		public async Task SyncBusinessOpsCopyAsync(int departmentId, string timecardId, string actorUserId = null)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(timecardId)) return;
			// A confirmed denial ends the sync; a check that could not be evaluated throws, so the outbox retries rather than dropping the sync.
			if (!await _businessOps.Value.CanUseWorkforceOrThrowAsync(departmentId)) return;
			await SyncBusinessOpsHoursAsync(departmentId, await SetupAsync(departmentId), timecardId.Trim(), actorUserId);
		}

		/// <summary>
		/// Brings a card's Business Ops copy to the card as it stands now: a Locked or Exported card's paid hours approved, and every other copy row
		/// of the card (found by the card's key, never by classifying the lines again against today's pay codes) zeroed and unapproved. Run from
		/// the outbox after a lock or reopen commits (and retried by it, up to its attempt cap); runs in its own transaction under the department lock
		/// and reads the card afresh, so the copy always ends at the card's latest state, whatever order the syncs of a lock and a reopen run in.
		/// Throws on failure, so the outbox retries.
		/// </summary>
		private async Task SyncBusinessOpsHoursAsync(int departmentId, Setup setup, string timecardId, string actorUserId)
		{
			await WriteAsync(departmentId, async after =>
			{
				var card = await _rows.GetAsync<WorkforceTimecard>(departmentId, timecardId);
				if (card == null) return false;
				var frozen = card.State == (int)TimecardStates.Locked || card.State == (int)TimecardStates.Exported;
				var lineRows = frozen
					? (await _rows.ListAsync<WorkforceTimeEntry>(departmentId, new { TimecardId = card.Id }, 0, 5000)).Where(e => e.Id != null)
						.GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase)
					: null;
				var desired = frozen ? BusinessOpsCopy(setup, card, lineRows) : new List<WorkforceWorkEntry>();
				var actor = actorUserId ?? SystemUserId;
				var worker = await _workforce.Value.GetOrCreateWorkerForUserAsync(departmentId, card.UserId, actor);
				if (worker == null) return false;
				var prefix = card.Id + ":";
				var existing = ((await _workforce.Value.GetWorkEntriesForWorkerAsync(departmentId, worker.WorkforceWorkerId, card.PeriodStart.Date.AddDays(-1), card.PeriodEnd.Date.AddDays(1)))
						?? new List<WorkforceWorkEntry>())
					.Where(e => string.Equals(e.ExternalSource, BusinessOpsSource, StringComparison.Ordinal) && e.ExternalId != null && e.ExternalId.StartsWith(prefix, StringComparison.Ordinal))
					.GroupBy(e => e.ExternalId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
				foreach (var stale in existing.Values.Where(e => desired.All(d => !string.Equals(d.ExternalId, e.ExternalId, StringComparison.Ordinal))))
					desired.Add(new WorkforceWorkEntry
					{
						WorkDate = stale.WorkDate.Date, Hours = 0m, HoursType = stale.HoursType, IsApproved = false, ExternalId = stale.ExternalId, TimecardLineId = stale.TimecardLineId,
						ShiftDayId = stale.ShiftDayId, CallId = stale.CallId
					});
				foreach (var row in desired)
				{
					if (existing.TryGetValue(row.ExternalId, out var have) && have.WorkDate.Date == row.WorkDate.Date && Money2(have.Hours) == Money2(row.Hours) && have.HoursType == row.HoursType
						&& have.IsApproved == row.IsApproved && string.Equals(have.TimecardLineId, row.TimecardLineId, StringComparison.OrdinalIgnoreCase) && have.ShiftDayId == row.ShiftDayId
						&& have.CallId == row.CallId)
						continue;
					row.DepartmentId = departmentId; row.WorkforceWorkerId = worker.WorkforceWorkerId; row.ExternalSource = BusinessOpsSource;
					await _workforce.Value.SaveWorkEntryAsync(row, actor, null, null);
				}
				return true;
			});
		}
	}
}
