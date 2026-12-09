using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Services
{
	public partial class VacancyService
	{
		#region Manual open, cancel and fill

		public async Task<VacancyOutcome<StaffingVacancy>> OpenVacancyAsync(VacancyOpenInput input, VacancyActor actor, CancellationToken cancellationToken = default)
		{
			if (input == null)
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.NotFound);
			var departmentId = input.DepartmentId;
			var access = await GetAccessAsync(departmentId, actor?.UserId);
			if (!access.Enabled)
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.Disabled);
			if (!access.CanManageAny)
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.NotAllowed);
			if (!Enum.IsDefined(typeof(VacancyCauses), input.Cause))
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidCause);

			var now = DateTime.UtcNow;
			var vacancy = new StaffingVacancy
			{
				DepartmentId = departmentId,
				Cause = input.Cause,
				Source = (int)VacancySources.Manual,
				Status = (int)VacancyStatuses.Open,
				ReplacesUserId = string.IsNullOrWhiteSpace(input.ReplacesUserId) ? null : input.ReplacesUserId.Trim(),
				CreatedOn = now,
				CreatedByUserId = actor?.UserId
			};

			if (input.ShiftDayId.HasValue)
			{
				ShiftDaySchedule schedule;
				try
				{
					schedule = await _roster.Value.GetScheduleForDayAsync(input.ShiftDayId.Value, RosterChecks.None, cancellationToken);
				}
				catch (RosterUnavailableException)
				{
					return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.RosterUnavailable);
				}
				if (schedule?.Shift == null || schedule.Day == null || schedule.Shift.DepartmentId != departmentId)
					return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidSeat);
				vacancy.ShiftId = schedule.Shift.ShiftId;
				vacancy.ShiftDayId = schedule.Day.ShiftDayId;
				vacancy.StartsOnUtc = schedule.StartsOnUtc;
				vacancy.EndsOnUtc = schedule.EndsOnUtc;
				// A part of the day (a late start, an early leave) may be given; it must sit inside the day.
				if (input.StartsOnUtc.HasValue || input.EndsOnUtc.HasValue)
				{
					var starts = input.StartsOnUtc ?? schedule.StartsOnUtc;
					var ends = input.EndsOnUtc ?? schedule.EndsOnUtc;
					if (starts < schedule.StartsOnUtc || ends > schedule.EndsOnUtc)
						return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidWindow);
					vacancy.StartsOnUtc = starts;
					vacancy.EndsOnUtc = ends;
				}

				if (input.ShiftPositionId.HasValue)
				{
					var position = (await _positions.Value.GetPositionsAsync(departmentId, schedule.Shift.ShiftId) ?? new List<ShiftPosition>())
						.FirstOrDefault(p => p != null && p.ShiftPositionId == input.ShiftPositionId.Value && !p.IsDeleted);
					if (position == null)
						return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidSeat);
					vacancy.ShiftPositionId = position.ShiftPositionId;
					vacancy.RoleId = position.RequiredRoleId;
					vacancy.DepartmentGroupId = position.DepartmentGroupId ?? input.DepartmentGroupId;
				}
				else
				{
					vacancy.RoleId = input.RoleId;
					vacancy.DepartmentGroupId = input.DepartmentGroupId;
				}

				var shiftGroups = (schedule.Shift.Groups ?? new List<ShiftGroup>()).Where(g => g != null).Select(g => g.DepartmentGroupId).ToList();
				if (vacancy.DepartmentGroupId.HasValue && shiftGroups.Count > 0 && !shiftGroups.Contains(vacancy.DepartmentGroupId.Value))
					return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidSeat);
			}
			else
			{
				if (!input.StartsOnUtc.HasValue || !input.EndsOnUtc.HasValue)
					return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidWindow);
				vacancy.StartsOnUtc = input.StartsOnUtc.Value;
				vacancy.EndsOnUtc = input.EndsOnUtc.Value;
				vacancy.RoleId = input.RoleId;
				vacancy.DepartmentGroupId = input.DepartmentGroupId;
			}

			if (vacancy.EndsOnUtc <= vacancy.StartsOnUtc || vacancy.EndsOnUtc - vacancy.StartsOnUtc > VacancyCampaignRules.MaxWindow || vacancy.EndsOnUtc <= now)
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidWindow);
			if (vacancy.StartsOnUtc <= now)
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.AlreadyStarted);
			if (vacancy.RoleId.HasValue)
			{
				var role = await _roles.GetRoleByIdAsync(vacancy.RoleId.Value);
				if (role == null || role.DepartmentId != departmentId)
					return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidSeat);
			}
			if (vacancy.DepartmentGroupId.HasValue)
			{
				var group = await _groups.GetGroupByIdAsync(vacancy.DepartmentGroupId.Value, false);
				if (group == null || group.DepartmentId != departmentId)
					return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidSeat);
			}
			if (!await CanManageVacancyAsync(access, vacancy))
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.NotAllowed);
			if (vacancy.ReplacesUserId != null &&
			    !DepartmentMemberStateHelper.IsCurrentMember(await _departments.GetDepartmentMemberAsync(vacancy.ReplacesUserId, departmentId, false), departmentId))
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidMember);

			vacancy = await _vacancyRows.InsertAsync(vacancy, cancellationToken, true);
			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.VacancyOpened, now, userId: vacancy.ReplacesUserId,
				actorUserId: actor?.UserId, cancellationToken: cancellationToken);
			Audit(departmentId, actor, AuditLogTypes.VacancyCreatedManually, null, Snapshot(vacancy), vacancy.ReplacesUserId);
			Publish(vacancy, VacancyWorkflowChanges.VacancyCreated, null, actor?.UserId, now);
			return VacancyOutcome<StaffingVacancy>.Ok(vacancy);
		}

		public async Task<VacancyOutcome<StaffingVacancy>> CancelVacancyAsync(int departmentId, int staffingVacancyId, VacancyReasonCodes reason, VacancyActor actor,
			CancellationToken cancellationToken = default)
		{
			if (reason == VacancyReasonCodes.None || !Enum.IsDefined(typeof(VacancyReasonCodes), reason))
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidReason);
			var (error, _, vacancy) = await ManagedVacancyAsync(departmentId, staffingVacancyId, actor?.UserId);
			if (error != VacancyErrors.None)
				return VacancyOutcome<StaffingVacancy>.Fail(error);
			if (!vacancy.IsOpen)
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.NotOpen);

			var before = Snapshot(vacancy);
			if (!await CancelOneAsync(vacancy, reason, actor?.UserId, DateTime.UtcNow, cancellationToken))
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.NotOpen);
			var after = await _vacancyRows.GetByIdForDepartmentAsync(departmentId, staffingVacancyId) ?? vacancy;
			Audit(departmentId, actor, AuditLogTypes.VacancyCancelled, before, Snapshot(after));
			return VacancyOutcome<StaffingVacancy>.Ok(after);
		}

		/// <summary>Cancels one open vacancy: its running campaign stops (offers withdrawn), then Open → Cancelled with the reason, logged.</summary>
		private async Task<bool> CancelOneAsync(StaffingVacancy vacancy, VacancyReasonCodes reason, string actorUserId, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			var departmentId = vacancy.DepartmentId;
			if (vacancy.Status == (int)VacancyStatuses.Offering && vacancy.VacancyCampaignId.HasValue)
			{
				var campaign = await _campaignRows.GetByIdForDepartmentAsync(departmentId, vacancy.VacancyCampaignId.Value);
				if (campaign != null && campaign.IsRunning)
					await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Stopped, actorUserId, (int)reason, nowUtc, cancellationToken,
						VacancyOfferActions.CampaignStopped);
			}

			var cancelled = false;
			foreach (var from in new[] { VacancyStatuses.Open, VacancyStatuses.Offering })
				if (await _vacancyRows.TryTransitionAsync(departmentId, vacancy.StaffingVacancyId, (int)from, (int)VacancyStatuses.Cancelled, null, (int)reason,
					    actorUserId, nowUtc, cancellationToken))
				{
					cancelled = true;
					break;
				}
			if (!cancelled)
				return false;

			// A campaign that a racing start left running is ended too.
			foreach (var campaign in (await _campaignRows.GetForVacancyAsync(departmentId, vacancy.StaffingVacancyId) ?? new List<VacancyCampaign>()).Where(c => c.IsRunning))
				await EndCampaignAsync(campaign, null, VacancyCampaignStatuses.Stopped, actorUserId, (int)reason, nowUtc, cancellationToken,
					VacancyOfferActions.CampaignStopped);

			vacancy.Status = (int)VacancyStatuses.Cancelled;
			vacancy.ReasonCode = (int)reason;
			vacancy.UpdatedOn = nowUtc;
			vacancy.UpdatedByUserId = actorUserId;
			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.VacancyCancelled, nowUtc, reasonCode: (int)reason, actorUserId: actorUserId,
				cancellationToken: cancellationToken);
			return true;
		}

		public async Task<VacancyOutcome<StaffingVacancy>> FillVacancyAsync(int departmentId, int staffingVacancyId, string memberUserId, VacancyReasonCodes reason,
			string laborRuleReason, VacancyActor actor, CancellationToken cancellationToken = default)
		{
			if (reason == VacancyReasonCodes.None || !Enum.IsDefined(typeof(VacancyReasonCodes), reason))
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidReason);
			var (error, _, vacancy) = await ManagedVacancyAsync(departmentId, staffingVacancyId, actor?.UserId);
			if (error != VacancyErrors.None)
				return VacancyOutcome<StaffingVacancy>.Fail(error);
			if (!vacancy.IsOpen)
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.NotOpen);
			if (string.IsNullOrWhiteSpace(memberUserId) || Same(memberUserId, vacancy.ReplacesUserId))
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidMember);
			var member = await _departments.GetDepartmentMemberAsync(memberUserId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.InvalidMember);
			memberUserId = member.UserId;

			var now = DateTime.UtcNow;
			try
			{
				var conflict = await MemberConflictAsync(vacancy, memberUserId, now, cancellationToken);
				if (conflict != VacancyErrors.None)
					return VacancyOutcome<StaffingVacancy>.Fail(conflict);
			}
			catch (RosterUnavailableException)
			{
				return VacancyOutcome<StaffingVacancy>.Fail(VacancyErrors.RosterUnavailable);
			}

			var before = Snapshot(vacancy);
			var claim = await ClaimAsync(vacancy, memberUserId, actor?.UserId, laborRuleReason, () =>
				_vacancyRows.TryFillAsync(departmentId, vacancy.StaffingVacancyId, memberUserId, (int)VacancyFillMethods.Manual, now, actor?.UserId,
					cancellationToken), cancellationToken, checkUnlinkedAssignment: true);
			if (claim.Error != VacancyErrors.None)
				return VacancyOutcome<StaffingVacancy>.Fail(claim.Error, claim.Gate);
			var wasOffering = vacancy.Status == (int)VacancyStatuses.Offering;
			vacancy.Status = (int)VacancyStatuses.Filled;
			vacancy.FilledByUserId = memberUserId;
			vacancy.FilledVia = (int)VacancyFillMethods.Manual;
			vacancy.FilledOn = now;

			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.FilledManually, now, vacancy.VacancyCampaignId, userId: memberUserId,
				reasonCode: (int)reason, actorUserId: actor?.UserId, cancellationToken: cancellationToken);

			VacancyCampaign campaign = null;
			if (wasOffering && vacancy.VacancyCampaignId.HasValue)
			{
				campaign = await _campaignRows.GetByIdForDepartmentAsync(departmentId, vacancy.VacancyCampaignId.Value);
				if (campaign != null && campaign.IsRunning)
					await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Filled, actor?.UserId, null, now, cancellationToken);
			}

			Audit(departmentId, actor, AuditLogTypes.VacancyFilledManually, before, new
			{
				vacancy.StaffingVacancyId,
				vacancy.ShiftId,
				vacancy.ShiftDayId,
				vacancy.ShiftPositionId,
				vacancy.RoleId,
				vacancy.DepartmentGroupId,
				vacancy.StartsOnUtc,
				vacancy.EndsOnUtc,
				vacancy.Status,
				vacancy.FilledByUserId,
				vacancy.FilledVia,
				vacancy.FilledOn,
				FillReasonCode = (int)reason,
				LaborRuleOverride = claim.Gate?.RecordsOverride == true
			}, memberUserId);
			Publish(vacancy, VacancyWorkflowChanges.VacancyFilled, campaign, actor?.UserId, now);
			return VacancyOutcome<StaffingVacancy>.Ok(vacancy);
		}

		/// <summary>Conflict (rostered over the window) or OnLeave (off-duty leave over it); throws <see cref="RosterUnavailableException"/>.</summary>
		private async Task<VacancyErrors> MemberConflictAsync(StaffingVacancy vacancy, string userId, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var leave = await _leave.GetOffDutyOverlappingAsync(vacancy.DepartmentId, vacancy.StartsOnUtc, vacancy.EndsOnUtc) ?? new List<MemberLeavePeriod>();
			if (leave.Any(p => p != null && Same(p.UserId, userId)))
				return VacancyErrors.OnLeave;
			var rostered = await RosteredOverAsync(vacancy.DepartmentId, vacancy.StartsOnUtc, vacancy.EndsOnUtc, nowUtc, cancellationToken);
			return rostered.Contains(userId) ? VacancyErrors.Conflict : VacancyErrors.None;
		}

		/// <summary>A conditional vacancy claim and its shift assignment must either both succeed or both roll back.</summary>
		private async Task<(VacancyErrors Error, LaborRuleGate Gate)> ClaimAsync(StaffingVacancy vacancy, string userId, string actor,
			string reason, Func<Task<bool>> claim, CancellationToken token, bool checkUnlinkedAssignment = false)
		{
			LaborRuleGate gate = null;
			ShiftActionResult<ShiftSignup> result = null;
			var started = false;
			var shiftBacked = vacancy.ShiftDayId.HasValue;
			async Task<bool> FillAsync()
			{
				started = true;
				// A shift-backed claim holds the day and member locks before checking the vacancy's actual window.
				if (shiftBacked || (checkUnlinkedAssignment && await _labor.Value.IsEnabledAsync(vacancy.DepartmentId)))
					gate = await _labor.Value.GateAsync(new[] { LaborInput(vacancy, userId, LaborRulePoints.Assign) }, actor, reason, token);
				if (gate?.Proceeds == false || !await claim()) return false;
				if (!shiftBacked) return true;

				var day = vacancy.ShiftDayId.Value;
				result = await _shifts.AssignUserToShiftDayAsync(day, userId, vacancy.DepartmentGroupId, actor, token, reason);
				if (result.Error == ShiftActionErrors.InvalidGroup && vacancy.DepartmentGroupId.HasValue)
					result = await _shifts.AssignUserToShiftDayAsync(day, userId, null, actor, token, reason);
				return result.Success || result.Error == ShiftActionErrors.AlreadyOnRoster;
			}

			var filled = shiftBacked ? await _admission.TryFillAsync(vacancy, userId, FillAsync, token) : await FillAsync();
			if (filled)
			{
				if (gate?.RecordsOverride == true)
				{
					try { await _labor.Value.CompleteGateAsync(gate, actor, CancellationToken.None); }
					catch (Exception ex) { Logging.LogException(ex, "The labor rule override could not be recorded after a vacancy fill."); }
				}
				if (shiftBacked)
				{
					// Also invalidate when the member was already rostered and admission emitted no change.
					try { await _roster.Value.InvalidateAsync(vacancy.DepartmentId); }
					catch (Exception ex) { Logging.LogException(ex, "The roster cache could not be cleared after a vacancy fill."); }
				}
				return (VacancyErrors.None, gate);
			}
			if (!started || result?.Error == ShiftActionErrors.RetryAdmission)
				return (VacancyErrors.RetryAdmission, null);
			if (gate?.Proceeds == false)
				return (gate.Outcome == LaborRuleGateOutcomes.ReasonRequired
					? VacancyErrors.LaborRuleReasonRequired : VacancyErrors.LaborRuleBlocked, gate);
			if (result == null) return (VacancyErrors.NotOpen, null);
			if (result.LaborGate?.Proceeds == false)
				return (result.LaborGate.Outcome == LaborRuleGateOutcomes.ReasonRequired
					? VacancyErrors.LaborRuleReasonRequired : VacancyErrors.LaborRuleBlocked, result.LaborGate);
			return (VacancyErrors.Conflict, null);
		}

		#endregion Manual open, cancel and fill

		#region Automatic vacancies

		public async Task<StaffingVacancy> OpenAutomaticAsync(AutomaticVacancyRequest request, CancellationToken cancellationToken = default)
		{
			if (request == null || request.DepartmentId <= 0 || string.IsNullOrWhiteSpace(request.DedupeKey))
				return null;
			var departmentId = request.DepartmentId;
			if (!await IsEnabledAsync(departmentId))
				return null;
			var policy = await GetDeliveryPolicyAsync(departmentId);
			var sourceOn = request.Source switch
			{
				VacancySources.TimeOff => policy.OpenFromTimeOff,
				VacancySources.Analyzer => policy.OpenFromAnalyzer,
				VacancySources.Deployment => policy.BackfillDeployments,
				_ => false
			};
			if (!sourceOn || !Enum.IsDefined(typeof(VacancyCauses), request.Cause))
				return null;

			var now = DateTime.UtcNow;
			if (request.EndsOnUtc <= request.StartsOnUtc || request.StartsOnUtc <= now || request.EndsOnUtc - request.StartsOnUtc > VacancyCampaignRules.MaxWindow)
				return null;
			var key = request.DedupeKey.Trim();
			var sourceId = string.IsNullOrWhiteSpace(request.SourceId) ? null : request.SourceId.Trim();
			if (key.Length > StaffingVacancy.MaxDedupeKeyLength || (sourceId != null && sourceId.Length > StaffingVacancy.MaxSourceIdLength))
			{
				Logging.LogError($"Shifts callbacks: an automatic vacancy key is too long ({key}).");
				return null;
			}

			var existing = await _vacancyRows.GetByDedupeKeyAsync(departmentId, key);
			if (existing != null)
				return existing;

			var vacancy = new StaffingVacancy
			{
				DepartmentId = departmentId,
				ShiftId = request.ShiftId,
				ShiftDayId = request.ShiftDayId,
				ShiftPositionId = request.ShiftPositionId,
				RoleId = request.RoleId,
				DepartmentGroupId = request.DepartmentGroupId,
				StartsOnUtc = request.StartsOnUtc,
				EndsOnUtc = request.EndsOnUtc,
				Cause = (int)request.Cause,
				Source = (int)request.Source,
				SourceId = sourceId,
				DedupeKey = key,
				ReplacesUserId = string.IsNullOrWhiteSpace(request.ReplacesUserId) ? null : request.ReplacesUserId.Trim(),
				Status = (int)VacancyStatuses.Open,
				CreatedOn = now
			};
			try
			{
				vacancy = await _vacancyRows.InsertAsync(vacancy, cancellationToken, true);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception)
			{
				// The dedupe unique index: another host opened it first ("already open").
				var again = await _vacancyRows.GetByDedupeKeyAsync(departmentId, key);
				if (again != null)
					return again;
				throw;
			}

			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.VacancyOpened, now, userId: vacancy.ReplacesUserId,
				reasonCode: null, cancellationToken: cancellationToken);
			Publish(vacancy, VacancyWorkflowChanges.VacancyCreated, null, null, now);
			return vacancy;
		}

		public async Task<int> CancelForSourceAsync(int departmentId, VacancySources source, string sourceId, VacancyReasonCodes reason,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(sourceId))
				return 0;
			if (reason == VacancyReasonCodes.None || !Enum.IsDefined(typeof(VacancyReasonCodes), reason))
				reason = VacancyReasonCodes.NoLongerNeeded;
			var cancelled = 0;
			var now = DateTime.UtcNow;
			foreach (var vacancy in (await _vacancyRows.GetBySourceAsync(departmentId, (int)source, sourceId.Trim()) ?? new List<StaffingVacancy>()).Where(v => v.IsOpen))
				if (await CancelOneAsync(vacancy, reason, null, now, cancellationToken))
					cancelled++;
			return cancelled;
		}

		#endregion Automatic vacancies

		#region Answers

		public async Task<OfferResponseResult> RespondByTokenAsync(string token, bool accept, OutreachResponseChannels channel, CancellationToken cancellationToken = default)
		{
			var offer = await OfferForTokenAsync(token);
			if (offer == null)
				return new OfferResponseResult { Outcome = OfferResponseOutcomes.NotFound };
			return await RespondToOfferAsync(offer, accept, channel, cancellationToken);
		}

		public async Task<OfferResponseResult> RespondByTokenAsync(int departmentId, string token, string userId, bool accept, OutreachResponseChannels channel,
			CancellationToken cancellationToken = default)
		{
			var offer = await OfferForTokenAsync(token);
			if (offer == null || offer.DepartmentId != departmentId || string.IsNullOrWhiteSpace(userId) || !Same(offer.UserId, userId))
				return new OfferResponseResult { Outcome = OfferResponseOutcomes.NotFound };
			return await RespondToOfferAsync(offer, accept, channel, cancellationToken);
		}

		/// <summary>The offer a token (or "VO:{token}" push code) names, or null; the token is 32 lowercase hex characters.</summary>
		private async Task<VacancyOffer> OfferForTokenAsync(string token)
		{
			var value = (token ?? string.Empty).Trim();
			if (value.StartsWith(VacancyOffer.PushCodePrefix, StringComparison.OrdinalIgnoreCase))
				value = value.Substring(VacancyOffer.PushCodePrefix.Length);
			value = value.ToLowerInvariant();
			if (value.Length != VacancyOffer.TokenLength || !value.All(Uri.IsHexDigit))
				return null;
			var offer = await _offerRows.GetByTokenAsync(value);
			return offer != null && string.Equals(offer.Token, value, StringComparison.Ordinal) ? offer : null;
		}

		public async Task<OfferResponseResult> RespondAsync(int departmentId, int vacancyOfferId, string userId, bool accept, OutreachResponseChannels channel,
			CancellationToken cancellationToken = default)
		{
			var offer = vacancyOfferId > 0 ? await _offerRows.GetByIdAsync(vacancyOfferId) : null;
			if (offer == null || offer.DepartmentId != departmentId || string.IsNullOrWhiteSpace(userId) || !Same(offer.UserId, userId))
				return new OfferResponseResult { Outcome = OfferResponseOutcomes.NotFound };
			return await RespondToOfferAsync(offer, accept, channel, cancellationToken);
		}

		/// <summary>
		/// One answer. Decline: Sent → Declined. Accept: the offer must be sent and open, the campaign running, the member still free (not
		/// rostered over the window, not on leave) and not blocked by a labor rule; then the conditional fill decides (two simultaneous
		/// accepts: exactly one wins). The winner is put on the shift day, the campaign ends Filled, the other open offers are withdrawn and
		/// the winner hears "it's yours"; a later accept reads TooLate and hears "it was taken".
		/// </summary>
		private async Task<OfferResponseResult> RespondToOfferAsync(VacancyOffer offer, bool accept, OutreachResponseChannels channel, CancellationToken cancellationToken)
		{
			var departmentId = offer.DepartmentId;
			var notFound = new OfferResponseResult { Outcome = OfferResponseOutcomes.NotFound };
			if (!await IsEnabledAsync(departmentId))
				return notFound;
			var member = await _departments.GetDepartmentMemberAsync(offer.UserId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return notFound;
			var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(departmentId, offer.StaffingVacancyId);
			if (vacancy == null)
				return notFound;

			var now = DateTime.UtcNow;
			var names = await NamesAsync(vacancy);
			OfferResponseResult Result(OfferResponseOutcomes outcome) => new OfferResponseResult
			{
				Outcome = outcome,
				StaffingVacancyId = vacancy.StaffingVacancyId,
				DepartmentId = departmentId,
				StartsOnUtc = vacancy.StartsOnUtc,
				EndsOnUtc = vacancy.EndsOnUtc,
				Label = Label(names)
			};
			var campaign = await _campaignRows.GetByIdForDepartmentAsync(departmentId, offer.VacancyCampaignId);
			var channelValue = (int)channel;

			switch ((VacancyOfferStatuses)offer.Status)
			{
				case VacancyOfferStatuses.Accepted:
				case VacancyOfferStatuses.Declined:
				case VacancyOfferStatuses.TooLate:
					return Result(OfferResponseOutcomes.AlreadyAnswered);
				case VacancyOfferStatuses.NoAnswer:
				case VacancyOfferStatuses.NotAwarded:
					return Result(OfferResponseOutcomes.Expired);
				case VacancyOfferStatuses.Bid:
					// Workforce Pro SM6 posting: a bid stands until bidding closes and list order awards the seat.
					return Result(accept ? OfferResponseOutcomes.BidRecorded : OfferResponseOutcomes.AlreadyAnswered);
				case VacancyOfferStatuses.Withdrawn:
					if (accept && vacancy.Status == (int)VacancyStatuses.Filled)
					{
						if (await _offerRows.TryTransitionAsync(departmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Withdrawn, (int)VacancyOfferStatuses.TooLate,
							    now, channelValue, cancellationToken))
						{
							await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.TooLate, now, offer: offer, channel: channelValue,
								actorUserId: offer.UserId, cancellationToken: cancellationToken);
							await SendOutcomeAsync(campaign, vacancy, offer, false, names, now, cancellationToken);
						}
						return Result(OfferResponseOutcomes.TooLate);
					}
					return Result(OfferResponseOutcomes.Expired);
				case VacancyOfferStatuses.Sent:
					break;
				default:
					return notFound;
			}

			// Workforce Pro SM6 posting: answers stop at the campaign close even when a delayed send gave the offer a later expiry.
			var deadline = AnswerDeadline(campaign, offer);
			if (deadline.HasValue && deadline.Value <= now)
			{
				if (await _offerRows.TryTransitionAsync(departmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.NoAnswer, now, null,
					    cancellationToken))
				{
					offer.Status = (int)VacancyOfferStatuses.NoAnswer;
					await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.NoAnswer, now, offer: offer, cancellationToken: cancellationToken);
					await ChargeAsync(campaign, vacancy, offer, CallbackChargeKinds.NoAnswer, null, cancellationToken);
				}
				return Result(OfferResponseOutcomes.Expired);
			}

			if (!accept)
			{
				if (!await _offerRows.TryTransitionAsync(departmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Declined, now,
					    channelValue, cancellationToken))
					return Result(OfferResponseOutcomes.AlreadyAnswered);
				offer.Status = (int)VacancyOfferStatuses.Declined;
				await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Declined, now, offer: offer, channel: channelValue,
					actorUserId: offer.UserId, cancellationToken: cancellationToken);
				// Workforce Pro SM6: a decline in a batch declines the member's other seats of it (one refusal, charged once).
				await CloseBatchSiblingsAsync(campaign, offer, VacancyOfferStatuses.Declined, now, cancellationToken);
				await ChargeAsync(campaign, vacancy, offer, CallbackChargeKinds.Declined, offer.UserId, cancellationToken);
				return Result(OfferResponseOutcomes.Declined);
			}

			if (!vacancy.IsOpen)
				return await TooLateAsync(campaign, vacancy, offer, channelValue, names, now, cancellationToken, Result);
			if (campaign == null || !campaign.IsRunning)
				return Result(OfferResponseOutcomes.Expired);

			// Checked again at accept: the member may have been rostered, gone on leave or crossed a labor rule since the offer went out.
			try
			{
				if (await MemberConflictAsync(vacancy, offer.UserId, now, cancellationToken) != VacancyErrors.None)
					return Result(OfferResponseOutcomes.Conflict);
			}
			catch (RosterUnavailableException ex)
			{
				// SF-13: an unreadable roster does not take the seat from the member; the fill decides.
				Logging.LogException(ex, "Shifts callbacks: the roster could not be read at accept; the accept goes ahead.");
			}
			if (await _labor.Value.IsEnabledAsync(departmentId))
			{
				var check = await LaborCheckAsync(vacancy, offer.UserId, LaborRulePoints.Offer, cancellationToken);
				if (check != null && check.IsBlocked)
					return Result(OfferResponseOutcomes.Blocked);
			}

			// Workforce Pro SM6 posting: the accept is a bid; list order awards the seat when bidding closes.
			if (campaign.Mode == (int)VacancyCampaignModes.Posting)
			{
				// The close is enforced at the write itself (a fresh clock, the campaign still running and bidding open), so a request in flight
				// cannot add a bid after the award pass has read the bids. The bid keeps its time and channel for the award and the metrics.
				var bidOn = DateTime.UtcNow;
				if (!await _offerRows.TryBidAsync(departmentId, offer.VacancyOfferId, offer.VacancyCampaignId, bidOn, channelValue, cancellationToken))
				{
					// Refused at the write: already a bid (a second request), or bidding closed or the offer ran out meanwhile.
					var current = await _offerRows.GetByIdAsync(offer.VacancyOfferId);
					switch ((VacancyOfferStatuses)(current?.Status ?? (int)VacancyOfferStatuses.Sent))
					{
						case VacancyOfferStatuses.Bid:
							return Result(OfferResponseOutcomes.BidRecorded);
						case VacancyOfferStatuses.Accepted:
						case VacancyOfferStatuses.Declined:
						case VacancyOfferStatuses.TooLate:
							return Result(OfferResponseOutcomes.AlreadyAnswered);
						default:
							return Result(OfferResponseOutcomes.Expired);
					}
				}
				offer.Status = (int)VacancyOfferStatuses.Bid;
				offer.RespondedOn = bidOn;
				offer.ResponseChannel = channelValue;
				await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Bid, bidOn, offer: offer, channel: channelValue, actorUserId: offer.UserId,
					cancellationToken: cancellationToken);
				return Result(OfferResponseOutcomes.BidRecorded);
			}

			// Workforce Pro SM6 batch: the member already holds another seat of the batch (the sibling cleanup after that accept did not run).
			// A batch that cannot be read is logged and leaves the decision to the seat claim below.
			bool holdsSeat;
			try
			{
				holdsSeat = await HoldsBatchSeatAsync(campaign, offer, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: the member's batch seats could not be read before an accept; the seat claim decides.");
				holdsSeat = false;
			}
			if (holdsSeat)
			{
				if (await _offerRows.TryTransitionAsync(departmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Withdrawn, now,
					    null, cancellationToken))
				{
					offer.Status = (int)VacancyOfferStatuses.Withdrawn;
					await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Withdrawn, now, offer: offer, cancellationToken: cancellationToken);
				}
				return Result(OfferResponseOutcomes.Expired);
			}

			// Workforce Pro SM6 batch: one seat per member. The seat is claimed before the fill, so two accepts of two seats of the batch cannot
			// both fill; a fill that does not happen releases the claim and the member's other seats stay open.
			if (!await TryClaimBatchSeatAsync(campaign, offer, cancellationToken))
				return Result(OfferResponseOutcomes.Conflict);
			(VacancyErrors Error, LaborRuleGate Gate) claim;
			try
			{
				claim = await ClaimAsync(vacancy, offer.UserId, campaign.StartedByUserId, null, () =>
					_vacancyRows.TryFillAsync(departmentId, vacancy.StaffingVacancyId, offer.UserId, (int)VacancyFillMethods.Offer, now, offer.UserId,
						cancellationToken), cancellationToken);
			}
			catch
			{
				await ReleaseBatchSeatAsync(campaign, offer);
				throw;
			}
			if (claim.Error != VacancyErrors.None)
			{
				await ReleaseBatchSeatAsync(campaign, offer);
				if (claim.Gate != null) return Result(OfferResponseOutcomes.Blocked);
				if (claim.Error is VacancyErrors.Conflict or VacancyErrors.RetryAdmission) return Result(OfferResponseOutcomes.Conflict);
				return await TooLateAsync(campaign, vacancy, offer, channelValue, names, now, cancellationToken, Result);
			}

			// The seat is the member's.
			if (!await _offerRows.TryTransitionAsync(departmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Accepted, now,
				    channelValue, cancellationToken))
				await _offerRows.TryTransitionAsync(departmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.NoAnswer, (int)VacancyOfferStatuses.Accepted, now,
					channelValue, cancellationToken);
			offer.Status = (int)VacancyOfferStatuses.Accepted;
			vacancy.Status = (int)VacancyStatuses.Filled;
			vacancy.FilledByUserId = offer.UserId;
			vacancy.FilledVia = (int)VacancyFillMethods.Offer;
			vacancy.FilledOn = now;
			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Accepted, now, offer: offer, channel: channelValue, actorUserId: offer.UserId,
				cancellationToken: cancellationToken);
			await ChargeAsync(campaign, vacancy, offer, CallbackChargeKinds.Accepted, offer.UserId, cancellationToken);
			await CloseBatchSiblingsAsync(campaign, offer, VacancyOfferStatuses.Withdrawn, now, cancellationToken);
			Publish(vacancy, VacancyWorkflowChanges.OfferAccepted, campaign, offer.UserId, now);

			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Filled, now, offer: offer, actorUserId: offer.UserId,
				cancellationToken: cancellationToken);
			await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Filled, offer.UserId, null, now, cancellationToken);

			var offersSent = (await _offerRows.GetForCampaignAsync(departmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>()).Count(WasDelivered);
			Publish(vacancy, VacancyWorkflowChanges.VacancyFilled, campaign, offer.UserId, now, offersSent);
			await SendOutcomeAsync(campaign, vacancy, offer, true, names, now, cancellationToken);
			return Result(OfferResponseOutcomes.Filled);
		}

		/// <summary>
		/// When an offer stops taking answers: its own expiry, or the posting's close when that comes first (Workforce Pro SM6: bidding ends at
		/// the close for every offer, a late or silent send included).
		/// </summary>
		internal static DateTime? AnswerDeadline(VacancyCampaign campaign, VacancyOffer offer)
		{
			var deadline = offer?.ExpiresOn;
			if (campaign?.Mode == (int)VacancyCampaignModes.Posting && campaign.PostingClosesOnUtc.HasValue &&
			    (!deadline.HasValue || campaign.PostingClosesOnUtc.Value < deadline.Value))
				deadline = campaign.PostingClosesOnUtc.Value;
			return deadline;
		}

		/// <summary>The claim key of a member's seat in a batch: the batch key and the member (one claimed seat per member per batch).</summary>
		internal static string BatchClaimKey(string batchKey, string userId) =>
			string.IsNullOrWhiteSpace(batchKey) || string.IsNullOrWhiteSpace(userId) ? null : batchKey.Trim() + ":" + userId.Trim().ToLowerInvariant();

		/// <summary>
		/// Claims the member's one seat of the campaign's batch for this offer (true with no batch). False: the member already claimed another
		/// seat of the batch. A claim store that cannot be read is logged and leaves the decision to the fill (as before the claim).
		/// Workforce Pro SM6 posting awards take the same claim before their fill.
		/// </summary>
		internal async Task<bool> TryClaimBatchSeatAsync(VacancyCampaign campaign, VacancyOffer offer, CancellationToken cancellationToken)
		{
			var key = BatchClaimKey(campaign?.BatchKey, offer?.UserId);
			if (key == null)
				return true;
			try
			{
				return await _offerRows.TryClaimBatchSeatAsync(offer.DepartmentId, offer.VacancyOfferId, key, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: a batch seat could not be claimed; the fill decides.");
				return true;
			}
		}

		/// <summary>Releases the offer's batch seat claim after a fill that did not happen (never cancelled: the claim must not be left behind).</summary>
		internal async Task ReleaseBatchSeatAsync(VacancyCampaign campaign, VacancyOffer offer)
		{
			if (BatchClaimKey(campaign?.BatchKey, offer?.UserId) == null)
				return;
			try
			{
				await _offerRows.ReleaseBatchSeatAsync(offer.DepartmentId, offer.VacancyOfferId, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: a batch seat claim could not be released after a fill that did not happen.");
			}
		}

		private async Task<OfferResponseResult> TooLateAsync(VacancyCampaign campaign, StaffingVacancy vacancy, VacancyOffer offer, int channel,
			(string Shift, string Seat, string Group) names, DateTime nowUtc, CancellationToken cancellationToken, Func<OfferResponseOutcomes, OfferResponseResult> result)
		{
			if (await _offerRows.TryTransitionAsync(offer.DepartmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.TooLate,
				    nowUtc, channel, cancellationToken))
			{
				await LogAsync(offer.DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.TooLate, nowUtc, offer: offer, channel: channel,
					actorUserId: offer.UserId, cancellationToken: cancellationToken);
				if (vacancy.Status == (int)VacancyStatuses.Filled || await IsFilledAsync(vacancy))
					await SendOutcomeAsync(campaign, vacancy, offer, false, names, nowUtc, cancellationToken);
			}
			return result(OfferResponseOutcomes.TooLate);
		}

		private async Task<bool> IsFilledAsync(StaffingVacancy vacancy) =>
			(await _vacancyRows.GetByIdForDepartmentAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId))?.Status == (int)VacancyStatuses.Filled;

		/// <summary>"It's yours" / "it was taken" on the channels the offer reached (push, SMS while under the caps, email); push at least.</summary>
		private async Task SendOutcomeAsync(VacancyCampaign campaign, StaffingVacancy vacancy, VacancyOffer offer, bool won,
			(string Shift, string Seat, string Group) names, DateTime nowUtc, CancellationToken cancellationToken)
		{
			try
			{
				var channels = offer.ChannelsSent & (int)(OutreachChannels.Push | OutreachChannels.Sms | OutreachChannels.Email);
				if ((channels & (int)OutreachChannels.Sms) != 0)
				{
					var budget = await GetBudgetAsync(offer.DepartmentId, nowUtc);
					var cap = campaign?.SmsCap ?? budget.Policy?.CampaignSmsCap ?? 0;
					var left = VacancyCampaignRules.Least(VacancyCampaignRules.Remaining(cap, campaign?.SmsSent ?? 0), budget.MonthlySmsRemaining);
					if (left.HasValue && left.Value <= 0)
						channels &= ~(int)OutreachChannels.Sms;
				}
				if (channels == 0)
					channels = (int)OutreachChannels.Push;
				var result = await DeliverAsync(new OutreachRequest
				{
					DepartmentId = offer.DepartmentId,
					UserId = offer.UserId,
					Kind = OutreachKinds.OfferOutcome,
					Channels = channels,
					Token = offer.Token,
					StartsOnUtc = vacancy.StartsOnUtc,
					EndsOnUtc = vacancy.EndsOnUtc,
					ShiftName = names.Shift,
					SeatName = names.Seat,
					GroupName = names.Group,
					Won = won
				}, cancellationToken);
				if (campaign != null && result.Pushes + result.Sms + result.VoiceCalls + result.Emails > 0)
					await _campaignRows.AddCountsAsync(offer.DepartmentId, campaign.VacancyCampaignId, result.Pushes, result.Sms, result.VoiceCalls, result.Emails,
						CancellationToken.None);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts callbacks: the offer outcome message could not be sent.");
			}
		}

		#endregion Answers
	}
}
