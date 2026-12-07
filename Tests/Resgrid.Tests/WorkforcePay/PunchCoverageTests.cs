using System;
using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>Holdover in roster-plus-punches mode is only the punched time no rostered slot covers (PR #599 review).</summary>
	[TestFixture]
	public class PunchCoverageTests
	{
		private static readonly DateTime Day = new DateTime(2026, 12, 7);

		private static DateTime At(int hour, int minute = 0) => Day.AddHours(hour).AddMinutes(minute);

		[Test]
		public void a_punch_across_a_split_roster_leaves_only_the_unrostered_hour()
		{
			var gaps = PunchCoverage.Uncovered(At(8), At(17), new[] { (At(8), At(12)), (At(13), At(17)) });

			gaps.Should().Equal(new List<(DateTime, DateTime)> { (At(12), At(13)) });
		}

		[Test]
		public void early_middle_and_late_time_are_each_uncovered()
		{
			var gaps = PunchCoverage.Uncovered(At(7), At(18), new[] { (At(13), At(17)), (At(8), At(12)) });

			gaps.Should().Equal(new List<(DateTime, DateTime)> { (At(7), At(8)), (At(12), At(13)), (At(17), At(18)) });
		}

		[Test]
		public void overlapping_and_touching_slots_merge()
		{
			var gaps = PunchCoverage.Uncovered(At(6), At(20), new[] { (At(8), At(12)), (At(10), At(14)), (At(14), At(16)) });

			gaps.Should().Equal(new List<(DateTime, DateTime)> { (At(6), At(8)), (At(16), At(20)) });
		}

		[Test]
		public void a_punch_inside_the_roster_has_no_holdover()
		{
			PunchCoverage.Uncovered(At(9), At(11, 30), new[] { (At(8), At(17)) }).Should().BeEmpty();
		}

		[Test]
		public void slots_outside_the_punch_are_ignored_and_an_uncovered_punch_is_returned_whole()
		{
			PunchCoverage.Uncovered(At(18), At(22), new[] { (At(8), At(17)), (At(23), At(23, 30)) })
				.Should().Equal(new List<(DateTime, DateTime)> { (At(18), At(22)) });
			PunchCoverage.Uncovered(At(18), At(22), null).Should().Equal(new List<(DateTime, DateTime)> { (At(18), At(22)) });
		}

		[Test]
		public void an_overnight_punch_past_a_slot_ending_at_midnight_is_late_holdover()
		{
			var gaps = PunchCoverage.Uncovered(At(15), At(26), new[] { (At(16), At(24)) });

			gaps.Should().Equal(new List<(DateTime, DateTime)> { (At(15), At(16)), (At(24), At(26)) });
		}

		[Test]
		public void an_empty_or_inverted_punch_has_no_gaps()
		{
			PunchCoverage.Uncovered(At(10), At(10), new[] { (At(8), At(9)) }).Should().BeEmpty();
			PunchCoverage.Uncovered(At(12), At(10), new[] { (At(8), At(9)) }).Should().BeEmpty();
		}
	}
}
