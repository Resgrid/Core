using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Events;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services.Approvals;

namespace Resgrid.Services
{
	/// <summary>
	/// Timecard approval through the approvals engine (shifts plan §12.4 rule 5, SignatureSubjectKinds.TimecardApproval). When the department
	/// has an active approval chain for timecards, a member's submitted card goes to the chain and the chain decides it: approvers here may
	/// still return a card, but not approve it directly, and nobody edits a card the chain holds. The chain inherits role and group-admin
	/// approvers, escalation, delegation, self-approval control and the L2 signature. The approval content is the card's hours and lines
	/// (never money) plus when it was submitted, so each submission is its own request and a changed card cannot be approved on an old one.
	/// A chain decision the card could not take (a blocking finding, a change, an approver with lines on it) is recorded on the approval; the
	/// pay sweep applies a decision again and re-sends a card whose submission did not reach the chain.
	/// </summary>
	public sealed partial class WorkforcePayService
	{
		private const int ChainSweepTake = 50;

		/// <summary>Whether timecards go to the department's approval chain now: the kind is available and a chain for it is active. Fails open to
		/// direct approval (false) when the chain cannot be read. Never call inside a pay transaction (it reads through the approvals engine).</summary>
		private async Task<bool> UsesChainAsync(int departmentId)
		{
			if (_approvals == null) return false;
			try
			{
				return await _approvals.Value.IsKindAvailableAsync(departmentId, SignatureSubjectKinds.TimecardApproval)
					&& await _approvals.Value.GetActiveChainAsync(departmentId, SignatureSubjectKinds.TimecardApproval) != null;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Workforce Pro: the timecard approval chain could not be read; approvers decide directly.");
				return false;
			}
		}

		/// <summary>A card the chain holds: submitted and linked to a chain request.</summary>
		private static bool HeldByChain(WorkforceTimecard card) => card.State == (int)TimecardStates.Submitted && card.ApprovalRequestId.HasValue;

		private static void RequireNotHeldByChain(WorkforceTimecard card)
		{
			if (HeldByChain(card)) throw Fail(409, "ApprovalChainDecides");
		}

		/// <summary>The approved content: who, which period and rule set version, when it was submitted, and its hours and lines without money.</summary>
		public static string TimecardApprovalHash(WorkforceTimecard card)
		{
			var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
			foreach (var line in lines) { line.Paid = null; line.HoursType = null; }
			return ApprovalDocuments.Hash(new
			{
				kind = "timecard/1", id = card.Id, userId = card.UserId?.ToLowerInvariant(), start = ApprovalDocuments.Date(card.PeriodStart), end = ApprovalDocuments.Date(card.PeriodEnd),
				card.RuleSetId, card.RuleSetVersion, submitted = ApprovalDocuments.Date(card.SubmittedOn), total = ApprovalDocuments.Money(card.TotalHours),
				regular = ApprovalDocuments.Money(card.RegularHours), overtime = ApprovalDocuments.Money(card.OvertimeHours), doubleTime = ApprovalDocuments.Money(card.DoubleTimeHours),
				leave = ApprovalDocuments.Money(card.LeaveHours), other = ApprovalDocuments.Money(card.OtherHours), compEarned = ApprovalDocuments.Money(card.CompEarnedHours),
				compElection = ApprovalDocuments.Money(card.CompElectionHours), lines
			});
		}

		public async Task<bool> IsTimecardApprovalAvailableAsync(int departmentId)
		{
			if (departmentId <= 0) return false;
			var access = await WorkforceProAsync(departmentId);
			return access.Offered && access.Licensed && await FlagAsync(FeatureFlagKeys.WorkforceTimecards, departmentId);
		}

		public async Task<ApprovalSubjectInfo> DescribeTimecardForApprovalAsync(int departmentId, string timecardId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(timecardId)) return null;
			var card = await _rows.GetAsync<WorkforceTimecard>(departmentId, timecardId.Trim());
			if (card == null || card.DepartmentId != departmentId) return null;
			return await DescribeAsync(card, await NamesAsync(departmentId));
		}

		public async Task<List<ApprovalSubjectInfo>> GetTimecardApprovalCandidatesAsync(int departmentId, int take)
		{
			var result = new List<ApprovalSubjectInfo>();
			if (departmentId <= 0 || take <= 0) return result;
			var cards = (await _rows.ListAsync<WorkforceTimecard>(departmentId, new { State = (int)TimecardStates.Submitted }, 0, 500, true))
				.Where(c => !c.ApprovalRequestId.HasValue).OrderByDescending(c => c.SubmittedOn ?? c.UpdatedOn).Take(Math.Min(take, 200)).ToList();
			if (cards.Count == 0) return result;
			var names = await NamesAsync(departmentId);
			foreach (var card in cards)
				result.Add(await DescribeAsync(card, names));
			return result;
		}

