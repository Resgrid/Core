using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// A workflow step that sends the payroll export file (ActionConfig <c>payrollExportAttachment: true</c>, PayrollExported trigger) moves pay
	/// data out of Resgrid on every export with no acting user. Whoever decides that, and where it goes, must hold Export payroll: the rule is
	/// applied when such a step is saved and when a credential such a step delivers through is changed (a credential holds the destination host
	/// or bucket of a file upload). The file itself also needs the export profile's egress acknowledgement at run time (shifts plan §12.5).
	/// </summary>
	public static class WorkflowPayrollAttachmentRule
	{
		public const string ExportPayrollRequired = "payroll_export_requires_export_payroll";

		/// <summary>The rule for a step's ActionConfig as saved; null when the step sends no payroll file or the member may save it.</summary>
		public static async Task<string> CheckStepAsync(IPayrollExportWorkflowAttachments payroll, int departmentId, string actionConfigJson, string userId)
		{
			if (!WorkflowService.ReadPayrollExportAttachment(actionConfigJson))
				return null;
			return payroll != null && await payroll.CanAttachPayrollExportAsync(departmentId, userId) ? null : ExportPayrollRequired;
		}

		/// <summary>The rule for changing a credential: when any step of the department sends payroll files through it, the member needs Export payroll.</summary>
		public static async Task<string> CheckCredentialAsync(IWorkflowService workflows, IPayrollExportWorkflowAttachments payroll, int departmentId,
			string credentialId, string userId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(credentialId))
				return null;

			foreach (var workflow in await workflows.GetWorkflowsByDepartmentIdAsync(departmentId, cancellationToken) ?? new List<Workflow>())
			{
				foreach (var step in await workflows.GetStepsByWorkflowIdAsync(workflow.WorkflowId, cancellationToken) ?? new List<WorkflowStep>())
				{
					if (!string.Equals(step.WorkflowCredentialId, credentialId, StringComparison.OrdinalIgnoreCase) || !WorkflowService.ReadPayrollExportAttachment(step.ActionConfig))
						continue;
					return payroll != null && await payroll.CanAttachPayrollExportAsync(departmentId, userId) ? null : ExportPayrollRequired;
				}
			}

			return null;
		}
	}
}
