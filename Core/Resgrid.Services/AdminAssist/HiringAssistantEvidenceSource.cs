using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Workforce Pro SM6 Hiring Assistant (shifts plan §4.11): whether ranking lists are offered to the department (Workforce.Pro and
	/// Workforce.HiringAssistant on), and whether the department's charge ledger last verified broken (the hash chain no longer matches: a row
	/// was changed or removed outside Resgrid). Read department-wide, not through a member's access. A flag only; never a member, a place or
	/// hours. A failed read fails the source: the flags are read fresh and directly (the list service's gate reads a failure as "off", which
	/// would turn an outage into a known answer and hide a broken ledger).
	/// </summary>
	public sealed class HiringAssistantEvidenceSource(IFeatureToggleService flags, ICallbackChargeChainCheckpointsRepository checkpoints)
		: IAdminAssistEvidenceSource
	{
		public string SourceId => "HiringAssistant";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "hiringAssistantOn", "callbackLedgerBroken" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var offered = await OfferedAsync(actor.DepartmentId);
			ct.ThrowIfCancellationRequested();
			var broken = false;
			if (offered)
				broken = (await checkpoints.GetAsync(actor.DepartmentId))?.IsBroken == true;

			return new[]
			{
				new ConfigurationEvidence("hiringAssistantOn", EvidenceState.Known, SourceId, "hiring-assistant-v1", now, Boolean: offered),
				new ConfigurationEvidence("callbackLedgerBroken", EvidenceState.Known, SourceId, "hiring-assistant-v1", now, Boolean: broken)
			};
		}

		/// <summary>Workforce.Pro, then Workforce.HiringAssistant (its child), each read fresh; a missing answer or a failed read throws.</summary>
		private async Task<bool> OfferedAsync(int departmentId)
		{
			var pro = await flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforcePro, departmentId) ?? throw new InvalidOperationException("Workforce Pro flag unavailable.");
			if (!pro.IsEnabled)
				return false;
			var hiring = await flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforceHiringAssistant, departmentId) ??
			             throw new InvalidOperationException("Hiring assistant flag unavailable.");
			return hiring.IsEnabled;
		}
	}
}
