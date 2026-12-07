using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Services;

namespace Resgrid.Services.Approvals
{
	/// <summary>
	/// Shifts SM4 time off (free tier): a member's time-off request decided by the department's approval chain for time off. Submittable while
	/// Pending; the completed chain approves it through the time-off service (slot limits, the leave record, staffing and notices follow);
	/// a rejection denies it. No amount. The approval document carries who, what kind, when and how long; never the private reason.
	/// </summary>
	public class TimeOffRequestApprovalSource : IApprovalSubjectSource
	{
		private readonly Lazy<ITimeOffService> _timeOff;

		public TimeOffRequestApprovalSource(Lazy<ITimeOffService> timeOff)
		{
			_timeOff = timeOff;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.TimeOffRequestApproval;

		public Task<bool> IsAvailableAsync(int departmentId) => ApprovalDocuments.SafeAsync(() => _timeOff.Value.IsEnabledAsync(departmentId), "Shifts time off");

		public async Task<ApprovalSubjectInfo> DescribeAsync(int departmentId, string subjectId) =>
			int.TryParse(subjectId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? await _timeOff.Value.DescribeForApprovalAsync(departmentId, id) : null;

		public Task<List<ApprovalSubjectInfo>> GetCandidatesAsync(int departmentId, int take) => _timeOff.Value.GetApprovalCandidatesAsync(departmentId, take);

		public Task OnApprovedAsync(ApprovalRequest approval, string approverUserId, CancellationToken cancellationToken = default) =>
			_timeOff.Value.OnChainApprovedAsync(approval, approverUserId, cancellationToken);

		public Task OnRejectedAsync(ApprovalRequest approval, string userId, string reason, CancellationToken cancellationToken = default) =>
			_timeOff.Value.OnChainRejectedAsync(approval, userId, reason, cancellationToken);
	}
}
