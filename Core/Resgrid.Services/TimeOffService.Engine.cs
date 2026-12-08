using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ContentNotices;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Helpers;
using Resgrid.Services.Approvals;

namespace Resgrid.Services
{
	/// <summary>A private field could not be sealed (ADP): the write is refused rather than stored in plaintext.</summary>
	public class TimeOffProtectedWriteException : Exception
	{
		public TimeOffProtectedWriteException(string reason) : base("Time off: the protected write was refused (" + reason + ").") { }
	}

	public partial class TimeOffService
	{
		#region Approvals engine

		public async Task<ApprovalSubjectInfo> DescribeForApprovalAsync(int departmentId, int timeOffRequestId)
		{
			var request = departmentId <= 0 ? null : await _requests.GetForDepartmentAsync(departmentId, timeOffRequestId);
			if (request == null)
				return null;
			var context = await LoadContextAsync(departmentId);
			return await DescribeAsync(context, request, await NamesAsync(departmentId), (await GetTypesAsync(departmentId, true)).ToDictionary(t => t.TimeOffTypeId));
		}

		public async Task<List<ApprovalSubjectInfo>> GetApprovalCandidatesAsync(int departmentId, int take)
		{
			var result = new List<ApprovalSubjectInfo>();
			if (departmentId <= 0 || take <= 0)
				return result;
			var pending = (await _requests.GetPendingAsync(departmentId) ?? new List<TimeOffRequest>())
				.Where(r => r.ApprovalMode == (int)TimeOffApprovalModes.ApprovalChain && !r.ApprovalRequestId.HasValue)
				.OrderByDescending(r => r.SubmittedOn).Take(take).ToList();
			if (pending.Count == 0)
				return result;
			var context = await LoadContextAsync(departmentId);
			var names = await NamesAsync(departmentId);
			var types = (await GetTypesAsync(departmentId, true)).ToDictionary(t => t.TimeOffTypeId);
			foreach (var r in pending)
				result.Add(await DescribeAsync(context, r, names, types));
			return result;
		}

		private Task<ApprovalSubjectInfo> DescribeAsync(TimeOffContext context, TimeOffRequest r, List<PersonName> names, Dictionary<int, TimeOffType> types)
		{
			var window = TimeOffRules.Of(r, context.Department);
			types.TryGetValue(r.TimeOffTypeId, out var type);
			var member = NameOf(names, r.UserId) ?? "A member";
			var dates = DatesText(r, context.Department, CultureInfo.InvariantCulture);
			// The approvable content: who, what kind, when and how long. Never the reason (private, ADP): approvers read it on the request.
			var stable = new
			{
				kind = "time-off-request/1", id = r.TimeOffRequestId, userId = r.UserId?.ToLowerInvariant(), r.TimeOffTypeId, starts = ApprovalDocuments.Date(r.StartsOnUtc),
				ends = ApprovalDocuments.Date(r.EndsOnUtc), r.IsPartial, hours = ApprovalDocuments.Money(r.Hours), r.ShiftDays
			};
			return Task.FromResult(new ApprovalSubjectInfo
			{
				Kind = SignatureSubjectKinds.TimeOffRequestApproval,
				SubjectId = r.TimeOffRequestId.ToString(CultureInfo.InvariantCulture),
				Title = ("Time off: " + member + " " + dates).Trim(),
				ContentSha256 = ApprovalDocuments.Hash(stable),
				RevisionId = r.TimeOffRequestId.ToString(CultureInfo.InvariantCulture),
				OwnerUserId = r.UserId,
				GroupId = context.GroupOf(r.UserId),
				Submittable = r.IsPending,
				DocumentHtml = ApprovalDocuments.Build("Time off request", new[]
				{
					("Member", member), ("Type", type?.Name), ("Dates", dates), ("First day", window?.FirstLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
					("Last day", window?.LastLocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("Partial day", r.IsPartial ? "Yes" : "No"),
					("Rostered hours", r.Hours.ToString("0.##", CultureInfo.InvariantCulture)), ("Rostered shift days", r.ShiftDays.ToString(CultureInfo.InvariantCulture)),
					("Document attached", r.HasDocument ? "Yes" : "No")
				})
			});
		}

		/// <summary>
		/// The chain approved: the request is approved as an approver would approve it (a required document, slot limits, the leave record). A
		/// refusal throws, so the approval records why it was not applied; the request stays pending and the sweep applies the approval again.
		/// </summary>
		public async Task OnChainApprovedAsync(ApprovalRequest approval, string approverUserId, CancellationToken cancellationToken = default)
		{
			var result = await ApplyChainApprovalAsync(approval, approverUserId, cancellationToken);
			if (result.Success || result.Refusal == TimeOffRefusals.NotPending)
				return;
			throw new InvalidOperationException(result.Refusal switch
			{
				TimeOffRefusals.SlotsFull => "Time off cannot be approved: the slot limit is full on " +
					string.Join(", ", (result.FullDates ?? new List<DateTime>()).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))) + ".",
				TimeOffRefusals.DocumentRequired => "Time off cannot be approved: a required document is missing.",
				TimeOffRefusals.NotAMember => "Time off cannot be approved: the member is no longer a current member.",
				TimeOffRefusals.InsufficientBalance => "Time off cannot be approved: the leave bank does not allow a negative balance and the request is more than what is left.",
				_ => "Time off cannot be approved (" + result.Refusal + ")."
			});
		}

