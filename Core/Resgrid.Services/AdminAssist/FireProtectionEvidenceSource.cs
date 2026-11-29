using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Industrial ERT G3 FW4: Admin Assist evidence for the fire protection rules "impairment over its threshold without a measure" and
	/// "active fire watch with no accepted watcher". Counts only, read through the fire protection service's own membership gate.
	/// </summary>
	public sealed class FireProtectionEvidenceSource(IFireProtectionService fire) : IAdminAssistEvidenceSource
	{
		public string SourceId => "FireProtection";
		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "fireProtectionAvailable", "impairmentsNeedingMeasure", "watchesWithoutWatcher" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var result = new List<ConfigurationEvidence>();
			bool available;
			try { available = await fire.IsAvailableAsync(actor.DepartmentId).WaitAsync(ct); }
			catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
			catch (Exception)
			{
				foreach (var id in EvidenceIds) result.Add(new ConfigurationEvidence(id, EvidenceState.Unknown, SourceId, "1", now, ReasonCode: "SourceUnavailable"));
				return result;
			}
			result.Add(new ConfigurationEvidence("fireProtectionAvailable", EvidenceState.Known, SourceId, "1", now, Boolean: available));
			if (!available)
			{
				result.Add(new ConfigurationEvidence("impairmentsNeedingMeasure", EvidenceState.Known, SourceId, "1", now, Number: 0));
				result.Add(new ConfigurationEvidence("watchesWithoutWatcher", EvidenceState.Known, SourceId, "1", now, Number: 0));
				return result;
			}
			try
			{
				var board = await fire.BoardAsync(new FireProtectionActor { DepartmentId = actor.DepartmentId, UserId = actor.UserId }).WaitAsync(ct);
				var measure = 0;
				foreach (var row in board.Impairments) if (row.NeedsMeasure) measure++;
				result.Add(new ConfigurationEvidence("impairmentsNeedingMeasure", EvidenceState.Known, SourceId, "1", now, Number: measure));
				result.Add(new ConfigurationEvidence("watchesWithoutWatcher", EvidenceState.Known, SourceId, "1", now, Number: board.WatchesWithoutWatcher));
			}
			catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
			catch (FireProtectionException ex) when (ex.StatusCode == 403)
			{
				result.Add(new ConfigurationEvidence("impairmentsNeedingMeasure", EvidenceState.Redacted, SourceId, "1", now, ReasonCode: "SourceAccessUnavailable"));
				result.Add(new ConfigurationEvidence("watchesWithoutWatcher", EvidenceState.Redacted, SourceId, "1", now, ReasonCode: "SourceAccessUnavailable"));
			}
			catch (Exception)
			{
				result.Add(new ConfigurationEvidence("impairmentsNeedingMeasure", EvidenceState.Unknown, SourceId, "1", now, ReasonCode: "SourceUnavailable"));
				result.Add(new ConfigurationEvidence("watchesWithoutWatcher", EvidenceState.Unknown, SourceId, "1", now, ReasonCode: "SourceUnavailable"));
			}
			return result;
		}
	}
}
