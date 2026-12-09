using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Roster;
using Resgrid.Model.ShiftPacks;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>The credit sync of <see cref="ActivityPointsService"/>: derived credits for a program year, idempotent and bounded per run.</summary>
	public sealed partial class ActivityPointsService
	{
		/// <summary>Calendar items looked up one by one when a check-in's item is not among the department's schedule items (an older item kind);
		/// past it the run is incomplete.</summary>
		private const int MaxCalendarLookups = 200;

		/// <summary>Longest calendar attendance credited in hours (a check-out left open longer is not counted as hours).</summary>
		private const decimal MaxCalendarHours = 48m;

		/// <summary>One credit the sources say the member earned.</summary>
		internal sealed class Candidate
		{
			public string UserId { get; init; }
			public string CategoryKey { get; init; }
			public string SourceRef { get; init; }
			public DateTime OccurredOn { get; init; }
			public decimal Quantity { get; init; }
			public string Label { get; init; }
			public int SourceKind { get; init; }
		}

		private static readonly HashSet<int> CalendarKinds = new HashSet<int>
		{
			(int)ActivityKinds.Drill, (int)ActivityKinds.Standby, (int)ActivityKinds.Meeting, (int)ActivityKinds.Event
		};

		/// <summary>The categories the sync writes credits for: everything but Flat units, Office and Other, and calendar kinds without types.</summary>
		public static bool IsDerived(ActivityPointsCategory category)
		{
			if (category == null || !category.Enabled || category.Unit == (int)ActivityCreditUnits.Flat) return false;
			switch ((ActivityKinds)category.Kind)
			{
				case ActivityKinds.CallResponse:
				case ActivityKinds.OnScene:
				case ActivityKinds.Training:
				case ActivityKinds.DutyShift:
					return true;
				case ActivityKinds.Drill:
				case ActivityKinds.Standby:
				case ActivityKinds.Meeting:
				case ActivityKinds.Event:
					return category.CalendarTypeIds != null && category.CalendarTypeIds.Count > 0;
				default:
					return false;
			}
		}

		public async Task<ActivityPointsSyncResult> SyncAsync(int departmentId, string userId, int year, CancellationToken cancellationToken = default)
		{
			var ctx = await CtxAsync(departmentId, userId);
			RequireManage(ctx);
			RequireProgram(ctx);
			ValidateYear(year);
			var result = await SyncCoreAsync(ctx, year, cancellationToken);
			if (result.Complete)
			{
				try
				{
					if (_cache != null)
						await _cache.SetStringAsync(SyncMarkerKey(ctx, year), "1", SyncCooldown);
				}
				catch (Exception ex) { Logging.LogException(ex, "Activity points: the sync marker could not be written."); }
			}
			return result;
		}

		private async Task<ActivityPointsSyncResult> SyncCoreAsync(Ctx ctx, int year, CancellationToken cancellationToken)
		{
			var result = new ActivityPointsSyncResult { Year = year };
			var program = ctx.Program;
			var categories = (program?.Categories ?? new List<ActivityPointsCategory>()).Where(IsDerived).ToList();
			if (categories.Count == 0) return result;

			var (start, end) = ActivityPointsYears.Range(year, program.YearStartMonth);
			var now = Now;
			var fromUtc = ToUtc(ctx.Department, start);
			var untilUtc = ToUtc(ctx.Department, end);
			if (untilUtc > now) untilUtc = now;
			if (untilUtc <= fromUtc) return result;

			// While a maintenance operation has paused data entry the sync writes nothing (a report stays read-only) and says so.
			if (await IsDepartmentLockedAsync(ctx.DepartmentId))
			{
				result.Locked = true;
				result.Complete = false;
				return result;
			}

			var members = await MembersAsync(ctx.DepartmentId);
			var candidates = new List<Candidate>();

			async Task Read(string source, Func<Task<List<Candidate>>> read)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try { candidates.AddRange(await read() ?? new List<Candidate>()); }
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Logging.LogException(ex, "Activity points: the " + source + " source could not be read for the sync.");
					result.NotRead.Add(source);
					result.Complete = false;
				}
			}

			var callCategories = categories.Where(c => c.Kind == (int)ActivityKinds.CallResponse || c.Kind == (int)ActivityKinds.OnScene).ToList();
			if (callCategories.Count > 0) await Read("calls", () => CallCandidatesAsync(ctx, callCategories, fromUtc, untilUtc));
			var trainingCategories = categories.Where(c => c.Kind == (int)ActivityKinds.Training).ToList();
			if (trainingCategories.Count > 0) await Read("training", () => TrainingCandidatesAsync(ctx, trainingCategories, fromUtc, untilUtc));
			var calendarCategories = categories.Where(c => CalendarKinds.Contains(c.Kind)).ToList();
			if (calendarCategories.Count > 0) await Read("calendar", () => CalendarCandidatesAsync(ctx, calendarCategories, fromUtc, untilUtc, result));
			var dutyCategories = categories.Where(c => c.Kind == (int)ActivityKinds.DutyShift).ToList();
			if (dutyCategories.Count > 0) await Read("roster", () => DutyCandidatesAsync(ctx, dutyCategories, fromUtc, untilUtc, cancellationToken));

			var wanted = Select(candidates, members, start, end, ctx.TodayLocal);
			await WriteAsync(ctx, wanted, result, now, cancellationToken);
			return result;
		}

		/// <summary>Current members only, dates inside the program year and not after today, one candidate per member, category and reference
		/// (the oldest first, so a bounded run fills the year from its start).</summary>
		internal static List<Candidate> Select(IEnumerable<Candidate> candidates, IReadOnlyDictionary<string, string> members, DateTime start, DateTime end, DateTime todayLocal)
		{
			var seen = new HashSet<(string, string, string)>();
			var list = new List<Candidate>();
			foreach (var candidate in (candidates ?? Enumerable.Empty<Candidate>()).Where(c => c != null).OrderBy(c => c.OccurredOn).ThenBy(c => c.SourceRef, StringComparer.Ordinal))
			{
				if (string.IsNullOrWhiteSpace(candidate.UserId) || string.IsNullOrWhiteSpace(candidate.SourceRef) || string.IsNullOrWhiteSpace(candidate.CategoryKey)) continue;
				if (!members.TryGetValue(candidate.UserId, out var memberId)) continue;
				var day = candidate.OccurredOn.Date;
				if (day < start || day >= end || day > todayLocal) continue;
				// The stored (two-place) quantity decides: a credit that would be written as zero never takes the member's reference.
				var quantity = ShiftPackMath.Round(candidate.Quantity, 2);
				if (quantity <= 0m || quantity > ActivityPointsLimits.MaxQuantity) continue;
				if (!seen.Add((memberId.ToLowerInvariant(), candidate.CategoryKey.ToLowerInvariant(), candidate.SourceRef))) continue;
				list.Add(new Candidate
				{
					UserId = memberId, CategoryKey = candidate.CategoryKey, SourceRef = candidate.SourceRef, OccurredOn = day, Quantity = quantity,
					Label = Trim(candidate.Label, ActivityPointsLimits.MaxLabelLength), SourceKind = candidate.SourceKind
				});
			}
			return list;
		}

		/// <summary>Inserts the candidates the ledger does not have yet (one existence read per category and 100 references), up to the run's budget.</summary>
		private async Task WriteAsync(Ctx ctx, List<Candidate> wanted, ActivityPointsSyncResult result, DateTime now, CancellationToken cancellationToken)
		{
			var createdBy = ctx.IsSystem ? SystemUserId : ctx.UserId;
			foreach (var category in wanted.GroupBy(c => c.CategoryKey, StringComparer.OrdinalIgnoreCase))
			{
				foreach (var chunk in category.GroupBy(c => c.SourceRef, StringComparer.Ordinal).Select(g => g.ToList()).Chunk(RefChunk))
				{
					cancellationToken.ThrowIfCancellationRequested();
					var refs = chunk.Select(g => g[0].SourceRef).ToArray();
					var existing = new HashSet<(string, string)>();
					for (var skip = 0; ; skip += Page)
					{
						var page = await _rows.ListAsync<ActivityCreditEntry>(ctx.DepartmentId, new { CategoryKey = category.Key, SourceRef = refs }, skip, Page) ?? new List<ActivityCreditEntry>();
						foreach (var row in page)
							if (row?.UserId != null && row.SourceRef != null)
								existing.Add((row.UserId.ToLowerInvariant(), row.SourceRef));
						if (page.Count < Page) break;
					}

					foreach (var candidate in chunk.SelectMany(g => g))
					{
						if (existing.Contains((candidate.UserId.ToLowerInvariant(), candidate.SourceRef))) continue;
						if (result.Added >= ActivityPointsLimits.MaxSyncInsertsPerRun)
						{
							result.LimitReached = true;
							result.Complete = false;
							return;
						}
						var entry = new ActivityCreditEntry
						{
							Id = Guid.NewGuid().ToString(), DepartmentId = ctx.DepartmentId, CreatedOn = now, CreatedBy = createdBy, UserId = candidate.UserId,
							CategoryKey = candidate.CategoryKey, OccurredOn = candidate.OccurredOn, Quantity = candidate.Quantity, SourceKind = candidate.SourceKind,
							SourceRef = candidate.SourceRef, Label = candidate.Label
						};
						Exception failure = null;
						try { await _rows.InsertAsync(entry); }
						catch (DbException ex)
						{
							// Another sync wrote the same credit first (the unique (member, category, reference) index keeps one): skipped only when that
							// credit is really there. Any other failure stops the run incomplete, so the next one retries.
							if (await CreditExistsAsync(entry)) continue;
							failure = ex;
						}
						catch (Exception ex) when (ex is not OperationCanceledException)
						{
							failure = ex;
						}
						if (failure != null)
						{
							Logging.LogException(failure, "Activity points: a synced credit could not be written; the sync stopped.");
							result.NotRead.Add("write");
							result.Complete = false;
							return;
						}
						result.Added++;
						result.AddedByCategory[candidate.CategoryKey] = (result.AddedByCategory.TryGetValue(candidate.CategoryKey, out var n) ? n : 0) + 1;
					}
				}
			}
		}

		/// <summary>The credit with the entry's member, category and source reference is in the ledger (false when it cannot be read).</summary>
		private async Task<bool> CreditExistsAsync(ActivityCreditEntry entry)
		{
			try
			{
				return ((await _rows.ListAsync<ActivityCreditEntry>(entry.DepartmentId, new { UserId = entry.UserId, CategoryKey = entry.CategoryKey, SourceRef = entry.SourceRef }, 0, 1))
					?? new List<ActivityCreditEntry>()).Count > 0;
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Logging.LogException(ex, "Activity points: a failed credit write could not be checked.");
				return false;
			}
		}

		/// <summary>The department is under a maintenance lock (data entry paused). A lock that cannot be read counts as none, like the request filter.</summary>
		private async Task<bool> IsDepartmentLockedAsync(int departmentId)
		{
			if (_departmentLocks == null) return false;
			try { return await _departmentLocks.IsDepartmentLockedAsync(departmentId); }
			catch (Exception ex)
			{
				Logging.LogException(ex, "Activity points: the department lock could not be read.");
				return false;
			}
		}

		/// <summary>Month-long windows over [fromUtc, untilUtc) (the action log and roster reads stay bounded).</summary>
		internal static IEnumerable<(DateTime From, DateTime Until)> Months(DateTime fromUtc, DateTime untilUtc)
		{
			for (var from = fromUtc; from < untilUtc;)
			{
				var until = from.AddMonths(1);
				if (until > untilUtc) until = untilUtc;
				yield return (from, until);
				from = until;
			}
		}

		// ---------------------------------------------------------------- calls

		/// <summary>
		/// Call responses and on-scene credits, dated by the call's logged day and only for calls logged in the window that are not deleted (the
		/// percent-of-calls denominator counts the same calls). Activity is read a day past the window so a response just after midnight on the
		/// year's last day still counts.
		/// </summary>
		private async Task<List<Candidate>> CallCandidatesAsync(Ctx ctx, List<ActivityPointsCategory> categories, DateTime fromUtc, DateTime untilUtc)
		{
			var calls = new Dictionary<int, Call>();
			foreach (var call in (await _calls.GetAllCallsByDepartmentDateRangeAsync(ctx.DepartmentId, fromUtc, untilUtc)) ?? Enumerable.Empty<Call>())
				if (call != null && call.DepartmentId == ctx.DepartmentId && !call.IsDeleted && call.LoggedOn >= fromUtc && call.LoggedOn < untilUtc)
					calls[call.CallId] = call;
			if (calls.Count == 0) return new List<Candidate>();

			var activityUntil = untilUtc.AddDays(1);
			if (activityUntil > Now) activityUntil = Now;
			var responded = new HashSet<(int, string)>();
			var onScene = new HashSet<(int, string)>();
			var users = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			void Note(HashSet<(int, string)> set, int callId, string userId)
			{
				if (callId <= 0 || string.IsNullOrWhiteSpace(userId) || !calls.ContainsKey(callId)) return;
				users.TryAdd(userId, userId);
				set.Add((callId, userId.ToLowerInvariant()));
			}

			var wantResponded = categories.Any(c => c.Kind == (int)ActivityKinds.CallResponse);
			var wantOnScene = categories.Any(c => c.Kind == (int)ActivityKinds.OnScene);
			Dictionary<int, int> baseTypes = null;
			if (wantOnScene)
				baseTypes = CallStatusLinkage.BuildBaseTypeMap(await _customStates.GetAllCustomStatesForDepartmentAsync(ctx.DepartmentId), CustomStateTypes.Personnel);

			foreach (var (from, until) in Months(fromUtc, activityUntil))
			{
				// Responded is SM7's per-call pay rule: a status toward the call or a check-in on it.
				foreach (var activity in (await _paySources.GetCallActivityAsync(ctx.DepartmentId, from, until)) ?? new List<WorkforceCallActivity>())
				{
					if (activity == null) continue;
					if (wantResponded && (activity.Responded || activity.CheckedIn)) Note(responded, activity.CallId, activity.UserId);
					if (wantOnScene && activity.CheckedIn) Note(onScene, activity.CallId, activity.UserId);
				}
				if (!wantOnScene) continue;
				foreach (var log in (await _actionLogs.GetAllActionLogsInDateRangeAsync(ctx.DepartmentId, from, until)) ?? new List<ActionLog>())
				{
					if (log == null || log.DepartmentId != ctx.DepartmentId) continue;
					var callId = CallStatusLinkage.LinkedCallId(log.DestinationId, log.DestinationType);
					if (!callId.HasValue) continue;
					var baseType = baseTypes.TryGetValue(log.ActionTypeId, out var custom) ? custom : (int)BuiltInStatusBaseTypes.ForPersonnelStatus(log.ActionTypeId);
					if (OnSceneBaseTypes.Contains(baseType)) Note(onScene, callId.Value, log.UserId);
				}
			}

			var list = new List<Candidate>();
			void Emit(HashSet<(int, string)> set, ActivityKinds kind)
			{
				foreach (var category in categories.Where(c => c.Kind == (int)kind))
					foreach (var (callId, user) in set)
					{
						var call = calls[callId];
						list.Add(new Candidate
						{
							UserId = users.TryGetValue(user, out var id) ? id : user, CategoryKey = category.Key, SourceRef = "call:" + callId.ToString(CultureInfo.InvariantCulture),
							OccurredOn = Local(ctx.Department, call.LoggedOn).Date, Quantity = 1m,
							Label = string.IsNullOrWhiteSpace(call.Number) ? callId.ToString(CultureInfo.InvariantCulture) : call.Number,
							SourceKind = (int)ActivityCreditSourceKinds.Call
						});
					}
			}
			Emit(responded, ActivityKinds.CallResponse);
			Emit(onScene, ActivityKinds.OnScene);
			return list;
		}

		// ---------------------------------------------------------------- training

		/// <summary>
		/// Verified transcript records of the training sources completed in the window, one credit per session (records the transcript links as
		/// one session count once, with the hours of the one that carries them).
		/// </summary>
		private async Task<List<Candidate>> TrainingCandidatesAsync(Ctx ctx, List<ActivityPointsCategory> categories, DateTime fromUtc, DateTime untilUtc)
		{
			var records = new List<LearningRecord>();
			for (var skip = 0; ; skip += Page)
			{
				var page = await _learning.QueryAsync(new LearningRecordQuery
				{
					DepartmentId = ctx.DepartmentId, From = fromUtc, To = untilUtc, Statuses = new List<int> { (int)LearningRecordStatuses.Verified },
					SourceKinds = TrainingSourceKinds.ToList(), Skip = skip, Take = Page
				}) ?? new List<LearningRecord>();
				records.AddRange(page);
				if (page.Count < Page) break;
			}

			var list = new List<Candidate>();
			var sessions = records
				.Where(r => r != null && r.DepartmentId == ctx.DepartmentId && r.Status == (int)LearningRecordStatuses.Verified && !string.IsNullOrWhiteSpace(r.UserId) &&
				            !r.UserId.StartsWith(LearningRecordQuery.ExternalLearnerUserIdPrefix, StringComparison.OrdinalIgnoreCase))
				.GroupBy(r => (User: r.UserId.ToLowerInvariant(), Ref: TrainingRef(r)));
			foreach (var session in sessions)
			{
				var first = session.OrderBy(r => r.CompletedOn).First();
				var hours = session.Max(r => r.Hours);
				foreach (var category in categories)
				{
					var quantity = category.Unit == (int)ActivityCreditUnits.Hour ? ShiftPackMath.Round(hours, 2) : 1m;
					if (quantity <= 0m) continue;
					list.Add(new Candidate
					{
						UserId = first.UserId, CategoryKey = category.Key, SourceRef = session.Key.Ref, OccurredOn = Local(ctx.Department, first.CompletedOn).Date,
						Quantity = quantity, Label = first.Title, SourceKind = (int)ActivityCreditSourceKinds.Training
					});
				}
			}
			return list;
		}

		// ---------------------------------------------------------------- calendar

		/// <summary>
		/// Check-ins on calendar items of the category's types: one credit per member and item (hours from check-in to check-out). The check-in's
		/// time decides the year, so every schedule item of the department is read (an edited check-in can sit far from its item's dates); an older
		/// item kind is looked up by id, and past <see cref="MaxCalendarLookups"/> the run is marked incomplete rather than dropping attendance.
		/// </summary>
		private async Task<List<Candidate>> CalendarCandidatesAsync(Ctx ctx, List<ActivityPointsCategory> categories, DateTime fromUtc, DateTime untilUtc,
			ActivityPointsSyncResult result)
		{
			var checkIns = ((await _calendar.GetCheckInsByDepartmentDateRangeAsync(ctx.DepartmentId, fromUtc, untilUtc)) ?? new List<CalendarItemCheckIn>())
				.Where(c => c != null && c.DepartmentId == ctx.DepartmentId && !string.IsNullOrWhiteSpace(c.UserId) && c.CheckInTime >= fromUtc && c.CheckInTime < untilUtc)
				.ToList();
			if (checkIns.Count == 0) return new List<Candidate>();

			// The same single read the range overload makes (it filters the department's items in memory), without the date filter.
			var items = new Dictionary<int, CalendarItem>();
			foreach (var item in (await _calendar.GetAllCalendarItemsForDepartmentAsync(ctx.DepartmentId)) ?? new List<CalendarItem>())
				if (item != null && item.DepartmentId == ctx.DepartmentId)
					items[item.CalendarItemId] = item;
			var lookups = 0;
			foreach (var id in checkIns.Select(c => c.CalendarItemId).Distinct().Where(id => !items.ContainsKey(id)).OrderBy(id => id))
			{
				if (++lookups > MaxCalendarLookups)
				{
					Logging.LogError("Activity points: more than " + MaxCalendarLookups.ToString(CultureInfo.InvariantCulture) + " calendar items had to be looked up one by one for department "
						+ ctx.DepartmentId.ToString(CultureInfo.InvariantCulture) + "; the sync is incomplete.");
					if (!result.NotRead.Contains("calendar")) result.NotRead.Add("calendar");
					result.Complete = false;
					break;
				}
				var item = await _calendar.GetCalendarItemByIdAsync(id);
				if (item != null && item.DepartmentId == ctx.DepartmentId) items[id] = item;
			}

			var list = new List<Candidate>();
			foreach (var attendance in checkIns.Where(c => items.ContainsKey(c.CalendarItemId)).GroupBy(c => (c.CalendarItemId, User: c.UserId.ToLowerInvariant())))
			{
				var item = items[attendance.Key.CalendarItemId];
				var first = attendance.OrderBy(c => c.CheckInTime).First();
				var hours = Math.Min(MaxCalendarHours, attendance.Sum(c => CheckInHours(c)));
				foreach (var category in categories.Where(c => c.CalendarTypeIds != null && c.CalendarTypeIds.Contains(item.ItemType)))
				{
					var quantity = category.Unit == (int)ActivityCreditUnits.Hour ? ShiftPackMath.Round(hours, 2) : 1m;
					if (quantity <= 0m) continue;
					list.Add(new Candidate
					{
						UserId = first.UserId, CategoryKey = category.Key, SourceRef = "calendar:" + item.CalendarItemId.ToString(CultureInfo.InvariantCulture),
						OccurredOn = Local(ctx.Department, first.CheckInTime).Date, Quantity = quantity, Label = item.Title, SourceKind = (int)ActivityCreditSourceKinds.Calendar
					});
				}
			}
			return list;
		}

		/// <summary>Hours of one attendance: check-in to check-out, nothing without a check-out or past <see cref="MaxCalendarHours"/>.</summary>
		public static decimal CheckInHours(CalendarItemCheckIn checkIn)
		{
			if (checkIn?.CheckOutTime == null || checkIn.CheckOutTime.Value <= checkIn.CheckInTime) return 0m;
			var hours = (decimal)(checkIn.CheckOutTime.Value - checkIn.CheckInTime).TotalHours;
			return hours > MaxCalendarHours ? 0m : ShiftPackMath.Round(hours, 2);
		}

		// ---------------------------------------------------------------- duty shifts

		/// <summary>
		/// Shift days the roster resolver puts the member on duty for (confirmed, not on leave): one credit per member and shift day (hours: all the
		/// day's on-duty segments), written only once every one of them has ended, so an early relief segment never credits the day short. The day
		/// belongs to the window its first segment starts in; the roster is read a longest shift either side so no segment of such a day is missed.
		/// </summary>
		private async Task<List<Candidate>> DutyCandidatesAsync(Ctx ctx, List<ActivityPointsCategory> categories, DateTime fromUtc, DateTime untilUtc,
			CancellationToken cancellationToken)
		{
			var now = Now;
			var span = Math.Max(2, await _roster.GetLookBackDaysAsync(ctx.DepartmentId));
			var segments = new Dictionary<(string User, int Day, DateTime Start, DateTime End), RosterSegment>();
			foreach (var (from, until) in Months(fromUtc.AddDays(-span), untilUtc.AddDays(span)))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var window = await _roster.ResolveAsync(ctx.DepartmentId, from, until, new RosterResolveOptions { IncludeStatic = false }, cancellationToken);
				foreach (var segment in window?.Segments ?? new List<RosterSegment>())
				{
					if (segment == null || !segment.IsOnDuty || !segment.ShiftDayId.HasValue || string.IsNullOrWhiteSpace(segment.UserId)) continue;
					segments.TryAdd((segment.UserId.ToLowerInvariant(), segment.ShiftDayId.Value, segment.StartsOnUtc, segment.EndsOnUtc), segment);
				}
			}

			var list = new List<Candidate>();
			foreach (var day in segments.Values.GroupBy(s => (User: s.UserId.ToLowerInvariant(), Day: s.ShiftDayId.Value)))
			{
				if (day.Any(s => s.EndsOnUtc > now)) continue;
				var first = day.OrderBy(s => s.StartsOnUtc).First();
				if (first.StartsOnUtc < fromUtc || first.StartsOnUtc >= untilUtc) continue;
				var hours = day.Sum(s => s.Hours);
				foreach (var category in categories)
				{
					var quantity = category.Unit == (int)ActivityCreditUnits.Hour ? ShiftPackMath.Round(hours, 2) : 1m;
					if (quantity <= 0m) continue;
					list.Add(new Candidate
					{
						UserId = first.UserId, CategoryKey = category.Key, SourceRef = "shiftday:" + day.Key.Day.ToString(CultureInfo.InvariantCulture),
						OccurredOn = Local(ctx.Department, first.StartsOnUtc).Date, Quantity = quantity, Label = first.ShiftName, SourceKind = (int)ActivityCreditSourceKinds.ShiftDay
					});
				}
			}
			return list;
		}
	}
}
