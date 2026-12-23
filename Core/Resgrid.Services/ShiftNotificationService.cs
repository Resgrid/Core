using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;

namespace Resgrid.Services
{
	/// <summary>
	/// Shift notices (shifts plan SM1, SF-19, §8 "Notification noise"). Every shift notice goes through <see cref="NotifyAsync"/>: the department
	/// policy (setting 158), the member's opt-outs and digest choice and quiet hours decide per member (the pure
	/// <see cref="ShiftNotificationGate"/>); approval notices also reach the policy's approver roles; a department may exempt shift notices from
	/// staffing suppression. Held notices wait in ShiftNotificationQueue for worker 107 (<see cref="RunAsync"/>), which also sends the
	/// before-shift reminder and raises ShiftDayStarting (356). Outbound text is English (project policy for outbound messages).
	/// </summary>
	public class ShiftNotificationService : IShiftNotificationService
	{
		/// <summary>Due held notices read per batch, and batches per pass.</summary>
		public const int QueueBatchSize = 500;
		public const int MaxQueueBatches = 10;

		/// <summary>Lines of a folded digest; the rest is counted.</summary>
		public const int MaxDigestLines = 10;

		/// <summary>How long after its start a day still gets its starting pass (a late worker run, or a lead of 0).</summary>
		public const int StartingGraceMinutes = 15;

		public const string DigestTitle = "Shift updates";

		// Shift days this process already started (ShiftDayId|start ticks → when): the process log is the record, this only saves re-reading it.
		private static readonly ConcurrentDictionary<string, DateTime> StartedInProcess = new ConcurrentDictionary<string, DateTime>();

		private readonly ICommunicationService _communication;
		private readonly IDepartmentSettingsService _settings;
		private readonly IDepartmentsService _departments;
		private readonly IUserProfileService _profiles;
		private readonly IPersonnelRolesService _roles;
		private readonly IShiftNotificationPreferencesRepository _preferences;
		private readonly IShiftNotificationQueueRepository _queue;
		private readonly IEventAggregator _events;
		private readonly IRosterReadRepository _rosterRead;
		private readonly IShiftCoverageAlertsRepository _shiftDayDepartments;
		private readonly IProcessLogRepository _processLogs;
		private readonly ILogService _logs;
		private readonly Lazy<IShiftsService> _shifts;
		private readonly Lazy<IShiftDispatchersService> _dispatchers;

		public ShiftNotificationService(ICommunicationService communication, IDepartmentSettingsService settings, IDepartmentsService departments,
			IUserProfileService profiles, IPersonnelRolesService roles, IShiftNotificationPreferencesRepository preferences,
			IShiftNotificationQueueRepository queue, IEventAggregator events, IRosterReadRepository rosterRead,
			IShiftCoverageAlertsRepository shiftDayDepartments, IProcessLogRepository processLogs, ILogService logs, Lazy<IShiftsService> shifts,
			Lazy<IShiftDispatchersService> dispatchers)
		{
			_communication = communication;
			_settings = settings;
			_departments = departments;
			_profiles = profiles;
			_roles = roles;
			_preferences = preferences;
			_queue = queue;
			_events = events;
			_rosterRead = rosterRead;
			_shiftDayDepartments = shiftDayDepartments;
			_processLogs = processLogs;
			_logs = logs;
			_shifts = shifts;
			_dispatchers = dispatchers;
		}

		/// <summary>Tests: forget the shift days this process already started.</summary>
		public static void ForgetStartedDays() => StartedInProcess.Clear();

		#region Notices

