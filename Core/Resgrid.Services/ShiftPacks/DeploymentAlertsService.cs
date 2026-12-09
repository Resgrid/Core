using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ShiftPacks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Identity;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM9 SAR/WL deployment rotation alerts (see <see cref="IDeploymentAlertsService"/>). A member's assignment starts on the later of the
	/// deployment's start and the day they were rostered on it (day 1), counted in the deployment's own time zone (else the department's). The
	/// sweep claims each send by inserting its <see cref="DeploymentRotationAlert"/> row first (the unique index on department, deployment,
	/// member and day lets only one host or pass win), records the earlier due days it skips, and only then hands the notice off, marking the
	/// row delivered once the notification service took it. A claim whose handoff never finished (the worker stopped, the service refused it) is
	/// re-claimed once its lease (<see cref="ClaimLease"/>) is stale and retried by a later pass, within <see cref="RetryWindow"/>; a delivered
	/// alert never goes again, and a late start or an outage never sends a burst. A department is done for its local day only when the pass
	/// reached every member and left no handoff pending. Messages go through <see cref="IShiftNotificationService"/> (the member's quiet hours,
	/// digest and opt-outs apply) in each recipient's language; nothing is published as an event.
	/// </summary>
	public class DeploymentAlertsService : IDeploymentAlertsService
	{
		/// <summary>Alerts go from this department-local hour on, never in the night.</summary>
		public const int SendLocalHour = 8;

		/// <summary>The sweep runs at most this often per process (worker 106 runs every minute).</summary>
		public static readonly TimeSpan PassInterval = TimeSpan.FromMinutes(15);

		/// <summary>A claimed alert whose handoff is still pending this long after its claim belongs to a pass that stopped: a later pass retries it.</summary>
		public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(10);

		/// <summary>A pending handoff is retried for this long after the alert was first claimed, then no longer (a notice the service keeps refusing
		/// never loops; each failed try is in the log).</summary>
		public static readonly TimeSpan RetryWindow = TimeSpan.FromHours(24);

		/// <summary>Open deployments whose members the page lists (the most recent; the sweep reads every open deployment).</summary>
		public const int MaxDeployments = 100;

		/// <summary>Alerts one department pass sends; the rest go on the next pass.</summary>
		public const int MaxAlertsPerPass = 500;

		private const int DeploymentPageSize = 500;
		/// <summary>Deployment pages one read pages through (10,000 open deployments); a department past that is logged.</summary>
		private const int DeploymentMaxPages = 20;
		private const int AlertPageSize = 500;
		private const int AlertMaxPages = 10;
		private const int DeploymentNameLength = 40;

		private static long _lastPassTicks;
		private static readonly ConcurrentDictionary<int, DateTime> SweptLocalDays = new ConcurrentDictionary<int, DateTime>();

		private readonly IShiftPacksService _packs;
		private readonly IDeploymentService _deployments;
		private readonly IShiftDeploymentHoldsRepository _holds;
		private readonly IWorkforceRowRepository _rows;
		private readonly IDepartmentsService _departments;
		private readonly IShiftNotificationService _notices;
		private readonly IUserProfileService _profiles;
		private readonly IPermissionsService _permissions;
		private readonly IPersonnelRolesService _roles;
		private readonly IDepartmentGroupsService _groups;

		public DeploymentAlertsService(IShiftPacksService packs, IDeploymentService deployments, IShiftDeploymentHoldsRepository holds, IWorkforceRowRepository rows,
			IDepartmentsService departments, IShiftNotificationService notices, IUserProfileService profiles, IPermissionsService permissions,
			IPersonnelRolesService roles, IDepartmentGroupsService groups)
		{
			_packs = packs;
			_deployments = deployments;
			_holds = holds;
			_rows = rows;
			_departments = departments;
			_notices = notices;
			_profiles = profiles;
			_permissions = permissions;
			_roles = roles;
			_groups = groups;
		}

		public async Task<DeploymentAlertsView> GetAsync(int departmentId, string userId, CancellationToken cancellationToken = default)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.DeploymentAlerts);
			var (saved, revision) = await _packs.GetSettingsAsync<DeploymentAlertSettings>(departmentId, ShiftPackKeys.DeploymentAlerts);
			var settings = saved ?? DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg);
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var nowUtc = DateTime.UtcNow;
			var (deployments, total) = await DeployedAsync(departmentId, MaxDeployments, cancellationToken);
			var members = DayCounts(deployments, department, saved, nowUtc);
			return new DeploymentAlertsView
			{
				Settings = settings, Revision = revision, Source = DeploymentAlertPresets.NwcgSource, TodayLocal = nowUtc.TimeConverter(department).Date,
				// Past the page's limit the most recent deployments are listed and the page says so; the sweep still reaches every one.
				Members = members, Deployments = total, DeploymentsShown = Math.Min(total, MaxDeployments)
			};
		}

		public async Task<int> SaveSettingsAsync(int departmentId, string userId, DeploymentAlertSettings settings, int? expectedRevision, string ipAddress = null,
			string userAgent = null)
		{
			await OperationalPackGate.RequireAsync(_packs, departmentId, userId, ShiftPackKeys.DeploymentAlerts);
			if (settings == null)
				throw new ShiftPackException(400, "InvalidSettings", new[] { "Settings" });
			settings = Normalize(settings);
			var errors = settings.Validate();
			if (!DeploymentAlertPresets.All.Contains(settings.PresetKey))
				errors.Add("PresetKey");
			OperationalPackGate.ThrowIfInvalid(errors);
			return await _packs.SaveSettingsAsync(departmentId, userId, ShiftPackKeys.DeploymentAlerts, settings, expectedRevision, ipAddress, userAgent);
		}

		public async Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			if (!TakePassTurn(nowUtc))
				return 0;

			List<int> departments;
			try
			{
				departments = await _holds.GetDepartmentsToSyncAsync(cancellationToken) ?? new List<int>();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Deployment alerts: the departments with deployments could not be read; no alerts this pass.");
				return 0;
			}

			var sent = 0;
			foreach (var departmentId in departments.Where(d => d > 0).Distinct())
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
					var nowLocal = nowUtc.TimeConverter(department);
					if (nowLocal.Hour < SendLocalHour)
						continue;
					if (SweptLocalDays.TryGetValue(departmentId, out var swept) && swept == nowLocal.Date)
						continue;
					var pass = await SweepAsync(departmentId, nowUtc, cancellationToken);
					sent += pass.Sent;
					// Done for the day only when the pass reached every member and left no handoff pending; otherwise the next pass comes back (the
					// alert rows keep the alerts already handed off from going again).
					if (pass.Complete)
						SweptLocalDays[departmentId] = nowLocal.Date;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					// Not marked swept: the next pass tries the department again (the alert rows keep it from sending twice).
					Logging.LogException(ex, $"Deployment alerts: the sweep of department {departmentId} failed.");
				}
			}
			return sent;
		}

		public async Task<int> SweepDepartmentAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken = default) =>
			(await SweepAsync(departmentId, nowUtc, cancellationToken)).Sent;

		/// <summary>
		/// One department's pass (the testable core of <see cref="RunAsync"/>): the alerts handed off, and whether the department is done for its
		/// local day. Not done when the pass stopped at <see cref="MaxAlertsPerPass"/>, a claim could not be written, another pass holds a claim
		/// whose handoff is not finished yet, or a handoff failed: <see cref="RunAsync"/> then comes back on its next pass.
		/// </summary>
		public async Task<DeploymentAlertSweep> SweepAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var result = new DeploymentAlertSweep { Complete = true };
			if (!await _packs.IsPackEnabledAsync(departmentId, ShiftPackKeys.DeploymentAlerts))
				return result;
			var (settings, _) = await _packs.GetSettingsAsync<DeploymentAlertSettings>(departmentId, ShiftPackKeys.DeploymentAlerts);
			// Nothing saved, no alert days or nobody to tell: nothing is sent or recorded.
			if (settings == null || settings.Days().Count == 0 || (!settings.NotifyMember && !settings.NotifyManagers))
				return result;

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (nowUtc.TimeConverter(department).Hour < SendLocalHour)
				return result;

			// Every open deployment, not only the page's most recent ones: the oldest deployments' members are the ones reaching their alert days.
			var (deployments, _) = await DeployedAsync(departmentId, int.MaxValue, cancellationToken);
			var counts = DayCounts(deployments, department, settings, nowUtc).Where(c => c.Day >= 1).ToList();
			if (counts.Count == 0)
				return result;

			var active = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>();
			var activeIds = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
			List<string> managers = null;
			foreach (var deployment in counts.GroupBy(c => c.DeploymentId, StringComparer.OrdinalIgnoreCase))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var history = await AlertRowsAsync(departmentId, deployment.Key, cancellationToken);
				foreach (var member in deployment)
				{
					history.TryGetValue(member.UserId, out var rows);
					rows ??= new List<DeploymentRotationAlert>();
					var (send, skip) = DeploymentDayMath.Due(settings, member.Day, rows.Select(r => r.Day).ToList());
					DeploymentRotationAlert claim;
					if (send.HasValue)
					{
						if (result.Sent >= MaxAlertsPerPass)
						{
							result.Complete = false;
							return result;
						}
						// The claim: whoever writes the row sends. A duplicate (another host or pass holds the day; the next pass checks its handoff) or a
						// failed write sends nothing now.
						claim = NewRow(departmentId, member, send.Value, nowUtc, null);
						if (await TryInsertAsync(claim) != ClaimOutcomes.Claimed)
						{
							result.Complete = false;
							continue;
						}
						foreach (var day in skip)
							await TryInsertAsync(NewRow(departmentId, member, day, nowUtc, nowUtc));
					}
					else
					{
						// A claimed day whose notice was never handed off (the pass that claimed it stopped, or the handoff failed): re-claimed once
						// its lease is stale and sent again; one still inside its lease belongs to a pass in flight.
						claim = PendingHandoff(rows, nowUtc);
						if (claim == null)
							continue;
						if (claim.AlertedOn > nowUtc - ClaimLease)
						{
							result.Complete = false;
							continue;
						}
						if (result.Sent >= MaxAlertsPerPass)
						{
							result.Complete = false;
							return result;
						}
						if (!await TryReclaimAsync(claim, nowUtc))
						{
							result.Complete = false;
							continue;
						}
					}

					if (settings.NotifyManagers && managers == null)
						managers = await ManagersAsync(departmentId);
					if (await NotifyAsync(department, settings, member, claim.Day, activeIds.Contains(member.UserId), managers, nowUtc, cancellationToken))
					{
						await MarkDeliveredAsync(claim, nowUtc);
						result.Sent++;
					}
					else
					{
						// Left pending: a later pass retries the handoff once the lease is stale.
						result.Complete = false;
					}
				}
			}
			return result;
		}

		// ---------------------------------------------------------------- reads

		/// <summary>
		/// The department's Active and Demobilizing deployments with their roster: every open deployment is paged through (most recent first, at
		/// most <see cref="DeploymentMaxPages"/> pages), and the first <paramref name="limit"/> are loaded. Total is every one found.
		/// </summary>
		private async Task<(List<Deployment> Deployments, int Total)> DeployedAsync(int departmentId, int limit, CancellationToken cancellationToken)
		{
			var headers = new List<Deployment>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var page = 0;
			for (; page < DeploymentMaxPages; page++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var rows = await _deployments.GetDeploymentsForDepartmentAsync(departmentId, true, page * DeploymentPageSize, DeploymentPageSize) ?? new List<Deployment>();
				// A deployment opened between two page reads shifts the pages: the one seen twice is kept once.
				foreach (var row in rows)
					if (row != null && !row.IsDeleted && IsDeployed(row.Status) && !string.IsNullOrWhiteSpace(row.DeploymentId) && seen.Add(row.DeploymentId))
						headers.Add(row);
				if (rows.Count < DeploymentPageSize)
					break;
			}
			if (page == DeploymentMaxPages)
				Logging.LogError($"Deployment alerts: department {departmentId} has more than {DeploymentMaxPages * DeploymentPageSize} open deployments; the oldest were not read.");

			var result = new List<Deployment>();
			foreach (var header in headers.Take(limit))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var deployment = await _deployments.GetDeploymentByIdAsync(header.DeploymentId, departmentId);
				if (deployment != null && deployment.DepartmentId == departmentId && IsDeployed(deployment.Status))
					result.Add(deployment);
			}
			return (result, headers.Count);
		}

		/// <summary>The alert rows already recorded per member on the deployment.</summary>
		private async Task<Dictionary<string, List<DeploymentRotationAlert>>> AlertRowsAsync(int departmentId, string deploymentId, CancellationToken cancellationToken)
		{
			var result = new Dictionary<string, List<DeploymentRotationAlert>>(StringComparer.OrdinalIgnoreCase);
			for (var page = 0; page < AlertMaxPages; page++)
			{
				var rows = await _rows.ListAsync<DeploymentRotationAlert>(departmentId, new { DeploymentId = deploymentId }, page * AlertPageSize, AlertPageSize, false,
					cancellationToken) ?? new List<DeploymentRotationAlert>();
				foreach (var row in rows.Where(r => r != null && !string.IsNullOrWhiteSpace(r.UserId)))
				{
					if (!result.TryGetValue(row.UserId, out var list))
						result[row.UserId] = list = new List<DeploymentRotationAlert>();
					list.Add(row);
				}
				if (rows.Count < AlertPageSize)
					break;
			}
			return result;
		}

		private enum ClaimOutcomes
		{
			Claimed,
			/// <summary>The unique index: another host or pass recorded the day.</summary>
			Duplicate,
			Failed
		}

		private static DeploymentRotationAlert NewRow(int departmentId, DeploymentDayCount member, int day, DateTime nowUtc, DateTime? deliveredOn) => new DeploymentRotationAlert
		{
			Id = Guid.NewGuid().ToString(), DepartmentId = departmentId, CreatedOn = nowUtc, DeploymentId = member.DeploymentId, UserId = member.UserId, Day = day,
			AlertedOn = nowUtc, DeliveredOn = deliveredOn, Revision = 1
		};

		private async Task<ClaimOutcomes> TryInsertAsync(DeploymentRotationAlert row)
		{
			try
			{
				await _rows.InsertAsync(row);
				return ClaimOutcomes.Claimed;
			}
			catch (Exception ex) when (ShiftPackStoreErrors.IsUniqueViolation(ex))
			{
				return ClaimOutcomes.Duplicate;
			}
			catch (Exception ex)
			{
				// Not written: nothing is sent for the day now, and the department is swept again on the next pass.
				Logging.LogException(ex, $"Deployment alerts: day {row.Day} of a member on deployment {row.DeploymentId} could not be recorded.");
				return ClaimOutcomes.Failed;
			}
		}

		/// <summary>
		/// The member's latest recorded day when its notice was never handed off and it was first claimed within <see cref="RetryWindow"/> (an older
		/// pending day a later alert day superseded is never sent).
		/// </summary>
		public static DeploymentRotationAlert PendingHandoff(IEnumerable<DeploymentRotationAlert> rows, DateTime nowUtc)
		{
			var latest = (rows ?? Enumerable.Empty<DeploymentRotationAlert>()).Where(r => r != null).OrderByDescending(r => r.Day).FirstOrDefault();
			return latest != null && !latest.DeliveredOn.HasValue && latest.CreatedOn > nowUtc - RetryWindow ? latest : null;
		}

		/// <summary>Takes over a pending claim (conditional on its revision): false when another pass took it first or the write failed.</summary>
		private async Task<bool> TryReclaimAsync(DeploymentRotationAlert row, DateTime nowUtc)
		{
			var expected = row.Revision;
			row.AlertedOn = nowUtc;
			row.Revision = expected + 1;
			try
			{
				return await _rows.UpdateAsync(row, expected);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Deployment alerts: the pending alert for day {row.Day} on deployment {row.DeploymentId} could not be re-claimed.");
				return false;
			}
		}

		/// <summary>Records the handoff. A failure leaves the claim pending, so a later pass may send it again (logged).</summary>
		private async Task MarkDeliveredAsync(DeploymentRotationAlert row, DateTime nowUtc)
		{
			var expected = row.Revision;
			row.DeliveredOn = nowUtc;
			row.Revision = expected + 1;
			try
			{
				if (!await _rows.UpdateAsync(row, expected))
					Logging.LogError($"Deployment alerts: the alert for day {row.Day} on deployment {row.DeploymentId} was handed off, but another pass had re-claimed it.");
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Deployment alerts: the alert for day {row.Day} on deployment {row.DeploymentId} was handed off but could not be marked delivered.");
			}
		}

		/// <summary>
		/// Department admins (active) and the members Manage Deployments (118) grants through group admin or select roles. "Everyone" never makes
		/// the whole department a recipient: admins only then.
		/// </summary>
		private async Task<List<string>> ManagersAsync(int departmentId)
		{
			var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var admin in await _departments.GetActiveAdminsForDepartmentAsync(departmentId) ?? new List<IdentityUser>())
					if (!string.IsNullOrWhiteSpace(admin?.Id))
						ids.Add(admin.Id);

				var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageDeployments);
				var action = (PermissionActions)(permission?.Action ?? (int)PermissionActions.DepartmentAdminsOnly);
				var groupAdmins = action == PermissionActions.DepartmentAndGroupAdmins || action == PermissionActions.DepartmentAndGroupAdminsAndSelectRoles;
				var roles = action == PermissionActions.DepartmentAdminsAndSelectRoles || action == PermissionActions.DepartmentAndGroupAdminsAndSelectRoles;
				if (groupAdmins || roles)
				{
					var active = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>();
					var admins = groupAdmins
						? new HashSet<string>((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId) ?? new List<DepartmentGroupMember>())
							.Where(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && !string.IsNullOrWhiteSpace(a.UserId)).Select(a => a.UserId),
							StringComparer.OrdinalIgnoreCase)
						: new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					var rolesByUser = roles
						? new Dictionary<string, List<PersonnelRole>>(await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>(),
							StringComparer.OrdinalIgnoreCase)
						: new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
					foreach (var userId in active)
					{
						rolesByUser.TryGetValue(userId, out var userRoles);
						if (RecordPermissionEvaluation.IsSatisfied((int)action, permission?.Data, false, admins.Contains(userId),
							    (userRoles ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId)))
							ids.Add(userId);
					}
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Deployment alerts: the managers of department {departmentId} could not all be read.");
			}
			return ids.ToList();
		}

		/// <summary>
		/// Hands the alert to the notification service: the member's own notice and the managers' notice, per language. True when every notice was
		/// accepted (or there is nobody to tell); false when one failed, so the claim stays pending and a later pass retries it.
		/// </summary>
		private async Task<bool> NotifyAsync(Department department, DeploymentAlertSettings settings, DeploymentDayCount member, int alertDay, bool memberActive,
			IReadOnlyCollection<string> managers, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var deploymentName = Shorten(member.DeploymentName);
			var recipients = Recipients(settings, member.UserId, memberActive, managers);
			if (recipients.Count == 0)
				return true;

			var handedOff = true;
			var languages = await LanguagesAsync(recipients.Select(r => r.UserId).ToList());
			foreach (var group in recipients.GroupBy(r => (r.Self, Language: languages.TryGetValue(r.UserId, out var language) ? language : "en")))
			{
				var culture = group.Key.Language;
				var message = group.Key.Self
					? ShiftPacksText.Get("Alert.MemberMessage", culture, deploymentName, member.Day, alertDay)
					: ShiftPacksText.Get("Alert.ManagerMessage", culture, deploymentName, member.Name ?? ShiftPacksText.Get("Alert.AMember", culture), member.Day, alertDay);
				try
				{
					await _notices.NotifyAsync(new ShiftNotice
					{
						DepartmentId = department?.DepartmentId ?? 0, Department = department, RecipientUserIds = group.Select(r => r.UserId).ToList(),
						Category = ShiftNotificationCategories.Reminders, Title = ShiftPacksText.Get("Alert.Title", culture, member.Day), Message = message, NowUtc = nowUtc
					}, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					// The claim stays pending: a later pass retries the handoff once its lease is stale.
					Logging.LogException(ex, $"Deployment alerts: an alert for deployment {member.DeploymentId} could not be handed off; it is retried.");
					handedOff = false;
				}
			}
			return handedOff;
		}

		/// <summary>
		/// Who an alert goes to: the member (when told and active), and with <see cref="DeploymentAlertSettings.NotifyManagers"/> the managers. A
		/// manager who is the deployed member is left out of the managers' notice only when they already get their own; otherwise they keep the
		/// managers' notice, so the alert is never recorded without anyone told.
		/// </summary>
		public static List<(string UserId, bool Self)> Recipients(DeploymentAlertSettings settings, string memberUserId, bool memberActive, IEnumerable<string> managers)
		{
			var recipients = new List<(string UserId, bool Self)>();
			if (settings == null)
				return recipients;
			var self = settings.NotifyMember && memberActive && !string.IsNullOrWhiteSpace(memberUserId);
			if (self)
				recipients.Add((memberUserId, true));
			if (settings.NotifyManagers)
				foreach (var manager in (managers ?? Enumerable.Empty<string>()).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase))
					if (!self || !string.Equals(manager, memberUserId, StringComparison.OrdinalIgnoreCase))
						recipients.Add((manager, false));
			return recipients;
		}

		private async Task<Dictionary<string, string>> LanguagesAsync(List<string> userIds)
		{
			var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var profile in await _profiles.GetSelectedUserProfilesAsync(userIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList()) ?? new List<UserProfile>())
					if (profile != null && !string.IsNullOrWhiteSpace(profile.UserId))
						result[profile.UserId] = ShiftPacksText.Language(profile.Language);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Deployment alerts: recipient languages could not be read; English is used.");
			}
			return result;
		}

		// ---------------------------------------------------------------- pure helpers (public static so the tests reach them)

		public static bool IsDeployed(int status) => status == (int)DeploymentStatuses.Active || status == (int)DeploymentStatuses.Demobilizing;

		public static DeploymentAlertSettings Normalize(DeploymentAlertSettings settings)
		{
			settings ??= new DeploymentAlertSettings();
			settings.AlertDays = (settings.AlertDays ?? new List<int>()).OrderBy(d => d).ToList();
			settings.PresetKey = string.IsNullOrWhiteSpace(settings.PresetKey) ? DeploymentAlertPresets.Custom : settings.PresetKey.Trim().ToLowerInvariant();
			return settings;
		}

		/// <summary>The member's first day on the deployment (UTC): the later of the deployment's start and the day they were rostered.</summary>
		public static DateTime StartUtc(Deployment deployment, DeploymentPersonnel person)
		{
			var added = person?.AddedOn ?? DateTime.MinValue;
			var start = deployment?.StartOn;
			return start.HasValue && start.Value > added ? start.Value : added;
		}

		/// <summary>
		/// Every deployed member's day count, today in the deployment's zone (else the department's): active roster rows only (removed members
		/// came home), one row per member and deployment (the earliest start), next alert day and alert days reached from
		/// <paramref name="settings"/> (none without settings).
		/// </summary>
		public static List<DeploymentDayCount> DayCounts(IEnumerable<Deployment> deployments, Department department, DeploymentAlertSettings settings, DateTime nowUtc)
		{
			var result = new List<DeploymentDayCount>();
			foreach (var deployment in deployments ?? Enumerable.Empty<Deployment>())
			{
				if (deployment == null || !IsDeployed(deployment.Status))
					continue;
				var zone = new Department
				{
					DepartmentId = department?.DepartmentId ?? deployment.DepartmentId,
					TimeZone = string.IsNullOrWhiteSpace(deployment.LocalTimeZoneId) ? department?.TimeZone : deployment.LocalTimeZoneId
				};
				var todayLocal = nowUtc.TimeConverter(zone).Date;
				var people = (deployment.Personnel ?? new List<DeploymentPersonnel>())
					.Where(p => p != null && !string.IsNullOrWhiteSpace(p.UserId) && (!p.RemovedOn.HasValue || p.RemovedOn.Value > nowUtc))
					.GroupBy(p => p.UserId, StringComparer.OrdinalIgnoreCase);
				foreach (var person in people)
				{
					var first = person.OrderBy(p => StartUtc(deployment, p)).First();
					var startLocal = StartUtc(deployment, first).TimeConverter(zone).Date;
					var day = DeploymentDayMath.DayNumber(startLocal, todayLocal);
					result.Add(new DeploymentDayCount
					{
						DeploymentId = deployment.DeploymentId, DeploymentName = ProtectedDataEnvelope.SafeDisplay(deployment.Name), UserId = first.UserId,
						Name = first.DisplayName, StartLocal = startLocal, Day = day, MaxDays = deployment.MaxDays,
						NextAlertDay = DeploymentDayMath.NextAlertDay(settings, day),
						ReachedAlertDays = (settings?.Days() ?? new List<int>()).Where(d => d <= day).ToList()
					});
				}
			}
			return result.OrderByDescending(r => r.Day).ThenBy(r => r.DeploymentName, StringComparer.CurrentCultureIgnoreCase)
				.ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		private static string Shorten(string value)
		{
			var text = string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();
			return text.Length <= DeploymentNameLength ? text : text.Substring(0, DeploymentNameLength - 3) + "...";
		}

		/// <summary>Takes this process's sweep turn (one pass per <see cref="PassInterval"/>).</summary>
		public static bool TakePassTurn(DateTime nowUtc)
		{
			var last = Interlocked.Read(ref _lastPassTicks);
			if (last != 0 && nowUtc.Ticks >= last && nowUtc.Ticks - last < PassInterval.Ticks)
				return false;
			return Interlocked.CompareExchange(ref _lastPassTicks, nowUtc.Ticks, last) == last;
		}

		/// <summary>Tests: forget the pass turn and the departments swept today.</summary>
		public static void ResetPassState()
		{
			Interlocked.Exchange(ref _lastPassTicks, 0);
			SweptLocalDays.Clear();
		}
	}
}
