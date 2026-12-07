using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Services;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Shift-driven staffing (shifts plan §13.8): whether Staffing Automation is on, how many other staffing automations can fight it
	/// (Department Staffing Reset, members' Staffing Schedules) and how many of its two targets match no staffing level. Settings and
	/// counts only; no member is named.
	/// </summary>
	public sealed class ShiftStaffingAutomationEvidenceSource(IShiftStaffingAutomationService automation, ICustomStateService customStates) : IAdminAssistEvidenceSource
	{
		public string SourceId => "ShiftStaffingAutomation";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "shiftStaffingAutomationOn", "shiftStaffingAutomationConflicts", "shiftStaffingAutomationUnresolvedTargets" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var config = await automation.GetConfigAsync(actor.DepartmentId, true) ?? throw new InvalidOperationException("Setting unavailable.");
			var conflicts = await automation.GetConflictsAsync(actor.DepartmentId) ?? throw new InvalidOperationException("Conflicts unavailable.");
			ct.ThrowIfCancellationRequested();

			var unresolved = 0;
			foreach (var target in new[] { config.GetStartTarget(), config.GetEndTarget() })
			{
				if (!(await customStates.ResolveStaffingResetAsync(actor.DepartmentId, target)).HasValue)
					unresolved++;
			}

			return new[]
			{
				new ConfigurationEvidence("shiftStaffingAutomationOn", EvidenceState.Known, SourceId, "shift-staffing-v1", now, Boolean: config.Enabled),
				new ConfigurationEvidence("shiftStaffingAutomationConflicts", EvidenceState.Known, SourceId, "shift-staffing-v1", now,
					Number: (conflicts.DepartmentStaffingResetOn ? 1 : 0) + conflicts.MemberStaffingSchedules),
				new ConfigurationEvidence("shiftStaffingAutomationUnresolvedTargets", EvidenceState.Known, SourceId, "shift-staffing-v1", now, Number: unresolved)
			};
		}
	}
}
