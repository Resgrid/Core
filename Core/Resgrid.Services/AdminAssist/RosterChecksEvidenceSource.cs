using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Shifts SM1 roster checks (shifts plan §4.3, SF-21, SF-22): over the next seven days of shift days, how many roster entries have a
	/// certification gap for a role they fill and how many overlap another shift, a static crew, a deployment, a calendar item or a class.
	/// Read through the one roster resolver with the department's roster settings; counts only, no member is named. A failed roster read,
	/// or a check that could not run (strict checks), fails the source (never zero).
	/// </summary>
	public sealed class RosterChecksEvidenceSource(IRosterService roster, IDepartmentsService departments) : IAdminAssistEvidenceSource
	{
		public const int LookAheadDays = 7;

		public string SourceId => "RosterChecks";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "rosterCertificationChecksOn", "rosterConflictChecksOn", "upcomingRosterCertificationGaps", "upcomingRosterConflicts" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var department = await departments.GetDepartmentByIdAsync(actor.DepartmentId, true) ?? throw new InvalidOperationException("Department unavailable.");
			var policy = await roster.GetPolicyAsync(actor.DepartmentId, true) ?? throw new InvalidOperationException("Setting unavailable.");
			var certificationsOn = policy.Qualification != RosterQualificationModes.Off;
			var conflictsOn = !policy.HideConflicts;

			var gaps = 0;
			var conflicts = 0;
			if (certificationsOn || conflictsOn)
			{
				var localToday = now.TimeConverter(department).Date;
				var checks = (certificationsOn ? RosterChecks.Certifications : RosterChecks.None) | (conflictsOn ? RosterChecks.Conflicts : RosterChecks.None) |
				             RosterChecks.Strict;
				// Seven local dates, inclusive: today through day 6.
				var schedules = await roster.GetSchedulesForLocalDatesAsync(actor.DepartmentId, localToday, localToday.AddDays(LookAheadDays - 1), null, checks, ct)
					?? throw new InvalidOperationException("Roster unavailable.");
				ct.ThrowIfCancellationRequested();

				var nowUtc = DateTime.SpecifyKind(now, DateTimeKind.Utc);
				var entries = schedules
					.Where(s => s?.Day != null && s.EndsOnUtc > nowUtc)
					.SelectMany(s => (s.Roster ?? new List<ShiftDayRosterEntry>()).Where(r => r != null && r.IsOnDuty()))
					.ToList();
				gaps = entries.Count(r => r.CertificationWarnings != null && r.CertificationWarnings.Count > 0);
				conflicts = entries.Count(r => r.Conflicts != null && r.Conflicts.Count > 0);
			}

			ConfigurationEvidence Count(string id, int value) => new(id, EvidenceState.Known, SourceId, "roster-checks-v1", now, Number: value);
			return new[]
			{
				new ConfigurationEvidence("rosterCertificationChecksOn", EvidenceState.Known, SourceId, "roster-checks-v1", now, Boolean: certificationsOn),
				new ConfigurationEvidence("rosterConflictChecksOn", EvidenceState.Known, SourceId, "roster-checks-v1", now, Boolean: conflictsOn),
				Count("upcomingRosterCertificationGaps", gaps),
				Count("upcomingRosterConflicts", conflicts)
			};
		}
	}
}
