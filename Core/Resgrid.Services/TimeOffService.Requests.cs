using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Events;
using Resgrid.Model.Services;
using Resgrid.Model.Helpers;

namespace Resgrid.Services
{
	public partial class TimeOffService
	{
		private static readonly int[] LiveStates = { (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Approved };

		/// <summary>One rostered shift day the member works inside a window: its UTC span (hours, overlap) and its department-local span (display, slot date).</summary>
		private sealed record RosteredShift(int ShiftDayId, DateTime LocalDate, DateTime StartUtc, DateTime EndUtc, string ShiftName, DateTime LocalStart, DateTime LocalEnd);

		/// <summary>A submission evaluated against everything it is checked against.</summary>
		private sealed class Evaluation
		{
			public TimeOffContext Context;
			public TimeOffActor Actor;
			public TimeOffType Type;
			public TimeOffPolicy Policy;
			public TimeOffWindow Window;
			public int? MemberGroupId;
			public bool RecordedBySupervisor;
			public List<RosteredShift> Rostered = new List<RosteredShift>();
			public TimeOffPreview Preview = new TimeOffPreview();
		}

		#region Submit

		public async Task<TimeOffPreview> PreviewAsync(TimeOffSubmitInput input) => (await EvaluateAsync(input, DateTime.UtcNow)).Preview;

		private async Task<Evaluation> EvaluateAsync(TimeOffSubmitInput input, DateTime nowUtc)
		{
			var e = new Evaluation();
			var p = e.Preview;
			if (input == null || input.DepartmentId <= 0 || string.IsNullOrWhiteSpace(input.UserId))
			{
				p.Refusal = TimeOffRefusals.InvalidRequest;
				return e;
			}
			if (!await IsEnabledAsync(input.DepartmentId))
			{
				p.Refusal = TimeOffRefusals.NotAllowed;
				return e;
			}

			var member = await _departments.GetDepartmentMemberAsync(input.UserId, input.DepartmentId, false);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, input.DepartmentId))
			{
				p.Refusal = TimeOffRefusals.NotAMember;
				return e;
			}

			e.Context = await LoadContextAsync(input.DepartmentId);
			var acting = string.IsNullOrWhiteSpace(input.ActingUserId) ? input.UserId : input.ActingUserId;
			e.Actor = await e.Context.ActorAsync(acting);
			e.MemberGroupId = e.Context.GroupOf(input.UserId);
			e.Policy = e.Context.PolicyForGroup(e.MemberGroupId);
			if (!Same(acting, input.UserId))
			{
				if (!TimeOffAuthority.CanRecordFor(e.Actor, e.Policy, e.MemberGroupId))
				{
					p.Refusal = TimeOffRefusals.NotAllowed;
					return e;
				}
				e.RecordedBySupervisor = true;
			}

			e.Type = await GetTypeAsync(input.DepartmentId, input.TimeOffTypeId);
			var department = e.Context.Department;
			e.Window = input.IsPartial
				? TimeOffRules.Partial(input.StartLocalDate, input.FromTime ?? TimeSpan.Zero, input.ToTime ?? TimeSpan.Zero, department)
				: TimeOffRules.WholeDays(input.StartLocalDate, input.EndLocalDate, department);
			p.Window = e.Window;
			if (e.Type == null || e.Type.IsArchived)
			{
				p.Refusal = TimeOffRefusals.TypeNotFound;
				return e;
			}
			if (e.Window == null)
			{
				p.Refusal = TimeOffRefusals.InvalidRequest;
				return e;
			}

			var blackouts = e.Policy.TimeOffPolicyId > 0
				? (await GetBlackoutsAsync(input.DepartmentId)).Where(b => b.TimeOffPolicyId == e.Policy.TimeOffPolicyId).ToList()
				: new List<TimeOffBlackout>();
			var live = await _requests.GetOverlappingAsync(input.DepartmentId, e.Window.StartsOnUtc, e.Window.EndsOnUtc, LiveStates, input.UserId) ?? new List<TimeOffRequest>();
			p.Refusal = TimeOffRules.Validate(new TimeOffSubmitCheck
			{
				Type = e.Type,
				Policy = e.Policy,
				Blackouts = blackouts,
				Window = e.Window,
				NowUtc = nowUtc,
				TodayLocal = TrainingDueDates.LocalDate(nowUtc, department),
				Reason = input.Reason,
				MemberLiveRequests = live,
				RecordedBySupervisor = e.RecordedBySupervisor
			});
			p.DocumentRequired = e.Type.RequiresDocumentation;
			if (p.Refusal == TimeOffRefusals.Blackout)
				p.BlackoutDates = e.Window.LocalDates().Where(d => blackouts.Any(b => b.Covers(d))).Distinct().OrderBy(d => d).ToList();
			if (p.Refusal != TimeOffRefusals.None)
				return e;

			e.Rostered = await RosteredAsync(input.DepartmentId, input.UserId, e.Window, department);
			p.RosteredDays = e.Rostered.Select(r => new TimeOffRosteredDay { ShiftDayId = r.ShiftDayId, ShiftName = r.ShiftName, LocalStart = r.LocalStart, LocalEnd = r.LocalEnd }).ToList();
			(p.Hours, p.ShiftDays) = TimeOffRules.MeasureHours(e.Window, e.Rostered.Select(r => (r.StartUtc, r.EndUtc)));

			if (!e.Type.ExemptFromLimits)
				await CheckSlotsAsync(input.DepartmentId, e, p);
			if (p.FullDates.Count > 0)
			{
				p.Refusal = TimeOffRefusals.SlotsFull;
				return e;
			}

			p.AutoApproves = e.RecordedBySupervisor || (TimeOffRules.AutoApproves(e.Type, e.Policy, p.Hours) && !e.Type.RequiresDocumentation);
			p.UsesApprovalChain = !p.AutoApproves && await UsesChainAsync(input.DepartmentId, e.Policy);
			return e;
		}

