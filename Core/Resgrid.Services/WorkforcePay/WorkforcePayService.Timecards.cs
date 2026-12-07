using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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

		/// <summary>The private Content of a timecard: the money as calculated (frozen once the card leaves Open), per pay line by index.</summary>
		private sealed class TimecardContent
		{
			public WorkforceTimecardMoney Money { get; set; }
			public List<TimecardLineMoney> Lines { get; set; } = new List<TimecardLineMoney>();
		}

		private sealed class TimecardLineMoney
		{
			public int Index { get; set; }
			public decimal? Rate { get; set; }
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
						if (string.IsNullOrWhiteSpace(uid) || !period.Contains(entry.Staffing?.Start ?? entry.Start)) continue;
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

		/// <summary>The member's punches in force with a punched time in the window. Corrections are resolved over every punch read before the
		/// window filter, so a punch moved out of (or into) the window replaces its original instead of leaving it to pair.</summary>
		private async Task<List<WorkforceTimePunch>> PunchesAsync(Book book, string userId, DateTime fromLocal, DateTime toLocalExclusive)
		{
			var rows = EffectivePunches(await _rows.ListAsync<WorkforceTimePunch>(book.DepartmentId, new { UserId = userId }, 0, 2000, true));
			return rows.Where(p => { var local = book.ToLocal(p.PunchedOn); return local >= fromLocal && local < toLocalExclusive; }).ToList();
		}

		/// <summary>Punches still in force: not a void marker and not replaced or voided by a later correction; oldest first.</summary>
		private static List<WorkforceTimePunch> EffectivePunches(IEnumerable<WorkforceTimePunch> punches)
		{
			var all = (punches ?? Enumerable.Empty<WorkforceTimePunch>()).ToList();
			var replaced = new HashSet<string>(all.Where(p => !string.IsNullOrWhiteSpace(p.ReplacesPunchId)).Select(p => p.ReplacesPunchId), StringComparer.OrdinalIgnoreCase);
			return all.Where(p => !p.IsVoid && !replaced.Contains(p.Id)).OrderBy(p => p.PunchedOn).ThenBy(p => p.CreatedOn).ToList();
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
		/// member traded away is a TradeCredit line (paid as if worked, never matched to punches). Pure apart from the inputs; <paramref name="notes"/>
		/// collects missing-punch findings.
		/// </summary>
		private List<WorkforceTimeEntry> DesiredEntries(Book book, WorkforceTimecard card, PayPeriod period, WorkforcePayRuleSet ruleSet, List<PayRuleDefinition> rules,
			List<OnShiftHoursEntry> roster, List<TimeOffRequest> timeOff, List<WorkforceTimePunch> punches, List<PayFinding> notes, List<OnShiftHoursEntry> tradedAway = null)
		{
			var desired = new List<WorkforceTimeEntry>();
			var mode = (TimeClockModes)(ruleSet?.TimeClockMode ?? (int)TimeClockModes.RosterOnly);
			var offs = timeOff.Where(r => Same(r.UserId, card.UserId))
				.Select(r => (Request: r, Start: book.ToLocal(r.StartsOnUtc), End: book.ToLocal(r.EndsOnUtc))).Where(o => o.End > o.Start).ToList();

			// Slots keep local times (work dates, punch matching) and UTC times: leave is measured against roster hours in elapsed (UTC) time, so a
			// daylight-saving day removes and pays the same hours.
			var slots = new List<(string Ref, DateTime Start, DateTime End, DateTime WorkDate, DateTime StartUtc, DateTime EndUtc)>();
			if (mode != TimeClockModes.PunchesOnly)
			{
				foreach (var shift in roster.Where(e => e.End > e.Start).OrderBy(e => e.Start))
				{
					var staffing = shift.Staffing;
					var occurrence = staffing?.ShiftDayId?.ToString(CultureInfo.InvariantCulture) ?? staffing?.WorkshiftDayId ?? "x";
					var source = staffing?.ShiftId?.ToString(CultureInfo.InvariantCulture) ?? staffing?.WorkshiftId ?? "x";
					var reference = $"roster:{source}:{occurrence}:{shift.Start.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}";
					var workDate = (staffing?.Start ?? shift.Start).Date;
					var startUtc = book.ToUtc(shift.Start);
					var endUtc = book.ToUtc(shift.End);
					slots.Add((reference, shift.Start, shift.End, workDate, startUtc, endUtc));
					var hours = Round((decimal)(endUtc - startUtc).TotalHours);
					var off = Round((decimal)Math.Min((double)hours, offs.Sum(o => Overlap(startUtc, endUtc, o.Request.StartsOnUtc, o.Request.EndsOnUtc))));
					var paid = hours - off;
					if (paid <= 0.01m) continue;
					// Worked for someone else in a trade: the reference stays the slot's, so a line already built keeps its id and only its source moves.
					desired.Add(new WorkforceTimeEntry
					{
						WorkDate = workDate, StartsOnUtc = startUtc, EndsOnUtc = endUtc, Hours = paid,
						Source = (int)(shift.IsTrade ? TimeEntrySources.TradeWorked : TimeEntrySources.Roster), SourceRef = reference, IsSystem = true,
						ShiftId = staffing?.ShiftId
					});
				}

				// Traded away under the "scheduled" mode: the scheduled member is paid as if they worked the slot (less their own approved leave).
				// Not a slot for punches or leave pay: the member was not there.
				if (TradedTimeModes.CreditsScheduledMember(rules))
				{
					foreach (var shift in (tradedAway ?? new List<OnShiftHoursEntry>()).Where(e => e.End > e.Start).OrderBy(e => e.Start))
					{
						var staffing = shift.Staffing;
						var occurrence = staffing?.ShiftDayId?.ToString(CultureInfo.InvariantCulture) ?? staffing?.WorkshiftDayId ?? "x";
						var source = staffing?.ShiftId?.ToString(CultureInfo.InvariantCulture) ?? staffing?.WorkshiftId ?? "x";
						var trade = shift.ShiftSignupTradeId?.ToString(CultureInfo.InvariantCulture) ?? "x";
						var reference = $"trade:{trade}:{source}:{occurrence}:{shift.Start.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture)}";
						var startUtc = book.ToUtc(shift.Start);
						var endUtc = book.ToUtc(shift.End);
						var hours = Round((decimal)(endUtc - startUtc).TotalHours);
						var off = Round((decimal)Math.Min((double)hours, offs.Sum(o => Overlap(startUtc, endUtc, o.Request.StartsOnUtc, o.Request.EndsOnUtc))));
						var credited = hours - off;
						if (credited <= 0.01m) continue;
						desired.Add(new WorkforceTimeEntry
						{
							WorkDate = (staffing?.Start ?? shift.Start).Date, StartsOnUtc = startUtc, EndsOnUtc = endUtc, Hours = credited,
							Source = (int)TimeEntrySources.TradeCredit, SourceRef = reference, IsSystem = true, ShiftId = staffing?.ShiftId
						});
					}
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

			var (pairs, open) = PairPunches(EffectivePunches(punches));
			foreach (var stale in open.Where(p => Now - p.PunchedOn > OpenPunchLimit && period.Contains(book.ToLocal(p.PunchedOn))))
				notes.Add(new PayFinding
				{
					Key = $"{MissingPunch}:{stale.Id}", Code = MissingPunch, Severity = (int)PayRuleSeverities.Warn, Date = book.ToLocal(stale.PunchedOn).Date,
					RuleSetVersion = ruleSet?.Version ?? 0, Label = "Clocked in without clocking out"
				});
			if (mode == TimeClockModes.RosterOnly) return desired;

			var rounding = rules.FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.Rounding);
			DateTime Rounded(DateTime local) => rounding?.Minutes > 0 ? TimecardPayEngine.RoundPunch(local, rounding.Minutes.Value, rounding.Mode) : local;
			var holdoverCode = SystemCodeId(book.Setup, "holdover");
			foreach (var pair in pairs)
			{
				var start = Rounded(book.ToLocal(pair.Start));
				var end = Rounded(book.ToLocal(pair.End));
				if (end <= start || !period.Contains(start)) continue;
				var covering = slots.Where(s => Overlap(s.Start, s.End, start, end) > 0).ToList();
				if (mode == TimeClockModes.PunchesOnly || covering.Count == 0)
				{
					desired.Add(Punched(book, start, end, null, TimeEntrySources.TimeClock, $"punch:{pair.In.Id}"));
					continue;
				}
				// Holdover is only the punched time no rostered slot covers: before the first, after the last, and between split slots.
				var firstStart = covering.Min(s => s.Start);
				var lastEnd = covering.Max(s => s.End);
				foreach (var gap in PunchCoverage.Uncovered(start, end, covering.Select(s => (s.Start, s.End))))
				{
					if ((gap.End - gap.Start).TotalMinutes < 1) continue;
					var part = gap.End <= firstStart ? "early" : gap.Start >= lastEnd ? "late" : "gap" + gap.Start.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
					desired.Add(Punched(book, gap.Start, gap.End, holdoverCode, TimeEntrySources.Holdover, $"holdover:{pair.In.Id}:{part}"));
				}
			}
			return desired;
		}

		private static WorkforceTimeEntry Punched(Book book, DateTime startLocal, DateTime endLocal, string payCodeId, TimeEntrySources source, string reference)
		{
			var startUtc = book.ToUtc(startLocal);
			var endUtc = book.ToUtc(endLocal);
			return new WorkforceTimeEntry
			{
				WorkDate = startLocal.Date, StartsOnUtc = startUtc, EndsOnUtc = endUtc, Hours = Round((decimal)(endUtc - startUtc).TotalHours), PayCodeId = payCodeId,
				Source = (int)source, SourceRef = reference, IsSystem = true
			};
		}

		/// <summary>Brings a card's system lines to <paramref name="desired"/> by SourceRef: unchanged lines stay (with their exclusion and sleep
		/// flags), changed ones update, new ones insert, vanished ones go. Manual lines are never touched.</summary>
		private async Task ReconcileAsync(WorkforceTimecard card, List<WorkforceTimeEntry> existing, List<WorkforceTimeEntry> desired, string actorUserId)
		{
			var current = new Dictionary<string, WorkforceTimeEntry>(StringComparer.Ordinal);
			foreach (var row in existing.Where(e => e.IsSystem))
			{
				if (row.SourceRef != null && !current.ContainsKey(row.SourceRef)) current[row.SourceRef] = row;
				else await _rows.DeleteAsync<WorkforceTimeEntry>(card.DepartmentId, row.Id);
			}
			foreach (var want in desired.GroupBy(d => d.SourceRef, StringComparer.Ordinal).Select(g => g.First()))
			{
				if (current.Remove(want.SourceRef, out var have))
				{
					if (have.WorkDate.Date == want.WorkDate.Date && have.StartsOnUtc == want.StartsOnUtc && have.EndsOnUtc == want.EndsOnUtc && have.Hours == want.Hours
						&& SameCode(have.PayCodeId, want.PayCodeId) && have.Source == want.Source)
						continue;
					var revision = have.Revision;
					have.WorkDate = want.WorkDate.Date; have.StartsOnUtc = want.StartsOnUtc; have.EndsOnUtc = want.EndsOnUtc; have.Hours = want.Hours; have.PayCodeId = want.PayCodeId;
					have.Source = want.Source; have.ShiftId = want.ShiftId;
					Stamp(have, actorUserId, revision);
					await _rows.UpdateAsync(have, revision);
				}
				else
				{
					want.Id = NewId(); want.DepartmentId = card.DepartmentId; want.TimecardId = card.Id; want.UserId = card.UserId; want.CreatedOn = Now;
					want.CreatedBy = actorUserId; want.WorkDate = want.WorkDate.Date;
					Stamp(want, actorUserId, null);
					await _rows.InsertAsync(want);
				}
			}
			foreach (var stale in current.Values) await _rows.DeleteAsync<WorkforceTimeEntry>(card.DepartmentId, stale.Id);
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
		/// the workload lane) sealed into Content. Mutates <paramref name="card"/>; the caller stamps and updates it in its transaction.
		/// </summary>
		private async Task RecalculateAsync(Book book, WorkforceTimecard card, string actorUserId, bool rebuild)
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
				var desired = DesiredEntries(book, card, period, ruleSet, rules, await RosterAsync(book, period, card.UserId), await TimeOffAsync(book, period), punches, notes,
					await TradedAwayAsync(book, period, card.UserId));
				await ReconcileAsync(card, entries, desired, actorUserId);
				entries = await _rows.ListAsync<WorkforceTimeEntry>(departmentId, new { TimecardId = card.Id }, 0, 5000);
			}
			else notes.AddRange(previous.Where(f => f.Code == MissingPunch));

			var anchor = ruleSet.WorkPeriodAnchor == default ? CalendarFor(book.Setup, ruleSet)?.AnchorDate ?? period.Start : ruleSet.WorkPeriodAnchor;
			var earlier = await EarlierEntriesAsync(departmentId, card, LookbackStart(rules, anchor, ruleSet.WorkPeriodDays, period));
			var compRule = rules.FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.CompTime);
			var compBank = compRule == null ? null : book.Setup.Banks.FirstOrDefault(b => Same(b.Id, compRule.BankId));
			var overridden = previous.Where(f => f.Overridden && f.Key != null).GroupBy(f => f.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
			var input = new PayEngineInput
			{
				Period = period, WorkPeriodAnchor = anchor, WorkPeriodDays = ruleSet.WorkPeriodDays, RuleSetVersion = ruleSet.Version, Rules = rules,
				RegularPayCodeId = ruleSet.RegularPayCodeId, OvertimePayCodeId = ruleSet.OvertimePayCodeId, DoubleTimePayCodeId = ruleSet.DoubleTimePayCodeId,
				PayCodes = book.Setup.PayCodes.ToDictionary(c => c.Id, PayEngineCode.From, StringComparer.OrdinalIgnoreCase),
				Entries = entries.Concat(earlier).Select(e => PayEngineEntry.From(e, book.ToLocal)).ToList(),
				CompElectionHours = card.CompElectionHours,
				// As of the period's end, the date the comp it earns takes effect: a later-dated entry is not part of the balance yet.
				CompBalanceHours = compBank == null ? 0m : AccrualCalculator.Balance((await LedgerAsync(departmentId, card.UserId))
					.Where(e => Same(e.BankId, compBank.Id) && e.EffectiveOn.Date <= card.PeriodEnd.Date)),
				CompCapHours = compBank?.MaxBalanceHours, OverriddenFindingKeys = new HashSet<string>(overridden.Keys, StringComparer.Ordinal)
			};
			var result = TimecardPayEngine.Calculate(input);
			var content = await PriceAsync(book, card, result.Lines, entries, roles, period, ruleSet.Version, notes);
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
		}

		private const string AmountUnreadable = "amount_unreadable";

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
		/// The money of a card's pay lines: hourly codes priced by the Business Ops labor calculator (rate × the code's multiplier, plus pay and
		/// employer components) at the compensation in force on each line's work date, flat codes by units × amount, an entry's amount override
		/// in place of either, comp and unpaid lines at zero. A line whose entry's private amount cannot be read is not silently priced as if it
		/// had none: it raises a blocking finding in <paramref name="notes"/>.
		/// </summary>
		private async Task<TimecardContent> PriceAsync(Book book, WorkforceTimecard card, List<PayLine> lines, List<WorkforceTimeEntry> entries, IReadOnlyCollection<int> roles, PayPeriod period,
			int ruleSetVersion, List<PayFinding> notes)
		{
			var codes = book.Setup.CodesById;
			// One profile prices the whole period when the period start and end resolve the same one; a change inside the period (a raise, a
			// member rate that ended) resolves each work date, so no line is priced at a rate that took effect after it was worked.
			var compensation = await CompensationOnAsync(book.DepartmentId, card.UserId, roles, period.End);
			var atStart = await CompensationOnAsync(book.DepartmentId, card.UserId, roles, period.Start);
			var changed = !string.Equals(compensation?.Profile?.EmployeeCompensationProfileId, atStart?.Profile?.EmployeeCompensationProfileId, StringComparison.OrdinalIgnoreCase);
			var byDate = new Dictionary<DateTime, MemberCompensation>();
			foreach (var date in lines.Where(l => codes.TryGetValue(l.PayCodeId ?? string.Empty, out var c) && c.IsPaid && c.Basis != (int)PayCodeBases.FlatPerUnit && l.Kind != (int)PayLineKinds.Comp)
				.Select(l => l.Date.Date).Distinct())
				byDate[date] = changed || compensation?.Profile != null && !compensation.Profile.Covers(date)
					? await CompensationOnAsync(book.DepartmentId, card.UserId, roles, date)
					: compensation;
			MemberCompensation CompensationFor(DateTime date) => byDate.TryGetValue(date.Date, out var found) ? found : compensation;

			var overrides = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
			var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var priced = entries.Where(e => !string.IsNullOrEmpty(e.Content)).ToList();
			if (priced.Count > 0)
			{
				// A failed workload read blanks the sealed values it could not resolve; those entries' amounts are unknown, not absent.
				await RevealForWorkloadAsync(book.DepartmentId, priced);
				foreach (var entry in priced)
				{
					if (string.IsNullOrEmpty(entry.Content)) { unreadable.Add(entry.Id); continue; }
					var amount = Decode<TimeEntryContent>(entry.Content)?.Amount;
					if (amount.HasValue) overrides[entry.Id] = amount.Value;
				}
			}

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
				else
				{
					var labor = FieldCostCalculator.CalculateLabor(new LaborCostInput
					{
						Work = new LaborWorkQuantity
						{
							WorkDate = line.Date, PayCode = code.CostingPayCode, Hours = line.Hours, Multiplier = code.Multiplier, SourceType = "timecard", SourceId = card.Id
						},
						Profile = lineCompensation.Profile, IsFallback = lineCompensation.IsFallback, AsOf = line.Date, Currency = money.Currency
					});
					rate = Math.Round(labor.BaseRate * labor.Multiplier, 4, MidpointRounding.AwayFromZero);
					amount = labor.PayAmount;
					money.PayComponents += labor.PayComponentAmount;
					money.EmployerCost += labor.EmployerCostAmount;
					if (labor.NeedsReview)
					{
						money.NeedsReview = true;
						foreach (var reason in labor.ReviewReasons) if (!money.ReviewReasons.Contains(reason)) money.ReviewReasons.Add(reason);
					}
				}
				money.GrossPay += amount;
				content.Lines.Add(new TimecardLineMoney { Index = index, Rate = rate, Amount = amount });
			}
			if (missingProfile)
			{
				money.NeedsReview = true;
				if (!money.ReviewReasons.Contains(LaborReviewReasons.NoProfile)) money.ReviewReasons.Insert(0, LaborReviewReasons.NoProfile);
			}
			money.GrossPay = Money2(money.GrossPay); money.PayComponents = Money2(money.PayComponents); money.EmployerCost = Money2(money.EmployerCost);
			money.LoadedCost = Money2(money.GrossPay + money.PayComponents + money.EmployerCost);
			return content;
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

		private async Task<bool> CanEditAsync(Ctx ctx, WorkforceTimecard card)
		{
			if (!ctx.Licensed) return false;
			var own = Same(card.UserId, ctx.UserId);
			if (card.State == (int)TimecardStates.Open && own && ctx.Seated) return true;
			if (card.State != (int)TimecardStates.Open && card.State != (int)TimecardStates.Submitted) return false;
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
			var canEdit = await CanEditAsync(ctx, card);
			var view = new WorkforceTimecardDetailView
			{
				Access = AccessView(ctx), Timecard = card, MemberName = NameOf(names, card.UserId), IsOwn = own, Withheld = withheld,
				RuleSetName = setup.RuleSets.FirstOrDefault(r => Same(r.Id, card.RuleSetId))?.Name, PayCodes = setup.PayCodes.Where(c => !c.IsArchived).ToList(),
				Findings = Decode<List<PayFinding>>(card.FindingsJson) ?? new List<PayFinding>(), Money = money?.Money,
				CanEdit = canEdit,
				CanSubmit = ctx.Licensed && own && ctx.Seated && card.State == (int)TimecardStates.Open,
				CanApprove = ctx.Licensed && ctx.Seated && isApprover && (card.State == (int)TimecardStates.Open || card.State == (int)TimecardStates.Submitted) && card.BlockingCount == 0,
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
					Units = line.Units, EntryId = line.EntryId, Rate = showMoney ? priced?.Rate : null, Amount = showMoney ? priced?.Amount : null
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
			// Gross pay is read under the viewer's own grant, as the card detail reads it; a card it does not open shows no amount.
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
					GrossPay = view.MoneyVisible && card != null && !WorkforceProtectionSeam.IsUnavailable(card.Content) ? Decode<TimecardContent>(card.Content)?.Money?.GrossPay : null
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
				if (!Same(PeriodFor(book, member.UserId, period.Start).Calendar.Id, calendar.Id)) continue;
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
				if (!existingWithheld)
				{
					var amount = ctx.HoldsManagePay ? input.Amount : existing?.Amount;
					row.Content = note == null && !amount.HasValue ? null : Encode(new TimeEntryContent { Note = note, Amount = amount });
					row.IsProtected = false;
					await SealAsync(ctx.Actor, row);
				}
				Stamp(row, ctx.UserId, revision == 0 ? (int?)null : revision);
				if (revision == 0) await _rows.InsertAsync(row);
				else if (!await _rows.UpdateAsync(row, revision)) throw Fail(409, "Conflict");
				await EventAsync(ctx.Actor, card, revision == 0 ? TimecardEventKinds.EntryAdded : TimecardEventKinds.EntryChanged, ctx.UserId, entryId: row.Id, note: note);
				await SaveRepricedAsync(ctx, card, after);
			});

		public Task<WorkforceTimecardDetailView> ExcludeEntryAsync(WorkforcePayActor actor, string timecardId, string entryId, bool excluded, string reason) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (!await CanEditAsync(ctx, card)) throw Fail(403, "PermissionRequired");
				var note = Text(reason, MaxText, excluded);
				var row = string.IsNullOrWhiteSpace(entryId) ? null : await _rows.GetAsync<WorkforceTimeEntry>(ctx.DepartmentId, entryId);
				if (row == null || !Same(row.TimecardId, card.Id)) throw Fail(404, "EntryNotFound");
				if (row.IsExcluded == excluded) return;
				var revision = row.Revision;
				row.IsExcluded = excluded;
				Stamp(row, ctx.UserId, revision);
				if (!await _rows.UpdateAsync(row, revision)) throw Fail(409, "Conflict");
				await EventAsync(ctx.Actor, card, excluded ? TimecardEventKinds.EntryRemoved : TimecardEventKinds.EntryChanged, ctx.UserId, entryId: row.Id, note: note);
				await SaveRepricedAsync(ctx, card, after);
			});

		public Task<WorkforceTimecardDetailView> SetCompElectionAsync(WorkforcePayActor actor, string timecardId, decimal hours) =>
			CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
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

		private async Task TransitionAsync(Ctx ctx, WorkforceTimecard card, int revision, TimecardStates to, TimecardEventKinds kind, TimecardWorkflowChanges change, string note,
			List<Func<Task>> after, Action<WorkforceTimecard> apply = null)
		{
			if (revision > 0 && revision != card.Revision) throw Fail(409, "Conflict");
			var from = card.State;
			var expected = card.Revision;
			card.State = (int)to;
			apply?.Invoke(card);
			Stamp(card, ctx.UserId, expected);
			if (!await _rows.UpdateAsync(card, expected)) throw Fail(409, "Conflict");
			await EventAsync(ctx.Actor, card, kind, ctx.UserId, from, (int)to, note: note);
			if (kind != TimecardEventKinds.Submitted)
				await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforceTimecardDecided, card.Id, new { card.Id, card.UserId, From = ((TimecardStates)from).ToString(), To = to.ToString(), card.PeriodStart, card.PeriodEnd });
			var snapshot = card;
			after.Add(async () => Publish(ctx.Access, Workflow(snapshot, change, ctx.UserId, await GroupIdOfAsync(snapshot.DepartmentId, snapshot.UserId))));
		}

		/// <summary>What a member or approver reviewed on an Open card: its lines, findings and totals.</summary>
		private static string ReviewedFingerprint(WorkforceTimecard card) => string.Join("\u001f", card.PayLinesJson ?? string.Empty, card.FindingsJson ?? string.Empty,
			card.TotalHours.ToString(CultureInfo.InvariantCulture), card.BlockingCount.ToString(CultureInfo.InvariantCulture));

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
			var before = card.BlockingCount;
			var expected = card.Revision;
			await RecalculateAsync(book, card, ctx.UserId, true);
			Stamp(card, ctx.UserId, expected);
			if (!await _rows.UpdateAsync(card, expected)) throw Fail(409, "Conflict");
			if (before == 0 && card.BlockingCount > 0) PublishFlagged(ctx.Access, card, ctx.UserId, after);
			return !string.Equals(reviewed, ReviewedFingerprint(card), StringComparison.Ordinal);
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
					c => { c.SubmittedOn = Now; c.SubmittedByUserId = ctx.UserId; });
			});
			if (changed) throw Fail(409, "TimecardChanged");
			return view;
		}

		public async Task<WorkforceTimecardDetailView> ApproveTimecardAsync(WorkforcePayActor actor, string timecardId, int revision)
		{
			var changed = false;
			var view = await CardCommandAsync(actor, timecardId, async (ctx, card, after) =>
			{
				if (!await IsApproverOfAsync(ctx, card)) throw Fail(403, "PermissionRequired");
				if (card.State != (int)TimecardStates.Open && card.State != (int)TimecardStates.Submitted) throw Fail(409, "TimecardNotOpen");
				if (revision > 0 && revision != card.Revision) throw Fail(409, "Conflict");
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
				await TransitionAsync(ctx, card, revision, TimecardStates.Open, TimecardEventKinds.Returned, TimecardWorkflowChanges.Returned, note, after,
					c => { c.ApprovedOn = null; c.ApprovedByUserId = null; });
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
					await PostTimecardLedgerAsync(book, card, "r" + card.Revision.ToString(CultureInfo.InvariantCulture), ctx.UserId);
					var lockedId = card.Id;
					after.Add(() => SyncBusinessOpsHoursAsync(book, lockedId, ctx.Actor));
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
				var book = await BookAsync(ctx.DepartmentId, ctx.Access, ctx.Department);
				await ReverseTimecardLedgerAsync(card, ctx.UserId);
				await TransitionAsync(ctx, card, 0, TimecardStates.Open, TimecardEventKinds.Reopened, TimecardWorkflowChanges.Reopened, note, after,
					c => { c.LockedOn = null; c.LockedByUserId = null; c.ApprovedOn = null; c.ApprovedByUserId = null; });
				var reopenedId = card.Id;
				after.Add(() => SyncBusinessOpsHoursAsync(book, reopenedId, ctx.Actor));
			});

		// ---------------------------------------------------------------- Business Ops costing (no double entry)

		/// <summary>
		/// The Business Ops copy of a card's paid hours: one work entry per day and hours type (split at 24 hours), keyed
		/// "{timecard}:{yyyyMMdd}:{type}[:n]" under source "workforce-pro". The copy carries hours only; none of Business Ops' pricing paths read
		/// these rows (field cost prices work entries by call or deployment, which the copy never sets), so it is never the pay record.
		/// </summary>
		private static List<WorkforceWorkEntry> BusinessOpsCopy(Setup setup, WorkforceTimecard card)
		{
			var codes = setup.CodesById;
			var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
			var buckets = lines.Where(l => l.Hours > 0 && l.Kind != (int)PayLineKinds.Premium)
				.Select(l =>
				{
					codes.TryGetValue(l.PayCodeId ?? string.Empty, out var code);
					var type = l.Kind == (int)PayLineKinds.Comp ? WorkHoursTypes.Overtime
						: code != null && Enum.IsDefined(typeof(WorkHoursTypes), code.CostingPayCode) ? (WorkHoursTypes)code.CostingPayCode : WorkHoursTypes.Regular;
					return (Date: l.Date.Date, Type: type, Hours: l.Hours, Paid: code?.IsPaid != false || l.Kind == (int)PayLineKinds.Comp);
				})
				.Where(b => b.Paid)
				.GroupBy(b => (b.Date, b.Type))
				.OrderBy(g => g.Key.Date).ThenBy(g => g.Key.Type)
				.ToList();
			var copy = new List<WorkforceWorkEntry>();
			foreach (var bucket in buckets)
			{
				var remaining = Round(bucket.Sum(b => b.Hours));
				for (var part = 0; remaining > 0; part++)
				{
					var hours = Math.Min(24m, remaining);
					copy.Add(new WorkforceWorkEntry
					{
						WorkDate = bucket.Key.Date, Hours = hours, HoursType = (int)bucket.Key.Type, IsApproved = true,
						ExternalId = $"{card.Id}:{bucket.Key.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:{(int)bucket.Key.Type}" + (part == 0 ? string.Empty : ":" + part.ToString(CultureInfo.InvariantCulture))
					});
					remaining -= hours;
				}
			}
			return copy;
		}

		/// <summary>
		/// Brings a card's Business Ops copy to the card as it stands now: a Locked or Exported card's paid hours approved, and every other copy row
		/// of the card (found by the card's key, never by classifying the lines again against today's pay codes) zeroed and unapproved. Queued after
		/// a lock or reopen commits; runs in its own transaction under the department lock and reads the card afresh, so the copy always ends at
		/// the card's latest state, whatever order the syncs of a lock and a reopen run in.
		/// </summary>
		private async Task SyncBusinessOpsHoursAsync(Book book, string timecardId, WorkforcePayActor actor)
		{
			if (!await _businessOps.Value.CanUseWorkforceAsync(book.DepartmentId)) return;
			await WriteAsync(book.DepartmentId, async after =>
			{
				var card = await _rows.GetAsync<WorkforceTimecard>(book.DepartmentId, timecardId);
				if (card == null) return false;
				var frozen = card.State == (int)TimecardStates.Locked || card.State == (int)TimecardStates.Exported;
				var desired = frozen ? BusinessOpsCopy(book.Setup, card) : new List<WorkforceWorkEntry>();
				var actorUserId = actor?.UserId ?? SystemUserId;
				var worker = await _workforce.Value.GetOrCreateWorkerForUserAsync(book.DepartmentId, card.UserId, actorUserId);
				if (worker == null) return false;
				var prefix = card.Id + ":";
				var existing = ((await _workforce.Value.GetWorkEntriesForWorkerAsync(book.DepartmentId, worker.WorkforceWorkerId, card.PeriodStart.Date.AddDays(-1), card.PeriodEnd.Date.AddDays(1)))
						?? new List<WorkforceWorkEntry>())
					.Where(e => string.Equals(e.ExternalSource, BusinessOpsSource, StringComparison.Ordinal) && e.ExternalId != null && e.ExternalId.StartsWith(prefix, StringComparison.Ordinal))
					.GroupBy(e => e.ExternalId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
				foreach (var stale in existing.Values.Where(e => desired.All(d => !string.Equals(d.ExternalId, e.ExternalId, StringComparison.Ordinal))))
					desired.Add(new WorkforceWorkEntry { WorkDate = stale.WorkDate.Date, Hours = 0m, HoursType = stale.HoursType, IsApproved = false, ExternalId = stale.ExternalId });
				foreach (var row in desired)
				{
					if (existing.TryGetValue(row.ExternalId, out var have) && have.WorkDate.Date == row.WorkDate.Date && Money2(have.Hours) == Money2(row.Hours) && have.HoursType == row.HoursType
						&& have.IsApproved == row.IsApproved)
						continue;
					row.DepartmentId = book.DepartmentId; row.WorkforceWorkerId = worker.WorkforceWorkerId; row.ExternalSource = BusinessOpsSource;
					await _workforce.Value.SaveWorkEntryAsync(row, actorUserId, actor?.IpAddress, actor?.UserAgent);
				}
				return true;
			});
		}
	}
}
