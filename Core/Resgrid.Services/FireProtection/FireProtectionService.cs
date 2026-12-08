using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Industrial ERT G3 FW1/FW2 (Readiness Pro + flag Readiness.FireWatch): the impairment register and the fire-watch engine. Reads need
	/// the flag and active membership (history stays readable after the add-on lapses); every write needs the full Readiness Pro gate.
	/// Writes run in one transaction under the department lock, with their audit row and outbox events; events dispatch after commit.
	/// </summary>
	public sealed partial class FireProtectionService : IFireProtectionService
	{
		private static readonly ResourceManager Strings = new ResourceManager("Resgrid.Localization.Areas.User.FireProtection.FireProtection", typeof(SupportedLocales).Assembly);
		public const int PageSize = 50;

		/// <summary>The last page a list accepts; a caller never advertises a page past it (HasMore stops here).</summary>
		public const int MaxPage = 10000;

		/// <summary>Whether a list page read as PageSize + 1 rows has a next page that the list will accept.</summary>
		public static bool HasNextPage(int rowsRead, int page) => rowsRead > PageSize && page < MaxPage;

		private readonly IReadinessRowRepository _rows;
		private readonly IReadinessAccessService _access;
		private readonly IFeatureToggleService _flags;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IUserProfileService _profiles;
		private readonly IDepartmentSettingsService _settings;
		private readonly ICommunicationService _communication;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IDomainEventOutboxService _outbox;
		private readonly IRmsPermitsRepository _permits;
		private readonly TimeProvider _clock;
		/// <summary>Shifts SM3 crew audiences (watchers from a crew). Lazy: the rotation service reaches the shift and roster services.</summary>
		private readonly Lazy<IShiftRotationService> _rotations;

		public FireProtectionService(IReadinessRowRepository rows, IReadinessAccessService access, IFeatureToggleService flags, IPermissionsService permissions,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IUserProfileService profiles,
			IDepartmentSettingsService settings, ICommunicationService communication, IUnitOfWork uow, IAuditLogsRepository audit,
			IDomainEventOutboxService outbox, IRmsPermitsRepository permits, TimeProvider clock = null, Lazy<IShiftRotationService> rotations = null)
		{
			_rows = rows; _access = access; _flags = flags; _permissions = permissions; _departments = departments; _groups = groups; _roles = roles;
			_profiles = profiles; _settings = settings; _communication = communication; _uow = uow; _audit = audit; _outbox = outbox; _permits = permits;
			_clock = clock ?? TimeProvider.System; _rotations = rotations;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		// ---------------------------------------------------------------- access

		public async Task<bool> IsAvailableAsync(int departmentId) => await _access.CanUseFireProtectionAsync(departmentId);

		public Task RequireAccessAsync(FireProtectionActor actor) => RequireReadAsync(actor);

		private async Task RequireReadAsync(FireProtectionActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) throw new FireProtectionException(403, "MembershipRequired");
			bool enabled;
			try { enabled = (await _flags.EvaluateFreshAsync(FeatureFlagKeys.ReadinessFireWatch, actor.DepartmentId))?.IsEnabled == true; }
			catch (Exception ex)
			{
				// Still refused (fail closed), but as a lookup failure (503), not as the module being off (404): a caller reporting what the
				// board shows, such as Admin Assist evidence, must not read a failed lookup as "nothing to report".
				Framework.Logging.LogException(ex);
				throw new FireProtectionException(503, "FireProtectionUnavailable");
			}
			if (!enabled) throw new FireProtectionException(404, "FireProtectionUnavailable");
			var member = await _departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, actor.DepartmentId)) throw new FireProtectionException(403, "MembershipRequired");
		}

		private async Task RequireWriteAsync(FireProtectionActor actor)
		{
			await RequireReadAsync(actor);
			// The read gate has just evaluated the flag (and reports a failed lookup as 503): only the Readiness Pro entitlement is left to
			// check. Asking CanUseFireProtectionAsync would read the flag a second time and turn a failure of that read into a 402.
			if (!await _access.CanUseMaintenanceAsync(actor.DepartmentId)) throw new FireProtectionException(402, "ReadinessProRequired");
		}

		public async Task<bool> CanManageAsync(FireProtectionActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) return false;
			var member = await _departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, actor.DepartmentId)) return false;
			var department = await _departments.GetDepartmentByIdAsync(actor.DepartmentId, false);
			var isAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(actor.UserId) == true;
			var group = await _groups.GetGroupForUserAsync(actor.UserId, actor.DepartmentId);
			var isGroupAdmin = group != null && group.DepartmentId == actor.DepartmentId && group.IsUserGroupAdmin(actor.UserId);
			var roles = ((await _roles.GetRolesForUserAsync(actor.UserId, actor.DepartmentId)) ?? new List<PersonnelRole>())
				.Where(r => r != null && r.DepartmentId == actor.DepartmentId).Select(r => r.PersonnelRoleId).ToList();
			return PermissionRights.Holds(await _permissions.GetPermissionByDepartmentTypeAsync(actor.DepartmentId, PermissionTypes.ManageFireProtection), isAdmin, isGroupAdmin, roles);
		}

		private async Task RequireManageAsync(FireProtectionActor actor)
		{
			if (!await CanManageAsync(actor)) throw new FireProtectionException(403, "PermissionRequired");
		}

		/// <summary>One transaction under the department lock; the outbox events collected in it dispatch after commit.</summary>
		private async Task<T> WriteAsync<T>(int departmentId, Func<List<long>, Task<T>> command)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Fire protection commands own their transaction.");
			var events = new List<long>(); T result;
			try
			{
				await _uow.CreateOrGetConnectionAsync(CancellationToken.None);
				await _rows.LockDepartmentAsync(departmentId);
				result = await command(events);
				_uow.CommitChanges();
			}
			catch { _uow.DiscardChanges(); throw; }
			if (events.Count > 0)
			{
				try { await _outbox.DispatchAfterCommitAsync(events); }
				catch (Exception ex) { Framework.Logging.LogException(ex); /* the outbox sweep retries pending events */ }
			}
			return result;
		}

		private async Task AuditAsync(int departmentId, string userId, AuditLogTypes type, string objectId, object data)
		{
			await _audit.InsertAsync(new AuditLog
			{
				DepartmentId = departmentId, ObjectDepartmentId = departmentId, UserId = userId, ObjectId = objectId, LogType = (int)type,
				LoggedOn = Now, Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName
			}, CancellationToken.None);
		}

		private async Task EventAsync(List<long> events, int departmentId, WorkflowTriggerEventType trigger, string aggregateType, string aggregateId, int version, object payload)
		{
			var entry = await _outbox.EnqueueAsync(departmentId, FireProtectionWorkflowPayload.Producer, new DomainEventEnvelope
			{
				EventName = trigger.ToString(), AggregateType = aggregateType, AggregateId = aggregateId, AggregateVersion = version, Trigger = trigger,
				OccurredOn = Now, Payload = payload
			});
			if (entry != null) events.Add(entry.DomainEventOutboxId);
		}

		/// <summary>The repository's largest page; <see cref="ListAllAsync{T}"/> reads past it instead of stopping at the first one.</summary>
		private const int RowPage = 5000;

		/// <summary>
		/// Every matching row, one repository page at a time, so a sweep, a board or a count never stops at the first page. Offset pages can
		/// shift while they are read (a newest-first page moves down by one for every row added meanwhile), so a row seen on an earlier page is
		/// kept once: the evidence exports and counts never repeat a round, an event or a watch.
		/// </summary>
		private async Task<List<T>> ListAllAsync<T>(int departmentId, object filter, bool newestFirst = false) where T : Resgrid.Model.Readiness.ReadinessRow
		{
			var all = new List<T>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (var skip = 0; ; skip += RowPage)
			{
				var rows = await _rows.ListAsync<T>(departmentId, filter, skip, RowPage, newestFirst);
				all.AddRange(rows.Where(r => r != null && (r.Id == null || seen.Add(r.Id))));
				if (rows.Count < RowPage) return all;
			}
		}

		/// <summary>Every child row of <paramref name="parentIds"/>, read in id chunks (each chunk is an IN list) and paged within each chunk.</summary>
		private async Task<List<T>> ListForAsync<T>(int departmentId, IEnumerable<string> parentIds, Func<string[], object> filter) where T : Resgrid.Model.Readiness.ReadinessRow
		{
			var all = new List<T>();
			foreach (var chunk in (parentIds ?? Enumerable.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(1000))
				all.AddRange(await ListAllAsync<T>(departmentId, filter(chunk)));
			return all;
		}

		private static string Text(string value, int max, bool required = false)
		{
			var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
			if (trimmed == null && required) throw new FireProtectionException(400, "InvalidInput");
			if (trimmed != null && trimmed.Length > max) throw new FireProtectionException(400, "TextTooLong");
			return trimmed;
		}

		private async Task<string> MemberIdAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId)) return null;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) throw new FireProtectionException(400, "MemberNotFound");
			return member.UserId;
		}

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId, IEnumerable<string> userIds)
		{
			var ids = new HashSet<string>((userIds ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)), StringComparer.OrdinalIgnoreCase);
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (ids.Count == 0) return names;
			var profiles = await _profiles.GetAllProfilesForDepartmentAsync(departmentId) ?? new Dictionary<string, UserProfile>();
			foreach (var id in ids)
				names[id] = profiles.TryGetValue(id, out var profile) && profile != null ? profile.FullName.AsFirstNameLastName?.Trim() ?? string.Empty : string.Empty;
			return names;
		}

		/// <summary>A FireProtection string in the member's language; the key itself if the resources are missing (never an exception).</summary>
		public static string Localized(string key, CultureInfo culture)
		{
			try { return Strings.GetString(key, culture) ?? key; }
			catch (MissingManifestResourceException) { return key; }
		}

		private static CultureInfo CultureFor(UserProfile profile)
		{
			try
			{
				var culture = CultureInfo.GetCultureInfo(profile?.Language ?? "en");
				return SupportedLocales.GetSupportedCultures().Contains(culture.TwoLetterISOLanguageName) ? culture : CultureInfo.GetCultureInfo("en");
			}
			catch (CultureNotFoundException) { return CultureInfo.GetCultureInfo("en"); }
		}

		/// <summary>
		/// Sends one alert to each active member over the paths they have on (push, SMS, email, chat platforms) and returns how many got it.
		/// The message names the impairment or watch by its title and area (operational data) only. A failure for one member never stops the rest.
		/// </summary>
		private async Task<int> NotifyAsync(int departmentId, IEnumerable<string> userIds, string titleKey, string messageKey, string eventCode, params object[] args)
		{
			var recipients = (userIds ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (recipients.Count == 0) return 0;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null) return 0;
			var number = await _settings.GetTextToCallNumberForDepartmentAsync(departmentId);
			var sent = 0;
			foreach (var userId in recipients)
			{
				try
				{
					var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
					if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) continue;
					var profile = await _profiles.GetProfileByUserIdAsync(userId);
					var culture = CultureFor(profile);
					var message = string.Format(culture, Localized(messageKey, culture), args);
					if (await _communication.SendNotificationDeliveredAsync(userId, departmentId, message, number, department, Localized(titleKey, culture), profile, false, eventCode))
						sent++;
				}
				catch (Exception ex)
				{
					// Provider errors can carry content or credentials; only routing and the exception type leave this boundary.
					Framework.Logging.LogError($"Fire protection alert failed for department {departmentId}: {ex.GetType().FullName}.");
				}
			}
			return sent;
		}

		/// <summary>Department admins plus members who hold Manage fire protection through a role (no group scope: the register is department-wide).</summary>
		private async Task<List<string>> ManagersAsync(int departmentId)
		{
			var users = new List<string>();
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department?.ManagingUserId != null) users.Add(department.ManagingUserId);
			foreach (var member in await _departments.GetAllMembersForDepartmentAsync(departmentId) ?? new List<DepartmentMember>())
				if (member?.IsAdmin == true && DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) users.Add(member.UserId);
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageFireProtection);
			if (permission != null && permission.Action == (int)PermissionActions.DepartmentAdminsAndSelectRoles && !string.IsNullOrWhiteSpace(permission.Data))
				foreach (var roleId in permission.Data.Split(',').Select(r => int.TryParse(r.Trim(), out var id) ? id : 0).Where(id => id > 0))
					users.AddRange(((await _roles.GetAllMembersOfRoleAsync(roleId)) ?? new List<PersonnelRoleUser>()).Where(m => m.DepartmentId == departmentId).Select(m => m.UserId));
			return users.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>The ids that are active members of the department, in order (a configured supervisor, lead or watcher may have left).</summary>
		private async Task<List<string>> ActiveMembersAsync(int departmentId, IEnumerable<string> userIds)
		{
			var active = new List<string>();
			foreach (var userId in (userIds ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
				if (DepartmentMemberStateHelper.IsActiveMember(await _departments.GetDepartmentMemberAsync(userId, departmentId, true), departmentId)) active.Add(userId);
			return active;
		}

		private async Task<List<string>> GroupMembersAsync(int departmentId, int? groupId)
		{
			if (!groupId.HasValue) return new List<string>();
			var group = await _groups.GetGroupByIdAsync(groupId.Value, false);
			if (group == null || group.DepartmentId != departmentId) return new List<string>();
			return (group.Members ?? new List<DepartmentGroupMember>()).Select(m => m.UserId).Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
		}

		private async Task<List<string>> RoleMembersAsync(int departmentId, int? roleId)
		{
			if (!roleId.HasValue) return new List<string>();
			return ((await _roles.GetAllMembersOfRoleAsync(roleId.Value)) ?? new List<PersonnelRoleUser>()).Where(m => m.DepartmentId == departmentId).Select(m => m.UserId).ToList();
		}

		private async Task RequireGroupAsync(int departmentId, int? groupId)
		{
			if (!groupId.HasValue) return;
			var group = await _groups.GetGroupByIdAsync(groupId.Value, false);
			if (group == null || group.DepartmentId != departmentId) throw new FireProtectionException(400, "GroupNotFound");
		}

		private async Task RequireRoleAsync(int departmentId, int? roleId)
		{
			if (!roleId.HasValue) return;
			if (!((await _roles.GetRolesForDepartmentAsync(departmentId)) ?? new List<PersonnelRole>()).Any(r => r.PersonnelRoleId == roleId.Value)) throw new FireProtectionException(400, "RoleNotFound");
		}

		// ---------------------------------------------------------------- board and counts

		public async Task<FireProtectionBoard> BoardAsync(FireProtectionActor actor)
		{
			await RequireReadAsync(actor);
			var board = new FireProtectionBoard { CanManage = await CanManageAsync(actor) };
			board.Impairments = await OpenImpairmentSummariesAsync(actor.DepartmentId);
			board.Watches = await WatchSummariesAsync(actor, await ListAllAsync<FireWatch>(actor.DepartmentId, new { State = (int)FireWatchState.Active }));
			board.ImpairedSystems = board.Impairments.Where(i => i.Impairment.State == (int)FireImpairmentState.Active).Sum(i => i.Systems);
			board.OverThreshold = board.Impairments.Count(i => i.OverThreshold);
			board.OverdueWatches = board.Watches.Count(w => w.Overdue);
			board.WatchesWithoutWatcher = board.Watches.Count(w => w.Watchers.Count == 0);
			return board;
		}

		public async Task<FireProtectionCounts> CountsAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var counts = new FireProtectionCounts();
			var open = await OpenImpairmentSummariesAsync(departmentId);
			counts.ActiveImpairments = open.Count(i => i.Impairment.State == (int)FireImpairmentState.Active);
			counts.ImpairedSystems = open.Where(i => i.Impairment.State == (int)FireImpairmentState.Active).Sum(i => i.Systems);
			counts.OverThreshold = open.Count(i => i.OverThreshold);
			counts.NeedsMeasure = open.Count(i => i.NeedsMeasure);
			var watches = await ListAllAsync<FireWatch>(departmentId, new { State = (int)FireWatchState.Active });
			counts.ActiveWatches = watches.Count;
			var now = Now;
			// The board's rule, so the board and the counts (dashboard widget, ERT report) agree on which watches are overdue.
			counts.OverdueWatches = watches.Count(w => IsOverdue(w, now));
			// One batched read of the open assignments (not one query per watch).
			var watched = new HashSet<string>((await ListForAsync<FireWatchWatcher>(departmentId, watches.Select(w => w.Id), ids => new { FireWatchId = ids, EndedOn = (DateTime?)null }))
				.Where(w => w.AcceptedOn.HasValue).Select(w => w.FireWatchId), StringComparer.OrdinalIgnoreCase);
			counts.WatchesWithoutWatcher = watches.Count(w => !watched.Contains(w.Id));
			// The whole history is read before the interval filter, so older rows in the interval are never cut off by a page of newer ones.
			var all = await ListAllAsync<FireImpairment>(departmentId, null, true);
			counts.ImpairmentsOpened = all.Count(i => i.StartedOn >= fromUtc && i.StartedOn < toUtc);
			counts.ImpairmentsRestored = all.Count(i => i.RestoredOn >= fromUtc && i.RestoredOn < toUtc);
			// Ended watches: closed ones count as closed; cancelled ones keep their round and miss logs, so they still count toward the round totals.
			var ended = await ListAllAsync<FireWatch>(departmentId, new { State = new[] { (int)FireWatchState.Closed, (int)FireWatchState.Cancelled } }, true);
			counts.WatchesClosed = ended.Count(w => w.State == (int)FireWatchState.Closed && w.ClosedOn >= fromUtc && w.ClosedOn < toUtc);
			var everyWatch = ended.Concat(watches);
			// Widened by the round clock tolerance: an offline round can be timed a few minutes before its watch started (or after it closed),
			// and it still belongs to the interval its accepted time falls in. The final filter below is on that time.
			var runningInInterval = everyWatch.Where(w => w.StartedOn.AddMinutes(-RoundClockBehindMinutes) < toUtc && (w.ClosedOn ?? now).AddMinutes(RoundClockAheadMinutes) >= fromUtc);
			var inInterval = runningInInterval.Select(w => w.Id).ToList();
			counts.RoundsRecorded = (await ListForAsync<FireWatchRound>(departmentId, inInterval, ids => new { FireWatchId = ids })).Count(r => r.PerformedOn >= fromUtc && r.PerformedOn < toUtc);
			counts.RoundsMissed = (await ListForAsync<FireWatchEvent>(departmentId, inInterval, ids => new { FireWatchId = ids, Kind = (int)FireWatchEventKind.RoundMissed }))
				.Count(e => e.CreatedOn >= fromUtc && e.CreatedOn < toUtc);
			return counts;
		}

		/// <summary>An active watch past its round deadline: declared missed by the sweep, or past due and not yet swept.</summary>
		internal static bool IsOverdue(FireWatch watch, DateTime now) =>
			watch.State == (int)FireWatchState.Active && (watch.MissedSince.HasValue || watch.NextRoundDueOn.HasValue && watch.NextRoundDueOn.Value < now);

		// ---------------------------------------------------------------- impairments

		private async Task<List<FireImpairmentSummary>> OpenImpairmentSummariesAsync(int departmentId)
		{
			var open = await ListAllAsync<FireImpairment>(departmentId, new { State = new[] { (int)FireImpairmentState.Planned, (int)FireImpairmentState.Active, (int)FireImpairmentState.Suspended } });
			return await SummariesAsync(departmentId, open);
		}

		private async Task<List<FireImpairmentSummary>> SummariesAsync(int departmentId, List<FireImpairment> impairments)
		{
			var result = new List<FireImpairmentSummary>();
			if (impairments.Count == 0) return result;
			var ids = impairments.Select(i => i.Id).ToList();
			// Every child row: 101 impairments of 50 systems are 5,050 rows, past one repository page.
			var intervals = (await ListForAsync<FireImpairmentInterval>(departmentId, ids, chunk => new { FireImpairmentId = chunk })).ToLookup(i => i.FireImpairmentId);
			var systems = (await ListForAsync<FireImpairmentSystem>(departmentId, ids, chunk => new { FireImpairmentId = chunk })).ToLookup(s => s.FireImpairmentId);
			var now = Now;
			foreach (var impairment in impairments)
			{
				var minutes = FireImpairmentClock.RollingMinutes(intervals[impairment.Id], now);
				var over = impairment.State == (int)FireImpairmentState.Active && minutes >= impairment.ThresholdMinutes
					|| impairment.ThresholdExceededOn.HasValue && impairment.State is (int)FireImpairmentState.Active or (int)FireImpairmentState.Suspended;
				result.Add(new FireImpairmentSummary
				{
					Impairment = impairment, Systems = systems[impairment.Id].Count(), RollingMinutes = minutes, OverThreshold = over,
					NeedsMeasure = over && impairment.Measure == (int)FireImpairmentMeasure.None
				});
			}
			return result;
		}

		public async Task<List<FireImpairmentSummary>> ImpairmentsAsync(FireProtectionActor actor, bool includeClosed, int page = 0)
		{
			await RequireReadAsync(actor);
			if (page < 0 || page > MaxPage) throw new FireProtectionException(400, "InvalidInput");
			var rows = includeClosed
				? await _rows.ListAsync<FireImpairment>(actor.DepartmentId, null, page * PageSize, PageSize + 1, true)
				: await _rows.ListAsync<FireImpairment>(actor.DepartmentId, new { State = new[] { (int)FireImpairmentState.Planned, (int)FireImpairmentState.Active, (int)FireImpairmentState.Suspended } }, page * PageSize, PageSize + 1, true);
			return await SummariesAsync(actor.DepartmentId, rows);
		}

		/// <summary>
		/// The whole impairment register for the CSV export, newest first. It is read oldest first (an impairment recorded during the export
		/// lands after the rows already read instead of shifting them into the next page, which offset pages of a newest-first list would
		/// repeat), and without a state filter (an impairment restored during the export cannot move out from under the pages); the open-only
		/// choice is applied afterwards.
		/// </summary>
		public async Task<List<FireImpairmentSummary>> ImpairmentRegisterAsync(FireProtectionActor actor, bool includeClosed)
		{
			await RequireReadAsync(actor);
			var rows = (await ListAllAsync<FireImpairment>(actor.DepartmentId, null))
				.GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
				.Where(i => includeClosed || i.State is (int)FireImpairmentState.Planned or (int)FireImpairmentState.Active or (int)FireImpairmentState.Suspended)
				.OrderByDescending(i => i.CreatedOn).ThenByDescending(i => i.Id, StringComparer.Ordinal).ToList();
			return await SummariesAsync(actor.DepartmentId, rows);
		}

		private async Task<FireImpairment> ImpairmentRowAsync(int departmentId, string id) =>
			await _rows.GetAsync<FireImpairment>(departmentId, id) ?? throw new FireProtectionException(404, "ImpairmentNotFound");

		/// <summary>Who must be told at shut-off and at restoration (NFPA 25 15.5: the fire department, the alarm company, the insurer and those affected).</summary>
		public static readonly IReadOnlyList<FireNotificationParty> RequiredParties = new[] { FireNotificationParty.FireDepartment, FireNotificationParty.AlarmMonitoring, FireNotificationParty.Insurer, FireNotificationParty.Internal };

		public async Task<FireImpairmentView> ImpairmentAsync(FireProtectionActor actor, string id)
		{
			await RequireReadAsync(actor);
			var impairment = await ImpairmentRowAsync(actor.DepartmentId, id);
			var view = new FireImpairmentView
			{
				Impairment = impairment, CanManage = await CanManageAsync(actor),
				Systems = await _rows.ListAsync<FireImpairmentSystem>(actor.DepartmentId, new { FireImpairmentId = id }),
				// Every interval and notification (not the first 500): the clocks, the evidence and "notified" must include the latest rows.
				Intervals = await ListAllAsync<FireImpairmentInterval>(actor.DepartmentId, new { FireImpairmentId = id }),
				Notifications = await ListAllAsync<FireImpairmentNotification>(actor.DepartmentId, new { FireImpairmentId = id })
			};
			var now = Now;
			view.RollingMinutes = FireImpairmentClock.RollingMinutes(view.Intervals, now);
			view.TotalMinutes = FireImpairmentClock.TotalMinutes(view.Intervals, now);
			view.ReachesThresholdOn = impairment.State == (int)FireImpairmentState.Active ? FireImpairmentClock.ReachesThresholdOn(view.Intervals, now, impairment.ThresholdMinutes) : null;
			view.OverThreshold = impairment.State == (int)FireImpairmentState.Active && view.RollingMinutes >= impairment.ThresholdMinutes
				|| impairment.ThresholdExceededOn.HasValue && impairment.State is (int)FireImpairmentState.Active or (int)FireImpairmentState.Suspended;
			view.NeedsMeasure = view.OverThreshold && impairment.Measure == (int)FireImpairmentMeasure.None;
			if (!string.IsNullOrWhiteSpace(impairment.FireWatchId)) view.Watch = await _rows.GetAsync<FireWatch>(actor.DepartmentId, impairment.FireWatchId);
			var (shutOffFrom, restorationFrom) = NoticeWindows(view.Intervals);
			foreach (var phase in new[] { FireNotificationPhase.ShutOff, FireNotificationPhase.Restoration })
			{
				if (phase == FireNotificationPhase.Restoration && impairment.State != (int)FireImpairmentState.Restored && impairment.State != (int)FireImpairmentState.Suspended) continue;
				var from = phase == FireNotificationPhase.ShutOff ? shutOffFrom : restorationFrom;
				foreach (var party in RequiredParties)
					view.Requirements.Add(new FireNotificationRequirement
					{
						Party = party, Phase = phase,
						Done = view.Notifications.LastOrDefault(n => n.Party == (int)party && n.Phase == (int)phase && (!from.HasValue || n.NotifiedOn >= from.Value))
					});
			}
			view.Names = await NamesAsync(actor.DepartmentId, new[] { impairment.CoordinatorUserId, impairment.AuthorizedBy, impairment.RestoredBy, impairment.CreatedBy }
				.Concat(view.Notifications.Select(n => n.CreatedBy)).Concat(view.Intervals.Select(i => i.EndedBy)));
			return view;
		}

		/// <summary>
		/// Which notices cover the current outage. Suspending and resuming starts a new out-of-service period, so a notice given for an earlier
		/// one is not proof for this one: a shut-off notice counts when it was given after the system last came back into service (any notice,
		/// an advance one included, for the first outage), and a restoration notice when it was given after the current outage began. Every
		/// notice stays in the history.
		/// </summary>
		internal static (DateTime? ShutOffFrom, DateTime? RestorationFrom) NoticeWindows(IEnumerable<FireImpairmentInterval> intervals)
		{
			var ordered = (intervals ?? Enumerable.Empty<FireImpairmentInterval>()).OrderBy(i => i.StartedOn).ToList();
			if (ordered.Count == 0) return (null, null);
			return (ordered.Count > 1 ? ordered[^2].EndedOn : null, ordered[^1].StartedOn);
		}

		private static void ValidateImpairment(FireImpairmentInput input)
		{
			if (input == null || !Enum.IsDefined(input.Kind)) throw new FireProtectionException(400, "InvalidInput");
			if (input.Systems == null || input.Systems.Count == 0) throw new FireProtectionException(400, "ImpairmentNeedsSystem");
			if (input.Systems.Count > 50 || input.Systems.Any(s => s == null || !Enum.IsDefined(s.SystemType))) throw new FireProtectionException(400, "InvalidInput");
			// The stored threshold is whole minutes: a value that rounds to 0 would be over the threshold the moment the impairment starts.
			if (input.ThresholdHours.HasValue && (input.ThresholdHours.Value <= 0 || input.ThresholdHours.Value > 24 || Math.Round(input.ThresholdHours.Value * 60m) < 1))
				throw new FireProtectionException(400, "ThresholdInvalid");
			if (input.PlannedStartOn.HasValue && input.ExpectedRestoreOn.HasValue && input.ExpectedRestoreOn.Value < input.PlannedStartOn.Value) throw new FireProtectionException(400, "RestoreBeforeStart");
			if ((input.Precautions ?? new List<FireImpairmentPrecautions>()).Any(p => !Enum.IsDefined(p))) throw new FireProtectionException(400, "InvalidInput");
		}

		public async Task<string> SaveImpairmentAsync(FireProtectionActor actor, FireImpairmentInput input)
		{
			ValidateImpairment(input);
			await RequireWriteAsync(actor);
			await RequireManageAsync(actor);
			var title = Text(input.Title, 200, true); var area = Text(input.Area, 500); var tag = Text(input.TagNumber, 64);
			var coordinator = await MemberIdAsync(actor.DepartmentId, input.CoordinatorUserId) ?? actor.UserId;
			var precautions = (input.Precautions ?? new List<FireImpairmentPrecautions>()).Aggregate(0, (all, p) => all | (int)p);
			var systems = input.Systems.Select(s => new { s.SystemType, Label = Text(s.Label, 200), InventoryAssetId = Guid.TryParse(s.InventoryAssetId, out var asset) ? asset.ToString("D") : null, s.PoiId }).ToList();
			return await WriteAsync(actor.DepartmentId, async events =>
			{
				var now = Now;
				FireImpairment row;
				var created = string.IsNullOrWhiteSpace(input.Id);
				if (created)
				{
					row = new FireImpairment
					{
						Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, Kind = (int)input.Kind,
						State = (int)FireImpairmentState.Planned, ThresholdMinutes = FireImpairmentClock.DefaultThresholdMinutes
					};
				}
				else
				{
					row = await ImpairmentRowAsync(actor.DepartmentId, input.Id);
					if (row.State is (int)FireImpairmentState.Restored or (int)FireImpairmentState.Cancelled) throw new FireProtectionException(409, "ImpairmentClosed");
					if (row.Revision != input.Revision) throw new FireProtectionException(409, "ChangedSinceLoaded");
				}
				row.Title = title; row.Area = area; row.TagNumber = tag; row.CoordinatorUserId = coordinator; row.Precautions = precautions;
				row.RmsOccupancyId = Text(input.RmsOccupancyId, 36); row.PoiId = input.PoiId;
				if (row.State == (int)FireImpairmentState.Planned) row.Kind = (int)input.Kind;
				row.PlannedStartOn = input.PlannedStartOn; row.ExpectedRestoreOn = input.ExpectedRestoreOn;
				if (input.ThresholdHours.HasValue) row.ThresholdMinutes = (int)Math.Round(input.ThresholdHours.Value * 60m);
				row.UpdatedOn = now;
				if (created) await _rows.InsertAsync(row);
				else
				{
					var expected = row.Revision; row.Revision++;
					if (!await _rows.UpdateAsync(row, expected)) throw new FireProtectionException(409, "ChangedSinceLoaded");
				}
				// Systems: replaced as a set while the impairment is open (each system is a line on the tag, not history).
				foreach (var old in await _rows.ListAsync<FireImpairmentSystem>(actor.DepartmentId, new { FireImpairmentId = row.Id }))
					await _rows.DeleteAsync<FireImpairmentSystem>(actor.DepartmentId, old.Id);
				foreach (var system in systems)
					await _rows.InsertAsync(new FireImpairmentSystem
					{
						Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireImpairmentId = row.Id,
						SystemType = (int)system.SystemType, Label = system.Label, InventoryAssetId = system.InventoryAssetId, PoiId = system.PoiId
					});
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new
				{
					Action = created ? "Created" : "Updated", row.Id, row.Kind, row.State, row.Title, row.Area, row.TagNumber, row.CoordinatorUserId, row.ThresholdMinutes,
					row.Precautions, row.PlannedStartOn, row.ExpectedRestoreOn, Systems = systems.Select(s => new { SystemType = (int)s.SystemType, s.Label, s.InventoryAssetId })
				});
				if (input.StartNow && row.State == (int)FireImpairmentState.Planned)
				{
					if (row.Kind == (int)FireImpairmentKind.Planned && row.AuthorizedOn == null) { row.AuthorizedBy = actor.UserId; row.AuthorizedOn = now; }
					await StartCoreAsync(actor, row, systems.Count, events);
				}
				return row.Id;
			});
		}

		private async Task<FireImpairment> TransitionAsync(FireProtectionActor actor, string id, int revision, Func<FireImpairment, List<long>, Task> change)
		{
			await RequireWriteAsync(actor);
			await RequireManageAsync(actor);
			return await WriteAsync(actor.DepartmentId, async events =>
			{
				var row = await ImpairmentRowAsync(actor.DepartmentId, id);
				if (row.Revision != revision) throw new FireProtectionException(409, "ChangedSinceLoaded");
				await change(row, events);
				return row;
			});
		}

		private async Task SaveRowAsync(FireImpairment row)
		{
			var expected = row.Revision; row.Revision++; row.UpdatedOn = Now;
			if (!await _rows.UpdateAsync(row, expected)) throw new FireProtectionException(409, "ChangedSinceLoaded");
		}

		public Task AuthorizeImpairmentAsync(FireProtectionActor actor, string id, int revision) => TransitionAsync(actor, id, revision, async (row, events) =>
		{
			if (row.State != (int)FireImpairmentState.Planned) throw new FireProtectionException(409, "ImpairmentNotPlanned");
			row.AuthorizedBy = actor.UserId; row.AuthorizedOn = Now;
			await SaveRowAsync(row);
			await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "Authorized", row.Id, row.AuthorizedOn });
		});

		public Task StartImpairmentAsync(FireProtectionActor actor, string id, int revision) => TransitionAsync(actor, id, revision, async (row, events) =>
		{
			if (row.State is not ((int)FireImpairmentState.Planned or (int)FireImpairmentState.Suspended)) throw new FireProtectionException(409, "ImpairmentNotStartable");
			// NFPA 25 15.5.1: a preplanned impairment is authorized before it starts; an emergency one starts at once.
			if (row.State == (int)FireImpairmentState.Planned && row.Kind == (int)FireImpairmentKind.Planned && row.AuthorizedOn == null) throw new FireProtectionException(409, "ImpairmentNotAuthorized");
			var systems = await _rows.CountAsync<FireImpairmentSystem>(actor.DepartmentId, new { FireImpairmentId = row.Id });
			await StartCoreAsync(actor, row, systems, events);
		});

		private async Task StartCoreAsync(FireProtectionActor actor, FireImpairment row, int systems, List<long> events)
		{
			var now = Now; var resumed = row.State == (int)FireImpairmentState.Suspended;
			row.State = (int)FireImpairmentState.Active; row.StartedOn ??= now;
			await SaveRowAsync(row);
			await _rows.InsertAsync(new FireImpairmentInterval { Id = Guid.NewGuid().ToString("D"), DepartmentId = row.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireImpairmentId = row.Id, StartedOn = now });
			await AuditAsync(row.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = resumed ? "Resumed" : "Started", row.Id, row.StartedOn, OutOfServiceFrom = now });
			if (!resumed) await EventAsync(events, row.DepartmentId, WorkflowTriggerEventType.FireImpairmentOpened, "FireImpairment", row.Id, row.Revision, ImpairmentPayload(row, systems, 0));
		}

		public Task SuspendImpairmentAsync(FireProtectionActor actor, string id, int revision) => TransitionAsync(actor, id, revision, async (row, events) =>
		{
			if (row.State != (int)FireImpairmentState.Active) throw new FireProtectionException(409, "ImpairmentNotActive");
			await CloseIntervalAsync(actor, row);
			row.State = (int)FireImpairmentState.Suspended;
			await SaveRowAsync(row);
			await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "Suspended", row.Id, ReturnedToServiceOn = Now });
		});

		private async Task CloseIntervalAsync(FireProtectionActor actor, FireImpairment row)
		{
			foreach (var open in await _rows.ListAsync<FireImpairmentInterval>(row.DepartmentId, new { FireImpairmentId = row.Id, EndedOn = (DateTime?)null }))
			{
				open.EndedOn = Now; open.EndedBy = actor.UserId;
				await _rows.UpdateAsync(open);
			}
		}

		public Task RestoreImpairmentAsync(FireProtectionActor actor, string id, int revision, bool tested) => TransitionAsync(actor, id, revision, async (row, events) =>
		{
			if (row.State is not ((int)FireImpairmentState.Active or (int)FireImpairmentState.Suspended)) throw new FireProtectionException(409, "ImpairmentNotActive");
			await CloseIntervalAsync(actor, row);
			// Every interval: the restoration audit and event persist the out-of-service total, so it must not stop at the first page.
			var intervals = await ListAllAsync<FireImpairmentInterval>(row.DepartmentId, new { FireImpairmentId = row.Id });
			row.State = (int)FireImpairmentState.Restored; row.RestoredOn = Now; row.RestoredBy = actor.UserId; row.RestorationTested = tested;
			await SaveRowAsync(row);
			var minutes = (int)Math.Round(FireImpairmentClock.TotalMinutes(intervals, Now));
			await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "Restored", row.Id, row.RestoredOn, row.RestorationTested, OutOfServiceMinutes = minutes });
			var systems = await _rows.CountAsync<FireImpairmentSystem>(actor.DepartmentId, new { FireImpairmentId = row.Id });
			await EventAsync(events, row.DepartmentId, WorkflowTriggerEventType.FireImpairmentRestored, "FireImpairment", row.Id, row.Revision, ImpairmentPayload(row, systems, minutes));
		});

		public Task CancelImpairmentAsync(FireProtectionActor actor, string id, int revision) => TransitionAsync(actor, id, revision, async (row, events) =>
		{
			if (row.State != (int)FireImpairmentState.Planned) throw new FireProtectionException(409, "ImpairmentNotPlanned");
			row.State = (int)FireImpairmentState.Cancelled; row.CancelledOn = Now;
			await SaveRowAsync(row);
			await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "Cancelled", row.Id, row.CancelledOn });
		});

		public Task SetMeasureAsync(FireProtectionActor actor, string id, int revision, FireImpairmentMeasure measure)
		{
			if (!Enum.IsDefined(measure)) throw new FireProtectionException(400, "InvalidInput");
			return TransitionAsync(actor, id, revision, async (row, events) =>
			{
				if (row.State is (int)FireImpairmentState.Restored or (int)FireImpairmentState.Cancelled) throw new FireProtectionException(409, "ImpairmentClosed");
				row.Measure = (int)measure;
				await SaveRowAsync(row);
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "MeasureRecorded", row.Id, Measure = (int)measure });
			});
		}

		public async Task LinkWorkOrderAsync(FireProtectionActor actor, string id, string workOrderId)
		{
			if (!Guid.TryParse(workOrderId, out var order)) throw new FireProtectionException(400, "InvalidInput");
			await RequireWriteAsync(actor);
			await RequireManageAsync(actor);
			await WriteAsync(actor.DepartmentId, async events =>
			{
				var row = await ImpairmentRowAsync(actor.DepartmentId, id);
				row.WorkOrderId = order.ToString("D");
				await SaveRowAsync(row);
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "WorkOrderLinked", row.Id, row.WorkOrderId });
				return true;
			});
		}

		public async Task RecordNotificationAsync(FireProtectionActor actor, FireNotificationInput input)
		{
			if (input == null || !Enum.IsDefined(input.Party) || !Enum.IsDefined(input.Phase) || !Enum.IsDefined(input.Method)) throw new FireProtectionException(400, "InvalidInput");
			var contact = Text(input.ContactName, 200); var reference = Text(input.Reference, 100);
			await RequireWriteAsync(actor);
			await RequireManageAsync(actor);
			await WriteAsync(actor.DepartmentId, async events =>
			{
				var row = await ImpairmentRowAsync(actor.DepartmentId, input.ImpairmentId);
				if (row.State == (int)FireImpairmentState.Cancelled) throw new FireProtectionException(409, "ImpairmentClosed");
				var now = Now;
				var notifiedOn = input.NotifiedOn ?? now;
				if (notifiedOn > now.AddMinutes(5)) throw new FireProtectionException(400, "FutureTime");
				var notice = new FireImpairmentNotification
				{
					Id = Guid.NewGuid().ToString("D"), DepartmentId = actor.DepartmentId, CreatedOn = now, CreatedBy = actor.UserId, FireImpairmentId = row.Id,
					Party = (int)input.Party, Phase = (int)input.Phase, Method = (int)input.Method, NotifiedOn = notifiedOn, ContactName = contact, Reference = reference
				};
				await _rows.InsertAsync(notice);
				await AuditAsync(actor.DepartmentId, actor.UserId, AuditLogTypes.FireImpairmentChanged, row.Id, new { Action = "Notified", row.Id, notice.Party, notice.Phase, notice.Method, notice.NotifiedOn, notice.ContactName, notice.Reference });
				return true;
			});
		}

		private static object ImpairmentPayload(FireImpairment row, int systems, int outOfServiceMinutes) => new
		{
			ImpairmentId = row.Id, row.State, row.Kind, row.TagNumber, Systems = systems, OutOfServiceMinutes = outOfServiceMinutes, row.ThresholdMinutes,
			row.Measure, WatchId = row.FireWatchId, row.WorkOrderId, row.CoordinatorUserId, row.StartedOn, row.RestoredOn, row.RestorationTested
		};
	}
}