		private async Task<ApprovalSubjectInfo> DescribeAsync(WorkforceTimecard card, Dictionary<string, string> names)
		{
			var member = NameOf(names, card.UserId) ?? "A member";
			var period = card.PeriodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " to " + card.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
			var groupId = await GroupIdOfAsync(card.DepartmentId, card.UserId);
			string Hours(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
			return new ApprovalSubjectInfo
			{
				Kind = SignatureSubjectKinds.TimecardApproval,
				SubjectId = card.Id,
				Title = ("Timecard: " + member + " " + period).Trim(),
				ContentSha256 = TimecardApprovalHash(card),
				// One revision per submission: a finding override on the submitted card does not stop the chain; a change to its hours does (the hash).
				RevisionId = (card.SubmittedOn ?? card.CreatedOn).Ticks.ToString(CultureInfo.InvariantCulture),
				OwnerUserId = card.UserId,
				GroupId = groupId > 0 ? groupId : (int?)null,
				Submittable = card.State == (int)TimecardStates.Submitted,
				// Hours only. Resgrid calculates; the department confirms.
				DocumentHtml = ApprovalDocuments.Build("Timecard", new[]
				{
					("Member", member), ("Pay period", period), ("Submitted", card.SubmittedOn?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC"),
					("Total hours", Hours(card.TotalHours)), ("Regular hours", Hours(card.RegularHours)), ("Overtime hours", Hours(card.OvertimeHours)),
					("Double time hours", Hours(card.DoubleTimeHours)), ("Leave hours", Hours(card.LeaveHours)), ("Other hours", Hours(card.OtherHours)),
					("Comp time earned", Hours(card.CompEarnedHours)), ("Findings", card.FindingCount.ToString(CultureInfo.InvariantCulture)),
					("Findings blocking approval", card.BlockingCount.ToString(CultureInfo.InvariantCulture))
				})
			};
		}

		private async Task<WorkforceTimecard> ChainCardAsync(ApprovalRequest approval)
		{
			if (approval == null || approval.SubjectKind != (int)SignatureSubjectKinds.TimecardApproval || string.IsNullOrWhiteSpace(approval.SubjectId)) return null;
			var card = await _rows.GetAsync<WorkforceTimecard>(approval.DepartmentId, approval.SubjectId.Trim());
			return card != null && card.DepartmentId == approval.DepartmentId ? card : null;
		}

		/// <summary>The acting context of a chain decision: the deciding approver, no grant (the card's events are sealed through the workload lane).</summary>
		private async Task<Ctx> ChainCtxAsync(int departmentId, string userId)
		{
			var access = await WorkforceProAsync(departmentId);
			if (!access.Licensed) throw new InvalidOperationException("The timecard cannot be decided: Workforce Pro is not licensed for the department.");
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false) ?? throw new InvalidOperationException("The department was not found.");
			return new Ctx
			{
				Actor = new WorkforcePayActor { DepartmentId = departmentId, UserId = string.IsNullOrWhiteSpace(userId) ? SystemUserId : userId, IpAddress = "approval-chain", UserAgent = "Resgrid.Approvals" },
				Access = access, Department = department
			};
		}

		public async Task OnTimecardChainApprovedAsync(ApprovalRequest approval, string approverUserId, CancellationToken cancellationToken = default)
		{
			var card = await ChainCardAsync(approval);
			if (card == null || card.State != (int)TimecardStates.Submitted) return;
			if (card.ApprovalRequestId.HasValue && card.ApprovalRequestId != approval.ApprovalRequestId) return;
			var departmentId = approval.DepartmentId;
			var ctx = await ChainCtxAsync(departmentId, approverUserId);
			// Department administrators are excepted from the lines rule, as on a direct approval (a one-admin department can still approve).
			var approverIsAdmin = false;
			if (!string.IsNullOrWhiteSpace(approverUserId))
			{
				var member = await _departments.GetDepartmentMemberAsync(approverUserId, departmentId, true);
				approverIsAdmin = member?.IsAdmin == true || Same(ctx.Department.ManagingUserId, approverUserId);
			}
			await WriteAsync(departmentId, async after =>
			{
				var fresh = await _rows.GetAsync<WorkforceTimecard>(departmentId, card.Id);
				if (fresh == null || fresh.State != (int)TimecardStates.Submitted) return true;
				if (fresh.ApprovalRequestId.HasValue && fresh.ApprovalRequestId != approval.ApprovalRequestId) return true;
				if (fresh.BlockingCount > 0)
					throw new InvalidOperationException("The timecard cannot be approved: findings block approval until an approver overrides them.");
				if (!SignatureTokens.HashEquals(approval.ContentSha256, TimecardApprovalHash(fresh)))
					throw new InvalidOperationException("The timecard changed after it was sent for approval: return it so the member submits it again.");
				if (!approverIsAdmin && !string.IsNullOrWhiteSpace(approverUserId) && (await _rows.ListAsync<WorkforceTimecardEvent>(departmentId, new { TimecardId = fresh.Id }, 0, 5000))
						.Any(e => Same(e.UserId, approverUserId) && (e.Kind == (int)TimecardEventKinds.EntryAdded || e.Kind == (int)TimecardEventKinds.EntryChanged || e.Kind == (int)TimecardEventKinds.EntryRemoved)))
					throw new InvalidOperationException("The timecard cannot be approved by an approver who added, changed or removed its lines: another approver approves it.");
				await TransitionAsync(ctx, fresh, 0, TimecardStates.Approved, TimecardEventKinds.Approved, TimecardWorkflowChanges.Approved, null, after,
					c => { c.ApprovedOn = Now; c.ApprovedByUserId = ctx.UserId; c.ApprovalRequestId = approval.ApprovalRequestId; }, true);
				return true;
			}, cancellationToken);
		}

		public async Task OnTimecardChainRejectedAsync(ApprovalRequest approval, string userId, string reason, CancellationToken cancellationToken = default)
		{
			var card = await ChainCardAsync(approval);
			if (card == null || card.State != (int)TimecardStates.Submitted) return;
			if (card.ApprovalRequestId.HasValue && card.ApprovalRequestId != approval.ApprovalRequestId) return;
			var departmentId = approval.DepartmentId;
			var ctx = await ChainCtxAsync(departmentId, userId);
			await WriteAsync(departmentId, async after =>
			{
				var fresh = await _rows.GetAsync<WorkforceTimecard>(departmentId, card.Id);
				if (fresh == null || fresh.State != (int)TimecardStates.Submitted) return true;
				if (fresh.ApprovalRequestId.HasValue && fresh.ApprovalRequestId != approval.ApprovalRequestId) return true;
				await TransitionAsync(ctx, fresh, 0, TimecardStates.Open, TimecardEventKinds.Returned, TimecardWorkflowChanges.Returned, Text(reason, MaxText), after,
					c => { c.ApprovedOn = null; c.ApprovedByUserId = null; c.ApprovalRequestId = null; }, true);
				return true;
			}, cancellationToken);
		}

		/// <summary>
		/// Sends a submitted card to the chain and links it. False when it was not linked: the card stays submitted and unlinked, and the sweep
		/// sends it again (approvers cannot approve it directly while the department uses the chain, but may return it).
		/// </summary>
		private async Task<bool> SendToChainAsync(int departmentId, string timecardId, string userId, CancellationToken cancellationToken = default)
		{
			ApprovalRequest accepted = null;
			try
			{
				var result = await _approvals.Value.SubmitAsync(new ApprovalSubmitInput
				{
					DepartmentId = departmentId, Kind = SignatureSubjectKinds.TimecardApproval, SubjectId = timecardId, UserId = userId, IsDepartmentAdmin = false,
					IpAddress = "timecard", UserAgent = "Resgrid.WorkforcePay"
				}, cancellationToken);
				if (result?.Succeeded == true) accepted = result.Request;
				else if (result?.Refusal == ApprovalRefusals.AlreadyPending)
				{
					// A submission that went through before its link failed: the chain's pending request for this content is linked now.
					var status = await _approvals.Value.GetSubjectStatusAsync(departmentId, SignatureSubjectKinds.TimecardApproval, timecardId, userId, true);
					accepted = (status?.History ?? new List<ApprovalRequest>()).FirstOrDefault(a => a != null && a.IsPending);
				}
				else if (result != null)
					Framework.Logging.LogError($"Workforce Pro: timecard {timecardId} was not taken by the approval chain ({result.Refusal}); the sweep sends it again.");
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				Framework.Logging.LogException(ex, "Workforce Pro: a timecard could not be sent to the approval chain; the sweep sends it again.");
			}
			if (accepted == null) return false;

			var linked = false;
			try
			{
				linked = await WriteAsync(departmentId, async after =>
				{
					var card = await _rows.GetAsync<WorkforceTimecard>(departmentId, timecardId);
					if (card == null || card.State != (int)TimecardStates.Submitted || card.ApprovalRequestId.HasValue) return false;
					var revision = card.Revision;
					card.ApprovalRequestId = accepted.ApprovalRequestId;
					Stamp(card, SystemUserId, revision);
					return await _rows.UpdateAsync(card, revision);
				}, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Workforce Pro: a timecard's approval chain request could not be linked; it is withdrawn.");
			}
			if (!linked) await WithdrawChainAsync(departmentId, accepted.ApprovalRequestId);
			return linked;
		}

		/// <summary>Withdraws a chain request the card no longer waits on (returned, or never linked). Best effort.</summary>
		private async Task WithdrawChainAsync(int departmentId, int approvalRequestId)
		{
			if (_approvals == null) return;
			try
			{
				var request = await _approvals.Value.GetRequestAsync(departmentId, approvalRequestId);
				if (request == null || !request.IsPending) return;
				await _approvals.Value.WithdrawAsync(departmentId, approvalRequestId, request.SubmittedByUserId ?? SystemUserId, true, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Workforce Pro: a timecard's approval chain request could not be withdrawn.");
			}
		}

		/// <summary>
		/// The sweep's chain pass: a submitted card linked to a decided request takes the decision again (the callback could not apply it); one
		/// linked to a request that closed undecided (withdrawn, superseded, expired) is unlinked; an unlinked submitted card is sent to the chain
		/// while the department uses one. Returns how many cards moved or were linked.
		/// </summary>
		private async Task<int> ReconcileChainsAsync(int departmentId, CancellationToken cancellationToken)
		{
			if (_approvals == null) return 0;
			var cards = (await _rows.ListAsync<WorkforceTimecard>(departmentId, new { State = (int)TimecardStates.Submitted }, 0, 500, true)).Take(ChainSweepTake).ToList();
			if (cards.Count == 0) return 0;
			var usesChain = await UsesChainAsync(departmentId);
			var acted = 0;
			foreach (var card in cards)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					if (!card.ApprovalRequestId.HasValue)
					{
						if (usesChain && await SendToChainAsync(departmentId, card.Id, card.UserId, cancellationToken)) acted++;
						continue;
					}
					var approval = await _approvals.Value.GetRequestAsync(departmentId, card.ApprovalRequestId.Value);
					if (approval == null || approval.IsPending) continue;
					if (approval.Status == (int)ApprovalRequestStatuses.Approved)
					{
						var decider = await _approvals.Value.GetDeciderUserIdAsync(departmentId, approval.ApprovalRequestId);
						if (string.IsNullOrWhiteSpace(decider)) continue;
						await OnTimecardChainApprovedAsync(approval, decider, cancellationToken);
						var after = await _rows.GetAsync<WorkforceTimecard>(departmentId, card.Id);
						if (after?.State == (int)TimecardStates.Approved)
						{
							acted++;
							try { await _approvals.Value.MarkAppliedAsync(departmentId, approval.ApprovalRequestId, CancellationToken.None); }
							catch (Exception ex) { Framework.Logging.LogException(ex, "Workforce Pro: a chain approval was applied but could not be marked applied."); }
						}
					}
					else if (approval.Status == (int)ApprovalRequestStatuses.Rejected)
					{
						await OnTimecardChainRejectedAsync(approval, approval.DecidedByUserId, approval.RejectReason, cancellationToken);
						acted++;
					}
					else
					{
						// Closed without a decision: the card waits for the chain again (re-sent on the next pass) or, without a chain, for an approver.
						await WriteAsync(departmentId, async after =>
						{
							var fresh = await _rows.GetAsync<WorkforceTimecard>(departmentId, card.Id);
							if (fresh == null || fresh.State != (int)TimecardStates.Submitted || fresh.ApprovalRequestId != approval.ApprovalRequestId) return false;
							var revision = fresh.Revision;
							fresh.ApprovalRequestId = null;
							Stamp(fresh, SystemUserId, revision);
							return await _rows.UpdateAsync(fresh, revision);
						}, cancellationToken);
						acted++;
					}
				}
				catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
				{
					// A refusal (a blocking finding, a changed card) stays on the approval until an approver returns the card.
					Framework.Logging.LogException(ex, $"Workforce Pro: the approval chain decision on timecard {card.Id} could not be applied; it retries on the next pass.");
				}
			}
			return acted;
		}
	}
}
