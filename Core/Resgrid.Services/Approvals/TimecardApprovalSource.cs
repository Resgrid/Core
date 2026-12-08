using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Services;

namespace Resgrid.Services.Approvals
{
	/// <summary>
	/// Workforce Pro SM7: a member's submitted timecard decided by the department's approval chain for timecards (shifts plan §12.4 rule 5).
	/// Submittable while Submitted; the completed chain approves it through the pay service (blocking findings, a changed card and an approver
	/// with lines on it refuse); a rejection returns it to the member. The approval document carries hours by kind, never rates or amounts.
	/// </summary>
	public class TimecardApprovalSource : IApprovalSubjectSource
	{
		private readonly Lazy<IWorkforcePayService> _pay;

		public TimecardApprovalSource(Lazy<IWorkforcePayService> pay)
		{
			_pay = pay;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.TimecardApproval;

		public Task<bool> IsAvailableAsync(int departmentId) => ApprovalDocuments.SafeAsync(() => _pay.Value.IsTimecardApprovalAvailableAsync(departmentId), "Workforce Pro timecards");

		public Task<ApprovalSubjectInfo> DescribeAsync(int departmentId, string subjectId) => _pay.Value.DescribeTimecardForApprovalAsync(departmentId, subjectId);

		public Task<List<ApprovalSubjectInfo>> GetCandidatesAsync(int departmentId, int take) => _pay.Value.GetTimecardApprovalCandidatesAsync(departmentId, take);

		public Task OnApprovedAsync(ApprovalRequest approval, string approverUserId, CancellationToken cancellationToken = default) =>
			_pay.Value.OnTimecardChainApprovedAsync(approval, approverUserId, cancellationToken);

		public Task OnRejectedAsync(ApprovalRequest approval, string userId, string reason, CancellationToken cancellationToken = default) =>
			_pay.Value.OnTimecardChainRejectedAsync(approval, userId, reason, cancellationToken);
	}
}
