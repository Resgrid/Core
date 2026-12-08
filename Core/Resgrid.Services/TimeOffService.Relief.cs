using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;

namespace Resgrid.Services
{
	/// <summary>
	/// Relief (Kelly) days as time off (shifts plan §4.4, SM3): a rotation's relief rule that names a time-off type grants each relief day as an
	/// approved request of that type (Source = Relief). The request owns the shared leave period (D45), so the roster, who's off, timecards and
	/// leave staffing read it like any approved time off. It is a grant, not a request: no approval, notice, blackout or slot limits, no
	/// notification and no workflow trigger (the rotation's own audit covers it). Only the relief ledger changes it.
	/// </summary>
	public partial class TimeOffService
	{
		public async Task<MemberLeavePeriod> GrantReliefAsync(int departmentId, string userId, int timeOffTypeId, DateTime startsOnUtc, DateTime endsOnUtc,
			string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || timeOffTypeId <= 0 || endsOnUtc <= startsOnUtc)
				return null;
			if (!await IsEnabledAsync(departmentId))
				return null;
			var type = await GetTypeAsync(departmentId, timeOffTypeId);
			if (type == null || type.IsArchived)
				return null;

			var now = DateTime.UtcNow;
			var starts = DateTime.SpecifyKind(startsOnUtc, DateTimeKind.Utc);
			var ends = DateTime.SpecifyKind(endsOnUtc, DateTimeKind.Utc);
			// The request, its leave period and its history entry commit together (joining the relief ledger's transaction when there is one):
			// a member who is no longer current gets neither.
			return await InTransactionAsync(async () =>
			{
				var request = await _requests.InsertAsync(new TimeOffRequest
				{
					DepartmentId = departmentId,
					UserId = userId,
					TimeOffTypeId = type.TimeOffTypeId,
					StartsOnUtc = starts,
					EndsOnUtc = ends,
					IsPartial = false,
					Hours = Math.Round((decimal)(ends - starts).TotalHours, 2),
					ShiftDays = 1,
					State = (int)TimeOffRequestStates.Approved,
					Source = (int)TimeOffRequestSources.Relief,
					ApprovalMode = (int)TimeOffApprovalModes.Supervisors,
					AwaitingStep = null,
					SubmittedOn = now,
					SubmittedByUserId = actingUserId,
					DecidedOn = now,
					DecidedByUserId = actingUserId,
					UpdatedOn = now
				}, cancellationToken);

				var leave = await _leave.SyncTimeOffAsync(departmentId, request.TimeOffRequestId, userId, starts, ends, type.PausesTraining, actingUserId, cancellationToken);
				if (leave == null)
				{
					await _requests.DeleteAsync(request, cancellationToken);
					return null;
				}

				await InsertDecisionAsync(request, TimeOffDecisionOutcomes.GrantedByRelief, actingUserId, false, 0, now, cancellationToken);
				return leave;
			}, cancellationToken);
		}

		public async Task<bool> RevokeReliefAsync(int departmentId, int timeOffRequestId, string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || timeOffRequestId <= 0)
				return false;
			var request = await _requests.GetForDepartmentAsync(departmentId, timeOffRequestId);
			if (request == null || !request.IsRelief)
				return false;
			if (!request.IsApproved)
				return true;

			// Works whether or not time off is still on for the department: a relief day the rule no longer grants must come off the roster.
			var now = DateTime.UtcNow;
			return await InTransactionAsync(async () =>
			{
				if (!await _requests.TryMoveStateAsync(departmentId, timeOffRequestId, (int)TimeOffRequestStates.Approved, (int)TimeOffRequestStates.Cancelled,
					    actingUserId, now, cancellationToken))
					return false;
				await _leave.RemoveTimeOffAsync(departmentId, timeOffRequestId, actingUserId, cancellationToken);
				await InsertDecisionAsync(request, TimeOffDecisionOutcomes.Cancelled, actingUserId, false, 0, now, cancellationToken);
				return true;
			}, cancellationToken);
		}
	}
}