		public async Task<ShiftNoticeResult> NotifyAsync(ShiftNotice notice, CancellationToken cancellationToken = default)
		{
			var result = new ShiftNoticeResult();
			if (notice == null || notice.DepartmentId <= 0 || String.IsNullOrWhiteSpace(notice.Message))
				return result;

			var policy = await GetPolicyAsync(notice.DepartmentId);
			var recipients = new List<string>(Distinct(notice.RecipientUserIds));

			if (notice.Category == ShiftNotificationCategories.Approvals)
				recipients = Distinct(recipients.Concat(await ApproverRoleMemberIdsAsync(notice.DepartmentId, policy))).ToList();

			var excluded = new HashSet<string>(Distinct(notice.ExcludeUserIds), StringComparer.OrdinalIgnoreCase);
			recipients = recipients.Where(x => !excluded.Contains(x)).ToList();
			result.Recipients = recipients.Count;

			if (recipients.Count == 0)
				return result;

			var department = notice.Department ?? await _departments.GetDepartmentByIdAsync(notice.DepartmentId, false);
			var nowUtc = DateTime.SpecifyKind(notice.NowUtc ?? DateTime.UtcNow, DateTimeKind.Utc);
			var nowLocal = department != null ? nowUtc.TimeConverter(department) : nowUtc;
			var eventCode = !String.IsNullOrWhiteSpace(notice.EventCode) ? notice.EventCode : ShiftNotificationGate.PushCodeFor(notice.ShiftDayId);
			var preferences = await PreferencesByUserAsync(notice.DepartmentId);

			var sendNow = new List<string>();
			foreach (var userId in recipients)
			{
				preferences.TryGetValue(userId, out var preference);
				var decision = ShiftNotificationGate.Decide(policy, preference, notice.Category, notice.Urgent, nowLocal, local => ToUtc(local, department));

				switch (decision.Decision)
				{
					case ShiftNotificationDecisions.SendNow:
						sendNow.Add(userId);
						break;
					case ShiftNotificationDecisions.Defer:
					case ShiftNotificationDecisions.Digest:
						try
						{
							await _queue.InsertAsync(new ShiftNotificationQueueEntry
							{
								DepartmentId = notice.DepartmentId,
								UserId = userId,
								Category = (int)notice.Category,
								Decision = (int)decision.Decision,
								Title = notice.Title,
								Message = notice.Message,
								EventCode = eventCode,
								ShiftId = notice.ShiftId,
								ShiftDayId = notice.ShiftDayId,
								CreatedOnUtc = nowUtc,
								DueOnUtc = decision.DueOnUtc ?? nowUtc
							}, cancellationToken);

							if (decision.Decision == ShiftNotificationDecisions.Defer)
								result.Deferred++;
							else
								result.Digested++;
						}
						catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
						{
							throw;
						}
						catch (Exception ex)
						{
							// Held rows are best effort: a failed write sends the notice now rather than losing it.
							Logging.LogException(ex, $"Shift notices: a held notice could not be stored for department {notice.DepartmentId}; sending it now.");
							sendNow.Add(userId);
						}
						break;
					default:
						result.Dropped++;
						break;
				}
			}

			if (sendNow.Count == 0)
				return result;

			var departmentNumber = notice.DepartmentNumber ?? await DepartmentNumberAsync(notice.DepartmentId);
			var profiles = await ProfilesAsync(sendNow);

			foreach (var userId in sendNow)
			{
				result.Sent++;
				profiles.TryGetValue(userId, out var profile);
				if (await SendAsync(userId, notice.DepartmentId, notice.Message, departmentNumber, department, notice.Title, profile, eventCode,
					    policy.ExemptFromStaffingSuppression))
					result.Delivered++;
			}

			return result;
		}

		private async Task<bool> SendAsync(string userId, int departmentId, string message, string departmentNumber, Department department, string title,
			UserProfile profile, string eventCode, bool exemptFromStaffingSuppression)
		{
			try
			{
				return await _communication.SendShiftNotificationAsync(userId, departmentId, message, departmentNumber, department,
					String.IsNullOrWhiteSpace(title) ? "Shifts" : title, profile, eventCode, exemptFromStaffingSuppression);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shift notices: a notice could not be sent in department {departmentId}.");
				return false;
			}
		}

		/// <summary>Members of the policy's approver roles; only roles of this department count (a stored id from elsewhere is ignored).</summary>
		private async Task<List<string>> ApproverRoleMemberIdsAsync(int departmentId, ShiftNotificationPolicy policy)
		{
			var ids = new List<string>();
			var roleIds = policy?.ApproverRoleIds ?? new List<int>();
			if (roleIds.Count == 0)
				return ids;

			try
			{
				var departmentRoleIds = new HashSet<int>(((await _roles.GetRolesForDepartmentAsync(departmentId)) ?? new List<PersonnelRole>())
					.Where(x => x != null).Select(x => x.PersonnelRoleId));

				foreach (var roleId in roleIds.Where(departmentRoleIds.Contains).Distinct())
					ids.AddRange(((await _roles.GetAllMembersOfRoleAsync(roleId)) ?? new List<PersonnelRoleUser>())
						.Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId)).Select(x => x.UserId));
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shift notices: the approver roles of department {departmentId} could not be read.");
			}

