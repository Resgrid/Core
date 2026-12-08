using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Workforce Pro SM6 Hiring Assistant (shifts plan §4.11): whether ranking lists are offered to the department (Workforce.Pro and
	/// Workforce.HiringAssistant on), and whether the department's charge ledger last verified broken (the hash chain no longer matches: a row
	/// was changed or removed outside Resgrid). Read department-wide, not through a member's access. A flag only; never a member, a place or
	/// hours. A failed read fails the source.
	/// </summary>
	public sealed class HiringAssistantEvidenceSource(ICallbackListService lists, ICallbackChargeChainCheckpointsRepository checkpoints)
		: IAdminAssistEvidenceSource
	{
		public string SourceId => "HiringAssistant";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "hiringAssistantOn", "callbackLedgerBroken" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			// No member: the access read answers only whether the add-on and its flag are on.
			var access = await lists.GetAccessAsync(actor.DepartmentId, null) ?? throw new InvalidOperationException("Hiring assistant access unavailable.");
			ct.ThrowIfCancellationRequested();
			var broken = false;
			if (access.Offered)
				broken = (await checkpoints.GetAsync(actor.DepartmentId))?.IsBroken == true;

			return new[]
			{
				new ConfigurationEvidence("hiringAssistantOn", EvidenceState.Known, SourceId, "hiring-assistant-v1", now, Boolean: access.Offered),
				new ConfigurationEvidence("callbackLedgerBroken", EvidenceState.Known, SourceId, "hiring-assistant-v1", now, Boolean: broken)
			};
		}
	}
}