		/// <summary>Applies a chain approval; NotPending when there is nothing (left) to apply.</summary>
		private async Task<TimeOffResult> ApplyChainApprovalAsync(ApprovalRequest approval, string approverUserId, CancellationToken cancellationToken)
		{
			var request = await ChainSubjectAsync(approval);
			if (request == null || !request.IsPending)
				return TimeOffResult.Refused(TimeOffRefusals.NotPending);
			var context = await LoadContextAsync(request.DepartmentId);
			var policy = context.PolicyFor(request.UserId);
			var type = await GetTypeAsync(request.DepartmentId, request.TimeOffTypeId);
			// The same rule an approver meets (DecideAsync): a type that needs a document is not approved without one.
			if (type?.RequiresDocumentation == true && !request.HasDocument)
				return TimeOffResult.Refused(TimeOffRefusals.DocumentRequired);
			return await ApproveInternalAsync(context, request, type, policy, approverUserId, TimeOffDecisionOutcomes.Approved, false, null, true,
				type?.RequiresDocumentation == true, cancellationToken);
		}

		/// <summary>
		/// The chain rejected: the request is denied. A failure propagates (the engine logs it and keeps the rejection); the request stays
		/// pending on a rejected approval and the sweep denies it again.
		/// </summary>
		public async Task OnChainRejectedAsync(ApprovalRequest approval, string userId, string reason, CancellationToken cancellationToken = default)
		{
			var request = await ChainSubjectAsync(approval);
			if (request == null || !request.IsPending)
				return;
			var context = await LoadContextAsync(request.DepartmentId);
			await DenyInternalAsync(context, request, userId, false, Trim(reason, TimeOffDecision.MaxNoteLength), cancellationToken);
		}

		/// <summary>
		/// A pending request whose chain request is already approved or rejected: the callback could not apply the decision (a full day, a
		/// missing document, a failed write), so it is applied again. True when the request moved.
		/// </summary>
		private async Task<bool> ReconcileChainAsync(TimeOffRequest r, CancellationToken cancellationToken)
		{
			try
			{
				var approval = await _chains.Value.GetRequestAsync(r.DepartmentId, r.ApprovalRequestId.Value);
				if (approval == null || approval.DepartmentId != r.DepartmentId)
					return false;
				if (approval.Status == (int)ApprovalRequestStatuses.Approved)
				{
					// Never applied without a decider: the completion hook claims the status before it records who signed last.
					var decider = await _chains.Value.GetDeciderUserIdAsync(r.DepartmentId, approval.ApprovalRequestId);
					if (string.IsNullOrWhiteSpace(decider))
						return false;
					if (!(await ApplyChainApprovalAsync(approval, decider, cancellationToken)).Success)
						return false;
					// Applied now: the approval no longer shows the earlier failure (its ApplyError) on the Approvals page.
					try { await _chains.Value.MarkAppliedAsync(r.DepartmentId, approval.ApprovalRequestId, CancellationToken.None); }
					catch (Exception ex) { Logging.LogException(ex, "Shifts time off: a chain approval was applied but could not be marked applied."); }
					return true;
				}
				if (approval.Status != (int)ApprovalRequestStatuses.Rejected)
					return false;
				await OnChainRejectedAsync(approval, approval.DecidedByUserId, approval.RejectReason, cancellationToken);
				return true;
			}
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				Logging.LogException(ex, "Shifts time off: a chain decision could not be applied again; it retries on the next pass.");
				return false;
			}
		}

