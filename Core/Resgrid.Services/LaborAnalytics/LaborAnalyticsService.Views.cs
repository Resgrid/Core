using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>The labor analytics views and their export (pure arithmetic in LaborAnalyticsCalculators; this part gathers and labels the facts).</summary>
	public sealed partial class LaborAnalyticsService
	{
		private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

		// ---------------------------------------------------------------- dimensions

		/// <summary>What the dimensions and filters of one run need, loaded only when a dimension or filter asks for it.</summary>
		private sealed class DimensionBook
		{
			public Dictionary<string, string> Names { get; init; }
			public GroupBook Groups { get; init; }
			public Dictionary<string, DepartmentMember> Members { get; set; }
			public Dictionary<string, WorkforcePayCode> PayCodes { get; set; }
			/// <summary>Time entry id → funding source id.</summary>
			public Dictionary<string, string> SourceByEntry { get; set; }
			public Dictionary<string, WorkforceFundingSource> Sources { get; set; }
			/// <summary>"USER|shiftDay" → the vacancy that member filled on that shift day.</summary>
			public Dictionary<string, StaffingVacancy> Filled { get; } = new Dictionary<string, StaffingVacancy>(StringComparer.Ordinal);
			/// <summary>"USER|shiftDay" → the seat (position) the member sat on that day.</summary>
			public Dictionary<string, int> Seats { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
			/// <summary>"USER|shiftDay" → the group (station) the member filled a slot for on that day.</summary>
			public Dictionary<string, int> RosterGroups { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
			public Dictionary<int, string> PositionNames { get; } = new Dictionary<int, string>();
			public bool Partial { get; set; }

			public int? RankOf(string userId) => userId != null && Members != null && Members.TryGetValue(userId, out var member) ? member.RankId : null;
			public string SourceOf(LaborFact fact) => fact?.EntryId != null && SourceByEntry != null && SourceByEntry.TryGetValue(fact.EntryId, out var source) ? source : null;
		}

		private static string DayKey(string userId, int day) => (userId ?? string.Empty).ToUpperInvariant() + "|" + day.ToString(Invariant);

		private static int? ShiftDayOf(LaborFact fact) =>
			int.TryParse(fact?.ShiftDayId, NumberStyles.Integer, Invariant, out var day) && day > 0 ? day : (int?)null;

		private static StaffingVacancy FilledBy(DimensionBook book, LaborFact fact)
		{
			var day = ShiftDayOf(fact);
			return day.HasValue && book.Filled.TryGetValue(DayKey(fact.UserId, day.Value), out var vacancy) ? vacancy : null;
		}

		private async Task<DimensionBook> DimensionsAsync(Gate gate, IReadOnlyCollection<LaborFact> facts, LaborReportFilter filter, string groupBy)
		{
			var departmentId = gate.DepartmentId;
			var book = new DimensionBook { Names = await NamesAsync(departmentId), Groups = await GroupsAsync(departmentId) };
			if (groupBy == LaborDimensions.Rank || filter?.RankId.HasValue == true) book.Members = await MembersAsync(departmentId);
			if (groupBy == LaborDimensions.PayCode)
				book.PayCodes = (await ListAllAsync<WorkforcePayCode>(departmentId)).GroupBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			if (groupBy == LaborDimensions.FundingSource || !string.IsNullOrWhiteSpace(filter?.FundingSourceId)) await LoadTagsAsync(book, departmentId);
			if (groupBy != LaborDimensions.Cause && groupBy != LaborDimensions.Position && groupBy != LaborDimensions.Station) return book;

			var overtime = facts.Where(f => OvertimeSpendCalculator.IsOvertime(f.Kind) && ShiftDayOf(f).HasValue).ToList();
			var days = overtime.Select(f => ShiftDayOf(f).Value).Distinct().ToList();
			// SM5: the overtime of a shift day the member filled an open seat on has that vacancy's cause, position and station.
			try
			{
				foreach (var chunk in days.Chunk(500))
					foreach (var vacancy in (await _vacancies.GetForShiftDaysAsync(departmentId, chunk)) ?? new List<StaffingVacancy>())
						if (vacancy != null && vacancy.DepartmentId == departmentId && vacancy.Status == (int)VacancyStatuses.Filled && vacancy.ShiftDayId.HasValue
							&& !string.IsNullOrWhiteSpace(vacancy.FilledByUserId))
							book.Filled.TryAdd(DayKey(vacancy.FilledByUserId, vacancy.ShiftDayId.Value), vacancy);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Labor analytics: the vacancies of the overtime shift days could not be read.");
				book.Partial = true;
			}
			if (groupBy == LaborDimensions.Cause) return book;

			if (groupBy == LaborDimensions.Position)
			{
				foreach (var shiftId in book.Filled.Values.Where(v => v.ShiftId.HasValue && v.ShiftPositionId.HasValue).Select(v => v.ShiftId.Value).Distinct().Take(MaxDayLookups))
				{
					try
					{
						foreach (var position in (await _positions.Value.GetPositionsAsync(departmentId, shiftId)) ?? new List<ShiftPosition>())
							if (position != null) book.PositionNames[position.ShiftPositionId] = position.Name;
					}
					catch (Exception ex) { Framework.Logging.LogException(ex); book.Partial = true; }
				}
				// SM3: other overtime takes the seat the member sat on that day.
				var pending = overtime.Where(f => FilledBy(book, f)?.ShiftPositionId == null).Select(f => ShiftDayOf(f).Value).Distinct().ToList();
				if (pending.Count > MaxDayLookups) book.Partial = true;
				foreach (var day in pending.Take(MaxDayLookups))
				{
					try
					{
						var seats = await _positions.Value.EvaluateDayAsync(departmentId, day);
						foreach (var fill in seats?.Positions ?? new List<Resgrid.Model.Rotations.PositionFill>())
						{
							if (fill?.Position == null) continue;
							book.PositionNames[fill.Position.ShiftPositionId] = fill.Position.Name;
							foreach (var seat in fill.Seats ?? new List<Resgrid.Model.Rotations.SeatAssignment>())
								if (!string.IsNullOrWhiteSpace(seat?.UserId)) book.Seats.TryAdd(DayKey(seat.UserId, day), fill.Position.ShiftPositionId);
						}
					}
					catch (Exception ex) { Framework.Logging.LogException(ex); book.Partial = true; }
				}
			}
			else
			{
				// SM3: the station is the group the member filled a slot for on that day (else the vacancy's group, else their own group).
				var pending = overtime.Where(f => FilledBy(book, f)?.DepartmentGroupId == null).Select(f => ShiftDayOf(f).Value).Distinct().ToList();
				if (pending.Count > MaxDayLookups) book.Partial = true;
				foreach (var day in pending.Take(MaxDayLookups))
				{
					try
					{
						var schedule = await _roster.Value.GetScheduleForDayAsync(day);
						if (schedule?.Shift != null && schedule.Shift.DepartmentId != departmentId) continue;
						foreach (var entry in schedule?.Roster ?? new List<ShiftDayRosterEntry>())
							if (entry?.DepartmentGroupId != null && !string.IsNullOrWhiteSpace(entry.UserId)) book.RosterGroups.TryAdd(DayKey(entry.UserId, day), entry.DepartmentGroupId.Value);
					}
					catch (Exception ex) { Framework.Logging.LogException(ex); book.Partial = true; }
				}
			}
			return book;
		}

		private async Task LoadTagsAsync(DimensionBook book, int departmentId)
		{
			book.SourceByEntry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var tag in await ListAllAsync<WorkforceFundingTag>(departmentId))
				if (!string.IsNullOrWhiteSpace(tag.TimeEntryId)) book.SourceByEntry.TryAdd(tag.TimeEntryId, tag.FundingSourceId);
			book.Sources = (await ListAllAsync<WorkforceFundingSource>(departmentId)).GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
		}

		private static string RankLabel(int? rankId, CultureInfo culture) => rankId.HasValue
			? LaborAnalyticsText.Format("RankNumber", "Rank {0}", culture, rankId.Value)
			: LaborAnalyticsText.Get("NoRank", "No rank", culture);

		private static string CauseKey(int cause) => ((VacancyCauses)cause) switch
		{
			VacancyCauses.Absence => "absence",
			VacancyCauses.Understaffed => "understaffed",
			VacancyCauses.Deployment => "deployment",
			VacancyCauses.Upstaff => "upstaff",
			VacancyCauses.Event => "event",
			_ => "other"
		};

		private static string CauseLabel(string key, CultureInfo culture) => key switch
		{
			"absence" => LaborAnalyticsText.Get("CauseAbsence", "Absence", culture),
			"understaffed" => LaborAnalyticsText.Get("CauseUnderstaffed", "Understaffed", culture),
			"deployment" => LaborAnalyticsText.Get("CauseDeployment", "Deployment", culture),
			"upstaff" => LaborAnalyticsText.Get("CauseUpstaff", "Upstaffing", culture),
			"event" => LaborAnalyticsText.Get("CauseEvent", "Event", culture),
			"other" => LaborAnalyticsText.Get("CauseOther", "Other vacancy", culture),
			_ => LaborAnalyticsText.Get("CauseNone", "Not from a vacancy", culture)
		};

		private static LaborDimensionResolver Resolver(DimensionBook book, string groupBy, CultureInfo culture)
		{
			switch (groupBy)
			{
				case LaborDimensions.Rank:
					return f =>
					{
						var rank = book.RankOf(f.UserId);
						return (rank?.ToString(Invariant) ?? string.Empty, RankLabel(rank, culture));
					};
				case LaborDimensions.Position:
					return f =>
					{
						var day = ShiftDayOf(f);
						int? position = FilledBy(book, f)?.ShiftPositionId;
						if (!position.HasValue && day.HasValue && book.Seats.TryGetValue(DayKey(f.UserId, day.Value), out var seat)) position = seat;
						if (!position.HasValue) return (string.Empty, LaborAnalyticsText.Get("NoPosition", "No position", culture));
						return (position.Value.ToString(Invariant), book.PositionNames.TryGetValue(position.Value, out var name) && !string.IsNullOrWhiteSpace(name)
							? name : LaborAnalyticsText.Format("PositionNumber", "Position {0}", culture, position.Value));
					};
				case LaborDimensions.Station:
					return f =>
					{
						var day = ShiftDayOf(f);
						int? group = FilledBy(book, f)?.DepartmentGroupId;
						if (!group.HasValue && day.HasValue && book.RosterGroups.TryGetValue(DayKey(f.UserId, day.Value), out var rostered)) group = rostered;
						group ??= book.Groups.GroupOf(f.UserId);
						if (!group.HasValue) return (string.Empty, LaborAnalyticsText.Get("NoStation", "No station", culture));
						return (group.Value.ToString(Invariant), book.Groups.NameOf(group) ?? group.Value.ToString(Invariant));
					};
				case LaborDimensions.Cause:
					return f =>
					{
						var vacancy = FilledBy(book, f);
						var key = vacancy == null ? "none" : CauseKey(vacancy.Cause);
						return (key, CauseLabel(key, culture));
					};
				case LaborDimensions.PayCode:
					return f =>
					{
						if (string.IsNullOrWhiteSpace(f.PayCodeId)) return (string.Empty, LaborAnalyticsText.Get("NoPayCode", "No pay code", culture));
						return book.PayCodes != null && book.PayCodes.TryGetValue(f.PayCodeId, out var code) ? (code.Id, $"{code.Code} {code.Name}".Trim()) : (f.PayCodeId, f.PayCodeId);
					};
				case LaborDimensions.Month:
					return f =>
					{
						var month = new DateTime(f.Date.Year, f.Date.Month, 1);
						return (month.ToString("yyyy-MM", Invariant), month.ToString("MMMM yyyy", culture ?? CultureInfo.CurrentCulture));
					};
				case LaborDimensions.FundingSource:
					return f =>
					{
						var source = book.SourceOf(f);
						if (source == null) return (string.Empty, LaborAnalyticsText.Get("NotTagged", "Not tagged", culture));
						return (source, book.Sources != null && book.Sources.TryGetValue(source, out var found) ? found.Name : source);
					};
				default:
					return f => (f.UserId, NameOf(book.Names, f.UserId));
			}
		}

		/// <summary>The member filters of a view: group (the member's group), rank and, for facts, funding source.</summary>
		private static bool IncludesMember(DimensionBook book, LaborReportFilter filter, string userId, int? budgetGroupId = null)
		{
			if (filter?.GroupId.HasValue == true && book.Groups.GroupOf(userId) != filter.GroupId) return false;
			if (budgetGroupId.HasValue && book.Groups.GroupOf(userId) != budgetGroupId) return false;
			if (filter?.RankId.HasValue == true && book.RankOf(userId) != filter.RankId) return false;
			return true;
		}

		private static IEnumerable<LaborFact> Filtered(IEnumerable<LaborFact> facts, LaborReportFilter filter, DimensionBook book, int? budgetGroupId = null) =>
			facts.Where(f => f != null && IncludesMember(book, filter, f.UserId, budgetGroupId)
				&& (string.IsNullOrWhiteSpace(filter?.FundingSourceId) || string.Equals(book.SourceOf(f), filter.FundingSourceId, StringComparison.OrdinalIgnoreCase)));

		// ---------------------------------------------------------------- overtime spend

		public async Task<LaborOvertimeSpendReport> GetOvertimeSpendAsync(WorkforcePayActor actor, LaborReportFilter filter) =>
			await OvertimeSpendAsync(await ReadGateAsync(actor), Checked(filter), CultureInfo.CurrentUICulture);

		private async Task<LaborOvertimeSpendReport> OvertimeSpendAsync(Gate gate, LaborReportFilter filter, CultureInfo culture)
		{
			var today = Today(gate);
			var (from, to) = filter.Resolve(today);
			var facts = await FactsAsync(gate, from, to, true);
			var book = await DimensionsAsync(gate, facts.Facts, filter, filter.GroupBy);
			var selected = Filtered(facts.Facts, filter, book).ToList();
			var report = Base(new LaborOvertimeSpendReport(), LaborAnalyticsViews.OvertimeSpend, gate, filter, facts, today, book.Groups);
			report.GroupBy = filter.GroupBy;
			report.Rows = OvertimeSpendCalculator.Aggregate(selected, Resolver(book, filter.GroupBy, culture), facts.MoneyIncluded);
			report.Totals = OvertimeSpendCalculator.Aggregate(selected, _ => ("total", LaborAnalyticsText.Get("Total", "Total", culture)), facts.MoneyIncluded).FirstOrDefault()
				?? new LaborSpendRow { Key = "total", Label = LaborAnalyticsText.Get("Total", "Total", culture), Amount = facts.MoneyIncluded ? 0m : (decimal?)null };
			report.DimensionPartial = book.Partial;
			return report;
		}

		// ---------------------------------------------------------------- overtime forecast

		public async Task<LaborOvertimeForecastReport> GetOvertimeForecastAsync(WorkforcePayActor actor, LaborReportFilter filter) =>
			await OvertimeForecastAsync(await ReadGateAsync(actor), Checked(filter));

		private async Task<LaborOvertimeForecastReport> OvertimeForecastAsync(Gate gate, LaborReportFilter filter)
		{
			var today = Today(gate);
			var budgets = (await ListAllAsync<WorkforceLaborBudget>(gate.DepartmentId)).Where(b => !b.IsArchived && BudgetVisible(gate, b)).OrderByDescending(b => b.StartDate).ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			WorkforceLaborBudget budget;
			if (!string.IsNullOrWhiteSpace(filter.BudgetId))
			{
				budget = await _rows.GetAsync<WorkforceLaborBudget>(gate.DepartmentId, filter.BudgetId);
				if (budget == null || budget.DepartmentId != gate.DepartmentId || !BudgetVisible(gate, budget)) throw Fail(404, "BudgetNotFound");
			}
			else budget = budgets.FirstOrDefault(b => b.StartDate.Date <= today && b.EndDate.Date >= today);

			DateTime start, end;
			if (budget != null) { start = budget.StartDate.Date; end = budget.EndDate.Date; }
			else if (filter.From.HasValue || filter.To.HasValue || filter.RelativeDays.HasValue)
			{
				(start, end) = filter.RelativeDays.HasValue ? filter.Resolve(today) : ((filter.From ?? new DateTime(today.Year, 1, 1)).Date, (filter.To ?? new DateTime(today.Year, 12, 31)).Date);
				if (end < start) (start, end) = (end, start);
			}
			else { start = new DateTime(today.Year, 1, 1); end = new DateTime(today.Year, 12, 31); }
			if ((end - start).TotalDays > WorkforcePayService.LaborFactsMaxRangeDays) throw Fail(400, "InvalidFilter", new[] { "Range" });

			// The budget's figures: a money reader under their own grant; an hours-only reader never causes a reveal.
			LaborBudgetContent content = null;
			var budgetWithheld = false;
			if (budget != null)
			{
				if (gate.Money)
				{
					budgetWithheld = (await RevealBudgetsAsync(gate, new List<WorkforceLaborBudget> { budget })).Count > 0;
					content = budgetWithheld ? null : Decode<LaborBudgetContent>(budget.Content);
				}
				else budgetWithheld = true;
				budget.Content = null;
			}

			var readTo = today < end ? today : end;
			var facts = readTo >= start ? await FactsAsync(gate, start, readTo, true) : new LaborFactsResult { From = start, To = start, DepartmentWide = gate.Wide, MoneyIncluded = gate.Money };
			var book = await DimensionsAsync(gate, facts.Facts, filter, LaborDimensions.Member);
			var selected = Filtered(facts.Facts, filter, book, budget?.GroupId).ToList();
			var report = Base(new LaborOvertimeForecastReport(), LaborAnalyticsViews.OvertimeForecast, gate, filter, facts, today, book.Groups);
			report.From = start;
			report.To = end;
			report.Budgets = budgets.Select(b => new LaborOption(b.Id, b.Name)).ToList();
			report.BudgetWithheld = budgetWithheld;
			if (budget != null)
				report.Budget = new LaborBudgetSummary { Id = budget.Id, Name = budget.Name, StartDate = budget.StartDate.Date, EndDate = budget.EndDate.Date, GroupId = budget.GroupId, GroupName = book.Groups.NameOf(budget.GroupId) };
			report.Forecast = OvertimeForecaster.Forecast(selected, start, end, today, content, facts.MoneyIncluded);
			return report;
		}

		// ---------------------------------------------------------------- leave liability

		public async Task<LaborLeaveLiabilityReport> GetLeaveLiabilityAsync(WorkforcePayActor actor, LaborReportFilter filter) =>
			await LeaveLiabilityAsync(await ReadGateAsync(actor), Checked(filter));

		/// <summary>The facts of one day with the leave balances and (money readers) the rates: only leave liability reads the department's ledger.</summary>
		private async Task<LaborFactsResult> BalanceFactsAsync(Gate gate, DateTime asOf)
		{
			try { return await _pay.Value.GetLaborAnalyticsFactsAsync(gate.Actor, asOf, asOf, gate.Money, true) ?? new LaborFactsResult { From = asOf, To = asOf }; }
			catch (WorkforcePayException ex) { throw Fail(ex.StatusCode, ex.Code, ex.Errors); }
		}

		private async Task<LaborLeaveLiabilityReport> LeaveLiabilityAsync(Gate gate, LaborReportFilter filter)
		{
			var today = Today(gate);
			var asOf = (filter.To ?? today).Date;
			var facts = await BalanceFactsAsync(gate, asOf);
			var book = await DimensionsAsync(gate, Array.Empty<LaborFact>(), filter, LaborDimensions.Member);
			var members = book.Members ?? await MembersAsync(gate.DepartmentId);
			var balances = facts.Balances.Where(b => members.ContainsKey(b.UserId) && IncludesMember(book, filter, b.UserId)).ToList();
			// Rates in more than one currency are never added into one liability: the currencies are those of the selected balances' rates (a
			// rate of a member the filter leaves out never withholds the selected members' figures).
			var rates = facts.Rates.GroupBy(r => r.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			var currencies = balances.Select(b => rates.TryGetValue(b.UserId, out var rate) ? rate.Currency : null).Where(c => !string.IsNullOrWhiteSpace(c))
				.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			var mixed = currencies.Count > 1;
			var inputs = balances.Select(b =>
			{
				var rate = !mixed && rates.TryGetValue(b.UserId, out var found) ? found : null;
				return new LeaveLiabilityInput
				{
					UserId = b.UserId, Name = NameOf(book.Names, b.UserId), BankId = b.BankId, BankName = b.BankName, BalanceHours = b.BalanceHours,
					HourlyRate = facts.MoneyIncluded ? rate?.HourlyRate : null, RateSource = rate?.RateSource
				};
			});
			var report = Base(new LaborLeaveLiabilityReport(), LaborAnalyticsViews.LeaveLiability, gate, filter, facts, today, book.Groups);
			report.AsOf = asOf;
			report.RatesWithheld = facts.RatesWithheld;
			report.MixedCurrencies = report.MixedCurrencies || mixed;
			report.Currency = currencies.Count == 1 ? currencies[0] : facts.Currency;
			report.Result = LeaveLiabilityCalculator.Calculate(inputs);
			return report;
		}

		// ---------------------------------------------------------------- leave and vacancy forecasts

		public async Task<LaborWeeklyForecastReport> GetLeaveForecastAsync(WorkforcePayActor actor, LaborReportFilter filter) =>
			await LeaveForecastAsync(await ReadGateAsync(actor), Checked(filter));

		/// <summary>The members a forecast counts: the reader's scope and the filter's group and rank.</summary>
		private Func<string, bool> MemberScope(Gate gate, DimensionBook book, LaborReportFilter filter) => userId =>
			!string.IsNullOrWhiteSpace(userId) && (gate.Wide || gate.GroupId.HasValue && book.Groups.GroupOf(userId) == gate.GroupId) && IncludesMember(book, filter, userId);

		/// <summary>
		/// The past years a forecast's pattern reads: the same weeks one to <see cref="ForecastHistoryYears"/> years back, observed days only. A window
		/// reaching today or later (a forecast more than a year ahead) stops yesterday, so leave booked ahead is its own week's known figure and
		/// never also a past year's sample (the forecaster skips a past week that is not wholly observed). Empty (To before From) when no past
		/// week is observed yet.
		/// </summary>
		private static (DateTime HistoryFrom, DateTime HistoryTo) HistoryWindow(DateTime from, DateTime to, DateTime today)
		{
			var historyTo = to.AddDays(-364).AddDays(6);
			var yesterday = today.Date.AddDays(-1);
			return (WeeklyForecaster.WeekStart(from).AddDays(-364 * ForecastHistoryYears), historyTo < yesterday ? historyTo : yesterday);
		}

		/// <summary>The forecast's range, refused (400 InvalidFilter Range) before anything is read when it has more weeks than the forecaster
		/// returns, so the reported range is always the range the totals cover.</summary>
		private static (DateTime From, DateTime To) ForecastRange(LaborReportFilter filter, DateTime today)
		{
			var (from, to) = filter.Resolve(today, true);
			if (WeeklyForecaster.WeekCount(from, to) > WeeklyForecaster.MaxWeeks) throw Fail(400, "InvalidFilter", new[] { "Range" });
			return (from, to);
		}

		/// <summary>An approved request's hours spread evenly over the department-local days it covers.</summary>
		private IEnumerable<(DateTime Date, decimal Value)> DailyHours(Gate gate, TimeOffRequest request)
		{
			var start = ToLocal(gate, request.StartsOnUtc);
			var end = ToLocal(gate, request.EndsOnUtc);
			if (end <= start) yield break;
			var first = start.Date;
			var last = (end.TimeOfDay == TimeSpan.Zero ? end.AddDays(-1) : end).Date;
			if (last < first) last = first;
			var days = (last - first).Days + 1;
			if (days > 3660) yield break;
			var hours = request.Hours > 0 ? request.Hours : (decimal)Math.Min((end - start).TotalHours, days * 24d);
			var perDay = hours / days;
			for (var day = first; day <= last; day = day.AddDays(1)) yield return (day, perDay);
		}

		private async Task<LaborWeeklyForecastReport> LeaveForecastAsync(Gate gate, LaborReportFilter filter)
		{
			var today = Today(gate);
			var (from, to) = ForecastRange(filter, today);
			var book = await DimensionsAsync(gate, Array.Empty<LaborFact>(), filter, LaborDimensions.Member);
			var include = MemberScope(gate, book, filter);
			var (historyFrom, historyTo) = HistoryWindow(from, to, today);
			var report = Base(new LaborWeeklyForecastReport(), LaborAnalyticsViews.LeaveForecast, gate, filter, null, today, book.Groups);
			report.From = from; report.To = to; report.Unit = LaborForecastUnits.Hours; report.HistoryYears = ForecastHistoryYears;

			// The two series are read apart: a read that fails leaves the other series' figures and says which one is missing.
			var known = new List<(DateTime, decimal)>();
			try
			{
				foreach (var request in (await _timeOff.Value.GetApprovedInRangeAsync(gate.DepartmentId, ToUtc(gate, from), ToUtc(gate, to.AddDays(1)))) ?? new List<TimeOffRequest>())
					if (request != null && request.DepartmentId == gate.DepartmentId && include(request.UserId))
						known.AddRange(DailyHours(gate, request).Where(d => d.Date >= from && d.Date <= to));
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Labor analytics: approved time off ahead could not be read for the leave forecast.");
				report.KnownUnavailable = true;
				known.Clear();
			}
			var history = new List<(DateTime, decimal)>();
			if (historyTo >= historyFrom)
				try
				{
					foreach (var request in (await _timeOff.Value.GetApprovedInRangeAsync(gate.DepartmentId, ToUtc(gate, historyFrom), ToUtc(gate, historyTo.AddDays(1)))) ?? new List<TimeOffRequest>())
						if (request != null && request.DepartmentId == gate.DepartmentId && include(request.UserId))
							history.AddRange(DailyHours(gate, request).Where(d => d.Date >= historyFrom && d.Date <= historyTo));
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex, "Labor analytics: past approved time off could not be read for the leave forecast.");
					report.HistoryUnavailable = true;
					history.Clear();
				}
			return Totals(report, WeeklyForecaster.Forecast(from, to, known, history, ForecastHistoryYears, today));
		}

		public async Task<LaborWeeklyForecastReport> GetVacancyForecastAsync(WorkforcePayActor actor, LaborReportFilter filter) =>
			await VacancyForecastAsync(await ReadGateAsync(actor), Checked(filter));

		private async Task<LaborWeeklyForecastReport> VacancyForecastAsync(Gate gate, LaborReportFilter filter)
		{
			var today = Today(gate);
			var (from, to) = ForecastRange(filter, today);
			var book = await DimensionsAsync(gate, Array.Empty<LaborFact>(), filter, LaborDimensions.Member);
			var include = MemberScope(gate, book, filter);
			var (historyFrom, historyTo) = HistoryWindow(from, to, today);
			var report = Base(new LaborWeeklyForecastReport(), LaborAnalyticsViews.VacancyForecast, gate, filter, null, today, book.Groups);
			report.From = from; report.To = to; report.Unit = LaborForecastUnits.Vacancies; report.HistoryYears = ForecastHistoryYears;

			// Known: every rostered seat on a scheduled shift day ahead whose member is on approved leave (the seat a vacancy will open for).
			var known = new List<(DateTime, decimal)>();
			try
			{
				foreach (var schedule in (await _roster.Value.GetSchedulesForLocalDatesAsync(gate.DepartmentId, from, to)) ?? new List<ShiftDaySchedule>())
				{
					if (schedule?.Day == null || schedule.Shift != null && schedule.Shift.DepartmentId != gate.DepartmentId) continue;
					// The roster could not read leave for this day: nobody is marked on leave, so its known vacancies are missing, not zero (the days
					// whose leave was read still count).
					if (schedule.LeaveUnavailable) { report.KnownUnavailable = true; continue; }
					var date = schedule.Day.Day.Date;
					var seats = (schedule.Roster ?? new List<ShiftDayRosterEntry>()).Count(e => e != null && e.OnLeave && !e.IsHiddenMember && include(e.UserId));
					if (seats > 0) known.Add((date, seats));
				}
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Labor analytics: the roster ahead could not be read for the vacancy forecast.");
				report.KnownUnavailable = true;
			}

			// Pattern: the vacancies the department opened in the same weeks of past years (a vacancy opened in error is not history). A read that
			// fails says so (the pattern is missing, not zero).
			var history = new List<(DateTime, decimal)>();
			if (historyTo >= historyFrom)
				try
				{
					foreach (var vacancy in (await _vacancies.GetForDepartmentAsync(gate.DepartmentId, ToUtc(gate, historyFrom), ToUtc(gate, historyTo.AddDays(1)), false)) ?? new List<StaffingVacancy>())
					{
						if (vacancy == null || vacancy.DepartmentId != gate.DepartmentId) continue;
						if (vacancy.Status == (int)VacancyStatuses.Cancelled && vacancy.ReasonCode == (int)VacancyReasonCodes.CreatedInError) continue;
						if (!gate.Wide && vacancy.DepartmentGroupId != gate.GroupId) continue;
						if (filter.GroupId.HasValue && vacancy.DepartmentGroupId != filter.GroupId) continue;
						var date = ToLocal(gate, vacancy.StartsOnUtc).Date;
						if (date >= historyFrom && date <= historyTo) history.Add((date, 1m));
					}
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex, "Labor analytics: the vacancy history could not be read.");
					report.HistoryUnavailable = true;
					history.Clear();
				}
			return Totals(report, WeeklyForecaster.Forecast(from, to, known, history, ForecastHistoryYears, today));
		}

		private static LaborWeeklyForecastReport Totals(LaborWeeklyForecastReport report, List<WeeklyForecastRow> rows)
		{
			report.Rows = rows;
			report.TotalKnown = rows.Sum(r => r.Known);
			report.TotalPattern = rows.Sum(r => r.Pattern);
			report.TotalForecast = rows.Sum(r => r.Forecast);
			return report;
		}

		// ---------------------------------------------------------------- equalization

		public async Task<LaborEqualizationReport> GetEqualizationAsync(WorkforcePayActor actor, LaborReportFilter filter) =>
			await EqualizationAsync(await ReadGateAsync(actor), Checked(filter), CultureInfo.CurrentUICulture);

		private async Task<LaborEqualizationReport> EqualizationAsync(Gate gate, LaborReportFilter filter, CultureInfo culture)
		{
			var today = Today(gate);
			var (from, to) = filter.Resolve(today);
			var facts = await FactsAsync(gate, from, to, false); // hours only: equalization never needs money
			var book = await DimensionsAsync(gate, facts.Facts, filter, LaborDimensions.Rank);
			var hours = facts.Facts.Where(f => OvertimeSpendCalculator.IsOvertime(f.Kind)).GroupBy(f => f.UserId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.Sum(f => f.Hours), StringComparer.OrdinalIgnoreCase);
			var threshold = filter.ThresholdPercent ?? DefaultThresholdPercent;
			var inputs = facts.MemberUserIds.Where(u => book.Members.ContainsKey(u) && IncludesMember(book, filter, u)).Select(u =>
			{
				var rank = book.RankOf(u);
				return new EqualizationInput { UserId = u, Name = NameOf(book.Names, u), RankId = rank, RankName = RankLabel(rank, culture), OvertimeHours = hours.TryGetValue(u, out var h) ? h : 0m };
			});
			var report = Base(new LaborEqualizationReport(), LaborAnalyticsViews.Equalization, gate, filter, facts, today, book.Groups);
			report.MoneyIncluded = false;
			report.MoneyWithheld = false;
			report.ThresholdPercent = threshold;
			report.Ranks = EqualizationCalculator.ByRank(inputs, threshold);
			return report;
		}

		// ---------------------------------------------------------------- funding summary

		public async Task<LaborFundingReport> GetFundingSummaryAsync(WorkforcePayActor actor, LaborReportFilter filter) =>
			await FundingAsync(await ReadGateAsync(actor), Checked(filter), CultureInfo.CurrentUICulture);

		private static bool CountsHours(LaborFact fact) => fact.Kind != (int)PayLineKinds.Premium && fact.Kind != (int)PayLineKinds.Flat;

		private async Task<LaborFundingReport> FundingAsync(Gate gate, LaborReportFilter filter, CultureInfo culture)
		{
			var today = Today(gate);
			var (from, to) = filter.Resolve(today);
			var facts = await FactsAsync(gate, from, to, true);
			var book = await DimensionsAsync(gate, facts.Facts, filter, LaborDimensions.FundingSource);
			var selected = Filtered(facts.Facts, new LaborReportFilter { GroupId = filter.GroupId, RankId = filter.RankId }, book).ToList();
			var money = facts.MoneyIncluded;
			var rows = new List<LaborFundingRow>();
			foreach (var group in selected.Where(f => book.SourceOf(f) != null).GroupBy(f => book.SourceOf(f), StringComparer.OrdinalIgnoreCase))
			{
				if (!string.IsNullOrWhiteSpace(filter.FundingSourceId) && !string.Equals(group.Key, filter.FundingSourceId, StringComparison.OrdinalIgnoreCase)) continue;
				book.Sources.TryGetValue(group.Key, out var source);
				rows.Add(new LaborFundingRow
				{
					Key = group.Key, Label = source?.Name ?? group.Key, Kind = source?.Kind, Reference = source?.Reference, IsArchived = source?.IsArchived == true,
					TaggedEntries = group.Select(f => f.EntryId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
					Members = group.Select(f => f.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
					OvertimeHours = Math.Round(group.Where(f => OvertimeSpendCalculator.IsOvertime(f.Kind)).Sum(f => f.Hours), 2),
					TotalHours = Math.Round(group.Where(CountsHours).Sum(f => f.Hours), 2),
					Amount = money ? Math.Round(group.Sum(f => f.Amount ?? 0m), 2) : (decimal?)null
				});
			}
			rows = rows.OrderByDescending(r => r.Amount ?? 0m).ThenByDescending(r => r.TotalHours).ThenBy(r => r.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
			if (string.IsNullOrWhiteSpace(filter.FundingSourceId))
			{
				var untagged = selected.Where(f => book.SourceOf(f) == null && OvertimeSpendCalculator.IsOvertime(f.Kind)).ToList();
				if (untagged.Count > 0)
					rows.Add(new LaborFundingRow
					{
						Key = string.Empty, Label = LaborAnalyticsText.Get("NotTagged", "Not tagged", culture),
						TaggedEntries = 0, Members = untagged.Select(f => f.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
						OvertimeHours = Math.Round(untagged.Sum(f => f.Hours), 2), TotalHours = Math.Round(untagged.Sum(f => f.Hours), 2),
						Amount = money ? Math.Round(untagged.Sum(f => f.Amount ?? 0m), 2) : (decimal?)null
					});
			}
			var report = Base(new LaborFundingReport(), LaborAnalyticsViews.Funding, gate, filter, facts, today, book.Groups);
			report.Rows = rows;
			var tagged = rows.Where(r => !string.IsNullOrEmpty(r.Key)).ToList();
			// The members of the sources the rows show (the selected source only, when one is), each counted once however many sources they are in.
			bool InSelectedSource(LaborFact fact)
			{
				var source = book.SourceOf(fact);
				return source != null && (string.IsNullOrWhiteSpace(filter.FundingSourceId) || string.Equals(source, filter.FundingSourceId, StringComparison.OrdinalIgnoreCase));
			}
			report.Totals = new LaborFundingRow
			{
				Key = "total", Label = LaborAnalyticsText.Get("TotalTagged", "Total tagged", culture), TaggedEntries = tagged.Sum(r => r.TaggedEntries),
				Members = selected.Where(InSelectedSource).Select(f => f.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
				OvertimeHours = tagged.Sum(r => r.OvertimeHours), TotalHours = tagged.Sum(r => r.TotalHours), Amount = money ? tagged.Sum(r => r.Amount ?? 0m) : (decimal?)null
			};
			return report;
		}

		// ---------------------------------------------------------------- export

		public async Task<LaborExportFile> ExportAsync(WorkforcePayActor actor, string view, LaborReportFilter filter, CultureInfo culture = null)
		{
			if (!LaborAnalyticsViews.IsKnown(view)) throw Fail(400, "UnknownView");
			var gate = await ReadGateAsync(actor);
			filter = Checked(filter);
			culture ??= CultureInfo.CurrentUICulture;
			string T(string key, string fallback) => LaborAnalyticsText.Get(key, fallback, culture);
			string H(decimal value) => Math.Round(value, 2).ToString("0.##", Invariant);
			string M(decimal? value) => value.HasValue ? Math.Round(value.Value, 2).ToString("0.00", Invariant) : string.Empty;
			string D(DateTime value) => value.ToString("yyyy-MM-dd", Invariant);
			var rows = new List<IReadOnlyList<string>>();
			DateTime from, to;
			switch (view)
			{
				case LaborAnalyticsViews.OvertimeSpend:
				{
					var report = await OvertimeSpendAsync(gate, filter, culture);
					from = report.From; to = report.To;
					var money = report.MoneyIncluded;
					var header = new List<string> { T("Dim_" + report.GroupBy, report.GroupBy), T("Members", "Members"), T("Lines", "Lines"), T("OvertimeHours", "Overtime hours"),
						T("DoubleTimeHours", "Double time hours"), T("CompHours", "Comp time hours"), T("TotalHours", "Total hours") };
					if (money) header.Add(T("Amount", "Estimated cost") + Currency(report.Currency));
					rows.Add(header);
					foreach (var row in report.Rows.Append(report.Totals))
					{
						var line = new List<string> { row.Label, row.Members.ToString(Invariant), row.Lines.ToString(Invariant), H(row.OvertimeHours), H(row.DoubleTimeHours), H(row.CompHours), H(row.TotalHours) };
						if (money) line.Add(M(row.Amount));
						rows.Add(line);
					}
					break;
				}
				case LaborAnalyticsViews.OvertimeForecast:
				{
					var report = await OvertimeForecastAsync(gate, filter);
					from = report.From; to = report.To;
					var money = report.MoneyIncluded;
					var header = new List<string> { T("Month", "Month"), T("ActualHours", "Actual hours"), T("ProjectedHours", "Projected hours") };
					if (money) { header.Add(T("ActualAmount", "Estimated cost to date") + Currency(report.Currency)); header.Add(T("ProjectedAmount", "Projected estimated cost") + Currency(report.Currency)); }
					rows.Add(header);
					foreach (var month in report.Forecast.Months)
					{
						var line = new List<string> { month.Month.ToString("yyyy-MM", Invariant), H(month.ActualHours), H(month.ProjectedHours) };
						if (money) { line.Add(M(month.ActualAmount)); line.Add(M(month.ProjectedAmount)); }
						rows.Add(line);
					}
					var total = new List<string> { T("Total", "Total"), H(report.Forecast.SpentHours), H(report.Forecast.ProjectedHours) };
					if (money) { total.Add(M(report.Forecast.SpentAmount)); total.Add(M(report.Forecast.ProjectedAmount)); }
					rows.Add(total);
					break;
				}
				case LaborAnalyticsViews.LeaveLiability:
				{
					var report = await LeaveLiabilityAsync(gate, filter);
					from = report.AsOf; to = report.AsOf;
					var money = report.MoneyIncluded;
					var header = new List<string> { T("Member", "Member"), T("Bank", "Bank"), T("BalanceHours", "Balance hours") };
					if (money) { header.Add(T("HourlyRate", "Base hourly rate")); header.Add(T("RateSource", "Rate source")); header.Add(T("Amount", "Estimated cost") + Currency(report.Currency)); }
					rows.Add(header);
					foreach (var row in report.Result.Rows)
					{
						var line = new List<string> { row.Name, row.BankName, H(row.BalanceHours) };
						if (money) { line.Add(row.HourlyRate.HasValue ? row.HourlyRate.Value.ToString("0.00##", Invariant) : string.Empty); line.Add(RateSourceLabel(row.RateSource, culture)); line.Add(M(row.Amount)); }
						rows.Add(line);
					}
					var total = new List<string> { T("Total", "Total"), string.Empty, H(report.Result.TotalHours) };
					if (money) { total.Add(string.Empty); total.Add(string.Empty); total.Add(M(report.Result.TotalAmount)); }
					rows.Add(total);
					break;
				}
				case LaborAnalyticsViews.LeaveForecast:
				case LaborAnalyticsViews.VacancyForecast:
				{
					var report = view == LaborAnalyticsViews.LeaveForecast ? await LeaveForecastAsync(gate, filter) : await VacancyForecastAsync(gate, filter);
					from = report.From; to = report.To;
					// A series that could not be read is left blank (missing, not zero) and a note under the total says which, as the page does.
					string Known(decimal value) => report.KnownUnavailable ? string.Empty : H(value);
					string Pattern(decimal value) => report.HistoryUnavailable ? string.Empty : H(value);
					rows.Add(new[] { T("WeekStart", "Week of"), T("Known", "Known"), T("Pattern", "Pattern"), T("PatternYears", "Years in pattern"), T("Forecast", "Forecast") });
					foreach (var row in report.Rows)
						rows.Add(new[] { D(row.WeekStart), Known(row.Known), Pattern(row.Pattern), report.HistoryUnavailable ? string.Empty : row.PatternYears.ToString(Invariant), H(row.Forecast) });
					rows.Add(new[] { T("Total", "Total"), Known(report.TotalKnown), Pattern(report.TotalPattern), string.Empty, H(report.TotalForecast) });
					if (report.KnownUnavailable)
						rows.Add(new[] { T("KnownUnavailable", "Part of the known data could not be read; the forecast may be low."), string.Empty, string.Empty, string.Empty, string.Empty });
					if (report.HistoryUnavailable)
						rows.Add(new[] { T("HistoryUnavailable", "The history could not be read; the pattern is missing and the forecast may be low."), string.Empty, string.Empty, string.Empty, string.Empty });
					break;
				}
				case LaborAnalyticsViews.Equalization:
				{
					var report = await EqualizationAsync(gate, filter, culture);
					from = report.From; to = report.To;
					rows.Add(new[] { T("Rank", "Rank"), T("Member", "Member"), T("OvertimeHours", "Overtime hours"), T("MeanHours", "Rank mean hours"), T("DeltaFromMean", "Difference from mean"), T("AboveThreshold", "Above threshold") });
					foreach (var rank in report.Ranks)
						foreach (var member in rank.Members)
							rows.Add(new[] { rank.RankName, member.Name, H(member.OvertimeHours), H(rank.MeanHours), H(member.DeltaFromMean), member.AboveThreshold ? T("Yes", "Yes") : T("No", "No") });
					break;
				}
				default:
				{
					var report = await FundingAsync(gate, filter, culture);
					from = report.From; to = report.To;
					var money = report.MoneyIncluded;
					var header = new List<string> { T("FundingSource", "Funding source"), T("Kind", "Kind"), T("Reference", "Reference"), T("TaggedEntries", "Tagged entries"), T("Members", "Members"),
						T("OvertimeHours", "Overtime hours"), T("TotalHours", "Total hours") };
					if (money) header.Add(T("Amount", "Estimated cost") + Currency(report.Currency));
					rows.Add(header);
					foreach (var row in report.Rows.Append(report.Totals))
					{
						var line = new List<string> { row.Label, row.Kind.HasValue ? KindLabel(row.Kind.Value, culture) : string.Empty, row.Reference, row.TaggedEntries.ToString(Invariant),
							row.Members.ToString(Invariant), H(row.OvertimeHours), H(row.TotalHours) };
						if (money) line.Add(M(row.Amount));
						rows.Add(line);
					}
					break;
				}
			}

			var count = Math.Max(0, rows.Count - 1);
			await AuditAsync(gate, AuditLogTypes.LaborReportExported, view, new { View = view, Rows = count });
			var text = Csv(rows);
			var preamble = Encoding.UTF8.GetPreamble();
			var body = Encoding.UTF8.GetBytes(text);
			var bytes = new byte[preamble.Length + body.Length];
			preamble.CopyTo(bytes, 0);
			body.CopyTo(bytes, preamble.Length);
			return new LaborExportFile
			{
				View = view, RowCount = count, Content = bytes, ContentType = "text/csv",
				FileName = $"labor-{view}-{from.ToString("yyyyMMdd", Invariant)}-{to.ToString("yyyyMMdd", Invariant)}.csv"
			};
		}

		private static string Currency(string currency) => string.IsNullOrWhiteSpace(currency) ? string.Empty : " (" + currency + ")";

		public static string RateSourceLabel(string source, CultureInfo culture = null) => source switch
		{
			LeaveRateSources.BusinessOps => LaborAnalyticsText.Get("RateSourceBusinessOps", "Business Ops", culture),
			LeaveRateSources.WorkforcePro => LaborAnalyticsText.Get("RateSourceWorkforcePro", "Workforce Pro", culture),
			_ => string.Empty
		};

		public static string KindLabel(int kind, CultureInfo culture = null) => (FundingSourceKinds)kind switch
		{
			FundingSourceKinds.Grant => LaborAnalyticsText.Get("KindGrant", "Grant", culture),
			FundingSourceKinds.Deployment => LaborAnalyticsText.Get("KindDeployment", "Deployment", culture),
			FundingSourceKinds.MutualAidClaim => LaborAnalyticsText.Get("KindMutualAidClaim", "Mutual aid or reimbursement claim", culture),
			_ => LaborAnalyticsText.Get("KindOther", "Other", culture)
		};

		/// <summary>RFC 4180 CSV; a text cell that a spreadsheet would run as a formula is prefixed with an apostrophe (numbers are left alone).</summary>
		public static string Csv(IEnumerable<IReadOnlyList<string>> rows)
		{
			var text = new StringBuilder();
			foreach (var row in rows)
				text.Append(string.Join(",", row.Select(Cell))).Append("\r\n");
			return text.ToString();
		}

		public static string Cell(string value)
		{
			if (string.IsNullOrEmpty(value)) return string.Empty;
			if ("=+-@\t\r".IndexOf(value[0]) >= 0 && !decimal.TryParse(value, NumberStyles.Number, Invariant, out _)) value = "'" + value;
			if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0) value = "\"" + value.Replace("\"", "\"\"") + "\"";
			return value;
		}
	}
}
