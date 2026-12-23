using System;
using System.Collections.Generic;
using System.Globalization;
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
using Resgrid.Model.Vacancies;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM5 vacancies, first-come callback campaigns and the hash-chained offer log (shifts plan §4.10, SM5; free, SMS and voice
	/// metered by count). A vacancy is one open seat; a campaign offers it to the members who may take it, wave by wave, through the outreach
	/// service; the first valid accept fills it (<see cref="IStaffingVacanciesRepository.TryFillAsync"/> decides). Every step is appended to
	/// the department's offer log, every manager action is audited, and VacancyCreated / OfferAccepted / VacancyFilled / VacancyUnfilled are
	/// raised for workflows. Manage Vacancies (150) is read on every call; a group-locked holder works the vacancies of their own groups.
	/// </summary>
	public partial class VacancyService : IVacancyService
	{
		private readonly IStaffingVacanciesRepository _vacancyRows;
		private readonly IVacancyCampaignsRepository _campaignRows;
		private readonly IVacancyOffersRepository _offerRows;
		private readonly IVacancyOfferEventsRepository _log;
		private readonly IVacancyOfferChainCheckpointsRepository _checkpoints;
		private readonly ITimeOffRequestsRepository _timeOff;
		private readonly IShiftCoverageAlertsRepository _alerts;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentSettingsService _settings;
		private readonly IShiftsService _shifts;
		private readonly IShiftAdmissionService _admission;
		private readonly IMemberLeaveService _leave;
		private readonly IUserProfileService _profiles;
		private readonly IEventAggregator _events;
		private readonly Lazy<IRosterService> _roster;
		private readonly Lazy<IShiftPositionsService> _positions;
		private readonly Lazy<IMemberAvailabilityService> _availability;
		private readonly Lazy<ILaborRulesService> _labor;
		private readonly Lazy<IShiftCoverageService> _coverage;
		private readonly Lazy<ICertificationService> _certifications;
		private readonly Lazy<IShiftOutreachService> _outreach;
		private readonly Lazy<ICommunicationService> _communication;
		private readonly Lazy<ICallbackListService> _hiring;
		private readonly IDepartmentAbuseLimiter _abuseLimiter;

		public VacancyService(IStaffingVacanciesRepository vacancyRows, IVacancyCampaignsRepository campaignRows, IVacancyOffersRepository offerRows,
			IVacancyOfferEventsRepository log, IVacancyOfferChainCheckpointsRepository checkpoints, ITimeOffRequestsRepository timeOff,
			IShiftCoverageAlertsRepository alerts, IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles,
			IPermissionsService permissions, IFeatureToggleService flags, IDepartmentSettingsService settings, IShiftsService shifts,
			IMemberLeaveService leave, IUserProfileService profiles, IEventAggregator events, Lazy<IRosterService> roster,
			Lazy<IShiftPositionsService> positions, Lazy<IMemberAvailabilityService> availability, Lazy<ILaborRulesService> labor,
			Lazy<IShiftCoverageService> coverage, Lazy<ICertificationService> certifications, Lazy<IShiftOutreachService> outreach,
			Lazy<ICommunicationService> communication, Lazy<ICallbackListService> hiring, IShiftAdmissionService admission,
			IDepartmentAbuseLimiter abuseLimiter)
		{
			_admission = admission;
			_vacancyRows = vacancyRows;
			_campaignRows = campaignRows;
			_offerRows = offerRows;
			_log = log;
			_checkpoints = checkpoints;
			_timeOff = timeOff;
			_alerts = alerts;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_flags = flags;
			_settings = settings;
			_shifts = shifts;
			_leave = leave;
			_profiles = profiles;
			_events = events;
			_roster = roster;
			_positions = positions;
			_availability = availability;
			_labor = labor;
			_coverage = coverage;
			_certifications = certifications;
			_outreach = outreach;
			_communication = communication;
			_hiring = hiring;
			_abuseLimiter = abuseLimiter;
		}

		#region Flag and access

		public async Task<bool> IsEnabledAsync(int departmentId)
		{
			if (departmentId <= 0)
				return false;
			try
			{
				var modules = await _settings.GetDepartmentModuleSettingsAsync(departmentId);
				if (modules != null && modules.ShiftsDisabled)
					return false;
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsVacancies, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: the module setting or feature flag could not be read; vacancies stay off.");
				return false;
			}
		}

		public async Task<VacancyAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new VacancyAccess { Enabled = await IsEnabledAsync(departmentId) };
			if (!access.Enabled || string.IsNullOrWhiteSpace(userId))
				return access;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return access;

			access.IsMember = true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			access.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;
			if (access.IsDepartmentAdmin)
			{
				access.CanManage = true;
				return access;
			}

			var groupOfUser = await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>();
			foreach (var pair in groupOfUser)
				if (Same(pair.Key, userId) && pair.Value > 0)
					access.GroupIds.Add(pair.Value);
			var adminOf = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
				.Where(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId))
				.Select(a => a.DepartmentGroupId).Distinct().ToList();
			foreach (var group in adminOf)
				access.GroupIds.Add(group);

			var roles = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageVacancies);
			var descriptor = VacancyPermissionCatalog.Get(PermissionTypes.ManageVacancies);
			access.CanManage = RecordPermissionEvaluation.IsSatisfied(permission?.Action ?? (int)descriptor.NoRowDefault, permission?.Data, false, adminOf.Count > 0, roles);
			access.LockedToGroup = permission?.LockToGroup ?? descriptor.NoRowLockToGroup;
			return access;
		}

		/// <summary>The groups a vacancy's seat belongs to: its own group, else its shift's groups (none: department-wide managers only).</summary>
		private async Task<List<int>> SeatGroupsAsync(StaffingVacancy vacancy, Dictionary<int, List<int>> shiftGroups = null)
		{
			if (vacancy == null)
				return new List<int>();
			if (vacancy.DepartmentGroupId.HasValue)
				return new List<int> { vacancy.DepartmentGroupId.Value };
			if (!vacancy.ShiftId.HasValue)
				return new List<int>();
			if (shiftGroups != null && shiftGroups.TryGetValue(vacancy.ShiftId.Value, out var cached))
				return cached;
			var groups = new List<int>();
			try
			{
				var shift = await _shifts.GetShiftByIdAsync(vacancy.ShiftId.Value);
				if (shift != null && shift.DepartmentId == vacancy.DepartmentId)
					groups = (shift.Groups ?? new List<ShiftGroup>()).Where(g => g != null).Select(g => g.DepartmentGroupId).Distinct().ToList();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: a vacancy's shift groups could not be read.");
			}
			if (shiftGroups != null)
				shiftGroups[vacancy.ShiftId.Value] = groups;
			return groups;
		}

		private async Task<bool> CanManageVacancyAsync(VacancyAccess access, StaffingVacancy vacancy, Dictionary<int, List<int>> shiftGroups = null)
		{
			if (access == null || vacancy == null || !access.CanManageAny)
				return false;
			if (access.CanManageDepartment)
				return true;
			return access.CanManageGroups(await SeatGroupsAsync(vacancy, shiftGroups));
		}

		/// <summary>The vacancy for a manager action, or why not.</summary>
		private async Task<(VacancyErrors Error, VacancyAccess Access, StaffingVacancy Vacancy)> ManagedVacancyAsync(int departmentId, int staffingVacancyId,
			string userId)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return (VacancyErrors.Disabled, access, null);
			if (!access.CanManageAny)
				return (VacancyErrors.NotAllowed, access, null);
			var vacancy = staffingVacancyId > 0 ? await _vacancyRows.GetByIdForDepartmentAsync(departmentId, staffingVacancyId) : null;
			if (vacancy == null || vacancy.DepartmentId != departmentId)
				return (VacancyErrors.NotFound, access, null);
			if (!await CanManageVacancyAsync(access, vacancy))
				return (VacancyErrors.NotAllowed, access, null);
			return (VacancyErrors.None, access, vacancy);
		}

		#endregion Flag and access

		#region Reads

		public async Task<List<StaffingVacancy>> GetVacanciesAsync(int departmentId, string userId, VacancyFilter filter)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.CanManageAny)
				return new List<StaffingVacancy>();

			var now = DateTime.UtcNow;
			var from = filter?.FromUtc ?? now.AddDays(-7);
			var to = filter?.ToUtc ?? now.AddDays(60);
			if (to < from)
				(from, to) = (to, from);
			var rows = await _vacancyRows.GetForDepartmentAsync(departmentId, from, to, false) ?? new List<StaffingVacancy>();
			var shiftGroups = new Dictionary<int, List<int>>();
			var result = new List<StaffingVacancy>();
			foreach (var vacancy in rows.Where(v => v != null && v.DepartmentId == departmentId))
			{
				if (filter?.Status != null && vacancy.Status != filter.Status.Value)
					continue;
				if (filter?.Cause != null && vacancy.Cause != filter.Cause.Value)
					continue;
				if (filter?.GroupId != null && !(await SeatGroupsAsync(vacancy, shiftGroups)).Contains(filter.GroupId.Value))
					continue;
				if (await CanManageVacancyAsync(access, vacancy, shiftGroups))
					result.Add(vacancy);
			}
			return result.OrderBy(v => v.StartsOnUtc).ThenBy(v => v.StaffingVacancyId).ToList();
		}

		public async Task<VacancyCounts> GetCountsAsync(int departmentId, string userId, DateTime nowUtc)
		{
			var counts = new VacancyCounts();
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.CanManageAny)
				return counts;

			var since = nowUtc.AddDays(-30);
			var rows = await _vacancyRows.GetForDepartmentAsync(departmentId, since, nowUtc.AddDays(400), false) ?? new List<StaffingVacancy>();
			var shiftGroups = new Dictionary<int, List<int>>();
			foreach (var vacancy in rows.Where(v => v != null && v.DepartmentId == departmentId))
			{
				if (!await CanManageVacancyAsync(access, vacancy, shiftGroups))
					continue;
				switch ((VacancyStatuses)vacancy.Status)
				{
					case VacancyStatuses.Open:
						counts.Open++;
						break;
					case VacancyStatuses.Offering:
						counts.Offering++;
						break;
					case VacancyStatuses.Filled:
						if (vacancy.FilledOn.HasValue && vacancy.FilledOn.Value >= since)
							counts.Filled30Days++;
						break;
					case VacancyStatuses.Expired:
						if (vacancy.StartsOnUtc >= since)
							counts.Unfilled30Days++;
						break;
				}
			}
			return counts;
		}

		public async Task<VacancyDetail> GetVacancyAsync(int departmentId, int staffingVacancyId, string userId)
		{
			var (error, _, vacancy) = await ManagedVacancyAsync(departmentId, staffingVacancyId, userId);
			if (error != VacancyErrors.None)
				return null;

			var detail = new VacancyDetail
			{
				Vacancy = vacancy,
				CanManage = true,
				Campaigns = (await _campaignRows.GetForVacancyAsync(departmentId, staffingVacancyId) ?? new List<VacancyCampaign>())
					.OrderByDescending(c => c.StartedOn).ThenByDescending(c => c.VacancyCampaignId).ToList(),
				Offers = (await _offerRows.GetForVacancyAsync(departmentId, staffingVacancyId) ?? new List<VacancyOffer>())
					.OrderBy(o => o.VacancyCampaignId).ThenBy(o => o.ListPosition == 0 ? int.MaxValue : o.ListPosition).ThenBy(o => o.VacancyOfferId).ToList(),
				Log = (await _log.GetForVacancyAsync(departmentId, staffingVacancyId) ?? new List<VacancyOfferEvent>()).OrderBy(e => e.Sequence).ToList()
			};
			// Each row's own hash is checked here (the rows of one vacancy interleave with the department's other rows, so the links between them
			// are checked by the department-wide verify).
			detail.TamperedSequences = detail.Log.Where(e => !string.Equals(e.Hash, VacancyOfferChain.ComputeHash(e), StringComparison.Ordinal))
				.Select(e => e.Sequence).ToList();
			detail.Chain = ChainStatus(departmentId, await _checkpoints.GetAsync(departmentId), null);
			return detail;
		}

		public async Task<List<MyVacancyOffer>> GetMyOffersAsync(int departmentId, string userId)
		{
			var result = new List<MyVacancyOffer>();
			if (string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return result;
			// Offers waiting for an answer, and standing overtime-posting bids (SM6) until the award at close.
			var offers = new List<VacancyOffer>(await _offerRows.GetOpenForUserAsync(departmentId, userId, DateTime.UtcNow) ?? new List<VacancyOffer>());
			offers.AddRange(await _offerRows.GetBidsForUserAsync(departmentId, userId) ?? new List<VacancyOffer>());
			var campaigns = new Dictionary<int, VacancyCampaign>();
			var seen = new HashSet<int>();
			foreach (var offer in offers.Where(o => o != null && o.DepartmentId == departmentId && Same(o.UserId, userId) && seen.Add(o.VacancyOfferId)))
			{
				var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(departmentId, offer.StaffingVacancyId);
				if (vacancy == null || !vacancy.IsOpen)
					continue;
				if (!campaigns.TryGetValue(offer.VacancyCampaignId, out var campaign))
				{
					campaign = await _campaignRows.GetByIdForDepartmentAsync(departmentId, offer.VacancyCampaignId);
					campaigns[offer.VacancyCampaignId] = campaign = campaign != null && campaign.DepartmentId == departmentId ? campaign : null;
				}
				// A bid stands only while its posting campaign runs.
				if (offer.Status == (int)VacancyOfferStatuses.Bid && campaign?.IsRunning != true)
					continue;
				result.Add(new MyVacancyOffer { Offer = offer, Vacancy = vacancy, Campaign = campaign });
			}
			return result.OrderBy(r => r.Vacancy.StartsOnUtc).ThenBy(r => r.Offer.VacancyOfferId).ToList();
		}

		public async Task<List<VacancyOffer>> GetOpenOffersForUserAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return new List<VacancyOffer>();
			return (await _offerRows.GetOpenForUserAsync(departmentId, userId, DateTime.UtcNow) ?? new List<VacancyOffer>())
				.Where(o => o != null && o.DepartmentId == departmentId && Same(o.UserId, userId))
				.OrderByDescending(o => o.SentOn).ThenByDescending(o => o.VacancyOfferId).ToList();
		}

		public async Task<VacancyMetrics> GetMetricsAsync(int departmentId, string userId, int days, DateTime nowUtc)
		{
			days = Math.Max(1, Math.Min(366, days));
			var metrics = new VacancyMetrics { Days = days };
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.CanManageAny)
				return metrics;

			var since = nowUtc.AddDays(-days);
			var rows = await _vacancyRows.GetForDepartmentAsync(departmentId, since, nowUtc.AddDays(400), false) ?? new List<StaffingVacancy>();
			var shiftGroups = new Dictionary<int, List<int>>();
			var vacancies = new List<StaffingVacancy>();
			foreach (var vacancy in rows.Where(v => v != null && v.DepartmentId == departmentId && v.CreatedOn >= since))
				if (await CanManageVacancyAsync(access, vacancy, shiftGroups))
					vacancies.Add(vacancy);

			metrics.Opened = vacancies.Count;
			var filled = vacancies.Where(v => v.Status == (int)VacancyStatuses.Filled).ToList();
			metrics.Filled = filled.Count;
			metrics.FilledByOffer = filled.Count(v => v.FilledVia == (int)VacancyFillMethods.Offer);
			metrics.FilledManually = metrics.Filled - metrics.FilledByOffer;
			metrics.Expired = vacancies.Count(v => v.Status == (int)VacancyStatuses.Expired);
			metrics.Cancelled = vacancies.Count(v => v.Status == (int)VacancyStatuses.Cancelled);
			metrics.StillOpen = vacancies.Count(v => v.IsOpen);
			var decided = metrics.Filled + metrics.Expired;
			metrics.FillRate = decided == 0 ? (decimal?)null : Math.Round((decimal)metrics.Filled / decided, 4);

			var hours = filled.Where(v => v.FilledOn.HasValue && v.FilledOn.Value >= v.CreatedOn)
				.Select(v => (v.FilledOn.Value - v.CreatedOn).TotalHours).OrderBy(h => h).ToList();
			if (hours.Count > 0)
			{
				metrics.AverageHoursToFill = Math.Round(hours.Average(), 2);
				metrics.MedianHoursToFill = Math.Round(hours.Count % 2 == 1 ? hours[hours.Count / 2] : (hours[hours.Count / 2 - 1] + hours[hours.Count / 2]) / 2, 2);
			}

			var ids = new HashSet<int>(vacancies.Select(v => v.StaffingVacancyId));
			var offers = (await _offerRows.GetSentSinceAsync(departmentId, since) ?? new List<VacancyOffer>())
				.Where(o => o != null && o.DepartmentId == departmentId && ids.Contains(o.StaffingVacancyId)).ToList();
			// Deliveries only: a batch seat opened silently (the member already heard of the batch) and a bounce are not offers sent.
			metrics.OffersSent = offers.Count(WasDelivered);
			metrics.Accepted = offers.Count(o => o.Status == (int)VacancyOfferStatuses.Accepted);
			metrics.Declined = offers.Count(o => o.Status == (int)VacancyOfferStatuses.Declined);
			metrics.NoAnswer = offers.Count(o => o.Status == (int)VacancyOfferStatuses.NoAnswer);
			foreach (var group in offers.Where(o => o.ResponseChannel.HasValue && o.RespondedOn.HasValue).GroupBy(o => o.ResponseChannel.Value))
				metrics.AnswersByChannel[group.Key] = group.Count();
			metrics.OffersPerFill = metrics.FilledByOffer == 0 ? (decimal?)null : Math.Round((decimal)metrics.OffersSent / metrics.FilledByOffer, 2);
			return metrics;
		}

		/// <summary>
		/// The offer reached the member on at least one channel. A silent batch seat (marked sent with no channel so the member's availability
		/// and expiry hold) and a bounce are not deliveries; neither is a send still in flight.
		/// </summary>
		internal static bool WasDelivered(VacancyOffer offer) =>
			offer != null && offer.SentOn.HasValue && offer.ChannelsSent > 0 && offer.Status != (int)VacancyOfferStatuses.Bounced;

		public async Task<VacancyDeliveryPolicy> GetDeliveryPolicyAsync(int departmentId)
		{
			try
			{
				return (await _settings.GetVacancyDeliveryPolicyAsync(departmentId) ?? new VacancyDeliveryPolicy()).Normalized();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: the delivery policy could not be read; the defaults apply.");
				return new VacancyDeliveryPolicy().Normalized();
			}
		}

		public async Task<OutreachBudget> GetBudgetAsync(int departmentId, DateTime nowUtc)
		{
			try
			{
				var budget = await _outreach.Value.GetBudgetAsync(departmentId, nowUtc);
				if (budget != null)
				{
					budget.Policy = (budget.Policy ?? await GetDeliveryPolicyAsync(departmentId)).Normalized();
					return budget;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: the outreach budget could not be read; the policy alone applies.");
			}
			return new OutreachBudget { Policy = await GetDeliveryPolicyAsync(departmentId) };
		}

		public async Task<VacancyOutcome<VacancyDeliveryPolicy>> SaveDeliveryPolicyAsync(int departmentId, VacancyDeliveryPolicy policy, VacancyActor actor,
			CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, actor?.UserId);
			if (!access.Enabled)
				return VacancyOutcome<VacancyDeliveryPolicy>.Fail(VacancyErrors.Disabled);
			if (!access.CanManageDepartment)
				return VacancyOutcome<VacancyDeliveryPolicy>.Fail(VacancyErrors.NotAllowed);
			if (policy == null)
				return VacancyOutcome<VacancyDeliveryPolicy>.Fail(VacancyErrors.NotFound);

			var before = await GetDeliveryPolicyAsync(departmentId);
			var normalized = policy.Normalized();
			await _settings.SetVacancyDeliveryPolicyAsync(departmentId, normalized, cancellationToken);
			Audit(departmentId, actor, AuditLogTypes.VacancyDeliveryPolicyChanged, PolicySnapshot(departmentId, before), PolicySnapshot(departmentId, normalized));
			return VacancyOutcome<VacancyDeliveryPolicy>.Ok(normalized);
		}

		public async Task<VacancyOutcome<VacancyChainStatus>> VerifyChainAsync(int departmentId, string userId, CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, userId);
			if (!access.Enabled)
				return VacancyOutcome<VacancyChainStatus>.Fail(VacancyErrors.Disabled);
			if (!access.CanManageDepartment)
				return VacancyOutcome<VacancyChainStatus>.Fail(VacancyErrors.NotAllowed);
			return VacancyOutcome<VacancyChainStatus>.Ok(await VerifyDepartmentChainAsync(departmentId, DateTime.UtcNow, cancellationToken));
		}

		private static VacancyChainStatus ChainStatus(int departmentId, VacancyOfferChainCheckpoint checkpoint, VacancyChainVerdict verdict) =>
			new VacancyChainStatus
			{
				DepartmentId = departmentId,
				Verified = checkpoint != null,
				IsBroken = checkpoint?.IsBroken == true,
				BrokenAtSequence = verdict?.BrokenAtSequence,
				Sequence = checkpoint?.Sequence ?? 0,
				Hash = checkpoint?.Hash,
				VerifiedOn = checkpoint?.VerifiedOn,
				RowsChecked = verdict?.RowsChecked ?? 0
			};

		#endregion Reads

		#region Helpers

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string Id(int value) => value.ToString(CultureInfo.InvariantCulture);

		private static T Lookup<T>(IDictionary<string, T> map, string userId)
		{
			if (map == null || string.IsNullOrWhiteSpace(userId))
				return default;
			if (map.TryGetValue(userId, out var direct))
				return direct;
			foreach (var pair in map)
				if (Same(pair.Key, userId))
					return pair.Value;
			return default;
		}

		/// <summary>Appends one row to the offer log. The log is evidence: a failed append is logged and never undoes the action it records.</summary>
		private async Task<VacancyOfferEvent> LogAsync(int departmentId, int staffingVacancyId, VacancyOfferActions action, DateTime nowUtc,
			int? vacancyCampaignId = null, VacancyOffer offer = null, string userId = null, int? channel = null, int? reasonCode = null,
			string actorUserId = null, CancellationToken cancellationToken = default)
		{
			try
			{
				return await _log.AppendAsync(new VacancyOfferEvent
				{
					DepartmentId = departmentId,
					StaffingVacancyId = staffingVacancyId,
					VacancyCampaignId = vacancyCampaignId ?? offer?.VacancyCampaignId,
					VacancyOfferId = offer?.VacancyOfferId,
					UserId = userId ?? offer?.UserId,
					Action = (int)action,
					Channel = channel,
					Wave = offer != null && offer.Wave > 0 ? offer.Wave : (int?)null,
					ListPosition = offer != null && offer.ListPosition > 0 ? offer.ListPosition : (int?)null,
					ReasonCode = reasonCode,
					ActorUserId = actorUserId,
					OccurredUtc = nowUtc
				}, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts callbacks: the offer log row {action} for vacancy {staffingVacancyId} could not be appended.");
				return null;
			}
		}

		private void Audit(int departmentId, VacancyActor actor, AuditLogTypes type, object before, object after, string targetUserId = null)
		{
			try
			{
				_events?.SendMessage(new AuditEvent
				{
					DepartmentId = departmentId,
					UserId = actor?.UserId,
					Type = type,
					Before = before == null ? null : JsonConvert.SerializeObject(before),
					After = after == null ? null : JsonConvert.SerializeObject(after),
					Successful = true,
					IpAddress = actor?.IpAddress,
					UserAgent = actor?.UserAgent,
					ServerName = Environment.MachineName,
					TargetUserId = targetUserId
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: the audit event could not be raised.");
			}
		}

		private void Publish(StaffingVacancy vacancy, VacancyWorkflowChanges change, VacancyCampaign campaign, string actorUserId, DateTime nowUtc,
			int offersSent = 0)
		{
			if (vacancy == null)
				return;
			try
			{
				_events?.SendMessage(new VacancyWorkflowEvent
				{
					DepartmentId = vacancy.DepartmentId,
					Change = change,
					VacancyId = vacancy.StaffingVacancyId,
					CampaignId = campaign?.VacancyCampaignId ?? vacancy.VacancyCampaignId,
					ShiftId = vacancy.ShiftId,
					ShiftDayId = vacancy.ShiftDayId,
					PositionId = vacancy.ShiftPositionId,
					RoleId = vacancy.RoleId,
					GroupId = vacancy.DepartmentGroupId,
					StartsOn = vacancy.StartsOnUtc,
					EndsOn = vacancy.EndsOnUtc,
					VacancyCause = ((VacancyCauses)vacancy.Cause).ToString(),
					Mode = campaign == null ? null : ((VacancyCampaignModes)campaign.Mode).ToString(),
					Wave = campaign?.CurrentWave ?? 0,
					OffersSent = offersSent,
					FilledByUserId = vacancy.FilledByUserId,
					FilledVia = vacancy.FilledVia.HasValue ? ((VacancyFillMethods)vacancy.FilledVia.Value).ToString() : null,
					ActorUserId = actorUserId,
					OccurredOn = nowUtc
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: the workflow event could not be raised.");
			}
		}

		/// <summary>The names an offer or notice shows: the shift, the seat (position, else role) and the group.</summary>
		private async Task<(string Shift, string Seat, string Group)> NamesAsync(StaffingVacancy vacancy)
		{
			string shift = null, seat = null, group = null;
			if (vacancy == null)
				return (null, null, null);
			try
			{
				if (vacancy.ShiftId.HasValue)
				{
					var row = await _shifts.GetShiftByIdAsync(vacancy.ShiftId.Value);
					if (row != null && row.DepartmentId == vacancy.DepartmentId)
						shift = row.Name;
					if (vacancy.ShiftPositionId.HasValue)
						seat = (await _positions.Value.GetPositionsAsync(vacancy.DepartmentId, vacancy.ShiftId.Value) ?? new List<ShiftPosition>())
							.FirstOrDefault(p => p != null && p.ShiftPositionId == vacancy.ShiftPositionId.Value)?.Name;
				}
				if (seat == null && vacancy.RoleId.HasValue)
				{
					var role = await _roles.GetRoleByIdAsync(vacancy.RoleId.Value);
					if (role != null && role.DepartmentId == vacancy.DepartmentId)
						seat = role.Name;
				}
				if (vacancy.DepartmentGroupId.HasValue)
				{
					var row = await _groups.GetGroupByIdAsync(vacancy.DepartmentGroupId.Value, false);
					if (row != null && row.DepartmentId == vacancy.DepartmentId)
						group = row.Name;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: a vacancy's names could not be read.");
			}
			return (shift, seat, group);
		}

		private static string Label((string Shift, string Seat, string Group) names) =>
			string.Join(" - ", new[] { names.Shift, names.Seat, names.Group }.Where(s => !string.IsNullOrWhiteSpace(s)));

		private static object Snapshot(StaffingVacancy v) => new
		{
			v.StaffingVacancyId,
			v.ShiftId,
			v.ShiftDayId,
			v.ShiftPositionId,
			v.RoleId,
			v.DepartmentGroupId,
			v.StartsOnUtc,
			v.EndsOnUtc,
			v.Cause,
			v.Source,
			v.Status,
			v.VacancyCampaignId,
			v.ReplacesUserId,
			v.FilledByUserId,
			v.FilledVia,
			v.FilledOn,
			v.ReasonCode
		};

		private static object CampaignSnapshot(VacancyCampaign c, int candidates, int skipped) => new
		{
			c.VacancyCampaignId,
			c.StaffingVacancyId,
			c.Mode,
			c.Status,
			c.Channels,
			c.WaveSize,
			c.WaveMinutes,
			c.OfferMinutes,
			c.RespectQuietHours,
			c.SmsCap,
			c.VoiceCap,
			c.EstimatedSms,
			c.EstimatedVoice,
			c.SmsSent,
			c.VoiceCalls,
			c.EmailsSent,
			c.PushesSent,
			c.ReasonCode,
			Candidates = candidates,
			Skipped = skipped
		};

		private static object PolicySnapshot(int departmentId, VacancyDeliveryPolicy p) => new
		{
			DepartmentId = departmentId,
			p.DefaultChannels,
			p.AllowSms,
			p.AllowVoice,
			p.WaveSize,
			p.WaveMinutes,
			p.OfferMinutes,
			p.QuietHoursEnabled,
			p.QuietStartMinute,
			p.QuietEndMinute,
			p.CampaignSmsCap,
			p.CampaignVoiceCap,
			p.MonthlySmsCap,
			p.MonthlyVoiceCap,
			p.OpenFromTimeOff,
			p.OpenFromAnalyzer,
			p.BackfillDeployments,
			p.UnfilledAlertHours
		};

		#endregion Helpers
	}
}
