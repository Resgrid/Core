using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services.Approvals
{
	/// <summary>
	/// e-Sign S4, Workforce Pro SM7 payroll runs: a payroll export batch (immutable; its file checksum is taken when it is written) approved by
	/// the department's chain for payroll runs before the file is handed to payroll. The hash covers the batch's checksum, so the approval
	/// binds to the exact file; a re-export writes a new batch that needs its own approval. Submittable while it is the newest batch of its pay
	/// period (a superseded batch is not). The approval document carries the period, counts, hours and checksum, never money, payroll ids or
	/// the file (those are private; the approver opens the batch in Time and Pay). No amount: the run's money is protected data, so amount
	/// thresholds do not apply (every step applies). The download is the gate (<see cref="IApprovalGateService"/> in
	/// WorkforcePayService.DownloadExportBatchAsync); approving or rejecting changes nothing on the batch.
	/// </summary>
	public class PayrollRunApprovalSource : IApprovalSubjectSource
	{
		private readonly IWorkforceRowRepository _rows;
		private readonly Lazy<IWorkforceProAccessService> _workforcePro;
		private readonly Lazy<IFeatureToggleService> _flags;

		public PayrollRunApprovalSource(IWorkforceRowRepository rows, Lazy<IWorkforceProAccessService> workforcePro, Lazy<IFeatureToggleService> flags)
		{
			_rows = rows;
			_workforcePro = workforcePro;
			_flags = flags;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.PayrollRunApproval;

		public Task<bool> IsAvailableAsync(int departmentId) => ApprovalDocuments.SafeAsync(async () =>
		{
			var access = await _workforcePro.Value.GetAccessAsync(departmentId);
			if (access == null || !access.Offered)
				return false;
			return (await _flags.Value.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTimecards, departmentId))?.IsEnabled == true
				&& (await _flags.Value.EvaluateFreshAsync(FeatureFlagKeys.WorkforcePayrollExport, departmentId))?.IsEnabled == true;
		}, "Workforce Pro payroll export");

		public async Task<ApprovalSubjectInfo> DescribeAsync(int departmentId, string subjectId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(subjectId))
				return null;
			var batch = await _rows.GetAsync<WorkforcePayrollExportBatch>(departmentId, subjectId.Trim());
			if (batch == null || batch.DepartmentId != departmentId)
				return null;
			var superseded = (await _rows.ListAsync<WorkforcePayrollExportBatch>(departmentId, new { SupersedesBatchId = batch.Id }, 0, 1) ?? new List<WorkforcePayrollExportBatch>()).Any();
			return Describe(batch, superseded);
		}

		/// <summary>The approvable view of a batch (pure, so tests pin the hash and the document).</summary>
		public static ApprovalSubjectInfo Describe(WorkforcePayrollExportBatch b, bool superseded)
		{
			var period = Day(b.PeriodStart) + " – " + Day(b.PeriodEnd);
			var stable = new
			{
				kind = "payroll-run/1", id = b.Id.ToLowerInvariant(), profile = b.ProfileId, b.ProfileVersion, calendar = b.PayCalendarId,
				start = Day(b.PeriodStart), end = Day(b.PeriodEnd), timecards = b.TimecardCount, members = b.MemberCount, lines = b.LineCount,
				hours = b.TotalHours.ToString("0.00", CultureInfo.InvariantCulture), checksum = (b.Checksum ?? string.Empty).ToLowerInvariant()
			};
			var rows = new List<(string, string)>
			{
				("Pay period", period),
				("Export layout", (b.ProfileName ?? string.Empty) + " (v" + b.ProfileVersion.ToString(CultureInfo.InvariantCulture) + ")"),
				("Timecards", b.TimecardCount.ToString(CultureInfo.InvariantCulture)),
				("Members", b.MemberCount.ToString(CultureInfo.InvariantCulture)),
				("Lines", b.LineCount.ToString(CultureInfo.InvariantCulture)),
				("Total hours", b.TotalHours.ToString("0.00", CultureInfo.InvariantCulture)),
				("File", b.FileName),
				("File SHA-256", (b.Checksum ?? string.Empty).ToLowerInvariant()),
				("Created (UTC)", ApprovalDocuments.Date(b.CreatedOn))
			};
			if (!string.IsNullOrWhiteSpace(b.SupersedesBatchId))
				rows.Add(("Replaces export", b.SupersedesBatchId));
			return new ApprovalSubjectInfo
			{
				Kind = SignatureSubjectKinds.PayrollRunApproval,
				SubjectId = b.Id,
				Title = "Payroll run " + period,
				ContentSha256 = ApprovalDocuments.Hash(stable),
				RevisionId = (b.Checksum ?? string.Empty).ToLowerInvariant(),
				OwnerUserId = b.CreatedBy,
				Submittable = !superseded,
				DocumentHtml = ApprovalDocuments.Build("Payroll run " + period, rows)
			};
		}

		public async Task<List<ApprovalSubjectInfo>> GetCandidatesAsync(int departmentId, int take)
		{
			var batches = (await _rows.ListAsync<WorkforcePayrollExportBatch>(departmentId, null, 0, 200, true) ?? new List<WorkforcePayrollExportBatch>())
				.Where(b => b != null && b.DepartmentId == departmentId).ToList();
			var replaced = new HashSet<string>(batches.Where(b => !string.IsNullOrWhiteSpace(b.SupersedesBatchId)).Select(b => b.SupersedesBatchId), StringComparer.OrdinalIgnoreCase);
			return batches.Where(b => !replaced.Contains(b.Id)).OrderByDescending(b => b.CreatedOn).Take(Math.Max(0, take)).Select(b => Describe(b, false)).ToList();
		}

		public Task OnApprovedAsync(ApprovalRequest approval, string approverUserId, CancellationToken cancellationToken = default) => Task.CompletedTask;

		public Task OnRejectedAsync(ApprovalRequest approval, string userId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;

		private static string Day(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
	}
}