		private async Task<TimeOffRequest> ChainSubjectAsync(ApprovalRequest approval)
		{
			if (approval == null || approval.SubjectKind != (int)SignatureSubjectKinds.TimeOffRequestApproval
				|| !int.TryParse(approval.SubjectId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
				return null;
			return await _requests.GetForDepartmentAsync(approval.DepartmentId, id);
		}

		#endregion Approvals engine

		#region Sweep

		/// <summary>Where the next pass starts: the last id a pass capped at <see cref="SweepPages"/> reached (0 after a full lap). Process-wide; the worker resolves the service per run.</summary>
		private static int _sweepAfter;

		/// <summary>The next sweep pass starts from the first candidate again.</summary>
		public static void ResetSweepCursor() => Interlocked.Exchange(ref _sweepAfter, 0);

		public async Task<int> SweepAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			// Page by id from where the last capped pass stopped, and wrap at the end: rows a pass skips (a disabled department, nothing due
			// yet) cannot fill every page and hold back the rows after them, pass after pass. A lap that began part way stops where it began.
			var acted = 0;
			var start = Volatile.Read(ref _sweepAfter);
			var after = start;
			var wrapped = false;
			try
			{
				for (var page = 0; page < SweepPages; page++)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var read = await _requests.GetSweepCandidatesAsync(nowUtc, SweepLookback, SweepBatch, after, cancellationToken) ?? new List<TimeOffRequest>();
					var rows = wrapped ? read.Where(r => r.TimeOffRequestId <= start).ToList() : read;
					if (rows.Count > 0)
					{
						// The cursor moves past a page only once the page finished: a page cancelled part way is read again by the next pass.
						var last = rows.Max(r => r.TimeOffRequestId);
						acted += await SweepPageAsync(rows, nowUtc, cancellationToken);
						after = last;
					}
					if (rows.Count == SweepBatch)
						continue;
					if (wrapped || start == 0)
					{
						after = 0;
						break;
					}
					wrapped = true;
					after = 0;
				}
			}
			finally
			{
				Interlocked.Exchange(ref _sweepAfter, after);
			}

			return acted;
		}

		private async Task<int> SweepPageAsync(List<TimeOffRequest> rows, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var acted = 0;
			foreach (var department in rows.GroupBy(r => r.DepartmentId))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					if (!await IsEnabledAsync(department.Key))
						continue;

					var context = await LoadContextAsync(department.Key);
					var types = (await GetTypesAsync(department.Key, true)).ToDictionary(t => t.TimeOffTypeId);
					var active = new HashSet<string>(await _departments.GetActiveMemberUserIdsAsync(department.Key) ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
					foreach (var r in department)
					{
						cancellationToken.ThrowIfCancellationRequested();
						types.TryGetValue(r.TimeOffTypeId, out var type);
						if (r.IsApproved && r.StartsOnUtc <= nowUtc && !r.LeaveStaffingAppliedOn.HasValue)
						{
							if (await ApplyLeaveStaffingAsync(r, type, active.Contains(r.UserId), nowUtc, cancellationToken))
								acted++;
						}
						else if (r.IsApproved && r.EndsOnUtc <= nowUtc && r.LeaveStaffingAppliedOn.HasValue && !r.ReturnStaffingAppliedOn.HasValue)
						{
							if (await ApplyReturnStaffingAsync(r, type, active.Contains(r.UserId), nowUtc, cancellationToken))
								acted++;
						}
						else if (r.IsPending && TimeOffRules.EscalationDue(r, context.PolicyFor(r.UserId), nowUtc))
						{
							if (await EscalateAsync(context, r, nowUtc, cancellationToken))
								acted++;
						}
						else if (r.IsPending && r.ApprovalMode == (int)TimeOffApprovalModes.ApprovalChain && r.ApprovalRequestId.HasValue)
						{
							if (await ReconcileChainAsync(r, cancellationToken))
								acted++;
						}
					}
				}
				catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
				{
					Logging.LogException(ex, "Shifts time off: the sweep failed for a department; it retries on the next pass.");
				}
			}

