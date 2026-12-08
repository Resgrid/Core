using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Providers;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// The payroll export file a workflow step on the PayrollExported trigger (336) carries (shifts plan §4.14, §12.5): an email action attaches
	/// it, a file action (SFTP, S3 and the other upload actions) uploads it. The step names no batch; the batch is the one the event announces, read
	/// department-scoped. The file leaves Resgrid only when an Export payroll holder acknowledged that for the batch's export profile, at the
	/// profile version the batch was written with. Resgrid has no built-in payroll vendor connection: the department chooses the destination.
	/// </summary>
	public interface IPayrollExportWorkflowAttachments
	{
		/// <summary>
		/// The stored batch file, checked against its checksum, for workflow run <paramref name="workflowRunId"/>. Throws
		/// InvalidOperationException with a reason the run log shows when the file may not or cannot be sent.
		/// </summary>
		Task<WorkflowAttachment> ResolvePayrollExportForWorkflowAsync(int departmentId, string batchId, string workflowRunId, CancellationToken cancellationToken = default);

		/// <summary>Whether the member may save a step that sends payroll files, or change the credential such a step delivers through (Export payroll).</summary>
		Task<bool> CanAttachPayrollExportAsync(int departmentId, string userId);
	}
}
