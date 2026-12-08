using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Invoicing;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Home-station backfill (VS45, shifts plan §4.10 "Deployments"): a member on an Active or Demobilizing Business Ops deployment is held off
	/// home rosters for the deployment window through an off-duty Deployment-source leave period (never pausing training), and each of their
	/// home seats in the next 14 days opens an automatic vacancy (source Deployment, the hold as source id). When the member comes home
	/// (removed from the deployment, or it completes or is cancelled) the hold is released, the period ends at the release and the open backfill
	/// vacancies are cancelled. Runs in the worker every 15 minutes with the Shifts.Recall flag and the policy's BackfillDeployments on.
	/// </summary>
	public partial class RecallService
	{
		public async Task<int> SyncDeploymentHoldsAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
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
				Logging.LogException(ex, "Shifts recall: the departments with deployments could not be read; holds were not synced.");
				return 0;
			}

			var changes = 0;
			foreach (var departmentId in departments.Distinct())
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					changes += await SyncDepartmentHoldsAsync(departmentId, nowUtc, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts recall: the deployment holds of department {departmentId} could not be synced.");
				}
			}
			return changes;
		}

		private async Task<int> SyncDepartmentHoldsAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken)
		{
			// Flag off: holds stop syncing and the rows already written stay as they are.
			if (!await IsEnabledAsync(departmentId))
				return 0;

			VacancyDeliveryPolicy policy;
			try { policy = (await _settings.GetVacancyDeliveryPolicyAsync(departmentId) ?? new VacancyDeliveryPolicy()).Normalized(); }
			catch (Exception ex) { Logging.LogException(ex, "Shifts recall: the delivery policy could not be read; holds were not synced."); return 0; }

			var holds = (await _holds.GetForDepartmentAsync(departmentId, false) ?? new List<ShiftDeploymentHold>()).Where(h => h != null).ToList();
			var byPersonnel = new Dictionary<string, ShiftDeploymentHold>(StringComparer.OrdinalIgnoreCase);
			foreach (var hold in holds.Where(h => !string.IsNullOrWhiteSpace(h.DeploymentPersonnelId)))
				byPersonnel.TryAdd(hold.DeploymentPersonnelId, hold);

			var changes = 0;
			var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var deployments = new Dictionary<string, Deployment>(StringComparer.OrdinalIgnoreCase);

			// The policy's switch off: nobody is held (every active hold is released below).
			if (policy.BackfillDeployments)
			{
				foreach (var header in await HoldingDeploymentsAsync(departmentId))
				{
					var deployment = await _deployments.GetDeploymentByIdAsync(header.DeploymentId, departmentId);
					if (deployment == null || deployment.DepartmentId != departmentId || !IsHolding(deployment.Status))
						continue;
					deployments[deployment.DeploymentId] = deployment;
					foreach (var person in deployment.Personnel ?? new List<DeploymentPersonnel>())
					{
						if (person == null || string.IsNullOrWhiteSpace(person.DeploymentPersonnelId) || string.IsNullOrWhiteSpace(person.UserId) ||
						    person.DepartmentId != departmentId)
							continue;
						// Removed from the deployment (at or before now): the member came home; released below.
						if (person.RemovedOn.HasValue && person.RemovedOn.Value <= nowUtc)
							continue;

						byPersonnel.TryGetValue(person.DeploymentPersonnelId, out var existing);
						var step = await UpsertHoldAsync(departmentId, deployment, person, existing, nowUtc, cancellationToken);
						if (step.Hold == null)
							continue;
						byPersonnel[person.DeploymentPersonnelId] = step.Hold;
						held.Add(person.DeploymentPersonnelId);
						changes += step.Changed ? 1 : 0;
						// Cleared after each member's change: a later member failing never leaves the roster showing this one on duty.
						if (step.LeaveChanged)
							await InvalidateRosterAsync(departmentId);
					}
				}
			}

			foreach (var hold in byPersonnel.Values.Where(h => !h.ReleasedOn.HasValue && !held.Contains(h.DeploymentPersonnelId)).ToList())
			{
				var releaseAt = await ReleaseTimeAsync(hold, deployments, policy.BackfillDeployments, nowUtc);
				// Kept this pass: its deployment could not be read, or it still holds the member.
				if (!releaseAt.HasValue)
					continue;
				await ReleaseHoldAsync(hold, releaseAt.Value, nowUtc, cancellationToken);
				changes++;
				await InvalidateRosterAsync(departmentId);
			}

			// Released holds whose backfill vacancies are still open (a cancel that failed at the release): cancelled again every sync.
			changes += await CancelReleasedBackfillAsync(departmentId, holds.Concat(byPersonnel.Values), cancellationToken);

			if (policy.BackfillDeployments)
				changes += await BackfillAsync(departmentId, byPersonnel.Values.Where(h => !h.ReleasedOn.HasValue && held.Contains(h.DeploymentPersonnelId)).ToList(),
					nowUtc, cancellationToken);
			return changes;
		}

		/// <summary>Open deployments read per page by the hold sync.</summary>
		private const int DeploymentPageSize = 500;

		/// <summary>Most deployment pages one hold sync reads; a hold whose deployment is beyond them is checked by id before any release.</summary>
		private const int DeploymentMaxPages = 20;

		/// <summary>The department's open deployments that hold their members, every page (a read failure throws: nothing is released).</summary>
		private async Task<List<Deployment>> HoldingDeploymentsAsync(int departmentId)
		{
			var result = new List<Deployment>();
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (var page = 0; page < DeploymentMaxPages; page++)
			{
				var batch = await _deployments.GetDeploymentsForDepartmentAsync(departmentId, true, page * DeploymentPageSize, DeploymentPageSize) ?? new List<Deployment>();
				foreach (var deployment in batch)
					if (deployment != null && !deployment.IsDeleted && IsHolding(deployment.Status) && !string.IsNullOrWhiteSpace(deployment.DeploymentId) &&
					    seen.Add(deployment.DeploymentId))
						result.Add(deployment);
				if (batch.Count < DeploymentPageSize)
					break;
			}
			return result;
		}

		/// <summary>Active and Demobilizing deployments hold their members; Planned, Standby, Completed and Cancelled do not.</summary>
		public static bool IsHolding(int deploymentStatus) =>
			deploymentStatus == (int)DeploymentStatuses.Active || deploymentStatus == (int)DeploymentStatuses.Demobilizing;

		private sealed class HoldStep
		{
			public ShiftDeploymentHold Hold { get; set; }
			public bool Changed { get; set; }
			public bool LeaveChanged { get; set; }
		}

		/// <summary>
		/// Creates or refreshes one member's hold (window from the deployment and roster row) and its off-duty period: the window's end, or for an
		/// open-ended hold <see cref="RecallLimits.BackfillDaysAhead"/> days ahead (extended every sync). A member who is no longer a current member
		/// of the department is not held.
		/// </summary>
		private async Task<HoldStep> UpsertHoldAsync(int departmentId, Deployment deployment, DeploymentPersonnel person, ShiftDeploymentHold hold, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			var member = await _departments.GetDepartmentMemberAsync(person.UserId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return new HoldStep();

			var window = RecallRules.HoldWindow(deployment.StartOn, deployment.EndOn, person.AddedOn, person.RemovedOn);
			var step = new HoldStep();
			if (hold == null)
			{
				hold = await _holds.InsertAsync(new ShiftDeploymentHold
				{
					DepartmentId = departmentId,
					DeploymentId = deployment.DeploymentId,
					DeploymentPersonnelId = person.DeploymentPersonnelId,
					UserId = member.UserId,
					StartsOnUtc = window.StartsOnUtc,
					EndsOnUtc = window.EndsOnUtc,
					CreatedOn = nowUtc
				}, cancellationToken);
				step.Changed = true;
			}
			else if (hold.ReleasedOn.HasValue || hold.StartsOnUtc != window.StartsOnUtc || hold.EndsOnUtc != window.EndsOnUtc || !Same(hold.UserId, member.UserId) ||
			         !Same(hold.DeploymentId, deployment.DeploymentId))
			{
				// Moved dates, or a member put back on the deployment after a release: the hold takes them again.
				hold.ReleasedOn = null;
				hold.DeploymentId = deployment.DeploymentId;
				hold.UserId = member.UserId;
				hold.StartsOnUtc = window.StartsOnUtc;
				hold.EndsOnUtc = window.EndsOnUtc;
				hold.UpdatedOn = nowUtc;
				await _holds.UpdateAsync(hold, cancellationToken);
				step.Changed = true;
			}
			step.Hold = hold;

			var periodEnd = hold.EndsOnUtc ?? nowUtc.AddDays(RecallLimits.BackfillDaysAhead);
			if (periodEnd <= hold.StartsOnUtc)
			{
				if (hold.MemberLeavePeriodId.HasValue)
				{
					await InTransactionAsync(async () =>
					{
						await _leave.RemoveDeploymentAsync(departmentId, hold.MemberLeavePeriodId.Value, cancellationToken);
						hold.MemberLeavePeriodId = null;
						hold.UpdatedOn = nowUtc;
						await _holds.UpdateAsync(hold, cancellationToken);
					}, cancellationToken);
					step.LeaveChanged = true;
				}
				return step;
			}

			// One transaction: a new period and the hold's link to it commit together, so a failed link never leaves a period the next sync
			// cannot find (it would write a second one).
			await InTransactionAsync(async () =>
			{
				var period = await _leave.SyncDeploymentAsync(departmentId, hold.MemberLeavePeriodId, hold.UserId, hold.StartsOnUtc, periodEnd, null, cancellationToken);
				if (period != null && period.MemberLeavePeriodId != hold.MemberLeavePeriodId)
				{
					hold.MemberLeavePeriodId = period.MemberLeavePeriodId;
					hold.UpdatedOn = nowUtc;
					await _holds.UpdateAsync(hold, cancellationToken);
					step.LeaveChanged = true;
				}
			}, cancellationToken);
			step.LeaveChanged |= step.Changed;
			return step;
		}

		/// <summary>
		/// When the member came home: the roster row's removal, else the deployment's completion or cancellation, else now (deleted deployment,
		/// moved back to Planned or Standby, the policy's switch turned off). Never later than now. Null keeps the hold this pass: with holds on
		/// (<paramref name="holding"/>), a deployment missing from the open list (the list moved while it was paged, or was cut short) that
		/// still holds the member, or one that could not be read, never releases on a guess.
		/// </summary>
		private async Task<DateTime?> ReleaseTimeAsync(ShiftDeploymentHold hold, Dictionary<string, Deployment> loaded, bool holding, DateTime nowUtc)
		{
			Deployment deployment = null;
			if (!string.IsNullOrWhiteSpace(hold.DeploymentId) && !loaded.TryGetValue(hold.DeploymentId, out deployment))
			{
				try { deployment = await _deployments.GetDeploymentByIdAsync(hold.DeploymentId, hold.DepartmentId); }
				catch (Exception ex)
				{
					Logging.LogException(ex, "Shifts recall: a held member's deployment could not be read.");
					if (holding)
						return null;
				}
				if (holding && StillHolds(deployment, hold, nowUtc))
					return null;
			}

			DateTime? candidate = null;
			if (deployment != null)
			{
				var person = (deployment.Personnel ?? new List<DeploymentPersonnel>())
					.FirstOrDefault(p => p != null && Same(p.DeploymentPersonnelId, hold.DeploymentPersonnelId));
				if (person?.RemovedOn != null && person.RemovedOn.Value <= nowUtc)
					candidate = person.RemovedOn;
				else if (deployment.Status == (int)DeploymentStatuses.Completed || deployment.Status == (int)DeploymentStatuses.Cancelled)
					candidate = deployment.StatusChangedOn ?? deployment.EndOn;
			}

			var at = candidate.HasValue && candidate.Value <= nowUtc ? candidate.Value : nowUtc;
			return DateTime.SpecifyKind(at, DateTimeKind.Utc);
		}

		/// <summary>The deployment is the department's, not deleted, Active or Demobilizing, and the hold's member is still on it.</summary>
		private static bool StillHolds(Deployment deployment, ShiftDeploymentHold hold, DateTime nowUtc)
		{
			if (deployment == null || deployment.DepartmentId != hold.DepartmentId || deployment.IsDeleted || !IsHolding(deployment.Status))
				return false;
			var person = (deployment.Personnel ?? new List<DeploymentPersonnel>()).FirstOrDefault(p => p != null && Same(p.DeploymentPersonnelId, hold.DeploymentPersonnelId));
			return person != null && (!person.RemovedOn.HasValue || person.RemovedOn.Value > nowUtc);
		}

		/// <summary>
		/// Cancels the open backfill vacancies (source Deployment) of released holds: the release cancels them, and a cancel that failed there is
		/// retried here every sync (the department stays in the sync while any are open). Failures are logged and retried next sync.
		/// </summary>
		private async Task<int> CancelReleasedBackfillAsync(int departmentId, IEnumerable<ShiftDeploymentHold> holds, CancellationToken cancellationToken)
		{
			var released = new HashSet<string>(holds.Where(h => h != null && h.ReleasedOn.HasValue).Select(h => Id(h.ShiftDeploymentHoldId)), StringComparer.Ordinal);
			if (released.Count == 0)
				return 0;
			List<StaffingVacancy> open;
			try
			{
				open = (await _vacancyRows.GetOpenBySourceAsync(departmentId, (int)VacancySources.Deployment)) ?? new List<StaffingVacancy>();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts recall: the open backfill vacancies of department {departmentId} could not be read.");
				return 0;
			}

			var cancelled = 0;
			foreach (var sourceId in open.Where(v => v != null && v.SourceId != null && released.Contains(v.SourceId)).Select(v => v.SourceId).Distinct(StringComparer.Ordinal))
			{
				try
				{
					cancelled += await _vacancies.Value.CancelForSourceAsync(departmentId, VacancySources.Deployment, sourceId, VacancyReasonCodes.MemberReturned, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts recall: the backfill vacancies of hold {sourceId} could not be cancelled; retried next sync.");
				}
			}
			return cancelled;
		}

		/// <summary>Releases a hold: the window and the period end at the release (a period not yet begun is removed), backfill vacancies cancelled.</summary>
		private async Task ReleaseHoldAsync(ShiftDeploymentHold hold, DateTime releaseAt, DateTime nowUtc, CancellationToken cancellationToken)
		{
			hold.ReleasedOn = releaseAt;
			if (!hold.EndsOnUtc.HasValue || hold.EndsOnUtc.Value > releaseAt)
				hold.EndsOnUtc = releaseAt;
			hold.UpdatedOn = nowUtc;

			// One transaction: the period's end (or removal) and the released hold commit together.
			await InTransactionAsync(async () =>
			{
				if (hold.MemberLeavePeriodId.HasValue)
				{
					MemberLeavePeriod period = null;
					if (hold.EndsOnUtc.Value > hold.StartsOnUtc)
						period = await _leave.SyncDeploymentAsync(hold.DepartmentId, hold.MemberLeavePeriodId, hold.UserId, hold.StartsOnUtc, hold.EndsOnUtc.Value, null,
							cancellationToken);
					// Not begun, or the member has since left the department: the period goes.
					if (period == null)
					{
						await _leave.RemoveDeploymentAsync(hold.DepartmentId, hold.MemberLeavePeriodId.Value, cancellationToken);
						hold.MemberLeavePeriodId = null;
					}
					else
					{
						hold.MemberLeavePeriodId = period.MemberLeavePeriodId;
					}
				}
				await _holds.UpdateAsync(hold, cancellationToken);
			}, cancellationToken);

			try
			{
				await _vacancies.Value.CancelForSourceAsync(hold.DepartmentId, VacancySources.Deployment, Id(hold.ShiftDeploymentHoldId), VacancyReasonCodes.MemberReturned,
					cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts recall: the backfill vacancies of hold {hold.ShiftDeploymentHoldId} could not be cancelled.");
			}
		}

		/// <summary>
		/// Opens a vacancy for each of the held members' home seats in the next <see cref="RecallLimits.BackfillDaysAhead"/> days that the hold
		/// covers (a seat partly covered opens for the covered part). A seat that already has a vacancy for its key is skipped (the vacancy service
		/// deduplicates by the same key). A roster read failure skips this pass.
		/// </summary>
		private async Task<int> BackfillAsync(int departmentId, List<ShiftDeploymentHold> holds, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var horizon = nowUtc.AddDays(RecallLimits.BackfillDaysAhead);
			holds = holds.Where(h => h.StartsOnUtc < horizon && (!h.EndsOnUtc.HasValue || h.EndsOnUtc.Value > nowUtc)).ToList();
			if (holds.Count == 0)
				return 0;

			RosterWindow window;
			try
			{
				window = await _roster.Value.ResolveAsync(departmentId, nowUtc, horizon,
					new RosterResolveOptions { IncludeStatic = false, IncludeDispatchers = false, NowUtc = nowUtc }, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts recall: the roster of department {departmentId} could not be read; backfill waits for the next sync.");
				return 0;
			}

			var existing = new HashSet<string>(((await _vacancyRows.GetForDepartmentAsync(departmentId, nowUtc.AddDays(-1), horizon.AddDays(1), false)) ?? new List<StaffingVacancy>())
				.Where(v => v != null && !string.IsNullOrWhiteSpace(v.DedupeKey)).Select(v => v.DedupeKey), StringComparer.Ordinal);
			var segments = (window?.Segments ?? new List<RosterSegment>()).Where(IsHomeSeat).ToList();
			var opened = 0;
			foreach (var hold in holds)
			{
				var holdEnd = hold.EndsOnUtc ?? horizon;
				foreach (var segment in segments.Where(s => Same(s.UserId, hold.UserId) && s.Overlaps(hold.StartsOnUtc, holdEnd) && s.EndsOnUtc > nowUtc)
					         .OrderBy(s => s.StartsOnUtc))
				{
					var key = RecallRules.BackfillDedupeKey(hold.ShiftDeploymentHoldId, segment.ShiftDayId.Value, segment.PositionId, segment.RoleId);
					if (!existing.Add(key))
						continue;
					var starts = segment.StartsOnUtc > hold.StartsOnUtc ? segment.StartsOnUtc : hold.StartsOnUtc;
					var ends = hold.EndsOnUtc.HasValue && hold.EndsOnUtc.Value < segment.EndsOnUtc ? hold.EndsOnUtc.Value : segment.EndsOnUtc;
					if (ends <= starts)
						continue;
					try
					{
						var vacancy = await _vacancies.Value.OpenAutomaticAsync(new AutomaticVacancyRequest
						{
							DepartmentId = departmentId,
							Source = VacancySources.Deployment,
							Cause = VacancyCauses.Deployment,
							SourceId = Id(hold.ShiftDeploymentHoldId),
							DedupeKey = key,
							ShiftId = segment.ShiftId,
							ShiftDayId = segment.ShiftDayId,
							ShiftPositionId = segment.PositionId,
							RoleId = segment.RoleId,
							DepartmentGroupId = segment.GroupId,
							StartsOnUtc = starts,
							EndsOnUtc = ends,
							ReplacesUserId = hold.UserId
						}, cancellationToken);
						if (vacancy != null)
							opened++;
					}
					catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Shifts recall: the backfill vacancy {key} could not be opened.");
					}
				}
			}
			return opened;
		}

		/// <summary>A seat on a shift day the member holds (standing, sign-up, assignment, trade, callback or partial), confirmed.</summary>
		public static bool IsHomeSeat(RosterSegment segment) =>
			segment != null && segment.ShiftDayId.HasValue && !string.IsNullOrWhiteSpace(segment.UserId) && segment.State == RosterSegmentStates.Confirmed &&
			(segment.IsShiftDaySource || segment.Source == RosterSegmentSources.Callback || segment.Source == RosterSegmentSources.Partial);

		public async Task<List<DeploymentHoldRow>> GetHoldsAsync(int departmentId, bool activeOnly)
		{
			var rows = new List<DeploymentHoldRow>();
			if (departmentId <= 0)
				return rows;
			var holds = (await _holds.GetForDepartmentAsync(departmentId, activeOnly) ?? new List<ShiftDeploymentHold>()).Where(h => h != null).ToList();
			if (holds.Count == 0)
				return rows;

			var ids = holds.Select(h => h.DeploymentId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			var deployments = ((await _deployments.GetDeploymentsByIdsAsync(departmentId, ids)) ?? new List<Deployment>()).Where(d => d != null)
				.GroupBy(d => d.DeploymentId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

			var now = DateTime.UtcNow;
			var from = holds.Min(h => h.StartsOnUtc).AddDays(-1);
			var to = holds.Max(h => h.EndsOnUtc ?? now).AddDays(RecallLimits.BackfillDaysAhead + 1);
			if (to < now)
				to = now.AddDays(1);
			var vacancies = ((await _vacancyRows.GetForDepartmentAsync(departmentId, from, to, false)) ?? new List<StaffingVacancy>())
				.Where(v => v != null && v.Source == (int)VacancySources.Deployment && !string.IsNullOrWhiteSpace(v.SourceId))
				.GroupBy(v => v.SourceId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.OrderBy(v => v.StartsOnUtc).ToList(), StringComparer.Ordinal);

			foreach (var hold in holds.OrderBy(h => h.ReleasedOn.HasValue).ThenBy(h => h.StartsOnUtc))
			{
				deployments.TryGetValue(hold.DeploymentId ?? string.Empty, out var deployment);
				rows.Add(new DeploymentHoldRow
				{
					Hold = hold,
					DeploymentName = deployment?.Name,
					DeploymentStatus = deployment?.Status,
					Vacancies = vacancies.TryGetValue(Id(hold.ShiftDeploymentHoldId), out var list) ? list : new List<StaffingVacancy>()
				});
			}
			return rows;
		}
	}
}
