using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Repositories.Queries;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro seats (shifts-scheduling-modernization-plan.md §7.2 seat rules, the LMS seat model of §17.4): purchased seats are the
	/// running interval's packs × the pack size (WorkforceProAddonConfig.PackSize). Only active members (inactive-member policy: not deleted,
	/// disabled or hidden) hold a counted seat; switching one on beyond the purchased seats is refused with the packs to add; seats are per
	/// department. Switching a seat off is always allowed while Workforce Pro is offered (even lapsed) and never deletes a record: the
	/// member's wellness records stay readable, only no longer editable. Only department administrators switch seats (enforced here, not only
	/// in the controller). Changes serialize on the department row and publish only after commit.
	/// </summary>
	public class WorkforceProSeatService : IWorkforceProSeatService
	{
		private readonly IWorkforceProSeatsRepository _seats;
		private readonly IWorkforceProAccessService _access;
		private readonly IDepartmentsService _departments;
		private readonly IUnitOfWork _work;
		private readonly IWorkforceRowRepository _rows;
		private readonly IEventAggregator _events;

		public WorkforceProSeatService(IWorkforceProSeatsRepository seats, IWorkforceProAccessService access, IDepartmentsService departments, IEventAggregator events,
			IUnitOfWork work, IWorkforceRowRepository rows)
		{
			_work = work;
			_rows = rows;
			_seats = seats;
			_access = access;
			_departments = departments;
			_events = events;
		}

		private static int PackSize => Math.Max(1, WorkforceProAddonConfig.PackSize);

		private async Task<(List<WorkforceProSeat> Rows, HashSet<string> Active)> ReadAsync(int departmentId)
		{
			var rows = await _seats.GetForDepartmentAsync(departmentId) ?? new List<WorkforceProSeat>();
			var active = await _departments.GetActiveMemberUserIdsAsync(departmentId) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			return (rows.Where(r => r != null && r.DepartmentId == departmentId).ToList(), new HashSet<string>(active, StringComparer.OrdinalIgnoreCase));
		}

		private static WorkforceProSeatSummary Summarize(WorkforceProAccess access, List<WorkforceProSeat> rows, HashSet<string> active)
		{
			var counted = WorkforceProSeatRules.CountedSeats(rows, active);
			var holders = rows.Select(r => r.UserId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
			// A failed renewal inside its dunning grace keeps the packs last paid for (seats can still be switched on).
			var running = WorkforceProSubscription.IsEntitled(access.State);
			var packs = running ? access.Packs : 0;
			if (access.SelfHosted)
				// Self-hosted (G2): every active member is seated (the gate's seat holders); nothing to buy or switch.
				return new WorkforceProSeatSummary
				{
					Offered = access.Offered,
					State = access.State,
					SelfHosted = true,
					PurchasedPacks = packs,
					PackSize = PackSize,
					EnabledSeats = access.SeatHolderUserIds?.Count ?? 0,
					EnabledUserIds = new HashSet<string>(access.SeatHolderUserIds ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase),
					LicensedUserIds = new HashSet<string>(access.SeatHolderUserIds ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase),
					MinimumPacks = 0
				};

			return new WorkforceProSeatSummary
			{
				Offered = access.Offered,
				State = access.State,
				PaidThroughUtc = access.PaidThroughUtc,
				GraceEndsUtc = access.GraceEndsUtc,
				PurchasedPacks = packs,
				PackSize = PackSize,
				EnabledSeats = counted.Count,
				DormantSeats = Math.Max(0, holders - counted.Count),
				EnabledUserIds = new HashSet<string>(counted.Select(s => s.UserId), StringComparer.OrdinalIgnoreCase),
				LicensedUserIds = WorkforceProSeatRules.Licensed(rows, active, packs * PackSize, access.Licensed),
				MinimumPacks = WorkforceProSeatRules.MinimumPacks(counted.Count, PackSize, WorkforceProAddonConfig.MinimumPacks)
			};
		}

		public async Task<WorkforceProSeatSummary> GetSummaryAsync(int departmentId)
		{
			var access = await _access.GetAccessAsync(departmentId);
			if (!access.Offered)
				return new WorkforceProSeatSummary { Offered = false, State = access.State, PackSize = PackSize, MinimumPacks = Math.Max(1, WorkforceProAddonConfig.MinimumPacks) };

			var (rows, active) = await ReadAsync(departmentId);
			return Summarize(access, rows, active);
		}

		public async Task<int> GetMinimumPacksAsync(int departmentId)
		{
			var (rows, active) = await ReadAsync(departmentId);
			return WorkforceProSeatRules.MinimumPacks(WorkforceProSeatRules.CountedSeats(rows, active).Count, PackSize, WorkforceProAddonConfig.MinimumPacks);
		}

		private async Task<bool> IsDepartmentAdminAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return false;
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return false;
			if (member.IsAdmin.GetValueOrDefault())
				return true;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			return department != null && string.Equals(department.ManagingUserId, userId, StringComparison.OrdinalIgnoreCase);
		}

		public async Task<WorkforceProSeatChangeResult> SetSeatAsync(int departmentId, string userId, bool enabled, string actingUserId, AuditOrigin origin = null,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.NotOffered };

			var access = await _access.GetAccessAsync(departmentId);
			if (!access.Offered)
				return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.NotOffered };
			if (!await IsDepartmentAdminAsync(departmentId, actingUserId))
				return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.NotAllowed };

			// Resolve external billing before taking the lock. Recount active holders inside it.
			if (_work.Transaction != null) throw new InvalidOperationException("Seat changes own their transaction.");
			WorkforceProSeatChangeResult result;
			try
			{
				await _work.CreateOrGetConnectionAsync(cancellationToken);
				await _rows.LockDepartmentAsync(departmentId, cancellationToken);
				result = await ChangeLockedAsync(departmentId, userId, enabled, actingUserId, access, cancellationToken);
				cancellationToken.ThrowIfCancellationRequested();
				_work.CommitChanges();
			}
			catch
			{
				_work.DiscardChanges();
				throw;
			}

			if (result.Outcome == WorkforceProSeatOutcomes.Enabled || result.Outcome == WorkforceProSeatOutcomes.Disabled)
			{
				_access.Invalidate(departmentId);
				Audit(departmentId, actingUserId, userId, new { enabled = !enabled, userId }, new { enabled, userId }, origin);
				PublishSeatsChanged(departmentId, actingUserId, enabled ? 1 : 0, enabled ? 0 : 1, result.Summary);
			}
			return result;
		}

		private async Task<WorkforceProSeatChangeResult> ChangeLockedAsync(int departmentId, string userId, bool enabled,
			string actingUserId, WorkforceProAccess access, CancellationToken cancellationToken)
		{
			var (rows, active) = await ReadAsync(departmentId);
			var held = rows.Where(r => string.Equals(r.UserId, userId, StringComparison.OrdinalIgnoreCase)).ToList();

			if (!enabled)
			{
				if (held.Count == 0)
					return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.Unchanged, Summary = Summarize(access, rows, active) };

				// Only the seat row goes: the member's wellness records are untouched (read-only from now on).
				if (await _seats.RemoveAsync(departmentId, new[] { held[0].UserId }, cancellationToken) == 0)
					throw new InvalidOperationException("The Workforce Pro seat could not be removed.");
				var remaining = rows.Where(r => !string.Equals(r.UserId, userId, StringComparison.OrdinalIgnoreCase)).ToList();
				var disabled = Summarize(access, remaining, active);
				return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.Disabled, Summary = disabled };
			}

			// Only an active member can hold a seat; the membership is read fresh, not from the cached roster.
			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
				return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.NotActiveMember, Summary = Summarize(access, rows, active) };
			active.Add(member.UserId);

			var summary = Summarize(access, rows, active);
			if (held.Count > 0)
				return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.Unchanged, Summary = summary };

			// Enabling needs a running add-on: nothing is seated free, and a lapsed department buys again first.
			if (!access.Licensed)
				return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.AddonInactive, Summary = summary };

			if (summary.EnabledSeats + 1 > summary.PurchasedSeats)
				return new WorkforceProSeatChangeResult
				{
					Outcome = WorkforceProSeatOutcomes.SeatsFull,
					Summary = summary,
					PacksNeeded = WorkforceProSeatRules.PacksNeeded(summary.EnabledSeats + 1, summary.PurchasedSeats, PackSize)
				};

			var seat = new WorkforceProSeat { DepartmentId = departmentId, UserId = member.UserId, EnabledOn = DateTime.UtcNow, EnabledByUserId = actingUserId };
			if (!await _seats.AddAsync(seat, cancellationToken))
				throw new InvalidOperationException("The Workforce Pro seat could not be added.");
			rows.Add(seat);
			var enabledSummary = Summarize(access, rows, active);
			return new WorkforceProSeatChangeResult { Outcome = WorkforceProSeatOutcomes.Enabled, Summary = enabledSummary };
		}

		/// <summary>The audit row: the acting admin, the member whose seat changed as the subject, and where the request came from.</summary>
		private void Audit(int departmentId, string userId, string memberUserId, object before, object after, AuditOrigin origin)
		{
			_events?.SendMessage(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = userId,
				TargetUserId = memberUserId,
				Type = AuditLogTypes.WorkforceProSeatsChanged,
				Before = JsonConvert.SerializeObject(before),
				After = JsonConvert.SerializeObject(after),
				IpAddress = origin?.IpAddress,
				UserAgent = origin?.UserAgent,
				ServerName = Environment.MachineName,
				Successful = true
			});
		}

		/// <summary>
		/// Family F15 (trigger 315, shifts plan §12.2): after the seat change is stored. Counts only, never who: the member is not in the
		/// payload, only the admin who changed it. Raised in every add-on state (the admin family is exempt from the licensed-only rule).
		/// </summary>
		private void PublishSeatsChanged(int departmentId, string actingUserId, int added, int removed, WorkforceProSeatSummary summary)
		{
			ContentWorkflowContext.Publish(_events, new WorkforceProAdminWorkflowEvent
			{
				DepartmentId = departmentId,
				Change = WorkforceProAdminWorkflowChanges.SeatsChanged,
				SeatsAdded = added,
				SeatsRemoved = removed,
				EnabledSeats = summary?.EnabledSeats,
				Packs = summary?.PurchasedPacks ?? 0,
				UserId = actingUserId,
				OccurredOn = DateTime.UtcNow
			});
		}
	}
}
