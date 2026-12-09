using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Bid round vacation picks as time off (Workforce Pro SM8, shifts plan §4.16): a pick of whole days becomes an approved request of the
	/// round's time-off type (Source = Bid) that owns the shared leave period (D45), so the roster, who's off, timecards, leave staffing and the
	/// leave banks read it like any approved time off. The round is the approval: its seniority order, places per day and per-member caps were
	/// applied by the bid service. The request is keyed by the pick ("bid:{pickId}"), so a retried pick writes it once, and only the round
	/// changes it (a voided pick cancels it).
	/// </summary>
	public partial class TimeOffService
	{
		public async Task<TimeOffResult> GrantBidAsync(int departmentId, string userId, int timeOffTypeId, DateTime firstLocalDate, DateTime lastLocalDate, string sourceKey,
			string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || timeOffTypeId <= 0 || string.IsNullOrWhiteSpace(sourceKey) || lastLocalDate.Date < firstLocalDate.Date)
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);

			var existing = await _requests.GetBySourceKeyAsync(departmentId, sourceKey);
			if (existing != null)
				return existing.IsBid && Same(existing.UserId, userId) ? TimeOffResult.Ok(Strip(existing)) : TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);

			if (!await IsEnabledAsync(departmentId))
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);
			var type = await GetTypeAsync(departmentId, timeOffTypeId);
			if (type == null || type.IsArchived)
				return TimeOffResult.Refused(TimeOffRefusals.TypeNotFound);
			// Ordinary approval refuses a type that needs a document until a completed file exists; a bid's request is approved as it is made and
			// never has one, so such a type is refused here too (round setup refuses it as well).
			if (type.RequiresDocumentation)
				return TimeOffResult.Refused(TimeOffRefusals.DocumentRequired);
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
				return TimeOffResult.Refused(TimeOffRefusals.NotAMember);

			var context = await LoadContextAsync(departmentId);
			var window = TimeOffRules.WholeDays(firstLocalDate.Date, lastLocalDate.Date, context.Department);
			if (window == null)
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			var live = await _requests.GetOverlappingAsync(departmentId, window.StartsOnUtc, window.EndsOnUtc, LiveStates, userId) ?? new List<TimeOffRequest>();
			if (live.Count > 0)
				return TimeOffResult.Refused(TimeOffRefusals.Overlaps);

			// The policy first: when the grant claims per-shift-day places the roster must be read (strict, as ordinary approval): a read that
			// fails throws before anything is written, so the pick stays retryable instead of approving leave whose shift days nobody counts.
			var policy = context.PolicyForGroup(context.GroupOf(userId));
			var rostered = await RosteredAsync(departmentId, userId, window, context.Department, strict: ClaimsShiftDays(type, policy));
			var (hours, shiftDays) = TimeOffRules.MeasureHours(window, rostered.Select(r => (r.StartUtc, r.EndUtc)));
			var now = DateTime.UtcNow;
			var request = new TimeOffRequest
			{
				DepartmentId = departmentId,
				UserId = userId,
				TimeOffTypeId = type.TimeOffTypeId,
				StartsOnUtc = window.StartsOnUtc,
				EndsOnUtc = window.EndsOnUtc,
				IsPartial = false,
				Hours = hours,
				ShiftDays = shiftDays,
				State = (int)TimeOffRequestStates.Approved,
				Source = (int)TimeOffRequestSources.Bid,
				SourceKey = sourceKey,
				ApprovalMode = (int)TimeOffApprovalModes.Supervisors,
				AwaitingStep = null,
				SubmittedOn = now,
				SubmittedByUserId = actingUserId,
				DecidedOn = now,
				DecidedByUserId = actingUserId,
				UpdatedOn = now
			};

			// Workforce Pro leave banks (SM7): a type tied to a bank that cannot go negative takes no more than the member has left.
			if (_balances != null && !string.IsNullOrWhiteSpace(type.AccrualBankTypeId))
			{
				LeaveBalanceCheckResult balance = null;
				try { balance = await _balances.Value.CheckAsync(request, type.AccrualBankTypeId, cancellationToken); }
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					Logging.LogException(ex, "Shift bids: the leave balance could not be checked; the pick goes on without it.");
				}
				if (balance?.Blocks == true)
					return new TimeOffResult { Refusal = TimeOffRefusals.InsufficientBalance, ShortHours = balance.ShortHours };
			}

			// The request, its places, its leave period and its history entry commit together (joining the pick's transaction).
			return await InTransactionAsync(async () =>
			{
				var inserted = await _requests.InsertAsync(request, cancellationToken);
				// The days count against the policy's places (so later requests see them taken) but never refuse: the round set its own caps.
				if (!type.ExemptFromLimits && policy != null)
				{
					if (policy.MaxOffPerDay is int perDay && perDay > 0)
						foreach (var date in window.LocalDates())
							await _slots.TryClaimAsync(departmentId, inserted.TimeOffRequestId, TimeOffRules.DayScope(policy.DepartmentGroupId), date, int.MaxValue, now, cancellationToken);
					if (policy.MaxOffPerShiftDay is int perShiftDay && perShiftDay > 0)
						foreach (var day in rostered)
							await _slots.TryClaimAsync(departmentId, inserted.TimeOffRequestId, TimeOffRules.ShiftDayScope(day.ShiftDayId, policy.DepartmentGroupId), day.LocalDate,
								int.MaxValue, now, cancellationToken);
				}

				var leave = await _leave.SyncTimeOffAsync(departmentId, inserted.TimeOffRequestId, userId, window.StartsOnUtc, window.EndsOnUtc, PausesTraining(inserted, type),
					actingUserId, cancellationToken);
				if (leave == null)
				{
					await _slots.ReleaseAsync(departmentId, inserted.TimeOffRequestId, null, CancellationToken.None);
					await _requests.DeleteAsync(inserted, CancellationToken.None);
					return TimeOffResult.Refused(TimeOffRefusals.NotAMember);
				}

				await InsertDecisionAsync(inserted, TimeOffDecisionOutcomes.GrantedByBid, actingUserId, false, 0, now, cancellationToken);
				return TimeOffResult.Ok(Strip(inserted));
			}, cancellationToken);
		}

		public async Task<bool> RevokeBidAsync(int departmentId, string sourceKey, string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(sourceKey))
				return false;
			var request = await _requests.GetBySourceKeyAsync(departmentId, sourceKey);
			if (request == null)
				return true;
			if (!request.IsBid)
				return false;
			if (!request.IsApproved)
				return true;

			// Works whether or not time off is still on for the department: a voided pick's days must come off the roster.
			var now = DateTime.UtcNow;
			return await InTransactionAsync(async () =>
			{
				if (!await _requests.TryMoveStateAsync(departmentId, request.TimeOffRequestId, (int)TimeOffRequestStates.Approved, (int)TimeOffRequestStates.Cancelled,
					    actingUserId, now, cancellationToken))
					return false;
				await _slots.ReleaseAsync(departmentId, request.TimeOffRequestId, null, cancellationToken);
				await _leave.RemoveTimeOffAsync(departmentId, request.TimeOffRequestId, actingUserId, cancellationToken);
				await InsertDecisionAsync(request, TimeOffDecisionOutcomes.Cancelled, actingUserId, false, 0, now, cancellationToken);
				return true;
			}, cancellationToken);
		}

		public async Task<List<TimeOffDaySpan>> GetApprovedDaysAsync(int departmentId, DateTime firstLocalDate, DateTime lastLocalDate)
		{
			var spans = new List<TimeOffDaySpan>();
			if (departmentId <= 0 || lastLocalDate.Date < firstLocalDate.Date)
				return spans;
			var context = await LoadContextAsync(departmentId);
			var window = TimeOffRules.WholeDays(firstLocalDate.Date, lastLocalDate.Date, context.Department);
			if (window == null)
				return spans;
			var rows = await _requests.GetOverlappingAsync(departmentId, window.StartsOnUtc, window.EndsOnUtc, new[] { (int)TimeOffRequestStates.Approved }) ??
			           new List<TimeOffRequest>();
			foreach (var row in rows)
			{
				var of = TimeOffRules.Of(row, context.Department);
				if (of != null && !string.IsNullOrWhiteSpace(row.UserId))
					spans.Add(new TimeOffDaySpan { UserId = row.UserId, FirstLocalDate = of.FirstLocalDate.Date, LastLocalDate = of.LastLocalDate.Date, SourceKey = row.SourceKey });
			}
			return spans;
		}
	}
}