			return acted;
		}

		/// <summary>
		/// Escalation: the mark, then the notice to the backup approvers, which is what the escalation is for. A notice that could not go out
		/// takes the mark back (only this pass's mark), so the next pass escalates again; the mark stays conditional, so retries never escalate
		/// twice. The history entry is written last and its failure does not undo a delivered escalation.
		/// </summary>
		private async Task<bool> EscalateAsync(TimeOffContext context, TimeOffRequest r, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (!await _requests.MarkEscalatedAsync(r.DepartmentId, r.TimeOffRequestId, nowUtc, cancellationToken))
				return false;
			r.EscalatedOn = nowUtc;
			bool delivered;
			try
			{
				delivered = await NotifyApproversAsync(context, r, context.PolicyFor(r.UserId), escalated: true, cancellationToken);
			}
			catch
			{
				// Stopped before the notice went out (a cancelled pass): the mark is taken back so the next pass escalates again.
				try { await ClearEscalationAsync(r, nowUtc); }
				catch (Exception clearEx) { Logging.LogException(clearEx, "Shifts time off: an escalation mark could not be taken back."); }
				throw;
			}
			if (!delivered)
			{
				await ClearEscalationAsync(r, nowUtc);
				return false;
			}

			try
			{
				await AddDecisionAsync(r, TimeOffDecisionOutcomes.Escalated, null, false, null, nowUtc, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Shifts time off: the escalation was sent but its history entry could not be written.");
			}
			return true;
		}

		/// <summary>Takes back only this pass's escalation mark (never one a later pass set).</summary>
		private async Task ClearEscalationAsync(TimeOffRequest r, DateTime nowUtc)
		{
			await _requests.ClearEscalatedAsync(r.DepartmentId, r.TimeOffRequestId, nowUtc, CancellationToken.None);
			r.EscalatedOn = null;
		}

		/// <summary>Time off started: the type's leave staffing, once (inactive members and types without one are marked decided).</summary>
		private async Task<bool> ApplyLeaveStaffingAsync(TimeOffRequest r, TimeOffType type, bool active, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (r.EndsOnUtc <= nowUtc || !active || type?.StaffingLevel == null)
				return await _requests.MarkLeaveStaffingAsync(r.DepartmentId, r.TimeOffRequestId, nowUtc, null, r.EndsOnUtc <= nowUtc, cancellationToken);

			// Only the row this pass writes is recorded as the leave's: a state another process set (a shift-end update at the same level) is
			// never adopted, so the return staffing cannot overwrite it. A pass stopped between the write and the mark writes the same level
			// again on the next pass, and that second row is the one recorded.
			var written = await _userStates.CreateUserState(r.UserId, r.DepartmentId, type.StaffingLevel.Value, "Time off", cancellationToken, autoGenerated: true);
			return await _requests.MarkLeaveStaffingAsync(r.DepartmentId, r.TimeOffRequestId, nowUtc, written?.UserStateId, false, CancellationToken.None);
		}

		/// <summary>Time off ended: the type's return staffing, only when the member still has the staffing the leave set.</summary>
		private async Task<bool> ApplyReturnStaffingAsync(TimeOffRequest r, TimeOffType type, bool active, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (active && type?.ReturnStaffingLevel != null && r.LeaveStaffingUserStateId.HasValue)
			{
				var last = await _userStates.GetLastUserStateByUserIdAsync(r.UserId);
				if (last != null && last.UserStateId == r.LeaveStaffingUserStateId.Value)
					await _userStates.CreateUserState(r.UserId, r.DepartmentId, type.ReturnStaffingLevel.Value, "Back from time off", cancellationToken, autoGenerated: true);
			}

			return await _requests.MarkReturnStaffingAsync(r.DepartmentId, r.TimeOffRequestId, nowUtc, cancellationToken);
		}

		#endregion Sweep

		#region Notifications

		private static string Link(int timeOffRequestId) =>
			(Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/') + "/User/ShiftTimeOff/Detail?id=" + timeOffRequestId.ToString(CultureInfo.InvariantCulture);

		private static string EventCode(int timeOffRequestId) => "TO:" + timeOffRequestId.ToString(CultureInfo.InvariantCulture);

		/// <summary>The request's dates in the reader's culture: one date, a date range, or a date with hours (department-local).</summary>
		internal static string DatesText(TimeOffRequest r, Department department, CultureInfo culture)
		{
			if (r == null || department == null)
				return string.Empty;
			culture ??= CultureInfo.InvariantCulture;
			if (r.IsPartial)
			{
				var from = DateTime.SpecifyKind(r.StartsOnUtc, DateTimeKind.Utc).TimeConverter(department);
				var to = DateTime.SpecifyKind(r.EndsOnUtc, DateTimeKind.Utc).TimeConverter(department);
				return from.ToString("d", culture) + " " + from.ToString("t", culture) + "–" + to.ToString("t", culture);
			}
			var window = TimeOffRules.Of(r, department);
			return window.FirstLocalDate == window.LastLocalDate
				? window.FirstLocalDate.ToString("d", culture)
				: window.FirstLocalDate.ToString("d", culture) + " – " + window.LastLocalDate.ToString("d", culture);
		}

		/// <summary>
		/// Tells the approvers a request waits: the policy's approvers (group admins when allowed, approver roles; department admins when there
		/// are none), or on escalation the backup approvers (department admins and Approve Time Off holders). Never names the type or reason.
		/// </summary>
		private async Task<bool> NotifyApproversAsync(TimeOffContext context, TimeOffRequest request, TimeOffPolicy policy, bool escalated, CancellationToken cancellationToken)
		{
			try
			{
				var memberGroup = context.GroupOf(request.UserId);
				var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				if (!escalated)
				{
					if (policy.GroupAdminsApprove && memberGroup.HasValue)
						ids.UnionWith(context.GroupAdmins.Where(a => a.DepartmentGroupId == memberGroup.Value).Select(a => a.UserId));
					foreach (var roleId in policy.GetApproverRoleIds())
						ids.UnionWith(((await _roles.GetAllMembersOfRoleAsync(roleId)) ?? new List<PersonnelRoleUser>()).Where(m => m.DepartmentId == request.DepartmentId).Select(m => m.UserId));
				}
				else
				{
					ids.UnionWith(await BackupApproversAsync(context, memberGroup));
				}

				ids.Remove(request.UserId ?? string.Empty);
				// Approvers who are no longer active do not count: when none is left the department's admins are told instead.
				var active = await _departments.GetActiveMemberUserIdsAsync(request.DepartmentId);
				if (active != null)
					ids.IntersectWith(active);
				if (ids.Count == 0)
					ids.UnionWith(((await _departments.GetActiveAdminsForDepartmentAsync(request.DepartmentId)) ?? new List<Model.Identity.IdentityUser>()).Select(u => u.Id).Where(id => !Same(id, request.UserId)));

				// Nobody to tell, or a host that does not transmit: there is nothing a retry would deliver, so this counts as done.
				if (ids.Count == 0 || !ConfigHelper.CanTransmit(request.DepartmentId))
					return true;

				var names = await NamesAsync(request.DepartmentId);
				var member = NameOf(names, request.UserId);
				// Every send failed: not delivered (an escalation takes its mark back and the next pass tries again).
				return await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, request.DepartmentId, ids, (culture, department) =>
						new ContentNoticeDelivery.Notice(
							ContentNoticeText.Get(escalated ? "TimeOff.Escalated.Title" : "TimeOff.Pending.Title", culture),
							ContentNoticeText.Format(escalated ? "TimeOff.Escalated.Message" : "TimeOff.Pending.Message", culture,
								member ?? ContentNoticeText.Get("TimeOff.AMember", culture), DatesText(request, department, culture), Link(request.TimeOffRequestId))),
					EventCode(request.TimeOffRequestId), "Time off notification", cancellationToken) > 0;
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts time off: the approvers could not be notified.");
				return false;
			}
		}

		/// <summary>Department admins and Approve Time Off holders for the member (lock to group: holders in the member's group).</summary>
		private async Task<HashSet<string>> BackupApproversAsync(TimeOffContext context, int? memberGroup)
		{
			var ids = new HashSet<string>(((await _departments.GetActiveAdminsForDepartmentAsync(context.DepartmentId)) ?? new List<Model.Identity.IdentityUser>()).Select(u => u.Id),
				StringComparer.OrdinalIgnoreCase);
			var permission = await context.ApprovePermissionAsync();
			if (permission == null)
				return ids;

			// The same levels the permission evaluation honours (TimeOffPermissionCatalog offers 0, 1, 2 and 4): level 4 is group admins
			// plus the selected roles, so its holders get the escalation notice too.
			var locked = permission.LockToGroup;
			var action = (PermissionActions)permission.Action;
			if (action == PermissionActions.DepartmentAndGroupAdmins || action == PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
				ids.UnionWith(context.GroupAdmins.Where(a => !locked || (memberGroup.HasValue && a.DepartmentGroupId == memberGroup.Value)).Select(a => a.UserId));

			if (action == PermissionActions.DepartmentAdminsAndSelectRoles || action == PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
			{
				var roleIds = (permission.Data ?? string.Empty).Split(',').Select(x => int.TryParse(x.Trim(), out var id) ? id : 0).Where(id => id > 0).Distinct();
				foreach (var roleId in roleIds)
					ids.UnionWith(((await _roles.GetAllMembersOfRoleAsync(roleId)) ?? new List<PersonnelRoleUser>())
						.Where(m => m.DepartmentId == context.DepartmentId && (!locked || (memberGroup.HasValue && context.GroupOf(m.UserId) == memberGroup)))
						.Select(m => m.UserId));
			}

			return ids;
		}

		private async Task NotifyMemberAsync(TimeOffRequest request, string messageKey, CancellationToken cancellationToken)
		{
			try
			{
				await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, request.DepartmentId, new[] { request.UserId }, (culture, department) =>
						new ContentNoticeDelivery.Notice(ContentNoticeText.Get("TimeOff.Decided.Title", culture),
							ContentNoticeText.Format(messageKey, culture, DatesText(request, department, culture), Link(request.TimeOffRequestId))),
					EventCode(request.TimeOffRequestId), "Time off notification", cancellationToken);
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, "Shifts time off: the member could not be notified.");
			}
		}

		#endregion Notifications

		#region Protection

		private async Task ProtectAsync<T>(int departmentId, T row, T existing, string rowKey,
			IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)> accessors, Action markProtected, CancellationToken cancellationToken) where T : class
		{
			var result = await _protectedWrite.Value.PrepareRecordsEntityWriteAsync(departmentId, row, existing, rowKey, accessors, markProtected, null, null, true, cancellationToken);
			if (result != null && !result.Success)
				throw new TimeOffProtectedWriteException(result.Reason ?? "refused");
		}

		/// <summary>Reveals for the caller's grant; true when something stayed withheld. Never throws (a failure withholds).</summary>
		private async Task<bool> RevealAsync<T>(int departmentId, List<T> rows, Func<T, string> key, IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)> accessors) where T : class
		{
			if (rows == null || rows.Count == 0)
				return false;
			try
			{
				var result = await _protectedRead.Value.ResolveRecordsEntitiesForReadAsync(departmentId, rows.Select(r => (r, key(r))).ToList(), accessors, _grant?.GrantToken, _grant?.UserId);
				return result != null && result.RedactedFields != null && result.RedactedFields.Count > 0;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Protected time-off fields could not be resolved for read.");
				foreach (var row in rows)
					foreach (var accessor in accessors.Values)
						if (ProtectedDataEnvelope.HasEnvelopePrefix(accessor.Get(row)))
							accessor.Set(row, ProtectedDataEnvelope.RedactionValue);
				return true;
			}
		}

		#endregion Protection
	}
}