			return ids;
		}

		#endregion Notices

		#region Policy and member choices

		public Task<ShiftNotificationPolicy> GetPolicyAsync(int departmentId, bool bypassCache = false) => PolicyAsync(departmentId, bypassCache);

		private async Task<ShiftNotificationPolicy> PolicyAsync(int departmentId, bool bypassCache = false)
		{
			try
			{
				return (await _settings.GetShiftNotificationPolicyAsync(departmentId, bypassCache) ?? new ShiftNotificationPolicy()).Normalized();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shift notices: the policy of department {departmentId} could not be read; the defaults apply.");
				return new ShiftNotificationPolicy().Normalized();
			}
		}

		public async Task<ShiftNotificationPolicy> SavePolicyAsync(int departmentId, ShiftNotificationPolicy policy, string actorUserId, string ipAddress,
			string userAgent, CancellationToken cancellationToken = default)
		{
			var before = await PolicyAsync(departmentId, true);
			var normalized = (policy ?? new ShiftNotificationPolicy()).Normalized();

			// Only this department's roles can be approver roles.
			var departmentRoleIds = new HashSet<int>(((await _roles.GetRolesForDepartmentAsync(departmentId)) ?? new List<PersonnelRole>())
				.Where(x => x != null).Select(x => x.PersonnelRoleId));
			normalized.ApproverRoleIds = normalized.ApproverRoleIds.Where(departmentRoleIds.Contains).ToList();

			await _settings.SetShiftNotificationPolicyAsync(departmentId, normalized, cancellationToken);

			try
			{
				_events?.SendMessage(new AuditEvent
				{
					DepartmentId = departmentId,
					UserId = actorUserId,
					Type = AuditLogTypes.ShiftNotificationPolicyChanged,
					Before = JsonConvert.SerializeObject(PolicySnapshot(departmentId, before)),
					After = JsonConvert.SerializeObject(PolicySnapshot(departmentId, normalized)),
					Successful = true,
					IpAddress = ipAddress,
					UserAgent = userAgent,
					ServerName = Environment.MachineName
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shift notices: the policy audit event could not be raised.");
			}

			return normalized;
		}

		/// <summary>The audit snapshot (ids, flags and minutes only).</summary>
		public static object PolicySnapshot(int departmentId, ShiftNotificationPolicy policy) => new
		{
			DepartmentId = departmentId,
			policy.DigestAllowed,
			policy.DigestMinuteOfDay,
			policy.QuietHoursEnabled,
			policy.QuietStartMinute,
			policy.QuietEndMinute,
			policy.ExemptFromStaffingSuppression,
			ApproverRoleIds = policy.ApproverRoleIds ?? new List<int>(),
			policy.StartingLeadMinutes,
			policy.RemindersEnabled
		};

		/// <summary>Every category a member can opt out of.</summary>
		public const int AllCategories = (int)(ShiftNotificationCategories.ShiftChanges | ShiftNotificationCategories.Assignments |
		                                       ShiftNotificationCategories.SignupDecisions | ShiftNotificationCategories.Trades |
		                                       ShiftNotificationCategories.Approvals | ShiftNotificationCategories.Reminders);

		public async Task<ShiftNotificationChoices> GetChoicesAsync(int departmentId, string userId)
		{
			var policy = await PolicyAsync(departmentId);
			var preference = String.IsNullOrWhiteSpace(userId) ? null : await _preferences.GetForUserAsync(departmentId, userId);
			return ChoicesOf(policy, preference);
		}

		public async Task<ShiftNotificationChoices> SaveChoicesAsync(int departmentId, string userId, int optOutCategories, bool digest,
			CancellationToken cancellationToken = default)
		{
			var policy = await PolicyAsync(departmentId);
			if (String.IsNullOrWhiteSpace(userId))
				return ChoicesOf(policy, null);

			var existing = await _preferences.GetForUserAsync(departmentId, userId);
			var mask = optOutCategories & AllCategories;
			// While the department does not allow digests the member's earlier choice is kept as it was (it applies again if they are allowed).
			var wantsDigest = policy.DigestAllowed ? digest : existing?.Digest ?? false;

			if (existing == null)
			{
				if (mask == 0 && !wantsDigest)
					return ChoicesOf(policy, null);

				existing = new ShiftNotificationPreference { DepartmentId = departmentId, UserId = userId };
			}

			existing.OptOutCategories = mask;
			existing.Digest = wantsDigest;
			existing.UpdatedOnUtc = DateTime.UtcNow;
			existing = await _preferences.SaveOrUpdateAsync(existing, cancellationToken, true);
			return ChoicesOf(policy, existing);
		}

		private static ShiftNotificationChoices ChoicesOf(ShiftNotificationPolicy policy, ShiftNotificationPreference preference) => new ShiftNotificationChoices
		{
			OptOutCategories = preference?.OptOutCategories ?? 0,
			Digest = preference?.Digest ?? false,
			DigestAllowed = policy.DigestAllowed,
			RemindersEnabled = policy.RemindersEnabled,
			DigestMinuteOfDay = policy.DigestMinuteOfDay
		};

		#endregion Policy and member choices

		#region Worker 107

		public async Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			nowUtc = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
			var handled = 0;
			var cache = new PassCache();

			handled += await RunPartAsync("held notices", () => RunQueueAsync(nowUtc, cache, cancellationToken), cancellationToken);
			handled += await RunPartAsync("retention", () => _queue.DeleteOlderThanAsync(nowUtc.AddDays(-ShiftNotificationGate.RetentionDays), cancellationToken),
				cancellationToken);
			handled += await RunPartAsync("starting days", () => RunStartingAsync(nowUtc, cache, cancellationToken), cancellationToken);

			return handled;
		}

		private static async Task<int> RunPartAsync(string name, Func<Task<int>> part, CancellationToken cancellationToken)
		{
			try
			{
				return await part();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shift notices: the {name} pass failed; it runs again on the next pass.");
				return 0;
			}
		}

		/// <summary>Per-pass reads shared by the held-notice and starting passes.</summary>
		private sealed class PassCache
		{
			public readonly Dictionary<int, Department> Departments = new Dictionary<int, Department>();
			public readonly Dictionary<int, ShiftNotificationPolicy> Policies = new Dictionary<int, ShiftNotificationPolicy>();
			public readonly Dictionary<int, Dictionary<string, ShiftNotificationPreference>> Preferences = new Dictionary<int, Dictionary<string, ShiftNotificationPreference>>();
			public readonly Dictionary<int, string> Numbers = new Dictionary<int, string>();
		}

		private async Task<Department> DepartmentAsync(PassCache cache, int departmentId)
		{
			if (!cache.Departments.TryGetValue(departmentId, out var department))
				cache.Departments[departmentId] = department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			return department;
		}

		private async Task<ShiftNotificationPolicy> PolicyAsync(PassCache cache, int departmentId)
		{
			if (!cache.Policies.TryGetValue(departmentId, out var policy))
				cache.Policies[departmentId] = policy = await PolicyAsync(departmentId);
			return policy;
		}

		/// <summary>Sends due deferred notices and folds due digest entries into one notice per member. Each member's rows are claimed by deleting them first, so two hosts never send one twice.</summary>
		private async Task<int> RunQueueAsync(DateTime nowUtc, PassCache cache, CancellationToken cancellationToken)
		{
			var handled = 0;
			var seen = new HashSet<int>();

			for (var batch = 0; batch < MaxQueueBatches; batch++)
			{
				var due = (await _queue.GetDueAsync(nowUtc, QueueBatchSize, cancellationToken) ?? new List<ShiftNotificationQueueEntry>())
					.Where(x => x != null && seen.Add(x.ShiftNotificationQueueEntryId)).ToList();
				if (due.Count == 0)
					break;

				foreach (var member in due.GroupBy(x => (x.DepartmentId, User: (x.UserId ?? "").ToLowerInvariant())))
				{
					cancellationToken.ThrowIfCancellationRequested();
					try
					{
						handled += await SendHeldAsync(member.Key.DepartmentId, member.ToList(), cache, cancellationToken);
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Shift notices: held notices for a member of department {member.Key.DepartmentId} could not be sent.");
					}
				}

				if (due.Count < QueueBatchSize)
					break;
			}

			return handled;
		}

		private async Task<int> SendHeldAsync(int departmentId, List<ShiftNotificationQueueEntry> entries, PassCache cache, CancellationToken cancellationToken)
		{
			var userId = entries.First().UserId;

			// Claim: only the host that removed the rows sends them.
			if (await _queue.DeleteByIdsAsync(entries.Select(x => x.ShiftNotificationQueueEntryId).ToList(), cancellationToken) <= 0)
				return 0;

			if (String.IsNullOrWhiteSpace(userId))
				return 0;

			var department = await DepartmentAsync(cache, departmentId);
			if (department == null)
				return 0;

			var policy = await PolicyAsync(cache, departmentId);
			if (!cache.Preferences.TryGetValue(departmentId, out var preferences))
				cache.Preferences[departmentId] = preferences = await PreferencesByUserAsync(departmentId);
			preferences.TryGetValue(userId, out var preference);

			// An opt-out made while the notice waited still applies.
			bool Wanted(ShiftNotificationQueueEntry entry) => preference == null || (preference.OptOutCategories & entry.Category) == 0;

			if (!cache.Numbers.TryGetValue(departmentId, out var number))
				cache.Numbers[departmentId] = number = await DepartmentNumberAsync(departmentId);

			var sent = 0;
			foreach (var entry in entries.Where(x => x.Decision == (int)ShiftNotificationDecisions.Defer && Wanted(x)).OrderBy(x => x.CreatedOnUtc))
			{
				await SendAsync(userId, departmentId, entry.Message, number, department, entry.Title, null, entry.EventCode, policy.ExemptFromStaffingSuppression);
				sent++;
			}

			var digest = entries.Where(x => x.Decision == (int)ShiftNotificationDecisions.Digest && Wanted(x)).OrderBy(x => x.CreatedOnUtc)
				.ThenBy(x => x.ShiftNotificationQueueEntryId).ToList();
			if (digest.Count > 0)
			{
				var folded = FoldDigest(digest);
				await SendAsync(userId, departmentId, folded.Message, number, department, folded.Title, null, folded.EventCode, policy.ExemptFromStaffingSuppression);
				sent++;
			}

			return sent;
		}

		/// <summary>One member's due digest entries as one notice: a single entry goes as it is; several are listed (up to <see cref="MaxDigestLines"/>).</summary>
		public static ShiftNotice FoldDigest(IReadOnlyList<ShiftNotificationQueueEntry> entries)
		{
			if (entries == null || entries.Count == 0)
				return null;

			if (entries.Count == 1)
				return new ShiftNotice { Title = entries[0].Title, Message = entries[0].Message, EventCode = entries[0].EventCode, ShiftDayId = entries[0].ShiftDayId };

			var lines = entries.Take(MaxDigestLines).Select(x => "- " + x.Message).ToList();
			if (entries.Count > MaxDigestLines)
				lines.Add($"and {entries.Count - MaxDigestLines} more");

			// The push opens the shift day only when every entry is about the same day.
			var codes = entries.Select(x => x.EventCode).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			return new ShiftNotice
			{
				Title = $"{DigestTitle} ({entries.Count})",
				Message = String.Join("\n", lines),
				EventCode = codes.Count == 1 ? codes[0] : null
			};
		}

		/// <summary>
		/// Shift days starting within each department's lead time (a cross-department "departments with shift days" read, then each such department's
		/// days in a three-day local window): the ShiftDayStarting trigger once per day and start instant (process log ShiftDayStarting), and the
		/// reminder to the day's working members when the department sends reminders.
		/// </summary>
		private async Task<int> RunStartingAsync(DateTime nowUtc, PassCache cache, CancellationToken cancellationToken)
		{
			PruneStartedMemory(nowUtc);

			var departmentIds = (await _shiftDayDepartments.GetDepartmentIdsWithShiftDaysAsync(nowUtc.Date.AddDays(-1), nowUtc.Date.AddDays(2), cancellationToken))
				?? new List<int>();
			var due = new List<StartingDay>();

			foreach (var departmentId in departmentIds.Where(x => x > 0).Distinct())
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					due.AddRange(await DueStartingDaysAsync(departmentId, nowUtc, cache, cancellationToken));
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shift notices: the starting days of department {departmentId} could not be read.");
				}
			}

			if (due.Count == 0)
				return 0;

			// One read of the process log for the pass, only when a day this process has not started is due.
			var logged = new HashSet<string>(((await _processLogs.GetByTypeAndSourcesAsync(ProcessLogTypes.ShiftDayStarting,
					due.Select(x => x.Day.ShiftDayId), cancellationToken)) ?? Enumerable.Empty<ProcessLog>())
				.Where(x => x != null)
				.Select(x => StartedKey(x.SourceId, x.TargetRunTime)));

			var handled = 0;
			foreach (var day in due)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var key = StartedKey(day.Day.ShiftDayId, day.StartUtc);
				if (logged.Contains(key))
				{
					StartedInProcess[key] = nowUtc;
					continue;
				}

				try
				{
					// Recorded first: the trigger fires once per day and start even if the reminder below fails.
					await _logs.SetProcessLogAsync(ProcessLogTypes.ShiftDayStarting, day.Day.ShiftDayId,
						DateTime.SpecifyKind(day.StartUtc, DateTimeKind.Unspecified), cancellationToken);
					StartedInProcess[key] = nowUtc;
					handled += await StartDayAsync(day, nowUtc, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shift notices: shift day {day.Day.ShiftDayId} could not be started.");
				}
			}

			return handled;
		}

		private sealed class StartingDay
		{
			public Department Department { get; set; }
			public ShiftNotificationPolicy Policy { get; set; }
			public ShiftDay Day { get; set; }
			public Shift Shift { get; set; }
			public DateTime StartUtc { get; set; }
			public DateTime EndUtc { get; set; }
		}

		/// <summary>True when <paramref name="nowUtc"/> is inside [start − lead, start + grace).</summary>
		public static bool IsStartingDue(DateTime startUtc, DateTime nowUtc, int leadMinutes) =>
			nowUtc >= startUtc.AddMinutes(-Math.Max(0, leadMinutes)) && nowUtc < startUtc.AddMinutes(StartingGraceMinutes);

		private async Task<List<StartingDay>> DueStartingDaysAsync(int departmentId, DateTime nowUtc, PassCache cache, CancellationToken cancellationToken)
		{
			var due = new List<StartingDay>();
			var department = await DepartmentAsync(cache, departmentId);
			if (department == null)
				return due;

			var policy = await PolicyAsync(cache, departmentId);
			var today = nowUtc.TimeConverter(department).Date;
			var days = await _rosterRead.GetShiftDaysInRangeAsync(departmentId, today.AddDays(-1), today.AddDays(2), cancellationToken) ?? new List<ShiftDay>();
			List<Shift> shifts = null;

			foreach (var day in days.Where(x => x != null && x.ShiftDayId > 0))
			{
				// Shift definitions are read only when a day has no stored instants, or to name the shift of a due day.
				DateTime startUtc, endUtc;
				Shift shift = null;
				if (day.StartsOnUtc.HasValue && day.EndsOnUtc.HasValue && day.EndsOnUtc.Value > day.StartsOnUtc.Value)
				{
					startUtc = DateTime.SpecifyKind(day.StartsOnUtc.Value, DateTimeKind.Utc);
					endUtc = DateTime.SpecifyKind(day.EndsOnUtc.Value, DateTimeKind.Utc);
				}
				else
				{
					shifts ??= await _rosterRead.GetShiftDefinitionsAsync(departmentId, cancellationToken) ?? new List<Shift>();
					shift = shifts.FirstOrDefault(x => x != null && x.ShiftId == day.ShiftId);
					if (shift == null)
						continue;
					(startUtc, endUtc) = ShiftTimes.UtcWindow(day, shift, department);
				}

				if (!IsStartingDue(startUtc, nowUtc, policy.StartingLeadMinutes) || StartedInProcess.ContainsKey(StartedKey(day.ShiftDayId, startUtc)))
					continue;

				if (shift == null)
				{
					shifts ??= await _rosterRead.GetShiftDefinitionsAsync(departmentId, cancellationToken) ?? new List<Shift>();
					shift = shifts.FirstOrDefault(x => x != null && x.ShiftId == day.ShiftId);
					if (shift == null)
						continue;
				}

				due.Add(new StartingDay { Department = department, Policy = policy, Day = day, Shift = shift, StartUtc = startUtc, EndUtc = endUtc });
			}

			return due;
		}

		private async Task<int> StartDayAsync(StartingDay day, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var shift = day.Shift;

			ContentWorkflowContext.Publish(_events, new ShiftWorkflowEvent
			{
				DepartmentId = day.Department.DepartmentId,
				Change = ShiftWorkflowChanges.ShiftDayStarting,
				ShiftId = shift.ShiftId,
				ShiftDayId = day.Day.ShiftDayId,
				ShiftName = shift.Name,
				ShiftCode = shift.Code,
				AssignmentType = ((ShiftAssignmentTypes)shift.AssignmentType).ToString(),
				StartsOn = day.StartUtc,
				EndsOn = day.EndUtc,
				LeadMinutes = day.Policy.StartingLeadMinutes,
				OccurredOn = nowUtc
			});

			if (!day.Policy.RemindersEnabled)
				return 1;

			var recipients = new List<string>();
			var schedule = await _shifts.Value.GetShiftDayScheduleAsync(day.Day.ShiftDayId);
			if (schedule?.Roster != null)
				recipients.AddRange(schedule.Roster.Where(x => x != null && x.IsOnDuty()).Select(x => x.UserId));

			try
			{
				// Dispatchers on the day's dispatch roster (M0324) work it too: a dispatch-only shift has nobody else.
				var dispatchers = await _dispatchers.Value.GetDayRosterAsync(day.Department.DepartmentId, day.Day.ShiftDayId);
				recipients.AddRange((dispatchers ?? new List<DispatcherDutyWindow>()).Where(x => x != null && x.IsOnDuty)
					.Select(x => x.UserId));
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shift notices: the dispatch roster of shift day {day.Day.ShiftDayId} could not be read.");
			}

			var startLocal = day.StartUtc.TimeConverter(day.Department);
			await NotifyAsync(new ShiftNotice
			{
				DepartmentId = day.Department.DepartmentId,
				Department = day.Department,
				RecipientUserIds = recipients,
				Category = ShiftNotificationCategories.Reminders,
				ShiftId = shift.ShiftId,
				ShiftDayId = day.Day.ShiftDayId,
				Title = shift.Name,
				Message = StartingReminderText(shift.Name, startLocal),
				NowUtc = nowUtc
			}, cancellationToken);

			return 1;
		}

		/// <summary>The lead reminder (English, like the 24-hour notice).</summary>
		public static string StartingReminderText(string shiftName, DateTime startLocal) =>
			$"Shift ({shiftName}) starts at {startLocal.ToShortTimeString()} on {startLocal.ToShortDateString()}";

		private static string StartedKey(int shiftDayId, DateTime startUtc) => $"{shiftDayId}|{startUtc.Ticks}";

		private static void PruneStartedMemory(DateTime nowUtc)
		{
			foreach (var item in StartedInProcess.Where(x => x.Value < nowUtc.AddDays(-2)).ToList())
				StartedInProcess.TryRemove(item.Key, out _);
		}

		#endregion Worker 107

		#region Helpers

		private static IEnumerable<string> Distinct(IEnumerable<string> userIds) =>
			(userIds ?? Enumerable.Empty<string>()).Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase);

		private static DateTime ToUtc(DateTime local, Department department) =>
			department == null ? DateTime.SpecifyKind(local, DateTimeKind.Utc)
				: DateTime.SpecifyKind(DateTime.SpecifyKind(local, DateTimeKind.Unspecified).DepartmentLocalToUtc(department), DateTimeKind.Utc);

		private async Task<Dictionary<string, ShiftNotificationPreference>> PreferencesByUserAsync(int departmentId)
		{
			var map = new Dictionary<string, ShiftNotificationPreference>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var preference in (await _preferences.GetForDepartmentAsync(departmentId)) ?? new List<ShiftNotificationPreference>())
					if (preference != null && !String.IsNullOrWhiteSpace(preference.UserId))
						map[preference.UserId] = preference;
			}
			catch (Exception ex)
			{
				// Without the members' choices every notice goes singly, as before SM1.
				Logging.LogException(ex, $"Shift notices: the member preferences of department {departmentId} could not be read.");
			}

			return map;
		}

		private async Task<Dictionary<string, UserProfile>> ProfilesAsync(List<string> userIds)
		{
			var map = new Dictionary<string, UserProfile>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var profile in (await _profiles.GetSelectedUserProfilesAsync(userIds)) ?? new List<UserProfile>())
					if (profile != null && !String.IsNullOrWhiteSpace(profile.UserId))
						map[profile.UserId] = profile;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}

			return map;
		}

		private async Task<string> DepartmentNumberAsync(int departmentId)
		{
			try
			{
				return await _settings.GetTextToCallNumberForDepartmentAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"DepartmentId:{departmentId}");
				return null;
			}
		}

		#endregion Helpers
	}
}
