using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Services.AdminAssist;

namespace Resgrid.Tests.AdminAssist
{
	/// <summary>Shifts SM1 roster checks evidence: counts on-duty entries with certification gaps or overlaps over the next week, per the roster settings.</summary>
	[TestFixture]
	public class RosterChecksEvidenceTests
	{
		private static readonly AdminAssistActor Actor = new(7, "admin");
		private static readonly DateTime Now = new(2026, 11, 1, 8, 30, 0, DateTimeKind.Utc);

		private static ShiftDaySchedule Schedule(DateTime endsUtc, params ShiftDayRosterEntry[] roster) =>
			new ShiftDaySchedule { Day = new ShiftDay { ShiftDayId = 1, Day = endsUtc.Date }, EndsOnUtc = endsUtc, StartsOnUtc = endsUtc.AddHours(-12), Roster = roster.ToList() };

		private static (RosterChecksEvidenceSource Source, Mock<IRosterService> Roster) Create(ShiftRosterPolicy policy, List<ShiftDaySchedule> schedules)
		{
			var roster = new Mock<IRosterService>();
			roster.Setup(r => r.GetPolicyAsync(7, true)).ReturnsAsync(policy);
			roster.Setup(r => r.GetSchedulesForLocalDatesAsync(7, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(schedules);
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(7, true)).ReturnsAsync(new Department { DepartmentId = 7, TimeZone = "UTC" });
			return (new RosterChecksEvidenceSource(roster.Object, departments.Object), roster);
		}

		[Test]
		public async Task Counts_on_duty_entries_with_gaps_and_overlaps_on_days_not_yet_over()
		{
			var gap = new ShiftDayRosterEntry { UserId = "a", CertificationWarnings = new List<RosterCertificationWarning> { new RosterCertificationWarning { RoleId = 1 } } };
			var overlap = new ShiftDayRosterEntry { UserId = "b", Conflicts = new List<RosterConflict> { new RosterConflict { Kind = RosterConflictKinds.Deployment } } };
			var pending = new ShiftDayRosterEntry { UserId = "c", ApprovalPending = true, CertificationWarnings = new List<RosterCertificationWarning> { new RosterCertificationWarning { RoleId = 1 } } };
			var over = new ShiftDayRosterEntry { UserId = "d", Conflicts = new List<RosterConflict> { new RosterConflict { Kind = RosterConflictKinds.Segment } } };
			var (source, roster) = Create(new ShiftRosterPolicy(), new List<ShiftDaySchedule>
			{
				Schedule(Now.AddHours(10), gap, overlap, pending),
				Schedule(Now.AddHours(-1), over)
			});

			var result = (await source.ReadAsync(Actor, Now, CancellationToken.None)).ToDictionary(e => e.Id);

			Assert.That(result["rosterCertificationChecksOn"].Boolean, Is.True);
			Assert.That(result["rosterConflictChecksOn"].Boolean, Is.True);
			Assert.That(result["upcomingRosterCertificationGaps"].Number, Is.EqualTo(1), "pending sign-ups are not on duty");
			Assert.That(result["upcomingRosterConflicts"].Number, Is.EqualTo(1), "a day already over is not upcoming");
			roster.Verify(r => r.GetSchedulesForLocalDatesAsync(7, Now.Date, Now.Date.AddDays(6), null, RosterChecks.All | RosterChecks.Strict, It.IsAny<CancellationToken>()),
				Times.Once, "seven local dates, and a check that cannot run fails the read");
		}

		[Test]
		public async Task Checks_the_department_turned_off_are_not_read()
		{
			var (source, roster) = Create(new ShiftRosterPolicy { QualificationMode = (int)RosterQualificationModes.Off, HideConflicts = true }, new List<ShiftDaySchedule>());

			var result = (await source.ReadAsync(Actor, Now, CancellationToken.None)).ToDictionary(e => e.Id);

			Assert.That(result["rosterCertificationChecksOn"].Boolean, Is.False);
			Assert.That(result["rosterConflictChecksOn"].Boolean, Is.False);
			Assert.That(result["upcomingRosterCertificationGaps"].Number, Is.EqualTo(0));
			roster.Verify(r => r.GetSchedulesForLocalDatesAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<RosterChecks>(),
				It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public void A_failed_roster_read_fails_the_source()
		{
			var (source, roster) = Create(new ShiftRosterPolicy(), null);
			roster.Setup(r => r.GetSchedulesForLocalDatesAsync(7, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, It.IsAny<RosterChecks>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new RosterUnavailableException(7, new InvalidOperationException()));

			Assert.ThrowsAsync<RosterUnavailableException>(() => source.ReadAsync(Actor, Now, CancellationToken.None));
		}
	}
}