		public async Task<TimeOffResult> SubmitAsync(TimeOffSubmitInput input, CancellationToken cancellationToken = default)
		{
			var now = DateTime.UtcNow;
			var e = await EvaluateAsync(input, now);
			var p = e.Preview;
			if (p.Refusal != TimeOffRefusals.None)
				return new TimeOffResult { Refusal = p.Refusal, FullDates = p.FullDates };

			var acting = string.IsNullOrWhiteSpace(input.ActingUserId) ? input.UserId : input.ActingUserId;
			var request = new TimeOffRequest
			{
				DepartmentId = input.DepartmentId,
				UserId = input.UserId,
				TimeOffTypeId = e.Type.TimeOffTypeId,
				StartsOnUtc = e.Window.StartsOnUtc,
				EndsOnUtc = e.Window.EndsOnUtc,
				IsPartial = e.Window.IsPartial,
				Hours = p.Hours,
				ShiftDays = p.ShiftDays,
				State = (int)TimeOffRequestStates.Pending,
				TimeOffPolicyId = e.Policy.TimeOffPolicyId > 0 ? e.Policy.TimeOffPolicyId : (int?)null,
				ApprovalMode = (int)(p.UsesApprovalChain ? TimeOffApprovalModes.ApprovalChain : TimeOffApprovalModes.Supervisors),
				AwaitingStep = 1,
				SubmittedOn = now,
				SubmittedByUserId = acting,
				UpdatedOn = now
			};
			request = await _requests.InsertAsync(request, cancellationToken);

			var reason = Trim(input.Reason, TimeOffRequest.MaxReasonLength);
			if (reason != null)
			{
				request.Reason = reason;
				try
				{
					await ProtectRequestAsync(request, cancellationToken);
				}
				catch (TimeOffProtectedWriteException ex)
				{
					// Never stored in plaintext in a protected department: the request is taken back and the member asked to try again.
					Logging.LogException(ex, "Shifts time off: the reason could not be sealed; the request was not kept.");
					await _requests.DeleteAsync(request, CancellationToken.None);
					return TimeOffResult.Refused(TimeOffRefusals.ProtectedDataUnavailable);
				}
				await _requests.UpdateAsync(request, cancellationToken);
			}

			await AddDecisionAsync(request, e.RecordedBySupervisor ? TimeOffDecisionOutcomes.RecordedBySupervisor : TimeOffDecisionOutcomes.Submitted, acting, false, null, now, cancellationToken);

			if (p.AutoApproves)
			{
				var outside = e.RecordedBySupervisor && TimeOffAuthority.DecideRights(e.Actor, request, e.Policy, e.MemberGroupId) == TimeOffDecideRights.OutsideChain;
				TimeOffResult approved;
				try
				{
					approved = await ApproveInternalAsync(e.Context, request, e.Type, e.Policy, acting, e.RecordedBySupervisor ? TimeOffDecisionOutcomes.Approved : TimeOffDecisionOutcomes.AutoApproved,
						outside, null, publishDecided: false, requireDocument: false, cancellationToken);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					// The approval rolled back (the roster or a write failed) and the request waits for an approver instead; or it committed and
					// a step after the commit failed, and it stands: only a request still pending goes on to the approvers.
					Logging.LogException(ex, "Shifts time off: a request could not be approved at once.");
					approved = await ApprovedAfterFailureAsync(request);
				}
				if (approved.Success)
				{
					Publish(request, TimeOffWorkflowChanges.Requested, acting, e.MemberGroupId, outside, now);
					return approved;
				}
				// Slots filled between the preview and now: the request waits for an approver instead.
			}

			if (request.ApprovalMode == (int)TimeOffApprovalModes.ApprovalChain && !await SendToChainAsync(request, cancellationToken))
				request.ApprovalMode = (int)TimeOffApprovalModes.Supervisors;

			if (request.ApprovalMode == (int)TimeOffApprovalModes.Supervisors)
				await NotifyApproversAsync(e.Context, request, e.Policy, escalated: false, cancellationToken);

			Publish(request, TimeOffWorkflowChanges.Requested, acting, e.MemberGroupId, false, now);
			return TimeOffResult.Ok(Strip(request));
		}

		/// <summary>After an approval threw: Ok when it committed anyway (the stored request is approved), else NotPending (it waits for an approver).</summary>
		private async Task<TimeOffResult> ApprovedAfterFailureAsync(TimeOffRequest request)
		{
			try
			{
				var stored = await _requests.GetForDepartmentAsync(request.DepartmentId, request.TimeOffRequestId);
				if (stored != null && stored.IsApproved)
					return TimeOffResult.Ok(Strip(stored));
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: the request could not be read after a failed approval; it waits for an approver.");
			}
			return TimeOffResult.Refused(TimeOffRefusals.NotPending);
		}

		private async Task<bool> UsesChainAsync(int departmentId, TimeOffPolicy policy)
		{
			if (policy == null || policy.ApprovalMode != (int)TimeOffApprovalModes.ApprovalChain)
				return false;
			try
			{
				return await _chains.Value.IsKindAvailableAsync(departmentId, SignatureSubjectKinds.TimeOffRequestApproval)
					&& await _chains.Value.GetActiveChainAsync(departmentId, SignatureSubjectKinds.TimeOffRequestApproval) != null;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: the approval chain could not be read; the request goes to supervisors.");
				return false;
			}
		}

		private async Task<bool> SendToChainAsync(TimeOffRequest request, CancellationToken cancellationToken)
		{
			var subjectId = request.TimeOffRequestId.ToString(CultureInfo.InvariantCulture);
			ApprovalRequest accepted = null;
			try
			{
				var result = await _chains.Value.SubmitAsync(new ApprovalSubmitInput
				{
					DepartmentId = request.DepartmentId,
					Kind = SignatureSubjectKinds.TimeOffRequestApproval,
					SubjectId = subjectId,
					UserId = request.UserId,
					IsDepartmentAdmin = false,
					IpAddress = "time-off",
					UserAgent = "Resgrid.TimeOff"
				}, cancellationToken);
				if (result != null && result.Succeeded)
					accepted = result.Request;
			}
			catch (Exception ex)
			{
				// The chain may have taken the request before the failure (or the cancellation): it is looked up rather than assumed lost, and
				// the request is linked to it or it is withdrawn, with no token, so a cancelled submission never leaves the request unlinked.
				if (!(ex is OperationCanceledException))
					Logging.LogException(ex, "Shifts time off: the request could not be sent to the approval chain.");
				accepted = await RecoveredChainRequestAsync(request, subjectId);
				var linked = await LinkChainAsync(request, accepted);
				if (ex is OperationCanceledException)
					throw;
				return linked;
			}

			return await LinkChainAsync(request, accepted);
		}

		/// <summary>Links the request to the chain's request, or routes it to supervisors (withdrawing a chain request that could not be linked).</summary>
		private async Task<bool> LinkChainAsync(TimeOffRequest request, ApprovalRequest accepted)
		{
			if (accepted == null)
			{
				await _requests.SetApprovalRoutingAsync(request.DepartmentId, request.TimeOffRequestId, (int)TimeOffApprovalModes.Supervisors, null, DateTime.UtcNow, CancellationToken.None);
				return false;
			}

			try
			{
				await _requests.SetApprovalRoutingAsync(request.DepartmentId, request.TimeOffRequestId, (int)TimeOffApprovalModes.ApprovalChain, accepted.ApprovalRequestId, DateTime.UtcNow,
					CancellationToken.None);
			}
			catch (Exception ex)
			{
				// The chain holds a request the time off is not linked to: it is withdrawn so it cannot decide, and supervisors decide instead.
				Logging.LogException(ex, "Shifts time off: the approval chain request could not be linked; it is withdrawn and the request goes to supervisors.");
				try { await _chains.Value.WithdrawAsync(request.DepartmentId, accepted.ApprovalRequestId, request.UserId, true, CancellationToken.None); }
				catch (Exception withdrawEx) { Logging.LogException(withdrawEx, "Shifts time off: an unlinked approval chain request could not be withdrawn."); }
				await _requests.SetApprovalRoutingAsync(request.DepartmentId, request.TimeOffRequestId, (int)TimeOffApprovalModes.Supervisors, null, DateTime.UtcNow, CancellationToken.None);
				return false;
			}

			// Linked: the chain decides. The history entry is bookkeeping only; its failure does not send the request to supervisors as well.
			request.ApprovalRequestId = accepted.ApprovalRequestId;
			try
			{
				await AddDecisionAsync(request, TimeOffDecisionOutcomes.SentToChain, request.UserId, false, null, DateTime.UtcNow, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: the sent-to-chain history entry could not be written.");
			}
			return true;
		}

		/// <summary>
		/// The chain's pending request for the subject, if a failed submission left one and it is complete (a step row for every approver);
		/// one the submission stopped part way through is withdrawn, since an approver without a step row is never told it is their turn.
		/// Null when there is none, it is incomplete, or it cannot be read. A pending request whose completeness cannot be read is withdrawn so
		/// supervisors can decide; when that withdrawal fails too it is returned (and linked) rather than left active but unlinked.
		/// </summary>
		private async Task<ApprovalRequest> RecoveredChainRequestAsync(TimeOffRequest request, string subjectId)
		{
			ApprovalRequest pending;
			try
			{
				var status = await _chains.Value.GetSubjectStatusAsync(request.DepartmentId, SignatureSubjectKinds.TimeOffRequestApproval, subjectId, request.UserId, true);
				pending = (status?.History ?? new List<ApprovalRequest>()).FirstOrDefault(a => a != null && a.IsPending);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: the approval chain could not be read after a failed submission.");
				return null;
			}
			if (pending == null)
				return null;

			bool complete;
			try
			{
				complete = await _chains.Value.HasAllStepsAsync(request.DepartmentId, pending.ApprovalRequestId);
			}
			catch (Exception ex)
			{
				// The chain holds a request whose steps cannot be checked. Withdrawn, supervisors decide; if it cannot be withdrawn either it stays
				// the request's chain (linked), so its decision still applies rather than an active chain request nothing points at.
				Logging.LogException(ex, "Shifts time off: the recovered approval chain request could not be checked for completeness.");
				try
				{
					await _chains.Value.WithdrawAsync(request.DepartmentId, pending.ApprovalRequestId, request.UserId, true, CancellationToken.None);
					return null;
				}
				catch (Exception withdrawEx)
				{
					Logging.LogException(withdrawEx, "Shifts time off: an unchecked approval chain request could not be withdrawn; the request stays linked to it.");
					return pending;
				}
			}
			if (complete)
				return pending;

			try { await _chains.Value.WithdrawAsync(request.DepartmentId, pending.ApprovalRequestId, request.UserId, true, CancellationToken.None); }
			catch (Exception ex) { Logging.LogException(ex, "Shifts time off: an incomplete approval chain request could not be withdrawn."); }
			return null;
		}

		#endregion Submit

		#region Decide

		public async Task<TimeOffResult> DecideAsync(TimeOffDecideInput input, CancellationToken cancellationToken = default)
		{
			if (input == null || input.DepartmentId <= 0 || string.IsNullOrWhiteSpace(input.ActingUserId))
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			if (!await IsEnabledAsync(input.DepartmentId))
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);

			var request = await _requests.GetForDepartmentAsync(input.DepartmentId, input.TimeOffRequestId);
			if (request == null)
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			if (!request.IsPending)
				return TimeOffResult.Refused(TimeOffRefusals.NotPending);

			var context = await LoadContextAsync(input.DepartmentId);
			var actor = await context.ActorAsync(input.ActingUserId);
			var groupId = context.GroupOf(request.UserId);
			var policy = context.PolicyForGroup(groupId);
			if (TimeOffAuthority.IsRefusedSelfApproval(actor, request))
				return TimeOffResult.Refused(TimeOffRefusals.SelfApproval);

			var rights = TimeOffAuthority.DecideRights(actor, request, policy, groupId);
			if (rights == TimeOffDecideRights.None)
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);

