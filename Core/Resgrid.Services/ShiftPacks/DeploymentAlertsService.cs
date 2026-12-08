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
	/// member and day lets only one host or pass win), records the earlier due days it skips, and only then sends, so an alert never goes twice
	/// and a late start or an outage never sends a burst. Messages go through <see cref="IShiftNotificationService"/> (the member's quiet hours,
	/// digest and opt-outs apply) in each recipient's language; nothing is published as an event.
	/// </summary>
	public class DeploymentAlertsService : IDeploymentAlertsService
	{
		/// <summary>Alerts go from this department-local hour on, never in the night.</summary>
		public const int SendLocalHour = 8;

		/// <summary>The sweep runs at most this often per process (worker 106 runs every minute).</summary>
		public static readonly TimeSpan PassInterval = TimeSpan.FromMinutes(15);

		/// <summary>Open deployments one department pass reads.</summary>
		public const int MaxDeployments = 100;

		/// <summary>Alerts one department pass sends.</summary>
		public const int MaxAlertsPerPass = 500;

		private const int DeploymentPageSize = 100;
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
			var deployments = await DeployedAsync(departmentId, cancellationToken);
			var members = DayCounts(deployments, department, saved, nowUtc);
			return new DeploymentAlertsView
			{
				Settings = settings, Revision = revision, Source = DeploymentAlertPresets.NwcgSource, TodayLocal = nowUtc.TimeConverter(department).Date,
				Members = members, Deployments = deployments.Count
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
					sent += await SweepDepartmentAsync(departmentId, nowUtc, cancellationToken);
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

		public async Task<int> SweepDepartmentAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			if (!await _packs.IsPackEnabledAsync(departmentId, ShiftPackKeys.DeploymentAlerts))
				return 0;
			var (settings, _) = await _packs.GetSettingsAsync<DeploymentAlertSettings>(departmentId, ShiftPackKeys.DeploymentAlerts);
			// Nothing saved, no alert days or nobody to tell: nothing is sent or recorded.
			if (settings == null || settings.Days().Count == 0 || (!settings.NotifyMember && !settings.NotifyManagers))
				return 0;

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (nowUtc.TimeConverter(department).Hour < SendLocalHour)
				return 0;

			var deployments = await DeployedAsync(departmentId, cancellationToken);
			var counts = DayCounts(deployments, department, settings, nowUtc).Where(c => c.Day >= 1).ToList();
			if (counts.Count == 0)
				return 0;

			var active = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>();
			var activeIds = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
			List<string> managers = null;
			var sentAlerts = 0;
			foreach (var deployment in counts.GroupBy(c => c.DeploymentId, StringComparer.OrdinalIgnoreCase))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var history = await SentDaysAsync(departmentId, deployment.Key, cancellationToken);
				foreach (var member in deployment)
				{
					if (sentAlerts >= MaxAlertsPerPass)
						return sentAlerts;
					history.TryGetValue(member.UserId, out var already);
					var (send, skip) = DeploymentDayMath.Due(settings, member.Day, already ?? new List<int>());
					if (!send.HasValue)
						continue;
					// The claim: whoever writes the row sends; a duplicate (another host, an earlier pass) or a failed write sends nothing.
					if (!await TryRecordAsync(departmentId, member.DeploymentId, member.UserId, send.Value, nowUtc))
						continue;
					foreach (var day in skip)
						await TryRecordAsync(departmentId, member.DeploymentId, member.UserId, day, nowUtc);

					if (settings.NotifyManagers && managers == null)
						managers = await ManagersAsync(departmentId);
					await NotifyAsync(department, settings, member, send.Value, activeIds.Contains(member.UserId), managers, nowUtc, cancellationToken);
					sentAlerts++;
				}
			}
			return sentAlerts;
		}

		// ---------------------------------------------------------------- reads

		/// <summary>The department's Active and Demobilizing deployments with their roster (bounded by <see cref="MaxDeployments"/>).</summary>
		private async Task<List<Deployment>> DeployedAsync(int departmentId, CancellationToken cancellationToken)
		{
			var headers = new List<Deployment>();
			for (var page = 0; headers.Count < MaxDeployments; page++)
			{
				var rows = await _deployments.GetDeploymentsForDepartmentAsync(departmentId, true, page * DeploymentPageSize, DeploymentPageSize) ?? new List<Deployment>();
				headers.AddRange(rows.Where(d => d != null && IsDeployed(d.Status)));
				if (rows.Count < DeploymentPageSize)
					break;
			}

			var result = new List<Deployment>();
			foreach (var header in headers.Take(MaxDeployments))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var deployment = await _deployments.GetDeploymentByIdAsync(header.DeploymentId, departmentId);
				if (deployment != null && deployment.DepartmentId == departmentId && IsDeployed(deployment.Status))
					result.Add(deployment);
			}
			return result;
		}

		/// <summary>Alert days already recorded per member on the deployment.</summary>
		private async Task<Dictionary<string, List<int>>> SentDaysAsync(int departmentId, string deploymentId, CancellationToken cancellationToken)
		{
			var result = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
			for (var page = 0; page < AlertMaxPages; page++)
			{
				var rows = await _rows.ListAsync<DeploymentRotationAlert>(departmentId, new { DeploymentId = deploymentId }, page * AlertPageSize, AlertPageSize, false,
					cancellationToken) ?? new List<DeploymentRotationAlert>();
				foreach (var row in rows.Where(r => r != null && !string.IsNullOrWhiteSpace(r.UserId)))
				{
					if (!result.TryGetValue(row.UserId, out var days))
						result[row.UserId] = days = new List<int>();
					days.Add(row.Day);
				}
				if (rows.Count < AlertPageSize)
					break;
			}
			return result;
		}

		private async Task<bool> TryRecordAsync(int departmentId, string deploymentId, string userId, int day, DateTime nowUtc)
		{
			try
			{
				await _rows.InsertAsync(new DeploymentRotationAlert
				{
					Id = Guid.NewGuid().ToString(), DepartmentId = departmentId, CreatedOn = nowUtc, DeploymentId = deploymentId, UserId = userId, Day = day,
					AlertedOn = nowUtc
				});
				return true;
			}
			catch (Exception ex)
			{
				// Most often the unique index: the day is already recorded. Anything else is logged and the alert waits for the next day's pass.
				Logging.LogDebug($"Deployment alerts: day {day} of a member on deployment {deploymentId} was not recorded ({ex.GetType().Name}).");
				return false;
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

		private async Task NotifyAsync(Department department, DeploymentAlertSettings settings, DeploymentDayCount member, int alertDay, bool memberActive,
			IReadOnlyCollection<string> managers, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var deploymentName = Shorten(member.DeploymentName);
			var recipients = new List<(string UserId, bool Self)>();
			if (settings.NotifyMember && memberActive)
				recipients.Add((member.UserId, true));
			if (settings.NotifyManagers)
				foreach (var manager in managers ?? Array.Empty<string>())
					if (!string.Equals(manager, member.UserId, StringComparison.OrdinalIgnoreCase))
						recipients.Add((manager, false));
			if (recipients.Count == 0)
				return;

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
					// The day is recorded: it is not sent again (at most once), and the failure is in the log.
					Logging.LogException(ex, $"Deployment alerts: an alert for deployment {member.DeploymentId} could not be sent.");
				}
			}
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
