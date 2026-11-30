using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Admin Assist evidence for the Workforce Pro Tasks rules (tasks.yaml): counts only, read through the Tasks gate as the asking administrator.
	/// The module off (not offered, Workforce.Tasks off) is NotApplicable; a member without Manage tasks or department admin is Redacted.
	/// </summary>
	public sealed class DepartmentTasksEvidenceSource(IDepartmentTasksService tasks) : IAdminAssistEvidenceSource
	{
		public const string UnownedOverdue = "unownedOverdueTaskCount";
		public const string CorrectiveWithoutVerification = "correctiveCategoriesWithoutVerification";

		public string SourceId => "Tasks";
		public IReadOnlyList<string> EvidenceIds { get; } = new[] { UnownedOverdue, CorrectiveWithoutVerification };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			ct.ThrowIfCancellationRequested();
			try
			{
				// The token reaches the evidence reads (they stop with the request); WaitAsync still returns promptly while a gate read finishes.
				var evidence = await tasks.GetAssistEvidenceAsync(new DepartmentTaskActor { DepartmentId = actor.DepartmentId, UserId = actor.UserId }, ct).WaitAsync(ct);
				return new[]
				{
					new ConfigurationEvidence(UnownedOverdue, EvidenceState.Known, SourceId, "1", now, Number: evidence.OverdueWithoutOwner),
					new ConfigurationEvidence(CorrectiveWithoutVerification, EvidenceState.Known, SourceId, "1", now, Number: evidence.CorrectiveCategoriesWithoutVerification)
				};
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
			catch (DepartmentTaskException ex)
			{
				var state = ex.StatusCode == 404 ? EvidenceState.NotApplicable : EvidenceState.Redacted;
				var reason = ex.StatusCode == 404 ? "TasksUnavailable" : "SourceAccessUnavailable";
				return new[]
				{
					new ConfigurationEvidence(UnownedOverdue, state, SourceId, "1", now, ReasonCode: reason),
					new ConfigurationEvidence(CorrectiveWithoutVerification, state, SourceId, "1", now, ReasonCode: reason)
				};
			}
			catch (Exception)
			{
				return new[]
				{
					new ConfigurationEvidence(UnownedOverdue, EvidenceState.Unknown, SourceId, "1", now, ReasonCode: "SourceUnavailable"),
					new ConfigurationEvidence(CorrectiveWithoutVerification, EvidenceState.Unknown, SourceId, "1", now, ReasonCode: "SourceUnavailable")
				};
			}
		}
	}
}
