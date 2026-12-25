using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Services
{
	public partial class VacancyService
	{
		private const OutreachChannels AllChannels = OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Voice | OutreachChannels.Email;

		/// <summary>The settings one campaign runs with: the start form's choices bounded by the delivery policy.</summary>
		private sealed class CampaignSettings
		{
			public int Channels;
			public int WaveSize;
			public int WaveMinutes;
			public int OfferMinutes;
			public bool RespectQuietHours;
			public int SmsCap;
			public int VoiceCap;
		}

		private static CampaignSettings SettingsFor(CampaignOptions options, VacancyDeliveryPolicy policy)
		{
			static int Clamp(int value, int min, int max) => Math.Min(max, Math.Max(min, value));
			policy ??= new VacancyDeliveryPolicy().Normalized();
			return new CampaignSettings
			{
				Channels = policy.AllowedChannels((options?.Channels ?? policy.DefaultChannels) & (int)AllChannels),
				WaveSize = Clamp(options?.WaveSize ?? policy.WaveSize, 0, VacancyDeliveryPolicy.MaxWaveSize),
				WaveMinutes = Clamp(options?.WaveMinutes ?? policy.WaveMinutes, 1, VacancyDeliveryPolicy.MaxWaveMinutes),
				OfferMinutes = Clamp(options?.OfferMinutes ?? policy.OfferMinutes, 5, VacancyDeliveryPolicy.MaxOfferMinutes),
				RespectQuietHours = options?.RespectQuietHours ?? true,
				SmsCap = Clamp(options?.SmsCap ?? policy.CampaignSmsCap, 0, VacancyDeliveryPolicy.MaxCap),
				VoiceCap = Clamp(options?.VoiceCap ?? policy.CampaignVoiceCap, 0, VacancyDeliveryPolicy.MaxCap)
			};
		}

		#region Preview, start and stop

		public async Task<VacancyOutcome<CampaignPreview>> PreviewCampaignAsync(int departmentId, int staffingVacancyId, CampaignOptions options, string userId,
			CancellationToken cancellationToken = default)
		{
			var (error, _, vacancy) = await ManagedVacancyAsync(departmentId, staffingVacancyId, userId);
			if (error != VacancyErrors.None)
				return VacancyOutcome<CampaignPreview>.Fail(error);
			var now = DateTime.UtcNow;
			var refusal = CanStart(vacancy, now);
			if (refusal != VacancyErrors.None)
				return VacancyOutcome<CampaignPreview>.Fail(refusal);

			var budget = await GetBudgetAsync(departmentId, now);
			var settings = SettingsFor(options, budget.Policy);
			List<CampaignCandidate> candidates;
			try
			{
				candidates = await EvaluateCandidatesAsync(vacancy, settings.Channels, settings.WaveSize, now, cancellationToken);
			}
			catch (RosterUnavailableException)
			{
				return VacancyOutcome<CampaignPreview>.Fail(VacancyErrors.RosterUnavailable);
			}
			return VacancyOutcome<CampaignPreview>.Ok(BuildPreview(vacancy, settings, budget, candidates, now));
		}

		/// <summary>One campaign start (single, or a whole ranked batch) counts as one message against the department's abuse caps.</summary>
		private async Task<bool> AcquireCampaignStartAsync(int departmentId, CancellationToken cancellationToken) =>
			await _abuseLimiter.TryAcquireMessageSendAsync(await _departments.GetDepartmentByIdAsync(departmentId, false), cancellationToken);

		public async Task<VacancyOutcome<VacancyCampaign>> StartCampaignAsync(int departmentId, int staffingVacancyId, CampaignOptions options, VacancyActor actor,
			CancellationToken cancellationToken = default)
		{
			var (error, _, vacancy) = await ManagedVacancyAsync(departmentId, staffingVacancyId, actor?.UserId);
			if (error != VacancyErrors.None)
				return VacancyOutcome<VacancyCampaign>.Fail(error);
			var now = DateTime.UtcNow;
			var refusal = CanStart(vacancy, now);
			if (refusal != VacancyErrors.None)
				return VacancyOutcome<VacancyCampaign>.Fail(refusal);

			var budget = await GetBudgetAsync(departmentId, now);
			var settings = SettingsFor(options, budget.Policy);
			List<CampaignCandidate> candidates;
			try
			{
				candidates = await EvaluateCandidatesAsync(vacancy, settings.Channels, settings.WaveSize, now, cancellationToken);
			}
			catch (RosterUnavailableException)
			{
				return VacancyOutcome<VacancyCampaign>.Fail(VacancyErrors.RosterUnavailable);
			}
			var offered = candidates.Where(c => !c.IsSkipped).ToList();
			if (offered.Count == 0)
				return VacancyOutcome<VacancyCampaign>.Fail(VacancyErrors.NoCandidates);
			if (!await AcquireCampaignStartAsync(departmentId, cancellationToken))
				return VacancyOutcome<VacancyCampaign>.Fail(VacancyErrors.TooMany);

			var estimate = VacancyCampaignRules.Estimate(offered);
			var campaign = await _campaignRows.InsertAsync(new VacancyCampaign
			{
				DepartmentId = departmentId,
				StaffingVacancyId = vacancy.StaffingVacancyId,
				Mode = (int)VacancyCampaignModes.FirstValidAccept,
				// Starting until every offer is written (then Running and due now); a start that dies part way is stopped by the worker's
				// stalled-start pass instead of running with half its members queued.
				Status = (int)VacancyCampaignStatuses.Starting,
				Channels = settings.Channels,
				WaveSize = settings.WaveSize,
				WaveMinutes = settings.WaveMinutes,
				OfferMinutes = settings.OfferMinutes,
				CurrentWave = 0,
				NextWaveOnUtc = null,
				RespectQuietHours = settings.RespectQuietHours,
				SmsCap = settings.SmsCap,
				VoiceCap = settings.VoiceCap,
				EstimatedSms = estimate.Sms,
				EstimatedVoice = estimate.Voice,
				StartedOn = now,
				StartedByUserId = actor?.UserId
			}, cancellationToken, true);

			if (!await _vacancyRows.TryTransitionAsync(departmentId, vacancy.StaffingVacancyId, (int)VacancyStatuses.Open, (int)VacancyStatuses.Offering,
				    campaign.VacancyCampaignId, null, actor?.UserId, now, cancellationToken))
			{
				// Another manager started one (or the vacancy was filled or cancelled) between the read and here.
				await _campaignRows.TryAbandonStartAsync(departmentId, campaign.VacancyCampaignId, actor?.UserId, null, now, CancellationToken.None);
				return VacancyOutcome<VacancyCampaign>.Fail(VacancyErrors.NotOpen);
			}
			vacancy.Status = (int)VacancyStatuses.Offering;
			vacancy.VacancyCampaignId = campaign.VacancyCampaignId;

			// The candidates are a snapshot: offered members queued in order, skipped members recorded with their reason.
			var offers = new List<VacancyOffer>();
			try
			{
				foreach (var candidate in candidates)
				{
					offers.Add(await _offerRows.InsertAsync(new VacancyOffer
					{
						DepartmentId = departmentId,
						VacancyCampaignId = campaign.VacancyCampaignId,
						StaffingVacancyId = vacancy.StaffingVacancyId,
						UserId = candidate.UserId,
						Wave = candidate.Wave,
						ListPosition = candidate.ListPosition,
						Status = (int)(candidate.IsSkipped ? VacancyOfferStatuses.Skipped : VacancyOfferStatuses.Queued),
						SkipReason = (int)candidate.SkipReason,
						ChannelsSent = 0,
						Token = VacancyCampaignRules.NewToken()
					}, cancellationToken, true));
				}

				// Ready: every offer is written, so the campaign becomes Running and due now (wave 1 goes below; if this request dies first, the
				// worker sends it).
				if (!await _campaignRows.TryActivateAsync(departmentId, campaign.VacancyCampaignId, null, now, cancellationToken))
					throw new InvalidOperationException($"Campaign {campaign.VacancyCampaignId} was no longer starting when its offers were written.");
				campaign.Status = (int)VacancyCampaignStatuses.Running;
				campaign.NextWaveOnUtc = now;
			}
			catch (Exception ex)
			{
				if (!(ex is OperationCanceledException))
					Logging.LogException(ex, $"Shifts callbacks: the start of campaign {campaign.VacancyCampaignId} failed; it is stopped and the seat reopened.");
				await AbandonStartAsync(campaign, actor?.UserId, now);
				throw;
			}

			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.CampaignStarted, now, campaign.VacancyCampaignId,
				channel: settings.Channels, actorUserId: actor?.UserId, cancellationToken: cancellationToken);
			foreach (var skipped in offers.Where(o => o.Status == (int)VacancyOfferStatuses.Skipped))
				await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Skipped, now, campaign.VacancyCampaignId, skipped,
					reasonCode: skipped.SkipReason, actorUserId: actor?.UserId, cancellationToken: cancellationToken);
			Audit(departmentId, actor, AuditLogTypes.CampaignStarted, null, CampaignSnapshot(campaign, offered.Count, candidates.Count - offered.Count));

			try
			{
				await SendDueWaveAsync(campaign, vacancy, now, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// The wave stays due; the worker sends it on its next pass.
				Logging.LogException(ex, "Shifts callbacks: wave 1 could not be sent at start; the worker will send it.");
			}

			return VacancyOutcome<VacancyCampaign>.Ok(await _campaignRows.GetByIdForDepartmentAsync(departmentId, campaign.VacancyCampaignId) ?? campaign);
		}

		public async Task<VacancyOutcome<VacancyCampaign>> StopCampaignAsync(int departmentId, int staffingVacancyId, VacancyReasonCodes reason, VacancyActor actor,
			CancellationToken cancellationToken = default)
		{
			if (!Enum.IsDefined(typeof(VacancyReasonCodes), reason))
				return VacancyOutcome<VacancyCampaign>.Fail(VacancyErrors.InvalidReason);
			var (error, _, vacancy) = await ManagedVacancyAsync(departmentId, staffingVacancyId, actor?.UserId);
			if (error != VacancyErrors.None)
				return VacancyOutcome<VacancyCampaign>.Fail(error);
			if (vacancy.Status != (int)VacancyStatuses.Offering || !vacancy.VacancyCampaignId.HasValue)
				return VacancyOutcome<VacancyCampaign>.Fail(VacancyErrors.NoCampaign);
			var campaign = await _campaignRows.GetByIdForDepartmentAsync(departmentId, vacancy.VacancyCampaignId.Value);
			if (campaign == null || !campaign.IsRunning)
				return VacancyOutcome<VacancyCampaign>.Fail(VacancyErrors.NoCampaign);

			var now = DateTime.UtcNow;
			var code = reason == VacancyReasonCodes.None ? (int?)null : (int)reason;
			if (!await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Stopped, actor?.UserId, code, now, cancellationToken,
				    VacancyOfferActions.CampaignStopped))
				return VacancyOutcome<VacancyCampaign>.Fail(VacancyErrors.NoCampaign);

			var ended = await _campaignRows.GetByIdForDepartmentAsync(departmentId, campaign.VacancyCampaignId) ?? campaign;
			Audit(departmentId, actor, AuditLogTypes.CampaignStopped, CampaignSnapshot(campaign, 0, 0), CampaignSnapshot(ended, 0, 0));
			return VacancyOutcome<VacancyCampaign>.Ok(ended);
		}

		private static VacancyErrors CanStart(StaffingVacancy vacancy, DateTime nowUtc)
		{
			if (vacancy.Status == (int)VacancyStatuses.Offering)
				return VacancyErrors.CampaignRunning;
			if (vacancy.Status != (int)VacancyStatuses.Open)
				return VacancyErrors.NotOpen;
			if (vacancy.StartsOnUtc <= nowUtc)
				return VacancyErrors.AlreadyStarted;
			return VacancyErrors.None;
		}

		private static CampaignPreview BuildPreview(StaffingVacancy vacancy, CampaignSettings settings, OutreachBudget budget, List<CampaignCandidate> candidates,
			DateTime nowUtc)
		{
			var offered = candidates.Where(c => !c.IsSkipped).ToList();
			var estimate = VacancyCampaignRules.Estimate(offered);
			var waves = offered.Select(c => c.Wave).DefaultIfEmpty(0).Max();
			return new CampaignPreview
			{
				StaffingVacancyId = vacancy.StaffingVacancyId,
				Channels = settings.Channels,
				WaveSize = settings.WaveSize,
				WaveMinutes = settings.WaveMinutes,
				OfferMinutes = settings.OfferMinutes,
				RespectQuietHours = settings.RespectQuietHours,
				Waves = waves,
				FirstWaveOnUtc = nowUtc,
				LastWaveOnUtc = waves > 1 ? nowUtc.AddMinutes((waves - 1) * (double)settings.WaveMinutes) : waves == 1 ? nowUtc : (DateTime?)null,
				Candidates = offered,
				Skipped = candidates.Where(c => c.IsSkipped).ToList(),
				EstimatedPushes = estimate.Pushes,
				EstimatedSms = estimate.Sms,
				EstimatedVoice = estimate.Voice,
				EstimatedEmails = estimate.Emails,
				SmsCap = settings.SmsCap,
				VoiceCap = settings.VoiceCap,
				MonthlySmsRemaining = budget?.MonthlySmsRemaining,
				MonthlyVoiceRemaining = budget?.MonthlyVoiceRemaining,
				QuietNow = settings.RespectQuietHours && budget?.QuietNow == true
			};
		}

		#endregion Preview, start and stop

		#region Candidates

		/// <summary>
		/// Every active member checked for the seat, in campaign order: Excluded (the member whose seat it is), NotQualified (seat qualification
		/// through the role coverage hierarchy, certifications in Block mode), OnLeave (off-duty leave over the window), Conflict (rostered over
		/// the window), Unavailable (an Unavailable window over it), NoChannel (not reachable on any campaign channel), NotRested (a labor rule
		/// blocks or needs a reason at the Offer point; a warning still offers). Deleted, disabled and hidden members are never candidates.
		/// </summary>
		private async Task<List<CampaignCandidate>> EvaluateCandidatesAsync(StaffingVacancy vacancy, int channels, int waveSize, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			var departmentId = vacancy.DepartmentId;
			var starts = vacancy.StartsOnUtc;
			var ends = vacancy.EndsOnUtc;

			var active = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>();
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var person in await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId))
					names[person.UserId] = person.Name;
			var groupOf = new Dictionary<string, int>(await _groups.GetGroupIdsForAllUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, int>(),
				StringComparer.OrdinalIgnoreCase);
			var rolesByUser = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
			foreach (var pair in await _roles.GetAllRolesForUsersInDepartmentAsync(departmentId) ?? new Dictionary<string, List<PersonnelRole>>())
				if (!string.IsNullOrWhiteSpace(pair.Key))
					rolesByUser[pair.Key] = pair.Value ?? new List<PersonnelRole>();

			// The seat: its position (role, group, qualification mode) or the role and group the vacancy names.
			ShiftPosition position = null;
			if (vacancy.ShiftPositionId.HasValue && vacancy.ShiftId.HasValue)
				position = (await _positions.Value.GetPositionsAsync(departmentId, vacancy.ShiftId.Value) ?? new List<ShiftPosition>())
					.FirstOrDefault(p => p != null && p.ShiftPositionId == vacancy.ShiftPositionId.Value);
			var requiredRoleId = vacancy.RoleId ?? position?.RequiredRoleId;
			var seatGroupId = vacancy.DepartmentGroupId ?? position?.DepartmentGroupId;
			var rosterPolicy = await _roster.Value.GetPolicyAsync(departmentId) ?? new ShiftRosterPolicy();
			var block = rosterPolicy.Qualification == RosterQualificationModes.Block ||
			            (rosterPolicy.Qualification != RosterQualificationModes.Off && position?.QualificationMode == (int)SeatQualificationModes.Block);
			var coverages = requiredRoleId.HasValue
				? await _positions.Value.GetCoveragesAsync(departmentId) ?? new List<PersonnelRoleCoverage>()
				: new List<PersonnelRoleCoverage>();
			var seat = new ShiftPosition
			{
				DepartmentId = departmentId,
				ShiftId = vacancy.ShiftId ?? 0,
				Name = position?.Name,
				RequiredRoleId = requiredRoleId,
				MinimumCount = 1,
				IsRequired = true,
				QualificationMode = (int)(block ? SeatQualificationModes.Block : SeatQualificationModes.Warn)
			};

			var onLeave = new HashSet<string>(((await _leave.GetOffDutyOverlappingAsync(departmentId, starts, ends)) ?? new List<MemberLeavePeriod>())
				.Where(p => p != null && !string.IsNullOrWhiteSpace(p.UserId)).Select(p => p.UserId), StringComparer.OrdinalIgnoreCase);
			var rostered = await RosteredOverAsync(departmentId, starts, ends, nowUtc, cancellationToken);

			var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var availableWhole = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (await _availability.Value.IsEnabledAsync(departmentId))
			{
				foreach (var window in await _availability.Value.GetWindowsAsync(departmentId, starts, ends) ?? new List<AvailabilityWindow>())
					if (window != null && window.Kind == (int)MemberAvailabilityKinds.Unavailable && window.StartsOnUtc < ends && window.EndsOnUtc > starts &&
					    !string.IsNullOrWhiteSpace(window.UserId))
						unavailable.Add(window.UserId);
				foreach (var window in await _availability.Value.GetAvailableForAsync(departmentId, starts, ends) ?? new List<AvailabilityWindow>())
					if (window != null && !string.IsNullOrWhiteSpace(window.UserId))
						availableWhole.Add(window.UserId);
			}
			var laborOn = await _labor.Value.IsEnabledAsync(departmentId);

			var candidates = new List<CampaignCandidate>();
			foreach (var userId in active.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				cancellationToken.ThrowIfCancellationRequested();
				var candidate = new CampaignCandidate
				{
					UserId = userId,
					Name = Lookup(names, userId) ?? userId,
					AvailableWholeWindow = availableWhole.Contains(userId),
					InVacancyGroup = seatGroupId.HasValue && groupOf.TryGetValue(userId, out var group) && group == seatGroupId.Value
				};
				candidates.Add(candidate);

				if (!string.IsNullOrWhiteSpace(vacancy.ReplacesUserId) && Same(vacancy.ReplacesUserId, userId))
					candidate.SkipReason = VacancySkipReasons.Excluded;
				else if (!await QualifiesAsync(seat, userId, rolesByUser, coverages, block, starts))
					candidate.SkipReason = VacancySkipReasons.NotQualified;
				else if (onLeave.Contains(userId))
					candidate.SkipReason = VacancySkipReasons.OnLeave;
				else if (rostered.Contains(userId))
					candidate.SkipReason = VacancySkipReasons.Conflict;
				else if (unavailable.Contains(userId))
					candidate.SkipReason = VacancySkipReasons.Unavailable;
				if (candidate.IsSkipped)
					continue;

				candidate.ReachableChannels = await ReachableAsync(departmentId, userId);
				candidate.Channels = channels & candidate.ReachableChannels;
				if (candidate.Channels == 0)
				{
					candidate.SkipReason = VacancySkipReasons.NoChannel;
					continue;
				}

				if (laborOn)
				{
					var check = await LaborCheckAsync(vacancy, userId, LaborRulePoints.Offer, cancellationToken);
					if (check != null && (check.IsBlocked || check.NeedsReason))
						candidate.SkipReason = VacancySkipReasons.NotRested;
					else if (check?.Findings?.Count > 0)
						candidate.LaborWarning = true;
				}
			}

			var ordered = VacancyCampaignRules.Order(candidates);
			VacancyCampaignRules.Number(ordered, waveSize);
			return ordered;
		}

		/// <summary>The member could sit in the seat: a route through the role coverage hierarchy and, in Block mode, the certifications for it.</summary>
		private async Task<bool> QualifiesAsync(ShiftPosition seat, string userId, Dictionary<string, List<PersonnelRole>> rolesByUser,
			List<PersonnelRoleCoverage> coverages, bool block, DateTime onDate)
		{
			if (!seat.RequiredRoleId.HasValue)
				return true;
			var roleIds = (Lookup(rolesByUser, userId) ?? new List<PersonnelRole>()).Where(r => r != null).Select(r => r.PersonnelRoleId).Distinct().ToList();
			var fill = ShiftPositionEvaluator.Evaluate(new[] { seat }, new[] { new SeatCandidate { UserId = userId, RoleIds = roleIds } }, coverages)
				.FirstOrDefault();
			var assignment = fill?.Seats.FirstOrDefault();
			if (assignment == null)
				return false;
			if (!block)
				return true;
			return await SeatQualificationAsync(seat.DepartmentId, assignment.ViaRoleId ?? seat.RequiredRoleId.Value, userId, onDate) != SeatQualification.Unqualified;
		}

		private async Task<SeatQualification> SeatQualificationAsync(int departmentId, int roleId, string userId, DateTime onDate)
		{
			try
			{
				var evaluation = await _certifications.Value.EvaluateUserForRoleAsync(departmentId, roleId, userId, onDate);
				if (evaluation == null || (evaluation.Qualified && (evaluation.Violations == null || evaluation.Violations.Count == 0)))
					return SeatQualification.Qualified;
				return evaluation.Qualified || evaluation.WarningsOnly ? SeatQualification.Warning : SeatQualification.Unqualified;
			}
			catch (Exception ex)
			{
				// As the seat evaluator: a certification read that fails never blocks; the seat reads as a warning.
				Logging.LogException(ex, "Shifts callbacks: a seat qualification could not be read.");
				return SeatQualification.Warning;
			}
		}

		/// <summary>Members on duty (confirmed, not on leave) at any moment of the window. Throws <see cref="RosterUnavailableException"/>.</summary>
		private async Task<HashSet<string>> RosteredOverAsync(int departmentId, DateTime startsOnUtc, DateTime endsOnUtc, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			var window = await _roster.Value.ResolveAsync(departmentId, startsOnUtc, endsOnUtc, new RosterResolveOptions { NowUtc = nowUtc }, cancellationToken);
			return new HashSet<string>((window?.Segments ?? new List<RosterSegment>())
				.Where(s => s != null && s.IsOnDuty && !string.IsNullOrWhiteSpace(s.UserId) && s.Overlaps(startsOnUtc, endsOnUtc))
				.Select(s => s.UserId), StringComparer.OrdinalIgnoreCase);
		}

		private async Task<int> ReachableAsync(int departmentId, string userId)
		{
			try
			{
				return await _outreach.Value.GetReachableChannelsAsync(departmentId, userId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: a member's reachable channels could not be read; push is assumed.");
				return (int)OutreachChannels.Push;
			}
		}

		private async Task<LaborRuleCheckResult> LaborCheckAsync(StaffingVacancy vacancy, string userId, LaborRulePoints point, CancellationToken cancellationToken)
		{
			try
			{
				return await _labor.Value.CheckAsync(LaborInput(vacancy, userId, point), cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// The accept checks again; a failed read never keeps a member from an offer.
				Logging.LogException(ex, "Shifts callbacks: a labor rule check could not run.");
				return null;
			}
		}

		private static LaborRuleCheckInput LaborInput(StaffingVacancy vacancy, string userId, LaborRulePoints point) => new LaborRuleCheckInput
		{
			DepartmentId = vacancy.DepartmentId,
			UserId = userId,
			Point = point,
			StartsOnUtc = vacancy.StartsOnUtc,
			EndsOnUtc = vacancy.EndsOnUtc,
			SubjectKind = point == LaborRulePoints.Offer ? "Offer" : "Vacancy",
			SubjectId = Id(vacancy.StaffingVacancyId),
			ShiftDayId = vacancy.ShiftDayId,
			IncludesOtherWorkOnShiftDay = true
		};

		#endregion Candidates

		#region Sending

		/// <summary>
		/// Claims and sends the campaign's next wave. The claim (CurrentWave n → n + 1) is conditional, so two worker hosts never send one wave
		/// twice. With no wave left the campaign stops being due. Returns the offers sent.
		/// </summary>
		private async Task<int> SendDueWaveAsync(VacancyCampaign campaign, StaffingVacancy vacancy, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var offers = await _offerRows.GetForCampaignAsync(campaign.DepartmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>();
			var lastWave = offers.Where(o => o.Wave > 0).Select(o => o.Wave).DefaultIfEmpty(0).Max();
			var next = campaign.CurrentWave + 1;
			if (next > lastWave)
			{
				await _campaignRows.TryClaimWaveAsync(campaign.DepartmentId, campaign.VacancyCampaignId, campaign.CurrentWave, campaign.CurrentWave, null,
					cancellationToken);
				campaign.NextWaveOnUtc = null;
				return 0;
			}

			var nextOn = VacancyCampaignRules.NextWaveOn(next, lastWave, nowUtc, campaign.WaveMinutes);
			if (!await _campaignRows.TryClaimWaveAsync(campaign.DepartmentId, campaign.VacancyCampaignId, campaign.CurrentWave, next, nextOn, cancellationToken))
				return 0;
			campaign.CurrentWave = next;
			campaign.NextWaveOnUtc = nextOn;
			return await SendOffersAsync(campaign, vacancy,
				offers.Where(o => o.Wave == next && o.Status == (int)VacancyOfferStatuses.Queued).OrderBy(o => o.ListPosition), nowUtc, cancellationToken);
		}

		/// <summary>
		/// Sends queued offers: each is claimed Queued → Sent first (so a second sender skips it), then delivered. SMS and voice drop once the
		/// campaign cap or the month's remainder is used up, and during quiet hours when the campaign respects them; push and email always go.
		/// An offer the caps leave no channel for bounces; one quiet hours alone hold stays queued until they end.
		/// </summary>
		private async Task<int> SendOffersAsync(VacancyCampaign campaign, StaffingVacancy vacancy, IEnumerable<VacancyOffer> offers, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			var list = (offers ?? Enumerable.Empty<VacancyOffer>()).Where(o => o != null && o.Status == (int)VacancyOfferStatuses.Queued).ToList();
			if (list.Count == 0)
				return 0;
			// Workforce Pro SM6 posting: nothing goes out once bidding has closed (the award pass ends the campaign and withdraws what is left).
			if (campaign.Mode == (int)VacancyCampaignModes.Posting && campaign.PostingClosesOnUtc.HasValue && campaign.PostingClosesOnUtc.Value <= nowUtc)
				return 0;

			var departmentId = campaign.DepartmentId;
			var budget = await GetBudgetAsync(departmentId, nowUtc);
			var policy = budget.Policy ?? new VacancyDeliveryPolicy().Normalized();
			var quiet = campaign.RespectQuietHours && budget.QuietNow;
			var names = await NamesAsync(vacancy);
			int sent = 0, pushes = 0, sms = 0, voice = 0, emails = 0;
			try
			{
				foreach (var offer in list)
				{
					cancellationToken.ThrowIfCancellationRequested();
					// Workforce Pro SM6 batch: a member already told about a seat of the batch is not messaged again; the offer opens silently.
					if (await HeardInBatchAsync(campaign, offer))
					{
						var silentExpires = OfferExpiresOn(campaign, vacancy, nowUtc);
						if (await _offerRows.TryMarkSentAsync(departmentId, offer.VacancyOfferId, 0, nowUtc, silentExpires, cancellationToken))
						{
							offer.Status = (int)VacancyOfferStatuses.Sent;
							offer.SentOn = nowUtc;
							offer.ExpiresOn = silentExpires;
							await LogAsync(departmentId, offer.StaffingVacancyId, VacancyOfferActions.Offered, nowUtc, offer: offer, channel: 0,
								cancellationToken: cancellationToken);
						}
						continue;
					}
					var smsLeft = VacancyCampaignRules.Least(VacancyCampaignRules.Remaining(campaign.SmsCap ?? policy.CampaignSmsCap, campaign.SmsSent + sms),
						budget.MonthlySmsRemaining.HasValue ? Math.Max(0, budget.MonthlySmsRemaining.Value - sms) : (int?)null);
					var voiceLeft = VacancyCampaignRules.Least(VacancyCampaignRules.Remaining(campaign.VoiceCap ?? policy.CampaignVoiceCap, campaign.VoiceCalls + voice),
						budget.MonthlyVoiceRemaining.HasValue ? Math.Max(0, budget.MonthlyVoiceRemaining.Value - voice) : (int?)null);
					var planned = campaign.Channels & await ReachableAsync(departmentId, offer.UserId);
					var underCaps = VacancyCampaignRules.ChannelsUnderCaps(planned, smsLeft, voiceLeft);
					if (underCaps == 0)
					{
						// Nothing left to reach the member on (the caps took SMS and voice, or the member is no longer reachable).
						if (await _offerRows.TryTransitionAsync(departmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Queued, (int)VacancyOfferStatuses.Bounced,
							    nowUtc, null, cancellationToken))
						{
							offer.Status = (int)VacancyOfferStatuses.Bounced;
							await LogAsync(departmentId, offer.StaffingVacancyId, VacancyOfferActions.Bounced, nowUtc, offer: offer,
								reasonCode: (int)VacancySkipReasons.NoChannel, cancellationToken: cancellationToken);
							await ChargeAsync(campaign, vacancy, offer, CallbackChargeKinds.ContactError, null, cancellationToken);
						}
						continue;
					}
					var now = VacancyCampaignRules.ChannelsNow(planned, smsLeft, voiceLeft, quiet);
					if (now == 0)
						continue; // held for quiet hours: the campaign sweep sends it when they end

					var expires = OfferExpiresOn(campaign, vacancy, nowUtc);
					// Claimed with no channel yet: only a confirmed delivery (SetChannelsSentAsync below) makes a batch sibling go out silently, so
					// a delivery still in flight, or one that fails, never leaves the member's other seats unannounced.
					if (!await _offerRows.TryMarkSentAsync(departmentId, offer.VacancyOfferId, 0, nowUtc, expires, cancellationToken))
						continue;
					offer.Status = (int)VacancyOfferStatuses.Sent;
					offer.SentOn = nowUtc;
					offer.ExpiresOn = expires;

					var result = await DeliverAsync(new OutreachRequest
					{
						DepartmentId = departmentId,
						UserId = offer.UserId,
						Kind = OutreachKinds.VacancyOffer,
						Channels = now,
						Token = offer.Token,
						StartsOnUtc = vacancy.StartsOnUtc,
						EndsOnUtc = vacancy.EndsOnUtc,
						ExpiresOnUtc = expires,
						ShiftName = names.Shift,
						SeatName = names.Seat,
						GroupName = names.Group
					}, cancellationToken);
					pushes += result.Pushes;
					sms += result.Sms;
					voice += result.VoiceCalls;
					emails += result.Emails;

					if (!result.Delivered)
					{
						if (await _offerRows.TryTransitionAsync(departmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Bounced,
							    nowUtc, null, cancellationToken))
						{
							offer.Status = (int)VacancyOfferStatuses.Bounced;
							await LogAsync(departmentId, offer.StaffingVacancyId, VacancyOfferActions.Bounced, nowUtc, offer: offer, channel: now,
								cancellationToken: cancellationToken);
							await ChargeAsync(campaign, vacancy, offer, CallbackChargeKinds.ContactError, null, cancellationToken);
						}
						offer.Status = (int)VacancyOfferStatuses.Bounced;
						continue;
					}
					await _offerRows.SetChannelsSentAsync(departmentId, offer.VacancyOfferId, result.ChannelsDelivered, cancellationToken);
					offer.ChannelsSent = result.ChannelsDelivered;
					await LogAsync(departmentId, offer.StaffingVacancyId, VacancyOfferActions.Offered, nowUtc, offer: offer, channel: result.ChannelsDelivered,
						cancellationToken: cancellationToken);
					await ChargeAsync(campaign, vacancy, offer, CallbackChargeKinds.Offered, null, cancellationToken);
					sent++;
				}
			}
			finally
			{
				if (pushes + sms + voice + emails > 0)
				{
					await _campaignRows.AddCountsAsync(departmentId, campaign.VacancyCampaignId, pushes, sms, voice, emails, CancellationToken.None);
					campaign.PushesSent += pushes;
					campaign.SmsSent += sms;
					campaign.VoiceCalls += voice;
					campaign.EmailsSent += emails;
				}
			}
			return sent;
		}

		/// <summary>An offer's expiry when sent now: the offer time (never past the seat's start), and never past a posting's close.</summary>
		private static DateTime OfferExpiresOn(VacancyCampaign campaign, StaffingVacancy vacancy, DateTime nowUtc)
		{
			var expires = VacancyCampaignRules.OfferExpiry(nowUtc, campaign.OfferMinutes, vacancy.StartsOnUtc);
			return campaign.Mode == (int)VacancyCampaignModes.Posting && campaign.PostingClosesOnUtc.HasValue && campaign.PostingClosesOnUtc.Value < expires
				? campaign.PostingClosesOnUtc.Value
				: expires;
		}

		private async Task<OutreachResult> DeliverAsync(OutreachRequest request, CancellationToken cancellationToken)
		{
			try
			{
				return await _outreach.Value.SendAsync(request, cancellationToken) ?? new OutreachResult();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: an outreach message could not be sent.");
				return new OutreachResult();
			}
		}

		/// <summary>
		/// Ends a running campaign (conditional: one caller ends it): open offers are withdrawn one by one (each logged), the vacancy goes back
		/// to Open unless it was filled, and the end is logged (<paramref name="action"/>, reason code: the end status, or the stop reason).
		/// </summary>
		private async Task<bool> EndCampaignAsync(VacancyCampaign campaign, StaffingVacancy vacancy, VacancyCampaignStatuses status, string actorUserId,
			int? reasonCode, DateTime nowUtc, CancellationToken cancellationToken, VacancyOfferActions action = VacancyOfferActions.CampaignEnded)
		{
			if (campaign == null)
				return false;
			var departmentId = campaign.DepartmentId;
			if (!await _campaignRows.TryEndAsync(departmentId, campaign.VacancyCampaignId, (int)status, actorUserId, reasonCode, nowUtc, cancellationToken))
				return false;
			campaign.Status = (int)status;
			campaign.EndedOn = nowUtc;
			campaign.EndedByUserId = actorUserId;
			campaign.ReasonCode = reasonCode;

			await WithdrawOpenOffersAsync(campaign, nowUtc, cancellationToken);
			if (status != VacancyCampaignStatuses.Filled && vacancy != null && vacancy.Status == (int)VacancyStatuses.Offering &&
			    await _vacancyRows.TryTransitionAsync(departmentId, vacancy.StaffingVacancyId, (int)VacancyStatuses.Offering, (int)VacancyStatuses.Open, null, null,
				    actorUserId, nowUtc, cancellationToken))
				vacancy.Status = (int)VacancyStatuses.Open;

			await LogAsync(departmentId, campaign.StaffingVacancyId, action, nowUtc, campaign.VacancyCampaignId,
				reasonCode: action == VacancyOfferActions.CampaignEnded ? (int)status : reasonCode, actorUserId: actorUserId, cancellationToken: cancellationToken);
			return true;
		}

		private async Task<int> WithdrawOpenOffersAsync(VacancyCampaign campaign, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var withdrawn = 0;
			// Two passes: an offer a concurrent wave moved Queued → Sent between the read and the first attempt is caught by the second.
			for (var pass = 0; pass < 2; pass++)
			{
				var open = (await _offerRows.GetForCampaignAsync(campaign.DepartmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>())
					.Where(o => o.Status == (int)VacancyOfferStatuses.Queued || o.Status == (int)VacancyOfferStatuses.Sent || o.Status == (int)VacancyOfferStatuses.Bid)
					.ToList();
				if (open.Count == 0)
					break;
				foreach (var offer in open)
				{
					if (!await _offerRows.TryTransitionAsync(campaign.DepartmentId, offer.VacancyOfferId, offer.Status, (int)VacancyOfferStatuses.Withdrawn, nowUtc,
						    null, cancellationToken))
						continue;
					withdrawn++;
					await LogAsync(campaign.DepartmentId, offer.StaffingVacancyId, VacancyOfferActions.Withdrawn, nowUtc, offer: offer,
						cancellationToken: cancellationToken);
				}
			}
			return withdrawn;
		}

		#endregion Sending
	}
}
