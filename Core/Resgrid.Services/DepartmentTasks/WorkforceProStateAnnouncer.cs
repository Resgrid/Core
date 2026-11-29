using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro add-on transitions, announced once each (shifts plan §12.2 family F15, §12.3 WorkforceProStateChanged): the gate's
	/// current state (Active, DunningGrace, or None = lapsed / read-only) is compared with WorkforceProAddonStates.LastNotifiedState and
	/// moved with a compare-and-set, so concurrent sweeps announce a transition once. The first observation records the state silently (no
	/// backfill). Not gated by the licence (the admin family is the exception to §12.2 rule 5); skipped while Workforce.Pro is off or billing
	/// cannot answer (Unknown), so neither a flag flip nor an outage reads as a lapse.
	/// </summary>
	public sealed class WorkforceProStateAnnouncer : IWorkforceProStateAnnouncer
	{
		public const string SystemUserId = "system";

		private readonly IWorkforceProAccessService _access;
		private readonly IWorkforceProAddonStatesRepository _states;
		private readonly IAuditLogsRepository _audit;
		private readonly IEventAggregator _events;
		private readonly TimeProvider _clock;

		public WorkforceProStateAnnouncer(IWorkforceProAccessService access, IWorkforceProAddonStatesRepository states, IAuditLogsRepository audit, IEventAggregator events,
			TimeProvider clock = null)
		{
			_access = access; _states = states; _audit = audit; _events = events;
			_clock = clock ?? TimeProvider.System;
		}

		public Task<List<int>> DepartmentsAsync(int afterDepartmentId, int take = 500) => _states.DepartmentIdsAsync(afterDepartmentId, Math.Clamp(take, 1, 5000));

		/// <summary>The state announced for the gate's answer; null when nothing may be concluded (not offered, billing unknown).</summary>
		public static WorkforceProSubscriptionStates? Announced(WorkforceProAccess access)
		{
			if (access == null || !access.Offered) return null;
			return access.State switch
			{
				WorkforceProSubscriptionStates.Active => WorkforceProSubscriptionStates.Active,
				WorkforceProSubscriptionStates.DunningGrace => WorkforceProSubscriptionStates.DunningGrace,
				WorkforceProSubscriptionStates.None => WorkforceProSubscriptionStates.None,
				_ => null
			};
		}

		public static WorkforceProAdminWorkflowChanges ChangeFor(WorkforceProSubscriptionStates current) => current switch
		{
			WorkforceProSubscriptionStates.DunningGrace => WorkforceProAdminWorkflowChanges.GraceStarted,
			WorkforceProSubscriptionStates.None => WorkforceProAdminWorkflowChanges.AddonLapsed,
			_ => WorkforceProAdminWorkflowChanges.AddonReactivated
		};

		/// <summary>Why it lapsed, from the stored state: RenewalCancelled, Refunded (ended before its paid-through date), PaymentFailed (a failed
		/// renewal's grace ran out) or Unknown.</summary>
		public static string LapseReason(WorkforceProAddonState state, int? previous)
		{
			if (state == null) return "Unknown";
			if (state.RenewalCancelled) return "RenewalCancelled";
			if (state.LapsedSinceUtc.HasValue && state.PaidThroughUtc.HasValue && state.LapsedSinceUtc.Value < state.PaidThroughUtc.Value) return "Refunded";
			if (previous == (int)WorkforceProSubscriptionStates.DunningGrace || state.LapsedSinceUtc.HasValue && state.PaidThroughUtc.HasValue) return "PaymentFailed";
			return "Unknown";
		}

		public async Task<bool> AnnounceAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0) return false;
			WorkforceProAccess access;
			try { access = await _access.GetAccessAsync(departmentId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); return false; }
			var current = Announced(access);
			if (current == null) return false;

			WorkforceProAddonState state;
			try { state = await _states.GetForDepartmentAsync(departmentId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); return false; }
			if (state == null) return false; // never held the add-on: nothing to announce

			var last = state.LastNotifiedState;
			if (last == null)
			{
				// First observation: record without announcing (no backfill of transitions that happened before the sweep existed).
				await _states.TrySetLastNotifiedStateAsync(departmentId, null, (int)current.Value);
				return false;
			}
			if (last.Value == (int)current.Value) return false;
			// Compare-and-set: only the sweep that moves the marker announces.
			if (!await _states.TrySetLastNotifiedStateAsync(departmentId, last, (int)current.Value)) return false;

			var now = _clock.GetUtcNow().UtcDateTime;
			var change = ChangeFor(current.Value);
			var lapsed = change == WorkforceProAdminWorkflowChanges.AddonLapsed;
			var workflowEvent = new WorkforceProAdminWorkflowEvent
			{
				DepartmentId = departmentId, Change = change,
				LapseReason = lapsed ? LapseReason(state, last) : null,
				LapsedSince = lapsed ? state.LapsedSinceUtc : null,
				PaidThrough = access.PaidThroughUtc ?? state.PaidThroughUtc,
				GraceEndsOn = access.GraceEndsUtc,
				Packs = lapsed ? state.Packs : access.Packs,
				UserId = null, OccurredOn = now
			};
			ContentWorkflowContext.Publish(_events, workflowEvent);

			try
			{
				await _audit.InsertAsync(new AuditLog
				{
					DepartmentId = departmentId, ObjectDepartmentId = departmentId, UserId = SystemUserId, ObjectId = departmentId.ToString(CultureInfo.InvariantCulture),
					LogType = (int)AuditLogTypes.WorkforceProStateChanged, LoggedOn = now, Successful = true, Message = AuditLogTypes.WorkforceProStateChanged.ToString(),
					ServerName = Environment.MachineName,
					Data = JsonConvert.SerializeObject(new
					{
						Change = change.ToString(), From = ((WorkforceProSubscriptionStates)last.Value).ToString(), To = current.Value.ToString(), workflowEvent.Packs,
						workflowEvent.PaidThrough, workflowEvent.GraceEndsOn, workflowEvent.LapsedSince, workflowEvent.LapseReason
					})
				}, CancellationToken.None);
			}
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			return true;
		}
	}
}