			var type = await GetTypeAsync(input.DepartmentId, request.TimeOffTypeId);
			if (input.Approve && type?.RequiresDocumentation == true && !request.HasDocument)
				return TimeOffResult.Refused(TimeOffRefusals.DocumentRequired);

			var outside = rights == TimeOffDecideRights.OutsideChain;
			var note = Trim(input.Note, TimeOffDecision.MaxNoteLength);
			var result = input.Approve
				? await ApproveInternalAsync(context, request, type, policy, input.ActingUserId, TimeOffDecisionOutcomes.Approved, outside, note, true, type?.RequiresDocumentation == true,
					cancellationToken)
				: await DenyInternalAsync(context, request, input.ActingUserId, outside, note, cancellationToken);

			// An Approve Time Off holder decided a chain-routed request: the engine's request is withdrawn so the chain stops asking.
			if (result.Success && request.ApprovalRequestId.HasValue)
				await WithdrawChainAsync(request, input.ActingUserId, cancellationToken);
			return result;
		}

		/// <summary>
		/// Approves a pending request. <paramref name="requireDocument"/>: the type needs a document, checked under the state move against the
		/// completed files (a delete of the last one waits on the row, see <see cref="DeleteFileAsync"/>), so an approval never lands without one.
		/// </summary>
		private async Task<TimeOffResult> ApproveInternalAsync(TimeOffContext context, TimeOffRequest request, TimeOffType type, TimeOffPolicy policy, string actorUserId,
			TimeOffDecisionOutcomes outcome, bool outsideChain, string note, bool publishDecided, bool requireDocument, CancellationToken cancellationToken)
		{
			var now = DateTime.UtcNow;
			// Workforce Pro leave banks (SM7): a type tied to a bank that does not allow a negative balance cannot be approved past what is
			// left. Only a licensed department with leave banks on is checked; a check that cannot run is logged and does not hold the approval.
			if (_balances != null && !string.IsNullOrWhiteSpace(type?.AccrualBankTypeId))
			{
				LeaveBalanceCheckResult balance = null;
				try { balance = await _balances.Value.CheckAsync(request, type.AccrualBankTypeId, cancellationToken); }
				catch (Exception ex) when (!(ex is OperationCanceledException))
				{
					Logging.LogException(ex, "Shifts time off: the leave balance could not be checked; the approval goes on without it.");
				}
				if (balance?.Blocks == true)
					return new TimeOffResult { Refusal = TimeOffRefusals.InsufficientBalance, ShortHours = balance.ShortHours };
			}
			// Read before any write: a per-shift-day limit claims against the member's rostered shifts, and a roster that cannot be read stops
			// the approval (it throws) rather than approving without those claims.
			var rostered = ClaimsShiftDays(type, policy)
				? await RosteredAsync(request.DepartmentId, request.UserId, TimeOffRules.Of(request, context.Department), context.Department, strict: true)
				: new List<RosteredShift>();

			// The state, the slot claims, the shared leave period and the approval's history entry commit together: the sweep and a cancellation
			// never see an approval that is half written (a cancellation's state move waits on this row until the approval commits), and a
			// refusal or a failure leaves the request Pending with nothing claimed, no leave written and no approval in its history.
			TimeOffDecision decision = null;
			var refused = await InTransactionAsync(async () =>
			{
				if (!await _requests.TryMoveStateAsync(request.DepartmentId, request.TimeOffRequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Approved, actorUserId, now,
						cancellationToken))
					return TimeOffResult.Refused(TimeOffRefusals.NotPending);

				TimeOffResult refusal = null;
				if (requireDocument && !await _files.HasCompletedFileAsync(request.DepartmentId, request.TimeOffRequestId, cancellationToken))
					refusal = TimeOffResult.Refused(TimeOffRefusals.DocumentRequired);
				if (refusal == null)
				{
					var full = await ClaimSlotsAsync(context, request, type, policy, rostered, now, cancellationToken);
					if (full.Count > 0)
						refusal = new TimeOffResult { Refusal = TimeOffRefusals.SlotsFull, FullDates = full };
				}
				// No leave period can be written for someone who is no longer a current member: the approval does not complete without it.
				if (refusal == null && await _leave.SyncTimeOffAsync(request.DepartmentId, request.TimeOffRequestId, request.UserId, request.StartsOnUtc, request.EndsOnUtc,
						PausesTraining(request, type), actorUserId, cancellationToken) == null)
					refusal = TimeOffResult.Refused(TimeOffRefusals.NotAMember);
				if (refusal != null)
				{
					// Undone in the same transaction (also when it is a caller's): nothing claimed, back to Pending.
					await _slots.ReleaseAsync(request.DepartmentId, request.TimeOffRequestId, null, CancellationToken.None);
					await _requests.TryMoveStateAsync(request.DepartmentId, request.TimeOffRequestId, (int)TimeOffRequestStates.Approved, (int)TimeOffRequestStates.Pending, actorUserId, now,
						CancellationToken.None);
					return refusal;
				}

				decision = await InsertDecisionAsync(request, outcome, actorUserId, outsideChain, 0, now, cancellationToken);
				return null;
			}, cancellationToken);
			if (refused != null)
				return refused;

			request.State = (int)TimeOffRequestStates.Approved;
			request.DecidedOn = now;
			request.DecidedByUserId = actorUserId;
			request.AwaitingStep = null;
			// After the commit nothing undoes the approval: the note is sealed outside the transaction and is only lost if that fails.
			try
			{
				await KeepDecisionNoteAsync(request, decision, note, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: an approval's note could not be kept.");
			}
			if (outsideChain)
				AuditOutsideChain(request, actorUserId, outcome);

			if (!Same(actorUserId, request.UserId) && outcome != TimeOffDecisionOutcomes.AutoApproved)
				await NotifyMemberAsync(request, "TimeOff.Approved.Message", CancellationToken.None);
			if (publishDecided)
				Publish(request, TimeOffWorkflowChanges.Decided, actorUserId, context.GroupOf(request.UserId), outsideChain, now);
			return TimeOffResult.Ok(Strip(request));
		}

		private async Task<TimeOffResult> DenyInternalAsync(TimeOffContext context, TimeOffRequest request, string actorUserId, bool outsideChain, string note, CancellationToken cancellationToken)
		{
			var now = DateTime.UtcNow;
			if (!await _requests.TryMoveStateAsync(request.DepartmentId, request.TimeOffRequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Denied, actorUserId, now, cancellationToken))
				return TimeOffResult.Refused(TimeOffRefusals.NotPending);

			request.State = (int)TimeOffRequestStates.Denied;
			request.DecidedOn = now;
			request.DecidedByUserId = actorUserId;
			request.AwaitingStep = null;
			await AddDecisionAsync(request, TimeOffDecisionOutcomes.Denied, actorUserId, outsideChain, note, now, CancellationToken.None);
			if (outsideChain)
				AuditOutsideChain(request, actorUserId, TimeOffDecisionOutcomes.Denied);
			if (!Same(actorUserId, request.UserId))
				await NotifyMemberAsync(request, "TimeOff.Denied.Message", CancellationToken.None);
			Publish(request, TimeOffWorkflowChanges.Decided, actorUserId, context.GroupOf(request.UserId), outsideChain, now);
			return TimeOffResult.Ok(Strip(request));
		}

		private async Task WithdrawChainAsync(TimeOffRequest request, string actorUserId, CancellationToken cancellationToken)
		{
			try
			{
				await _chains.Value.WithdrawAsync(request.DepartmentId, request.ApprovalRequestId.Value, actorUserId, true, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: the approval chain request could not be withdrawn after a decision outside the chain.");
			}
		}

		#endregion Decide

		#region Cancel and end early

		public async Task<TimeOffResult> CancelAsync(int departmentId, int timeOffRequestId, string actingUserId, string note, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(actingUserId))
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			if (!await IsEnabledAsync(departmentId))
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);

			var request = await _requests.GetForDepartmentAsync(departmentId, timeOffRequestId);
			if (request == null)
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			// A relief day is owned by its rotation's relief ledger (Shifts → Rotations) and a bid pick's time off by its round: never changed here.
			if (request.IsOwned)
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);

			var now = DateTime.UtcNow;
			var context = await LoadContextAsync(departmentId);
			var groupId = context.GroupOf(request.UserId);
			var policy = context.PolicyForGroup(groupId);
			var trimmed = Trim(note, TimeOffDecision.MaxNoteLength);

			if (Same(actingUserId, request.UserId))
			{
				var refusal = TimeOffRules.CanMemberCancel(request, policy, now);
				if (refusal != TimeOffRefusals.None)
					return TimeOffResult.Refused(refusal);

				if (request.IsPending)
				{
					if (!await _requests.TryMoveStateAsync(departmentId, timeOffRequestId, (int)TimeOffRequestStates.Pending, (int)TimeOffRequestStates.Withdrawn, actingUserId, now, cancellationToken))
						return TimeOffResult.Refused(TimeOffRefusals.NotPending);
					request.State = (int)TimeOffRequestStates.Withdrawn;
					await AddDecisionAsync(request, TimeOffDecisionOutcomes.Withdrawn, actingUserId, false, trimmed, now, CancellationToken.None);
					if (request.ApprovalRequestId.HasValue)
					{
						try { await _chains.Value.WithdrawAsync(departmentId, request.ApprovalRequestId.Value, actingUserId, false, CancellationToken.None); }
						catch (Exception ex) { Logging.LogException(ex, "Shifts time off: the approval chain request could not be withdrawn."); }
					}
					Publish(request, TimeOffWorkflowChanges.Cancelled, actingUserId, groupId, false, now);
					return TimeOffResult.Ok(Strip(request));
				}

				return await CancelApprovedAsync(context, request, actingUserId, false, trimmed, notifyMember: false, now, cancellationToken);
			}

			var actor = await context.ActorAsync(actingUserId);
			var inPolicy = TimeOffAuthority.IsPolicyApprover(actor, policy, groupId);
			var overrides = TimeOffAuthority.CanOverride(actor, groupId);
			if (!inPolicy && !overrides)
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);
			if (!request.IsApproved)
				return TimeOffResult.Refused(TimeOffRefusals.NotPending);
			if (request.StartsOnUtc <= now)
				return TimeOffResult.Refused(TimeOffRefusals.TooLate);

			var outside = !inPolicy || request.ApprovalMode == (int)TimeOffApprovalModes.ApprovalChain;
			return await CancelApprovedAsync(context, request, actingUserId, outside, trimmed, notifyMember: true, now, cancellationToken);
		}

		private async Task<TimeOffResult> CancelApprovedAsync(TimeOffContext context, TimeOffRequest request, string actingUserId, bool outside, string note, bool notifyMember,
			DateTime now, CancellationToken cancellationToken)
		{
			// The state, the released places and the removed leave period commit together; an approval still committing holds the row, so the
			// cancellation removes the period after the approval wrote it, never before.
			var cancelled = await InTransactionAsync(async () =>
			{
				if (!await _requests.TryMoveStateAsync(request.DepartmentId, request.TimeOffRequestId, (int)TimeOffRequestStates.Approved, (int)TimeOffRequestStates.Cancelled, actingUserId, now,
						cancellationToken))
					return false;
				await _slots.ReleaseAsync(request.DepartmentId, request.TimeOffRequestId, null, cancellationToken);
				await _leave.RemoveTimeOffAsync(request.DepartmentId, request.TimeOffRequestId, actingUserId, cancellationToken);
				return true;
			}, cancellationToken);
			if (!cancelled)
				return TimeOffResult.Refused(TimeOffRefusals.NotPending);

			request.State = (int)TimeOffRequestStates.Cancelled;
			request.CancelledOn = now;
			request.CancelledByUserId = actingUserId;
			await AddDecisionAsync(request, TimeOffDecisionOutcomes.Cancelled, actingUserId, outside, note, now, CancellationToken.None);
			if (outside)
				AuditOutsideChain(request, actingUserId, TimeOffDecisionOutcomes.Cancelled);
			if (notifyMember)
				await NotifyMemberAsync(request, "TimeOff.Cancelled.Message", CancellationToken.None);
			Publish(request, TimeOffWorkflowChanges.Cancelled, actingUserId, context.GroupOf(request.UserId), outside, now);
			return TimeOffResult.Ok(Strip(request));
		}

		public async Task<TimeOffResult> EndEarlyAsync(int departmentId, int timeOffRequestId, string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(actingUserId))
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			if (!await IsEnabledAsync(departmentId))
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);

			var request = await _requests.GetForDepartmentAsync(departmentId, timeOffRequestId);
			if (request == null)
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			// A relief day is owned by its rotation's relief ledger (Shifts → Rotations) and a bid pick's time off by its round: never changed here.
			if (request.IsOwned)
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);

			var now = DateTime.UtcNow;
			if (!TimeOffRules.CanEndEarly(request, now))
				return TimeOffResult.Refused(TimeOffRefusals.NotPending);

			var context = await LoadContextAsync(departmentId);
			var groupId = context.GroupOf(request.UserId);
			var policy = context.PolicyForGroup(groupId);
			var outside = false;
			if (!Same(actingUserId, request.UserId))
			{
				var actor = await context.ActorAsync(actingUserId);
				var inPolicy = TimeOffAuthority.IsPolicyApprover(actor, policy, groupId);
				if (!inPolicy && !TimeOffAuthority.CanOverride(actor, groupId))
					return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);
				outside = !inPolicy;
			}

			var end = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute + TimeSpan.TicksPerMinute, DateTimeKind.Utc);
			if (end > request.EndsOnUtc)
				end = request.EndsOnUtc;
			var type = await GetTypeAsync(departmentId, request.TimeOffTypeId);
			var window = new TimeOffWindow { StartsOnUtc = request.StartsOnUtc, EndsOnUtc = end, IsPartial = request.IsPartial };
			var tomorrow = TrainingDueDates.LocalDate(now, context.Department).AddDays(1);
			// Places from tomorrow on go by date. Before that the shift-day places to give back start from what the approval claimed, not from
			// today's roster: a shift traded away since the approval is no longer rostered but still holds its place.
			var claimedShiftDays = ((await _slots.GetForRequestAsync(departmentId, timeOffRequestId)) ?? new List<TimeOffSlotClaim>())
				.Where(c => c.SlotDate.Date < tomorrow)
				.Select(c => TimeOffRules.TryParseShiftDayScope(c.ScopeKey, out var shiftDayId) ? shiftDayId : 0)
				.Where(id => id > 0).Distinct().ToList();
			// The roster decides which of those places stay, so a roster that cannot be read stops the edit.
			var rostered = await RosteredAsync(departmentId, request.UserId, TimeOffRules.Of(request, context.Department), context.Department,
				strict: ClaimsShiftDays(type, policy) || claimedShiftDays.Count > 0);
			var (hours, shiftDays) = TimeOffRules.MeasureHours(window, rostered.Select(r => (r.StartUtc, r.EndUtc)));
			// A claimed shift day keeps its place only while the member is still rostered on it and the shortened leave still reaches the shift.
			var stillCovered = rostered.Where(r => TimeOffRules.Overlaps(r.StartUtc, r.EndUtc, request.StartsOnUtc, end)).Select(r => r.ShiftDayId).ToHashSet();
			var droppedShiftDays = claimedShiftDays.Where(id => !stillCovered.Contains(id)).ToList();

			// The new end (only ever earlier: a stale read cannot lengthen it again), the released places and the leave period commit together.
			var moved = await InTransactionAsync(async () =>
			{
				if (!await _requests.SetApprovedEndAsync(departmentId, timeOffRequestId, end, hours, shiftDays, now, cancellationToken))
					return false;
				await _slots.ReleaseAsync(departmentId, timeOffRequestId, tomorrow, cancellationToken);
				if (droppedShiftDays.Count > 0)
					await _slots.ReleaseShiftDaysAsync(departmentId, timeOffRequestId, droppedShiftDays, cancellationToken);
				// Null only for someone no longer a current member: they are not rostered, so their period is left as it is.
				if (await _leave.SyncTimeOffAsync(departmentId, timeOffRequestId, request.UserId, request.StartsOnUtc, end, PausesTraining(request, type), actingUserId,
						cancellationToken) == null)
					Logging.LogInfo($"Shifts time off: request {timeOffRequestId} ended early for someone no longer a member; the leave record was left as it was.");
				return true;
			}, cancellationToken);
			if (!moved)
				return TimeOffResult.Refused(TimeOffRefusals.NotPending);

			request.EndsOnUtc = end;
			request.Hours = hours;
			request.ShiftDays = shiftDays;
			await AddDecisionAsync(request, TimeOffDecisionOutcomes.Edited, actingUserId, outside, null, now, CancellationToken.None);
			if (outside)
				AuditOutsideChain(request, actingUserId, TimeOffDecisionOutcomes.Edited);
			Publish(request, TimeOffWorkflowChanges.Cancelled, actingUserId, groupId, outside, now);
			return TimeOffResult.Ok(Strip(request));
		}

		#endregion Cancel and end early

		#region Reads

		public async Task<TimeOffRequest> GetRequestAsync(int departmentId, int timeOffRequestId) =>
			departmentId <= 0 ? null : Strip(await _requests.GetForDepartmentAsync(departmentId, timeOffRequestId));

		public async Task<TimeOffRequestView> GetRequestViewAsync(int departmentId, int timeOffRequestId, string viewerUserId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(viewerUserId) || !await IsEnabledAsync(departmentId))
				return null;
			var request = await _requests.GetForDepartmentAsync(departmentId, timeOffRequestId);
			return request == null ? null : await BuildViewAsync(departmentId, request, viewerUserId);
		}

		public async Task<TimeOffRequestView> GetMemberExportViewAsync(int departmentId, int timeOffRequestId, string userId)
		{
			// No feature gate: the export covers what the department holds. Only the member's own request, through the same view (and redaction).
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return null;
			var request = await _requests.GetForDepartmentAsync(departmentId, timeOffRequestId);
			return request == null || !Same(request.UserId, userId) ? null : await BuildViewAsync(departmentId, request, userId);
		}

		private async Task<TimeOffRequestView> BuildViewAsync(int departmentId, TimeOffRequest request, string viewerUserId)
		{
			var timeOffRequestId = request.TimeOffRequestId;
			var now = DateTime.UtcNow;
			var context = await LoadContextAsync(departmentId);
			var viewer = await context.ActorAsync(viewerUserId);
			var groupId = context.GroupOf(request.UserId);
			var policy = context.PolicyForGroup(groupId);
			if (!TimeOffAuthority.SeesDetails(viewer, request, policy, groupId))
				return null;

			var isMember = Same(viewerUserId, request.UserId);
			var names = await NamesAsync(departmentId);
			var view = new TimeOffRequestView
			{
				Request = Copy(request),
				MemberName = NameOf(names, request.UserId),
				SeesDetails = true,
				Type = await GetTypeAsync(departmentId, request.TimeOffTypeId),
				ApprovalRequestId = request.ApprovalRequestId
			};

			var revealed = Copy(request);
			await RevealAsync(departmentId, new List<TimeOffRequest> { revealed }, r => r.TimeOffRequestId.ToString(CultureInfo.InvariantCulture), TimeOffProtectedFields.Requests);
			view.Reason = revealed.Reason;
			view.Request.Reason = null;

			if (request.IsPending)
			{
				var rights = TimeOffAuthority.IsRefusedSelfApproval(viewer, request) ? TimeOffDecideRights.None : TimeOffAuthority.DecideRights(viewer, request, policy, groupId);
				view.CanApprove = rights != TimeOffDecideRights.None;
				view.DecidesOutsideChain = rights == TimeOffDecideRights.OutsideChain;
				view.CanWithdraw = isMember;
			}
			else if (request.IsApproved)
			{
				var approver = !isMember && (TimeOffAuthority.IsPolicyApprover(viewer, policy, groupId) || TimeOffAuthority.CanOverride(viewer, groupId));
				view.CanCancel = isMember ? TimeOffRules.CanMemberCancel(request, policy, now) == TimeOffRefusals.None : approver && !request.IsOwned && request.StartsOnUtc > now;
				view.CanEndEarly = (isMember || approver) && TimeOffRules.CanEndEarly(request, now);
			}
			view.CanAttach = request.IsLive && !request.IsOwned;

			var decisions = await _decisions.GetForRequestAsync(departmentId, timeOffRequestId) ?? new List<TimeOffDecision>();
			await RevealAsync(departmentId, decisions, d => d.TimeOffDecisionId.ToString(CultureInfo.InvariantCulture), TimeOffProtectedFields.Decisions);
			view.History = decisions.Select(d => new TimeOffDecisionView { Decision = d, ActorName = NameOf(names, d.ActorUserId) }).ToList();

			var files = await _files.GetHeadersForRequestAsync(departmentId, timeOffRequestId) ?? new List<TimeOffRequestFile>();
			await RevealAsync(departmentId, files, f => f.TimeOffRequestFileId.ToString(CultureInfo.InvariantCulture),
				TimeOffProtectedFields.Files.Where(a => a.Key.EndsWith(".filename", StringComparison.OrdinalIgnoreCase)).ToDictionary(a => a.Key, a => a.Value, StringComparer.OrdinalIgnoreCase));
			view.Files = files;
			return view;
		}

		public async Task<List<TimeOffRequest>> GetMemberRequestsAsync(int departmentId, string userId, DateTime fromUtc, DateTime toUtc)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || toUtc <= fromUtc)
				return new List<TimeOffRequest>();
			return ((await _requests.GetForMemberAsync(departmentId, userId, fromUtc, toUtc)) ?? new List<TimeOffRequest>()).Select(Strip).ToList();
		}

		public async Task<List<TimeOffRequest>> GetApprovalQueueAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return new List<TimeOffRequest>();
			var pending = await _requests.GetPendingAsync(departmentId) ?? new List<TimeOffRequest>();
			if (pending.Count == 0)
				return pending;

			var context = await LoadContextAsync(departmentId);
			var actor = await context.ActorAsync(userId);
			return pending.Where(r =>
			{
				var groupId = context.GroupOf(r.UserId);
				return !TimeOffAuthority.IsRefusedSelfApproval(actor, r) && TimeOffAuthority.DecideRights(actor, r, context.PolicyForGroup(groupId), groupId) != TimeOffDecideRights.None;
			}).Select(Strip).ToList();
		}

		public async Task<List<TimeOffRequest>> GetApprovedInRangeAsync(int departmentId, DateTime fromUtc, DateTime toUtc, string userId = null)
		{
			if (departmentId <= 0 || toUtc <= fromUtc)
				return new List<TimeOffRequest>();
			return ((await _requests.GetOverlappingAsync(departmentId, fromUtc, toUtc, new[] { (int)TimeOffRequestStates.Approved }, userId)) ?? new List<TimeOffRequest>())
				.Select(Strip).ToList();
		}

		public async Task<List<TimeOffOffEntry>> GetEmployeesOffAsync(int departmentId, string viewerUserId, DateTime fromLocalDate, DateTime toLocalDate)
		{
			var entries = new List<TimeOffOffEntry>();
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(viewerUserId) || toLocalDate.Date < fromLocalDate.Date || !await IsEnabledAsync(departmentId))
				return entries;
			if ((toLocalDate.Date - fromLocalDate.Date).TotalDays >= TimeOffRules.MaxRangeDays)
				toLocalDate = fromLocalDate.Date.AddDays(TimeOffRules.MaxRangeDays - 1);

			var context = await LoadContextAsync(departmentId);
			var viewer = await context.ActorAsync(viewerUserId);
			if (string.IsNullOrWhiteSpace(viewer.UserId) || (await _departments.GetDepartmentMemberAsync(viewerUserId, departmentId, false)) is not DepartmentMember member
				|| !DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
				return entries;

			var window = TimeOffRules.WholeDays(fromLocalDate, toLocalDate, context.Department);
			if (window == null)
				return entries;
			var rows = await _requests.GetOverlappingAsync(departmentId, window.StartsOnUtc, window.EndsOnUtc, LiveStates) ?? new List<TimeOffRequest>();
			if (rows.Count == 0)
				return entries;
			// The View Users permission (group only) limits whose names appear, as it does on the personnel pages. The member's own rows and
			// the members someone approves for always show.
			var viewable = await _authorization.Value.GetViewablePersonIdsAsync(viewerUserId, rows.Select(r => r.UserId).Where(id => id != null).Distinct(),
				departmentId) ?? new HashSet<string>();
			var names = await NamesAsync(departmentId);
			var types = (await GetTypesAsync(departmentId, true)).ToDictionary(t => t.TimeOffTypeId);
			var groups = ((await _groups.GetAllGroupsForDepartmentUnlimitedThinAsync(departmentId)) ?? new List<DepartmentGroup>()).ToDictionary(g => g.DepartmentGroupId, g => g.Name);
			foreach (var r in rows)
			{
				var groupId = context.GroupOf(r.UserId);
				var sees = TimeOffAuthority.SeesDetails(viewer, r, context.PolicyForGroup(groupId), groupId);
				if (r.IsPending && !sees)
					continue;
				if (!sees && !viewable.Contains(r.UserId ?? string.Empty))
					continue;
				var w = TimeOffRules.Of(r, context.Department);
				types.TryGetValue(r.TimeOffTypeId, out var type);
				entries.Add(new TimeOffOffEntry
				{
					TimeOffRequestId = r.TimeOffRequestId,
					UserId = r.UserId,
					MemberName = NameOf(names, r.UserId),
					GroupId = groupId,
					GroupName = groupId.HasValue && groups.TryGetValue(groupId.Value, out var name) ? name : null,
					StartsOnUtc = r.StartsOnUtc,
					EndsOnUtc = r.EndsOnUtc,
					FirstLocalDate = w.FirstLocalDate,
					LastLocalDate = w.LastLocalDate,
					IsPartial = r.IsPartial,
					State = r.State,
					TypeName = sees ? type?.Name : null,
					TypeColor = sees ? type?.Color : null
				});
			}

			return entries.OrderBy(x => x.StartsOnUtc).ThenBy(x => x.MemberName, StringComparer.OrdinalIgnoreCase).ToList();
		}

		#endregion Reads

		#region Files

		public async Task<TimeOffResult> AttachFileAsync(int departmentId, int timeOffRequestId, string actingUserId, string fileName, string contentType, byte[] data,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(actingUserId) || data == null || data.Length == 0 || string.IsNullOrWhiteSpace(fileName))
				return TimeOffResult.Refused(TimeOffRefusals.InvalidRequest);
			if (data.Length > TimeOffRequestFile.MaxBytes)
				return TimeOffResult.Refused(TimeOffRefusals.TooLong);
			if (!await IsEnabledAsync(departmentId))
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);

			var request = await _requests.GetForDepartmentAsync(departmentId, timeOffRequestId);
			if (request == null || !request.IsLive)
				return TimeOffResult.Refused(request == null ? TimeOffRefusals.InvalidRequest : TimeOffRefusals.NotPending);
			if (request.IsOwned)
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);
			if (!await SeesDetailsAsync(departmentId, request, actingUserId))
				return TimeOffResult.Refused(TimeOffRefusals.NotAllowed);

			var now = DateTime.UtcNow;
			var file = await _files.InsertAsync(new TimeOffRequestFile
			{
				DepartmentId = departmentId,
				TimeOffRequestId = timeOffRequestId,
				ContentType = Trim(contentType, 200) ?? "application/octet-stream",
				Size = data.Length,
				UploadedByUserId = actingUserId,
				UploadedOn = now
			}, cancellationToken);
			file.FileName = Trim(System.IO.Path.GetFileName(fileName), 255);
			file.Content = Convert.ToBase64String(data);
			try
			{
				await ProtectAsync(departmentId, file, null, file.TimeOffRequestFileId.ToString(CultureInfo.InvariantCulture), TimeOffProtectedFields.Files,
					() => { file.IsProtected = true; file.ProtectedCatalogVersion = Math.Max(file.ProtectedCatalogVersion, TimeOffProtectedFields.CatalogVersion); }, cancellationToken);
			}
			catch (TimeOffProtectedWriteException ex)
			{
				Logging.LogException(ex, "Shifts time off: a document could not be sealed; it was not kept.");
				await _files.DeleteForDepartmentAsync(departmentId, file.TimeOffRequestFileId, CancellationToken.None);
				// The flag follows the completed files that are left (a delete that ran meanwhile set it while this upload was in flight).
				await _requests.RefreshHasDocumentAsync(departmentId, timeOffRequestId, DateTime.UtcNow, CancellationToken.None);
				return TimeOffResult.Refused(TimeOffRefusals.ProtectedDataUnavailable);
			}
			await _files.UpdateAsync(file, cancellationToken);
			await _requests.SetHasDocumentAsync(departmentId, timeOffRequestId, true, now, cancellationToken);
			request.HasDocument = true;
			return TimeOffResult.Ok(Strip(request));
		}

		public async Task<(TimeOffRequestFile File, byte[] Data)> GetFileAsync(int departmentId, int timeOffRequestFileId, string viewerUserId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(viewerUserId) || !await IsEnabledAsync(departmentId))
				return (null, null);
			var file = await _files.GetForDepartmentAsync(departmentId, timeOffRequestFileId);
			if (file == null)
				return (null, null);
			var request = await _requests.GetForDepartmentAsync(departmentId, file.TimeOffRequestId);
			if (request == null || !await SeesDetailsAsync(departmentId, request, viewerUserId))
				return (null, null);

			var rows = new List<TimeOffRequestFile> { file };
			if (await RevealAsync(departmentId, rows, f => f.TimeOffRequestFileId.ToString(CultureInfo.InvariantCulture), TimeOffProtectedFields.Files))
				return (null, null);
			try
			{
				var data = Convert.FromBase64String(file.Content ?? string.Empty);
				file.Content = null;
				return (file, data);
			}
			catch (FormatException)
			{
				return (null, null);
			}
		}

		public async Task<bool> DeleteFileAsync(int departmentId, int timeOffRequestFileId, string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(actingUserId) || !await IsEnabledAsync(departmentId))
				return false;
			var file = await _files.GetForDepartmentAsync(departmentId, timeOffRequestFileId);
			if (file == null)
				return false;
			var request = await _requests.GetForDepartmentAsync(departmentId, file.TimeOffRequestId);
			if (request == null || !request.IsPending || !await SeesDetailsAsync(departmentId, request, actingUserId))
				return false;
			// Under the pending request's row: an approval that checks for a document either committed first (the request is no longer
			// pending, so its document stays) or runs after this delete and sees the files left.
			return await InTransactionAsync(async () =>
			{
				var now = DateTime.UtcNow;
				if (!await _requests.LockPendingAsync(departmentId, request.TimeOffRequestId, now, cancellationToken))
					return false;
				if (!await _files.DeleteForDepartmentAsync(departmentId, timeOffRequestFileId, cancellationToken))
					return false;
				// Set from the completed files the request has at the moment of the update, not from an earlier read: an upload meanwhile keeps it true.
				await _requests.RefreshHasDocumentAsync(departmentId, request.TimeOffRequestId, now, cancellationToken);
				return true;
			}, cancellationToken);
		}

		private async Task<bool> SeesDetailsAsync(int departmentId, TimeOffRequest request, string userId)
		{
			if (Same(userId, request.UserId))
				return true;
			var context = await LoadContextAsync(departmentId);
			var groupId = context.GroupOf(request.UserId);
			return TimeOffAuthority.SeesDetails(await context.ActorAsync(userId), request, context.PolicyForGroup(groupId), groupId);
		}

		#endregion Files

		#region Shared

		/// <summary>
		/// The member's rostered shift days that overlap the window (standing roster, signups, trades; not pending signups). A roster that cannot
		/// be read is empty (hours then use the window's length) unless <paramref name="strict"/>: slot claims need it, so it throws then.
		/// </summary>
		private async Task<List<RosteredShift>> RosteredAsync(int departmentId, string userId, TimeOffWindow window, Department department, bool strict = false)
		{
			var result = new List<RosteredShift>();
			if (window == null || department == null)
				return result;
			try
			{
				// Every shift day running at some moment of the window, from the schedule's own look-back: a long shift that began days
				// before the window (a 96-hour shift from Monday under a Wednesday request) is found too; the exact overlap is checked below.
				var schedules = await _shifts.GetShiftDaySchedulesOverlappingAsync(departmentId, window.StartsOnUtc, window.EndsOnUtc) ?? new List<ShiftDaySchedule>();
				foreach (var s in schedules)
				{
					if (s?.Day == null || s.Roster == null || !s.Roster.Any(r => Same(r.UserId, userId) && !r.ApprovalPending))
						continue;
					var localStart = DateTime.SpecifyKind(s.Day.Start, DateTimeKind.Unspecified);
					var localEnd = DateTime.SpecifyKind(s.Day.End, DateTimeKind.Unspecified);
					var startUtc = DateTime.SpecifyKind(localStart.DepartmentLocalToUtc(department), DateTimeKind.Utc);
					var endUtc = DateTime.SpecifyKind(localEnd.DepartmentLocalToUtc(department), DateTimeKind.Utc);
					if (!TimeOffRules.Overlaps(startUtc, endUtc, window.StartsOnUtc, window.EndsOnUtc))
						continue;
					result.Add(new RosteredShift(s.Day.ShiftDayId, localStart.Date, startUtc, endUtc, s.Shift?.Name ?? s.Day.Shift?.Name, localStart, localEnd));
				}
			}
			catch (Exception ex) when (!strict && !(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts time off: the member's rostered shifts could not be read; hours use the window's length.");
			}

			return result.GroupBy(r => r.ShiftDayId).Select(g => g.First()).OrderBy(r => r.StartUtc).ToList();
		}

		/// <summary>The approval claims per-shift-day places (and so needs the member's roster).</summary>
		private static bool ClaimsShiftDays(TimeOffType type, TimeOffPolicy policy) =>
			type != null && !type.ExemptFromLimits && policy?.MaxOffPerShiftDay is int perShiftDay && perShiftDay > 0;

		/// <summary>Training pauses only for whole days of a pausing type.</summary>
		private static bool PausesTraining(TimeOffRequest request, TimeOffType type) => type?.PausesTraining == true && !request.IsPartial;

		private async Task CheckSlotsAsync(int departmentId, Evaluation e, TimeOffPreview p)
		{
			var places = new Dictionary<DateTime, int>();
			void Note(DateTime date, int left)
			{
				if (left <= 0)
				{
					if (!p.FullDates.Contains(date.Date))
						p.FullDates.Add(date.Date);
				}
				places[date.Date] = places.TryGetValue(date.Date, out var existing) ? Math.Min(existing, left) : left;
			}

			if (e.Policy.MaxOffPerDay is int perDay && perDay > 0)
			{
				var taken = await _slots.CountAsync(departmentId, TimeOffRules.DayScope(e.Policy.DepartmentGroupId), e.Window.FirstLocalDate, e.Window.LastLocalDate);
				foreach (var date in e.Window.LocalDates())
					Note(date, perDay - (taken.TryGetValue(date, out var t) ? t : 0));
			}

			if (e.Policy.MaxOffPerShiftDay is int perShiftDay && perShiftDay > 0)
			{
				foreach (var day in e.Rostered)
				{
					var taken = await _slots.CountAsync(departmentId, TimeOffRules.ShiftDayScope(day.ShiftDayId, e.Policy.DepartmentGroupId), day.LocalDate, day.LocalDate);
					Note(day.LocalDate, perShiftDay - (taken.TryGetValue(day.LocalDate, out var t) ? t : 0));
				}
			}

			p.PlacesLeft = places.Where(x => x.Value > 0).ToDictionary(x => x.Key, x => x.Value);
			p.FullDates.Sort();
		}

		/// <summary>
		/// Claims every place the approval needs (per-shift-day places on <paramref name="rostered"/>, read before the transaction); returns the
		/// dates that were full (nothing is kept then: the caller releases).
		/// </summary>
		private async Task<List<DateTime>> ClaimSlotsAsync(TimeOffContext context, TimeOffRequest request, TimeOffType type, TimeOffPolicy policy,
			IReadOnlyList<RosteredShift> rostered, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var full = new List<DateTime>();
			if (type == null || type.ExemptFromLimits || policy == null)
				return full;

			var window = TimeOffRules.Of(request, context.Department);
			if (policy.MaxOffPerDay is int perDay && perDay > 0)
			{
				foreach (var date in window.LocalDates())
					if (!await _slots.TryClaimAsync(request.DepartmentId, request.TimeOffRequestId, TimeOffRules.DayScope(policy.DepartmentGroupId), date, perDay, nowUtc, cancellationToken))
						full.Add(date);
			}

			if (policy.MaxOffPerShiftDay is int perShiftDay && perShiftDay > 0)
			{
				foreach (var day in rostered ?? new List<RosteredShift>())
					if (!await _slots.TryClaimAsync(request.DepartmentId, request.TimeOffRequestId, TimeOffRules.ShiftDayScope(day.ShiftDayId, policy.DepartmentGroupId), day.LocalDate, perShiftDay, nowUtc, cancellationToken)
						&& !full.Contains(day.LocalDate))
						full.Add(day.LocalDate);
			}

			full.Sort();
			return full;
		}

		private async Task AddDecisionAsync(TimeOffRequest request, TimeOffDecisionOutcomes outcome, string actorUserId, bool outsideChain, string note, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			var decision = await InsertDecisionAsync(request, outcome, actorUserId, outsideChain, request.AwaitingStep ?? 0, nowUtc, cancellationToken);
			await KeepDecisionNoteAsync(request, decision, note, cancellationToken);
		}

		/// <summary>The history entry without its note (the note is sealed separately, <see cref="KeepDecisionNoteAsync"/>).</summary>
		private Task<TimeOffDecision> InsertDecisionAsync(TimeOffRequest request, TimeOffDecisionOutcomes outcome, string actorUserId, bool outsideChain, int step, DateTime nowUtc,
			CancellationToken cancellationToken) =>
			_decisions.InsertAsync(new TimeOffDecision
			{
				DepartmentId = request.DepartmentId,
				TimeOffRequestId = request.TimeOffRequestId,
				Step = step,
				ActorUserId = actorUserId,
				Outcome = (int)outcome,
				OutsideChain = outsideChain,
				OccurredOn = nowUtc
			}, cancellationToken);

		/// <summary>Seals and stores a decision's note (ADP); a note that cannot be sealed is not kept rather than stored in plaintext.</summary>
		private async Task KeepDecisionNoteAsync(TimeOffRequest request, TimeOffDecision decision, string note, CancellationToken cancellationToken)
		{
			if (note == null || decision == null)
				return;

			decision.Note = note;
			try
			{
				await ProtectAsync(request.DepartmentId, decision, null, decision.TimeOffDecisionId.ToString(CultureInfo.InvariantCulture), TimeOffProtectedFields.Decisions,
					() => { decision.IsProtected = true; decision.ProtectedCatalogVersion = Math.Max(decision.ProtectedCatalogVersion, TimeOffProtectedFields.CatalogVersion); }, cancellationToken);
			}
			catch (TimeOffProtectedWriteException ex)
			{
				// The decision stands; its note is not kept rather than stored in plaintext.
				Logging.LogException(ex, "Shifts time off: a decision note could not be sealed and was not kept.");
				return;
			}
			await _decisions.UpdateAsync(decision, cancellationToken);
		}

		private Task ProtectRequestAsync(TimeOffRequest request, CancellationToken cancellationToken) =>
			ProtectAsync(request.DepartmentId, request, null, request.TimeOffRequestId.ToString(CultureInfo.InvariantCulture), TimeOffProtectedFields.Requests,
				() => { request.IsProtected = true; request.ProtectedCatalogVersion = Math.Max(request.ProtectedCatalogVersion, TimeOffProtectedFields.CatalogVersion); }, cancellationToken);

		private void Publish(TimeOffRequest request, TimeOffWorkflowChanges change, string actorUserId, int? groupId, bool outsideChain, DateTime nowUtc)
		{
			try
			{
				ContentWorkflowContext.Publish(_events, new TimeOffWorkflowEvent
				{
					DepartmentId = request.DepartmentId,
					Change = change,
					TimeOffRequestId = request.TimeOffRequestId,
					UserId = request.UserId,
					ActorUserId = actorUserId ?? string.Empty,
					State = ((TimeOffRequestStates)request.State).ToString(),
					StartsOnUtc = request.StartsOnUtc,
					EndsOnUtc = request.EndsOnUtc,
					IsPartial = request.IsPartial,
					Hours = request.Hours,
					ShiftDays = request.ShiftDays,
					GroupId = groupId ?? 0,
					OutsideChain = outsideChain,
					OccurredOn = nowUtc
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: the workflow event could not be raised.");
			}
		}

		/// <summary>Ids, states and dates only (never the reason or a note).</summary>
		private void AuditOutsideChain(TimeOffRequest request, string actorUserId, TimeOffDecisionOutcomes outcome)
		{
			var record = Newtonsoft.Json.JsonConvert.SerializeObject(new
			{
				request.TimeOffRequestId,
				request.UserId,
				request.TimeOffTypeId,
				request.StartsOnUtc,
				request.EndsOnUtc,
				request.IsPartial,
				request.Hours,
				State = ((TimeOffRequestStates)request.State).ToString(),
				Outcome = outcome.ToString(),
				request.ApprovalMode,
				request.ApprovalRequestId,
				SelfDecision = Same(actorUserId, request.UserId)
			});
			Audit(request.DepartmentId, actorUserId, AuditLogTypes.TimeOffDecidedOutsideChain, null, record);
		}

		private async Task<List<PersonName>> NamesAsync(int departmentId) => await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>();

		private static string NameOf(List<PersonName> names, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return null;
			var name = names?.FirstOrDefault(n => Same(n.UserId, userId))?.Name?.Trim();
			return string.IsNullOrWhiteSpace(name) ? null : name;
		}

		/// <summary>A copy without the private reason (lists, results and every reader that is not the detail view).</summary>
		private static TimeOffRequest Strip(TimeOffRequest request)
		{
			if (request == null)
				return null;
			var copy = Copy(request);
			copy.Reason = null;
			return copy;
		}

		private static TimeOffRequest Copy(TimeOffRequest r) =>
			Newtonsoft.Json.JsonConvert.DeserializeObject<TimeOffRequest>(Newtonsoft.Json.JsonConvert.SerializeObject(r),
				new Newtonsoft.Json.JsonSerializerSettings { DateTimeZoneHandling = Newtonsoft.Json.DateTimeZoneHandling.RoundtripKind });

		#endregion Shared
	}
}
