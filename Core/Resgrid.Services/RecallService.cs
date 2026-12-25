using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ShiftRecall;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM5 emergency recall with headcount (VS26) and the deployment availability poll (VS28) (shifts plan §4.10, SM5; free, SMS and voice
	/// metered by count, D2). A recall is not a vacancy fill: it pages qualified members, each through their own <see cref="RecallResponse"/>
	/// (a 32-hex token is the push code "RC:{token}" and the voice handle), and counts Coming (with an ETA) and Can't. Delivery goes through
	/// <see cref="IShiftOutreachService"/>: an emergency recall is critical and ignores quiet hours and the caps (its SMS and voice still count
	/// toward the month: life safety outranks the cap), a poll honours both. The start sends inside the request for a few seconds; the worker's
	/// every-minute pass (<see cref="RunAsync"/>) sends the rest, closes recalls at their close time, and every 15 minutes syncs deployment
	/// holds (the home-station backfill, VS45, in <c>RecallService.Holds.cs</c>). Answers are codes and an ETA: no free text is stored (§12.5).
	/// </summary>
	public partial class RecallService : IRecallService
	{
		/// <summary>How long a start sends inside the web request before leaving the rest to the worker.</summary>
		public static readonly TimeSpan InRequestSendBudget = TimeSpan.FromSeconds(20);

		/// <summary>The worker leaves a recall this young to the request still sending it.</summary>
		public static readonly TimeSpan CatchUpGrace = TimeSpan.FromSeconds(30);

		/// <summary>Unsent responses read per page by the worker's catch-up pass.</summary>
		public const int CatchUpBatch = 2000;

		/// <summary>Most pages one catch-up pass reads (the next pass starts again from the first).</summary>
		public const int CatchUpMaxPages = 25;

		/// <summary>Sent counts are written to the recall every this many sends (and at the end).</summary>
		private const int CountFlushEvery = 25;

		private const OutreachChannels KnownChannels = OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Voice | OutreachChannels.Email;

		private readonly IRecallsRepository _recalls;
		private readonly IRecallResponsesRepository _responses;
		private readonly IShiftDeploymentHoldsRepository _holds;
		private readonly IStaffingVacanciesRepository _vacancyRows;
		private readonly Lazy<IShiftOutreachService> _outreach;
		private readonly Lazy<IVacancyService> _vacancies;
		private readonly Lazy<IRosterService> _roster;
		private readonly IMemberLeaveService _leave;
		private readonly IDeploymentService _deployments;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentSettingsService _settings;
		private readonly IUserProfileService _profiles;
		private readonly Lazy<ICommunicationService> _communication;
		private readonly IEventAggregator _events;
		private readonly IDepartmentAbuseLimiter _abuseLimiter;
		private readonly Lazy<ICallsService> _calls;
		private readonly IUnitOfWork _unitOfWork;

		public RecallService(IRecallsRepository recalls, IRecallResponsesRepository responses, IShiftDeploymentHoldsRepository holds,
			IStaffingVacanciesRepository vacancyRows, Lazy<IShiftOutreachService> outreach, Lazy<IVacancyService> vacancies, Lazy<IRosterService> roster,
			IMemberLeaveService leave, IDeploymentService deployments, IDepartmentsService departments, IDepartmentGroupsService groups,
			IPersonnelRolesService roles, IPermissionsService permissions, IFeatureToggleService flags, IDepartmentSettingsService settings,
			IUserProfileService profiles, Lazy<ICommunicationService> communication, IEventAggregator events,
			IDepartmentAbuseLimiter abuseLimiter, Lazy<ICallsService> calls, IUnitOfWork unitOfWork = null)
		{
			_recalls = recalls;
			_responses = responses;
			_holds = holds;
			_vacancyRows = vacancyRows;
			_outreach = outreach;
			_vacancies = vacancies;
			_roster = roster;
			_leave = leave;
			_deployments = deployments;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_flags = flags;
			_settings = settings;
			_profiles = profiles;
			_communication = communication;
			_events = events;
			_abuseLimiter = abuseLimiter;
			_calls = calls;
			_unitOfWork = unitOfWork;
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
				return await _flags.IsEnabledAsync(FeatureFlagKeys.ShiftsRecall, departmentId, true);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts recall: the Shifts module or the Shifts.Recall flag could not be read; recall stays off.");
				return false;
			}
		}

		public async Task<RecallAccess> GetAccessAsync(int departmentId, string userId)
		{
			var access = new RecallAccess { Enabled = await IsEnabledAsync(departmentId) };
			if (!access.Enabled || string.IsNullOrWhiteSpace(userId))
				return access;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
				return access;

			access.IsMember = true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			access.IsDepartmentAdmin = member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true;
			if (access.IsDepartmentAdmin)
			{
				access.CanStart = true;
				return access;
			}

			// Start Recall (151): department-wide, no group lock; the no-row default is department admins only.
			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.StartRecall);
			var descriptor = VacancyPermissionCatalog.Get(PermissionTypes.StartRecall);
			var action = permission?.Action ?? (int)descriptor.NoRowDefault;
			var isGroupAdmin = false;
			if (action == (int)PermissionActions.DepartmentAndGroupAdmins || action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
				isGroupAdmin = ((await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId)) ?? new List<DepartmentGroupMember>())
					.Any(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId));
			var roles = new List<PersonnelRole>();
			if (action == (int)PermissionActions.DepartmentAdminsAndSelectRoles || action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
				roles = ((await _roles.GetRolesForUserAsync(userId, departmentId)) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
			access.CanStart = RecordPermissionEvaluation.IsSatisfied(action, permission?.Data, false, isGroupAdmin, roles);
			return access;
		}

		#endregion Flag and access

		#region Start

		public Task<RecallOutcome> StartRecallAsync(StartRecallRequest request, RecallActor actor, CancellationToken cancellationToken = default) =>
			StartAsync(RecallKinds.Emergency, request, actor, cancellationToken);

		public Task<RecallOutcome> StartDeploymentPollAsync(StartRecallRequest request, RecallActor actor, CancellationToken cancellationToken = default) =>
			StartAsync(RecallKinds.DeploymentPoll, request, actor, cancellationToken);

		/// <summary>
		/// Validates, selects the recipients, writes the recall and one response per recipient, audits, raises RecallStarted and sends for up to
		/// <see cref="InRequestSendBudget"/>. The caller's cancellation stops it until the recall is written; once the recall and its responses
		/// commit nothing listens to it: a page closed in the browser never leaves a recall half sent (the worker finishes it).
		/// </summary>
		private async Task<RecallOutcome> StartAsync(RecallKinds kind, StartRecallRequest request, RecallActor actor, CancellationToken cancellationToken)
		{
			if (request == null)
				return RecallOutcome.Fail(RecallErrors.NotFound);
			cancellationToken.ThrowIfCancellationRequested();
			var departmentId = request.DepartmentId;
			var access = await GetAccessAsync(departmentId, actor?.UserId);
			if (!access.Enabled)
				return RecallOutcome.Fail(RecallErrors.Disabled);
			if (!access.CanStart)
				return RecallOutcome.Fail(RecallErrors.NotAllowed);

			var checkedRequest = await ValidateAsync(kind, request);
			if (checkedRequest.Error != RecallErrors.None)
				return RecallOutcome.Fail(checkedRequest.Error);
			cancellationToken.ThrowIfCancellationRequested();

			var now = DateTime.UtcNow;
			var recipients = await SelectRecipientsAsync(kind, request, checkedRequest.Deployment, now);
			if (recipients.Count == 0)
				return RecallOutcome.Fail(RecallErrors.NoRecipients);

			var budget = await BudgetAsync(departmentId, now);
			cancellationToken.ThrowIfCancellationRequested();

			var callId = kind == RecallKinds.Emergency ? await OwnCallIdAsync(departmentId, request.CallId) : null;

			// Counted last, so a refused or mistyped start uses nothing. An emergency has its own cap: message use never blocks one.
			var allowed = kind == RecallKinds.Emergency
				? await _abuseLimiter.TryAcquireEmergencyRecallAsync(departmentId, cancellationToken)
				: await _abuseLimiter.TryAcquireMessageSendAsync(await _departments.GetDepartmentByIdAsync(departmentId, false), cancellationToken);
			if (!allowed)
				return RecallOutcome.Fail(RecallErrors.TooMany);

			// One transaction: the recall and every recipient's response commit together, before anything is published or sent, so a failed
			// insert never leaves an open recall whose missing recipients nobody would ever page.
			Recall recall = null;
			var rows = new List<RecallResponse>(recipients.Count);
			await InTransactionAsync(async () =>
			{
				recall = await _recalls.InsertAsync(new Recall
				{
					DepartmentId = departmentId,
					Kind = (int)kind,
					Status = (int)RecallStatuses.Open,
					Message = checkedRequest.Message,
					ReportTo = checkedRequest.ReportTo,
					DepartmentGroupId = request.DepartmentGroupId,
					RoleIds = RecallRules.FormatRoleIds(checkedRequest.RoleIds),
					NeededCount = request.NeededCount,
					DeploymentId = kind == RecallKinds.DeploymentPoll ? checkedRequest.Deployment?.DeploymentId : null,
					CallId = callId,
					Channels = (budget.Policy ?? new VacancyDeliveryPolicy()).AllowedChannels(request.Channels & (int)KnownChannels),
					IncludeOnDuty = request.IncludeOnDuty,
					Recipients = recipients.Count,
					StartedOn = now,
					StartedByUserId = actor?.UserId,
					ClosesOn = request.ClosesInMinutes.HasValue ? now.AddMinutes(request.ClosesInMinutes.Value) : (DateTime?)null
				}, CancellationToken.None);

				foreach (var userId in recipients)
					rows.Add(await InsertResponseAsync(recall, userId));
			}, cancellationToken);

			Audit(departmentId, actor, AuditLogTypes.RecallStarted, null, JsonConvert.SerializeObject(Snapshot(recall, null, null)));
			Publish(recall, VacancyWorkflowChanges.RecallStarted, 0, 0, 0, actor?.UserId, now);

			var sent = 0;
			try
			{
				sent = await SendAsync(recall, rows, budget, checkedRequest.Deployment, InRequestSendBudget);
			}
			catch (Exception ex)
			{
				// The worker's catch-up pass sends whatever is left unsent.
				Logging.LogException(ex, $"Shifts recall: recall {recall.RecallId} of department {departmentId} stopped sending; the worker sends the rest.");
			}

			return new RecallOutcome { Recall = recall, Recipients = rows.Count, Sent = sent };
		}

		/// <summary>The call id when the call is this department's; otherwise null. The recall still goes out: the call is only a reference.</summary>
		private async Task<int?> OwnCallIdAsync(int departmentId, int? callId)
		{
			if (!(callId > 0))
				return null;
			try
			{
				var call = await _calls.Value.GetCallByIdAsync(callId.Value);
				return call != null && call.DepartmentId == departmentId ? callId : null;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts recall: call {callId} could not be read; the recall of department {departmentId} goes out without it.");
				return null;
			}
		}

		private async Task<RecallResponse> InsertResponseAsync(Recall recall, string userId)
		{
			// A token collision (2^-128) fails the unique index: a fresh token is drawn and the insert tried again.
			for (var attempt = 1; ; attempt++)
			{
				try
				{
					return await _responses.InsertAsync(new RecallResponse
					{
						RecallId = recall.RecallId,
						DepartmentId = recall.DepartmentId,
						UserId = userId,
						Answer = (int)RecallAnswers.Pending,
						Token = RecallRules.NewToken()
					}, CancellationToken.None);
				}
				catch (Exception) when (attempt < 3)
				{
				}
			}
		}

		private sealed class CheckedRequest
		{
			public RecallErrors Error { get; set; }
			public string Message { get; set; }
			public string ReportTo { get; set; }
			public List<int> RoleIds { get; set; } = new List<int>();
			public Deployment Deployment { get; set; }
		}

		private async Task<CheckedRequest> ValidateAsync(RecallKinds kind, StartRecallRequest request)
		{
			var result = new CheckedRequest();
			var departmentId = request.DepartmentId;

			if (kind == RecallKinds.DeploymentPoll)
			{
				var deployment = string.IsNullOrWhiteSpace(request.DeploymentId) ? null : await _deployments.GetDeploymentByIdAsync(request.DeploymentId.Trim(), departmentId);
				if (deployment == null || deployment.DepartmentId != departmentId || deployment.IsDeleted)
					return Fail(RecallErrors.DeploymentNotFound);
				if (!deployment.IsOpen)
					return Fail(RecallErrors.DeploymentClosed);
				result.Deployment = deployment;
			}

			var message = (request.Message ?? string.Empty).Trim();
			// A poll without a message asks about the deployment by name.
			if (message.Length == 0 && kind == RecallKinds.DeploymentPoll)
				message = (result.Deployment?.Name ?? string.Empty).Trim();
			if (message.Length > Recall.MaxMessageLength && kind == RecallKinds.DeploymentPoll && string.IsNullOrWhiteSpace(request.Message))
				message = message.Substring(0, Recall.MaxMessageLength);
			if (message.Length == 0 || message.Length > Recall.MaxMessageLength)
				return Fail(RecallErrors.InvalidMessage);
			result.Message = message;

			var reportTo = (request.ReportTo ?? string.Empty).Trim();
			if (reportTo.Length > Recall.MaxReportToLength)
				return Fail(RecallErrors.InvalidReportTo);
			result.ReportTo = reportTo.Length == 0 ? null : reportTo;

			if (request.DepartmentGroupId.HasValue)
			{
				var group = request.DepartmentGroupId.Value > 0 ? await _groups.GetGroupByIdAsync(request.DepartmentGroupId.Value, false) : null;
				if (group == null || group.DepartmentId != departmentId)
					return Fail(RecallErrors.InvalidGroup);
			}

			var roleIds = (request.RoleIds ?? new List<int>()).Distinct().ToList();
			if (roleIds.Count > RecallLimits.MaxRoles || roleIds.Any(id => id <= 0))
				return Fail(RecallErrors.InvalidRoles);
			if (roleIds.Count > 0)
			{
				var known = new HashSet<int>(((await _roles.GetRolesForDepartmentAsync(departmentId)) ?? new List<PersonnelRole>())
					.Where(r => r != null && r.DepartmentId == departmentId).Select(r => r.PersonnelRoleId));
				if (roleIds.Any(id => !known.Contains(id)))
					return Fail(RecallErrors.InvalidRoles);
			}
			result.RoleIds = roleIds;

			if (request.NeededCount.HasValue && (request.NeededCount.Value < 1 || request.NeededCount.Value > RecallLimits.MaxNeeded))
				return Fail(RecallErrors.InvalidNeeded);
			if (request.ClosesInMinutes.HasValue && (request.ClosesInMinutes.Value < 1 || request.ClosesInMinutes.Value > RecallLimits.MaxClosesInMinutes))
				return Fail(RecallErrors.InvalidCloses);
			return result;

			static CheckedRequest Fail(RecallErrors error) => new CheckedRequest { Error = error };
		}

		public async Task<int> CountRecipientsAsync(StartRecallRequest request, RecallKinds kind, DateTime nowUtc)
		{
			if (request == null || !await IsEnabledAsync(request.DepartmentId))
				return 0;
			Deployment deployment = null;
			if (kind == RecallKinds.DeploymentPoll)
			{
				deployment = string.IsNullOrWhiteSpace(request.DeploymentId) ? null : await _deployments.GetDeploymentByIdAsync(request.DeploymentId.Trim(), request.DepartmentId);
				// The same checks as the start: a deleted or closed deployment has nobody to poll.
				if (deployment == null || deployment.DepartmentId != request.DepartmentId || deployment.IsDeleted || !deployment.IsOpen)
					return 0;
			}
			return (await SelectRecipientsAsync(kind, request, deployment, nowUtc)).Count;
		}

		/// <summary>
		/// Who a recall pages: active members (deleted, disabled and hidden members never), in the group and its child groups when one is
		/// chosen, holding any chosen role, off duty now unless on-duty members are included, not on off-duty leave and not held on a
		/// deployment. A poll skips members already on the deployment. A roster read failure never narrows an emergency recall: with the
		/// roster unavailable nobody is taken out as on duty (the dispatch fallback: page the whole group).
		/// </summary>
		private async Task<List<string>> SelectRecipientsAsync(RecallKinds kind, StartRecallRequest request, Deployment deployment, DateTime nowUtc)
		{
			var departmentId = request.DepartmentId;
			IEnumerable<string> pool = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>();

			if (request.DepartmentGroupId.HasValue)
			{
				var groups = await _groups.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>();
				var wanted = GroupAndDescendants(groups, request.DepartmentGroupId.Value);
				var groupOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				foreach (var pair in await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>())
					if (!string.IsNullOrWhiteSpace(pair.Key))
						groupOf[pair.Key] = pair.Value;
				pool = pool.Where(u => groupOf.TryGetValue(u, out var g) && wanted.Contains(g));
			}

			var roleIds = (request.RoleIds ?? new List<int>()).Where(id => id > 0).ToHashSet();
			if (roleIds.Count > 0)
			{
				var holders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var pair in await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>())
					if (!string.IsNullOrWhiteSpace(pair.Key) && (pair.Value ?? new List<PersonnelRole>()).Any(r => r != null && roleIds.Contains(r.PersonnelRoleId)))
						holders.Add(pair.Key);
				pool = pool.Where(holders.Contains);
			}

			var list = pool.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (list.Count == 0)
				return list;

			if (!request.IncludeOnDuty)
			{
				try
				{
					var onDuty = new HashSet<string>(((await _roster.Value.GetOnDutyAtAsync(departmentId, nowUtc)) ?? new List<Model.Roster.RosterSegment>())
						.Where(s => s != null && s.IsOnDuty && s.UserId != null).Select(s => s.UserId), StringComparer.OrdinalIgnoreCase);
					list = list.Where(u => !onDuty.Contains(u)).ToList();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts recall: the roster of department {departmentId} could not be read; nobody is left out as on duty.");
				}
			}

			var leave = await _leave.GetOffDutyOverlappingAsync(departmentId, nowUtc, nowUtc.AddMinutes(1)) ?? new List<MemberLeavePeriod>();
			var held = new HashSet<string>(((await _holds.GetForDepartmentAsync(departmentId, true)) ?? new List<ShiftDeploymentHold>())
				.Where(h => h != null && h.ReleasedOn == null && h.StartsOnUtc <= nowUtc && (!h.EndsOnUtc.HasValue || h.EndsOnUtc.Value > nowUtc))
				.Select(h => h.UserId).Where(u => u != null), StringComparer.OrdinalIgnoreCase);
			list = list.Where(u => !held.Contains(u) && !MemberLeaveRules.IsOffDutyAt(leave, u, nowUtc)).ToList();

			if (kind == RecallKinds.DeploymentPoll && deployment != null)
			{
				var onDeployment = new HashSet<string>((deployment.Personnel ?? new List<DeploymentPersonnel>())
					.Where(p => p != null && !p.RemovedOn.HasValue && p.UserId != null).Select(p => p.UserId), StringComparer.OrdinalIgnoreCase);
				list = list.Where(u => !onDeployment.Contains(u)).ToList();
			}

			return list.OrderBy(u => u, StringComparer.OrdinalIgnoreCase).ToList();
		}

		/// <summary>The group and every group below it.</summary>
		public static HashSet<int> GroupAndDescendants(IEnumerable<DepartmentGroup> groups, int departmentGroupId)
		{
			var all = (groups ?? Enumerable.Empty<DepartmentGroup>()).Where(g => g != null).ToList();
			var result = new HashSet<int> { departmentGroupId };
			var added = true;
			while (added)
			{
				added = false;
				foreach (var group in all)
					if (group.ParentDepartmentGroupId.HasValue && result.Contains(group.ParentDepartmentGroupId.Value) && result.Add(group.DepartmentGroupId))
						added = true;
			}
			return result;
		}

		#endregion Start

		#region Sending

		/// <summary>
		/// Sends the unsent responses: each is claimed first (the request and the worker never send one twice), sent through the outreach
		/// service on the channels the recall's kind allows now, and marked with what was delivered (nothing delivered reads Bounced). SMS and
		/// voice counts go to the recall (the month's use). Stops after <paramref name="budget"/> when one is given.
		/// </summary>
		private async Task<int> SendAsync(Recall recall, IEnumerable<RecallResponse> responses, OutreachBudget outreachBudget, Deployment deployment, TimeSpan? budget)
		{
			var kind = (RecallKinds)recall.Kind;
			var policy = outreachBudget?.Policy ?? new VacancyDeliveryPolicy();
			int? smsLeft = null, voiceLeft = null;
			if (kind != RecallKinds.Emergency)
			{
				smsLeft = RecallRules.Min(policy.CampaignSmsCap > 0 ? policy.CampaignSmsCap - recall.SmsSent : (int?)null, outreachBudget?.MonthlySmsRemaining);
				voiceLeft = RecallRules.Min(policy.CampaignVoiceCap > 0 ? policy.CampaignVoiceCap - recall.VoiceCalls : (int?)null, outreachBudget?.MonthlyVoiceRemaining);
			}

			string groupName = null;
			if (recall.DepartmentGroupId.HasValue)
			{
				try { groupName = (await _groups.GetGroupByIdAsync(recall.DepartmentGroupId.Value, false))?.Name; }
				catch (Exception ex) { Logging.LogException(ex, "Shifts recall: the group name could not be read."); }
			}
			if (kind == RecallKinds.DeploymentPoll && deployment == null && !string.IsNullOrWhiteSpace(recall.DeploymentId))
			{
				try { deployment = await _deployments.GetDeploymentByIdAsync(recall.DeploymentId, recall.DepartmentId); }
				catch (Exception ex) { Logging.LogException(ex, "Shifts recall: the poll's deployment could not be read."); }
			}

			var clock = Stopwatch.StartNew();
			int sent = 0, sms = 0, voice = 0;
			// The claim decides what is sendable (unsent, or a stale claim with no outcome; recall still open).
			foreach (var row in responses.Where(r => r != null))
			{
				if (budget.HasValue && clock.Elapsed > budget.Value)
					break;
				try
				{
					if (!await _responses.TryClaimSendAsync(recall.DepartmentId, row.RecallResponseId, DateTime.UtcNow, CancellationToken.None))
						continue;

					var channels = RecallRules.ChannelsFor(kind, recall.Channels, policy, outreachBudget?.QuietNow ?? false, smsLeft, voiceLeft);
					OutreachResult result = null;
					try
					{
						result = await _outreach.Value.SendAsync(new OutreachRequest
						{
							DepartmentId = recall.DepartmentId,
							UserId = row.UserId,
							Kind = kind == RecallKinds.Emergency ? OutreachKinds.EmergencyRecall : OutreachKinds.DeploymentPoll,
							Channels = channels,
							Token = row.Token,
							Critical = kind == RecallKinds.Emergency,
							Message = recall.Message,
							ReportTo = recall.ReportTo,
							GroupName = groupName,
							ExpiresOnUtc = recall.ClosesOn,
							ShiftName = deployment?.Name,
							StartsOnUtc = deployment?.StartOn,
							EndsOnUtc = deployment?.EndOn
						}, CancellationToken.None);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Shifts recall: recall {recall.RecallId} could not reach {row.UserId}.");
					}

					// What went out is counted before the delivery record is written: a failed record never hides paid SMS and voice from the
					// caps or the month's use (the counts are flushed below and at the end).
					sent++;
					sms += result?.Sms ?? 0;
					voice += result?.VoiceCalls ?? 0;
					if (smsLeft.HasValue) smsLeft -= result?.Sms ?? 0;
					if (voiceLeft.HasValue) voiceLeft -= result?.VoiceCalls ?? 0;

					var delivered = result?.ChannelsDelivered ?? 0;
					var at = DateTime.UtcNow;
					await _responses.MarkSentAsync(recall.DepartmentId, row.RecallResponseId, delivered, at, CancellationToken.None);
					row.SentOn = at;
					row.ChannelsSent = delivered;
					if (delivered == 0 && row.Answer == (int)RecallAnswers.Pending)
						row.Answer = (int)RecallAnswers.Bounced;

					if (sent % CountFlushEvery == 0 && (sms > 0 || voice > 0))
					{
						await AddCountsAsync(recall, sms, voice);
						sms = voice = 0;
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts recall: response {row.RecallResponseId} of recall {recall.RecallId} could not be sent.");
				}
			}

			if (sms > 0 || voice > 0)
				await AddCountsAsync(recall, sms, voice);
			return sent;
		}

		private async Task AddCountsAsync(Recall recall, int sms, int voice)
		{
			await _recalls.AddCountsAsync(recall.DepartmentId, recall.RecallId, 0, sms, voice, CancellationToken.None);
			recall.SmsSent += sms;
			recall.VoiceCalls += voice;
		}

		/// <summary>The department's delivery policy and month's use; when it cannot be read a poll withholds SMS and voice (push still goes).</summary>
		private async Task<OutreachBudget> BudgetAsync(int departmentId, DateTime nowUtc)
		{
			try
			{
				var budget = await _outreach.Value.GetBudgetAsync(departmentId, nowUtc);
				if (budget != null)
				{
					budget.Policy = (budget.Policy ?? new VacancyDeliveryPolicy()).Normalized();
					return budget;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts recall: the delivery budget of department {departmentId} could not be read.");
			}

			VacancyDeliveryPolicy policy;
			try { policy = await _settings.GetVacancyDeliveryPolicyAsync(departmentId); }
			catch (Exception ex) { Logging.LogException(ex, "Shifts recall: the delivery policy could not be read; defaults apply."); policy = null; }
			return new OutreachBudget
			{
				Policy = (policy ?? new VacancyDeliveryPolicy()).Normalized(),
				QuietNow = true,
				MonthlySmsUsed = VacancyDeliveryPolicy.MaxCap,
				MonthlyVoiceUsed = VacancyDeliveryPolicy.MaxCap
			};
		}

		/// <summary>
		/// The worker's catch-up: responses of open recalls nobody claimed yet (the start ran out of time or failed) or whose claim went stale.
		/// Pages by response id, so rows it skips (a department with recall off, a recall still sending in its request) never hide the rows
		/// behind them.
		/// </summary>
		private async Task<int> SendUnsentAsync(DateTime nowUtc, CancellationToken cancellationToken)
		{
			var sent = 0;
			var enabled = new Dictionary<int, bool>();
			var after = 0;
			for (var page = 0; page < CatchUpMaxPages; page++)
			{
				var rows = (await _responses.GetUnsentAsync(after, CatchUpBatch, nowUtc, cancellationToken) ?? new List<RecallResponse>()).Where(r => r != null).ToList();
				if (rows.Count == 0)
					break;
				after = rows.Max(r => r.RecallResponseId);
				sent += await SendUnsentPageAsync(rows, enabled, nowUtc, cancellationToken);
				if (rows.Count < CatchUpBatch)
					break;
			}
			return sent;
		}

		private async Task<int> SendUnsentPageAsync(List<RecallResponse> rows, Dictionary<int, bool> enabled, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var sent = 0;
			foreach (var group in rows.GroupBy(r => (r.DepartmentId, r.RecallId)))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					var departmentId = group.Key.DepartmentId;
					if (!enabled.TryGetValue(departmentId, out var on))
						enabled[departmentId] = on = await IsEnabledAsync(departmentId);
					// Flag off (the kill switch): nothing more goes out.
					if (!on)
						continue;
					var recall = await _recalls.GetByIdForDepartmentAsync(departmentId, group.Key.RecallId);
					if (recall == null || !recall.IsOpen || recall.StartedOn > nowUtc - CatchUpGrace)
						continue;
					sent += await SendAsync(recall, group.ToList(), await BudgetAsync(departmentId, nowUtc), null, null);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts recall: the unsent responses of recall {group.Key.RecallId} could not be sent.");
				}
			}
			return sent;
		}

		#endregion Sending

		#region Answers

		public async Task<RecallResponseResult> RespondByTokenAsync(string token, bool coming, int? etaMinutes, OutreachResponseChannels channel,
			CancellationToken cancellationToken = default)
		{
			var value = (token ?? string.Empty).Trim();
			if (value.StartsWith(RecallResponse.PushCodePrefix, StringComparison.OrdinalIgnoreCase))
				value = value.Substring(RecallResponse.PushCodePrefix.Length);
			value = value.ToLowerInvariant();
			if (value.Length != RecallResponse.TokenLength)
				return new RecallResponseResult { Outcome = RecallResponseOutcomes.NotFound };
			return await AnswerAsync(await _responses.GetByTokenAsync(value), coming, etaMinutes, channel);
		}

		public async Task<RecallResponseResult> RespondAsync(int departmentId, int recallId, string userId, bool coming, int? etaMinutes, OutreachResponseChannels channel,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || recallId <= 0 || string.IsNullOrWhiteSpace(userId))
				return new RecallResponseResult { Outcome = RecallResponseOutcomes.NotFound };
			return await AnswerAsync(await _responses.GetForRecallAndUserAsync(departmentId, recallId, userId), coming, etaMinutes, channel);
		}

		/// <summary>
		/// Records Coming (with an ETA clamped to 0–<see cref="RecallResponse.MaxEtaMinutes"/>) or Can't. A member may change the answer while
		/// the recall is open; after it closed (or its close time passed) nothing is recorded.
		/// </summary>
		private async Task<RecallResponseResult> AnswerAsync(RecallResponse response, bool coming, int? etaMinutes, OutreachResponseChannels channel)
		{
			if (response == null)
				return new RecallResponseResult { Outcome = RecallResponseOutcomes.NotFound };
			var recall = await _recalls.GetByIdForDepartmentAsync(response.DepartmentId, response.RecallId);
			if (recall == null || !await IsEnabledAsync(response.DepartmentId))
				return new RecallResponseResult { Outcome = RecallResponseOutcomes.NotFound };

			var result = new RecallResponseResult { RecallId = recall.RecallId, DepartmentId = recall.DepartmentId, Kind = recall.Kind, ReportTo = recall.ReportTo };
			var now = DateTime.UtcNow;
			if (!recall.IsOpen || (recall.ClosesOn.HasValue && recall.ClosesOn.Value <= now))
			{
				result.Outcome = RecallResponseOutcomes.Closed;
				return result;
			}

			int? eta = coming && etaMinutes.HasValue ? Math.Clamp(etaMinutes.Value, 0, RecallResponse.MaxEtaMinutes) : (int?)null;
			// The write re-checks that the recall is still open: a close landing after the read above wins.
			var recorded = await _responses.SetAnswerAsync(response.DepartmentId, response.RecallResponseId, coming ? (int)RecallAnswers.Coming : (int)RecallAnswers.Cant, eta,
				(int)channel, now, CancellationToken.None);
			result.Outcome = recorded ? RecallResponseOutcomes.Recorded : RecallResponseOutcomes.Closed;
			return result;
		}

		public async Task<List<RecallResponse>> GetOpenForUserAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return new List<RecallResponse>();
			return await _responses.GetOpenForUserAsync(departmentId, userId) ?? new List<RecallResponse>();
		}

		public async Task<MemberRecall> GetMemberRecallAsync(int departmentId, int recallId, string userId)
		{
			if (departmentId <= 0 || recallId <= 0 || string.IsNullOrWhiteSpace(userId))
				return null;
			var response = await _responses.GetForRecallAndUserAsync(departmentId, recallId, userId);
			if (response == null)
				return null;
			var recall = await _recalls.GetByIdForDepartmentAsync(departmentId, recallId);
			return recall == null ? null : new MemberRecall { Recall = recall, Response = response };
		}

		public async Task<List<MemberRecall>> GetMyOpenRecallsAsync(int departmentId, string userId)
		{
			var result = new List<MemberRecall>();
			foreach (var response in await GetOpenForUserAsync(departmentId, userId))
			{
				var recall = await _recalls.GetByIdForDepartmentAsync(departmentId, response.RecallId);
				if (recall != null && recall.IsOpen)
					result.Add(new MemberRecall { Recall = recall, Response = response });
			}
			return result.OrderByDescending(r => r.Recall.StartedOn).ToList();
		}

		#endregion Answers

		#region Close and read

		public async Task<RecallOutcome> CloseRecallAsync(int departmentId, int recallId, bool standDown, RecallActor actor, CancellationToken cancellationToken = default)
		{
			var access = await GetAccessAsync(departmentId, actor?.UserId);
			if (!access.Enabled)
				return RecallOutcome.Fail(RecallErrors.Disabled);
			if (!access.CanStart)
				return RecallOutcome.Fail(RecallErrors.NotAllowed);
			var recall = recallId > 0 ? await _recalls.GetByIdForDepartmentAsync(departmentId, recallId) : null;
			if (recall == null)
				return RecallOutcome.Fail(RecallErrors.NotFound);
			if (!recall.IsOpen)
				return RecallOutcome.Fail(RecallErrors.AlreadyClosed);
			return await CloseAsync(recall, actor, standDown, DateTime.UtcNow);
		}

		/// <summary>
		/// Open → Closed (only one closer wins), pending answers read No answer, RecallClosed with the headcount. A close by hand is audited
		/// and may tell the members coming to stand down; the worker's close at the close time is a lifecycle step (no audit row, no stand-down:
		/// those coming are still expected).
		/// </summary>
		private async Task<RecallOutcome> CloseAsync(Recall recall, RecallActor actor, bool standDown, DateTime nowUtc)
		{
			var before = JsonConvert.SerializeObject(Snapshot(recall, null, null));

			// One transaction: the close and the pending answers turning No answer commit together, so a failure between them never leaves a
			// closed recall with answers still Pending (a retry would find it already closed and stop).
			var closed = false;
			await InTransactionAsync(async () =>
			{
				closed = await _recalls.TryCloseAsync(recall.DepartmentId, recall.RecallId, actor?.UserId, nowUtc, CancellationToken.None);
				if (closed)
					await _responses.MarkNoAnswerAsync(recall.DepartmentId, recall.RecallId, CancellationToken.None);
			}, CancellationToken.None);
			if (!closed)
				return RecallOutcome.Fail(RecallErrors.AlreadyClosed);

			recall.Status = (int)RecallStatuses.Closed;
			recall.ClosedOn = nowUtc;
			recall.ClosedByUserId = actor?.UserId;
			var counts = await _responses.CountByAnswerAsync(recall.DepartmentId, recall.RecallId) ?? new Dictionary<int, int>();
			var coming = counts.TryGetValue((int)RecallAnswers.Coming, out var c) ? c : 0;
			var cant = counts.TryGetValue((int)RecallAnswers.Cant, out var n) ? n : 0;
			var offersSent = await CountSentAsync(recall);

			if (actor != null && !string.IsNullOrWhiteSpace(actor.UserId))
				Audit(recall.DepartmentId, actor, AuditLogTypes.RecallClosed, before, JsonConvert.SerializeObject(Snapshot(recall, coming, cant)));
			Publish(recall, VacancyWorkflowChanges.RecallClosed, coming, cant, offersSent, actor?.UserId, nowUtc);

			if (standDown && coming > 0)
				await StandDownAsync(recall);
			return new RecallOutcome { Recall = recall, Recipients = recall.Recipients };
		}

		/// <summary>Responses actually sent (claimed for delivery) on the recall, for the RecallClosed payload; 0 when they cannot be read.</summary>
		private async Task<int> CountSentAsync(Recall recall)
		{
			try
			{
				return ((await _responses.GetForRecallAsync(recall.DepartmentId, recall.RecallId)) ?? new List<RecallResponse>()).Count(r => r != null && r.SentOn.HasValue);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts recall: the sent responses of recall {recall.RecallId} could not be counted.");
				return 0;
			}
		}

		/// <summary>"Stand down" to the members who said they were coming, each in their own language; failures are logged, never thrown.</summary>
		private async Task StandDownAsync(Recall recall)
		{
			try
			{
				var coming = ((await _responses.GetForRecallAsync(recall.DepartmentId, recall.RecallId)) ?? new List<RecallResponse>())
					.Where(r => r != null && r.Answer == (int)RecallAnswers.Coming).Select(r => r.UserId).ToList();
				if (coming.Count == 0)
					return;
				var key = recall.Kind == (int)RecallKinds.DeploymentPoll ? "Notice.PollClosed" : "Notice.StandDown";
				await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, recall.DepartmentId, coming, (culture, department) =>
						new ContentNoticeDelivery.Notice(ShiftRecallText.Get(key + ".Title", culture), ShiftRecallText.Get(key + ".Message", culture)),
					null, "Recall stand-down", CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts recall: the stand-down of recall {recall.RecallId} could not be sent.");
			}
		}

		public async Task<List<Recall>> GetRecallsAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
			departmentId <= 0 ? new List<Recall>() : await _recalls.GetForDepartmentAsync(departmentId, fromUtc, toUtc) ?? new List<Recall>();

		public async Task<List<Recall>> GetOpenRecallsAsync(int departmentId) =>
			departmentId <= 0 ? new List<Recall>() : await _recalls.GetOpenAsync(departmentId) ?? new List<Recall>();

		public async Task<Recall> GetRecallAsync(int departmentId, int recallId) =>
			departmentId <= 0 || recallId <= 0 ? null : await _recalls.GetByIdForDepartmentAsync(departmentId, recallId);

		public async Task<RecallConsole> GetConsoleAsync(int departmentId, int recallId)
		{
			var recall = await GetRecallAsync(departmentId, recallId);
			if (recall == null)
				return null;
			var responses = await _responses.GetForRecallAsync(departmentId, recallId) ?? new List<RecallResponse>();
			var console = new RecallConsole
			{
				Recall = recall,
				Responses = responses,
				Headcount = RecallHeadcount.From(responses, recall.NeededCount)
			};

			if (recall.Kind == (int)RecallKinds.DeploymentPoll && !string.IsNullOrWhiteSpace(recall.DeploymentId))
			{
				var deployment = await _deployments.GetDeploymentByIdAsync(recall.DeploymentId, departmentId);
				if (deployment != null)
				{
					console.DeploymentName = deployment.Name;
					foreach (var person in (deployment.Personnel ?? new List<DeploymentPersonnel>()).Where(p => p != null && !p.RemovedOn.HasValue && p.UserId != null))
						console.OnDeploymentUserIds.Add(person.UserId);
				}
			}

			if (recall.DepartmentGroupId.HasValue)
				console.GroupName = (await _groups.GetGroupByIdAsync(recall.DepartmentGroupId.Value, false))?.Name;
			var roleIds = RecallRules.ParseRoleIds(recall.RoleIds);
			if (roleIds.Count > 0)
				console.RoleNames = ((await _roles.GetRolesForDepartmentAsync(departmentId)) ?? new List<PersonnelRole>())
					.Where(r => r != null && roleIds.Contains(r.PersonnelRoleId)).Select(r => r.Name).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
			return console;
		}

		#endregion Close and read

		#region Worker

		private static long _lastHoldSyncTicks;

		/// <summary>True when the hold sync has not run for <see cref="RecallLimits.HoldSyncInterval"/> (or ever).</summary>
		public static bool IsHoldSyncDue(DateTime nowUtc, DateTime? lastSyncUtc) =>
			!lastSyncUtc.HasValue || nowUtc - lastSyncUtc.Value >= RecallLimits.HoldSyncInterval || nowUtc < lastSyncUtc.Value;

		/// <summary>Takes this process's hold-sync turn when one is due (one sync per interval per process, whichever pass gets there first).</summary>
		private static bool TakeHoldSyncTurn(DateTime nowUtc)
		{
			var last = Interlocked.Read(ref _lastHoldSyncTicks);
			if (!IsHoldSyncDue(nowUtc, last == 0 ? (DateTime?)null : new DateTime(last, DateTimeKind.Utc)))
				return false;
			return Interlocked.CompareExchange(ref _lastHoldSyncTicks, nowUtc.Ticks, last) == last;
		}

		public async Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var changes = 0;

			foreach (var recall in await _recalls.GetOpenClosingBeforeAsync(nowUtc, cancellationToken) ?? new List<Recall>())
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					if ((await CloseAsync(recall, null, false, nowUtc)).Success)
						changes++;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts recall: recall {recall.RecallId} could not be closed at its close time.");
				}
			}

			try
			{
				changes += await SendUnsentAsync(nowUtc, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts recall: the unsent recall responses could not be read.");
			}

			if (TakeHoldSyncTurn(nowUtc))
				changes += await SyncDeploymentHoldsAsync(nowUtc, cancellationToken);
			return changes;
		}

		#endregion Worker

		#region Helpers

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		/// <summary>Ids, codes and counts only (§12.3 rule 3): never the message or report-to text.</summary>
		private static object Snapshot(Recall r, int? coming, int? cant) => new
		{
			r.RecallId,
			r.Kind,
			r.Status,
			r.DepartmentGroupId,
			r.RoleIds,
			r.NeededCount,
			r.DeploymentId,
			r.CallId,
			r.Channels,
			r.IncludeOnDuty,
			r.Recipients,
			r.StartedOn,
			r.ClosesOn,
			r.ClosedOn,
			ComingCount = coming,
			CantCount = cant
		};

		/// <summary>
		/// RecallStarted / RecallClosed. <paramref name="offersSent"/> is what went out so far (none at the start, published before the first
		/// page; the responses sent at the close), never the members selected.
		/// </summary>
		private void Publish(Recall recall, VacancyWorkflowChanges change, int coming, int cant, int offersSent, string actorUserId, DateTime nowUtc)
		{
			try
			{
				_events?.SendMessage(new VacancyWorkflowEvent
				{
					DepartmentId = recall.DepartmentId,
					Change = change,
					RecallId = recall.RecallId,
					GroupId = recall.DepartmentGroupId,
					RoleId = RecallRules.ParseRoleIds(recall.RoleIds).Cast<int?>().FirstOrDefault(),
					Mode = ((RecallKinds)recall.Kind).ToString(),
					OffersSent = offersSent,
					ComingCount = coming,
					CantCount = cant,
					ActorUserId = actorUserId,
					OccurredOn = nowUtc
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts recall: the workflow event could not be raised.");
			}
		}

		private void Audit(int departmentId, RecallActor actor, AuditLogTypes type, string before, string after)
		{
			_events?.SendMessage(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = actor?.UserId,
				Type = type,
				Before = before,
				After = after,
				IpAddress = actor?.IpAddress,
				UserAgent = actor?.UserAgent,
				ServerName = Environment.MachineName,
				Successful = true
			});
		}

		/// <summary>
		/// Runs <paramref name="work"/> in one transaction (joining one already open, which then commits it): writes that only make sense
		/// together commit together. The token only covers opening the connection; the writes inside pass their own.
		/// </summary>
		private async Task InTransactionAsync(Func<Task> work, CancellationToken cancellationToken)
		{
			var owns = _unitOfWork != null && _unitOfWork.Transaction == null;
			if (_unitOfWork != null)
				await _unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await work();
				if (owns)
					_unitOfWork.CommitChanges();
			}
			catch
			{
				if (owns)
					_unitOfWork.DiscardChanges();
				throw;
			}
		}

		private async Task InvalidateRosterAsync(int departmentId)
		{
			try
			{
				await _roster.Value.InvalidateAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts recall: the roster cache could not be cleared.");
			}
		}

		private static string Id(int value) => value.ToString(CultureInfo.InvariantCulture);

		#endregion Helpers
	}
}
