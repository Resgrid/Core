using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// Payroll file delivery (shifts plan §4.14, §12.5): the egress acknowledgement on an export profile and the file a PayrollExported workflow
	/// step sends. Download from the export page needs no acknowledgement; a workflow step that sends the file somewhere does.
	/// </summary>
	public sealed partial class WorkforcePayService : IPayrollExportWorkflowAttachments
	{
		public async Task<WorkforcePayrollExportProfile> SetExportEgressAcknowledgementAsync(WorkforcePayActor actor, string profileId, bool acknowledged, int revision)
		{
			var ctx = await WriteGateAsync(actor);
			if (!ctx.HoldsExport) throw Fail(403, "PermissionRequired");
			if (!ctx.PayrollExport) throw Fail(404, "PayrollExportUnavailable");
			RequireSeat(ctx);
			var saved = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = string.IsNullOrWhiteSpace(profileId) ? null : await _rows.GetAsync<WorkforcePayrollExportProfile>(ctx.DepartmentId, profileId);
				if (row == null || row.DepartmentId != ctx.DepartmentId || row.IsArchived) throw Fail(404, "ExportProfileNotFound");
				var expected = RevisionOf(row);
				if (revision > 0 && revision != expected) throw Fail(409, "Conflict");
				row.EgressAcknowledgedOn = acknowledged ? Now : (DateTime?)null;
				row.EgressAcknowledgedByUserId = acknowledged ? ctx.UserId : null;
				Stamp(row, ctx.UserId, expected);
				if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
				return row;
			});
			await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforcePayrollExportProfileChanged, saved.Id,
				new { Table = saved.TableName, saved.Id, saved.Version, EgressAcknowledged = acknowledged });
			return saved;
		}

		public async Task<WorkflowAttachment> ResolvePayrollExportForWorkflowAsync(int departmentId, string batchId, string workflowRunId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(batchId)) throw new InvalidOperationException("The event names no payroll export batch.");
			var access = await WorkforceProAsync(departmentId);
			if (!access.Offered || !access.Licensed || !await FlagAsync(FeatureFlagKeys.WorkforceTimecards, departmentId) ||
				!await FlagAsync(FeatureFlagKeys.WorkforcePayrollExport, departmentId))
				throw new InvalidOperationException("Payroll export is not available for this department.");

			var batch = await _rows.GetAsync<WorkforcePayrollExportBatch>(departmentId, batchId.Trim());
			if (batch == null || batch.DepartmentId != departmentId) throw new InvalidOperationException("The payroll export batch was not found.");
			var profile = string.IsNullOrWhiteSpace(batch.ProfileId) ? null : await _rows.GetAsync<WorkforcePayrollExportProfile>(departmentId, batch.ProfileId);
			// The acknowledgement covers the profile's layout when it was given (a layout change clears it), so a batch written with an older
			// layout is not covered by a newer acknowledgement.
			if (profile == null || profile.DepartmentId != departmentId || !profile.EgressAcknowledgedOn.HasValue || profile.Version != batch.ProfileVersion)
				throw new InvalidOperationException("Sending this export profile's files out of Resgrid is not acknowledged. An Export payroll holder acknowledges it on the export profile.");

			if (!await RevealForWorkloadAsync(departmentId, new[] { batch }, cancellationToken, WorkforcePayTables.ExportWorkloadPurpose) || batch.Content == null)
				throw new InvalidOperationException("The payroll export file is withheld by protected data.");
			byte[] bytes;
			try { bytes = BatchFileBytes(batch); }
			catch (WorkforcePayException) { throw new InvalidOperationException("The payroll export file no longer matches its checksum."); }

			// e-Sign S4: the same approval that holds back a download holds back a file a workflow would send to payroll.
			if (_approvalGate != null)
			{
				var gate = await _approvalGate.Value.CheckAsync(departmentId, SignatureSubjectKinds.PayrollRunApproval, batch.Id);
				if (!gate.Allows)
					throw new InvalidOperationException(gate.ChangedSinceApproval ? "The payroll run changed since it was approved. Submit it for approval again."
						: "The payroll run needs its approval before its file can be sent.");
			}

			await AuditAsync(null, departmentId, AuditLogTypes.WorkforcePayrollExportDownloaded, batch.Id,
				new { batch.Id, batch.Checksum, Delivery = "workflow", WorkflowRunId = workflowRunId });
			return new WorkflowAttachment { FileName = batch.FileName, ContentType = batch.ContentType, Data = bytes, ExportRunId = batch.Id };
		}

		public async Task<bool> CanAttachPayrollExportAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return false;
			try
			{
				var ctx = await ReadGateAsync(new WorkforcePayActor { DepartmentId = departmentId, UserId = userId });
				return ctx.HoldsExport;
			}
			catch (WorkforcePayException)
			{
				return false;
			}
		}
	}
}
