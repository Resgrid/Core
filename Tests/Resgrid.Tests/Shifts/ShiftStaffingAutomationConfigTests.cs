using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using NUnit.Framework;
using ProtoBuf;
using Resgrid.Model;

namespace Resgrid.Tests.Shifts
{
	/// <summary>Department setting 155 (shift-driven staffing): stored with ProtoBuf, normalized before every save.</summary>
	[TestFixture]
	public class ShiftStaffingAutomationConfigTests
	{
		private static ShiftStaffingAutomationConfig RoundTrip(ShiftStaffingAutomationConfig config)
		{
			using var stream = new MemoryStream();
			Serializer.Serialize(stream, config);
			stream.Position = 0;
			return Serializer.Deserialize<ShiftStaffingAutomationConfig>(stream);
		}

		[Test]
		public void Every_field_survives_a_round_trip()
		{
			var stored = RoundTrip(new ShiftStaffingAutomationConfig
			{
				Enabled = true, SelectedShiftsOnly = true, ShiftIds = new List<int> { 3, 7 }, StartTarget = "12", EndTarget = "b2", StartLeadMinutes = 15,
				EndLagMinutes = 10, ProtectedMeanings = new List<int> { 2, 3 }, HoldoverMaxMinutes = 240
			});

			stored.Enabled.Should().BeTrue();
			stored.SelectedShiftsOnly.Should().BeTrue();
			stored.ShiftIds.Should().Equal(3, 7);
			stored.GetStartTarget().Should().Be("12");
			stored.GetEndTarget().Should().Be("b2");
			stored.StartLeadMinutes.Should().Be(15);
			stored.EndLagMinutes.Should().Be(10);
			stored.ProtectedMeanings.Should().Equal(2, 3);
			stored.HoldoverMaxMinutes.Should().Be(240);
		}

		[Test]
		public void An_empty_setting_reads_as_off_with_the_default_targets()
		{
			var stored = RoundTrip(new ShiftStaffingAutomationConfig());

			stored.Enabled.Should().BeFalse();
			stored.IsOn().Should().BeFalse();
			stored.ShiftIds.Should().BeEmpty();
			stored.ProtectedMeanings.Should().BeEmpty();
			stored.GetStartTarget().Should().Be("b4", "On Shift");
			stored.GetEndTarget().Should().Be("b5", "Off Duty");
		}

		[Test]
		public void Normalized_clamps_minutes_and_cleans_the_lists()
		{
			var normalized = new ShiftStaffingAutomationConfig
			{
				Enabled = true, ShiftIds = new List<int> { 0, -2, 4, 4, 9 }, StartTarget = " b4 ", EndTarget = " 31 ", StartLeadMinutes = 500, EndLagMinutes = -5,
				ProtectedMeanings = new List<int> { (int)StaffingBaseTypes.None, 99, 3, 2, 2 }, HoldoverMaxMinutes = 9999
			}.Normalized();

			normalized.ShiftIds.Should().Equal(4, 9);
			normalized.StartTarget.Should().BeNull("a default target is stored blank so a later default follows");
			normalized.EndTarget.Should().Be("31");
			normalized.StartLeadMinutes.Should().Be(ShiftStaffingAutomationConfig.MaxLeadMinutes);
			normalized.EndLagMinutes.Should().Be(0);
			normalized.ProtectedMeanings.Should().Equal(2, 3);
			normalized.HoldoverMaxMinutes.Should().Be(ShiftStaffingAutomationConfig.MaxHoldoverMinutes);
		}

		[Test]
		public void Chosen_shifts_decide_what_is_covered()
		{
			var config = new ShiftStaffingAutomationConfig { Enabled = true };
			config.CoversShift(5).Should().BeTrue("every shift while no shifts are chosen");

			config.SelectedShiftsOnly = true;
			config.IsOn().Should().BeFalse("chosen shifts with none chosen covers nothing");
			config.CoversShift(5).Should().BeFalse();

			config.SetShiftCovered(5, true).Should().BeTrue();
			config.SetShiftCovered(5, true).Should().BeFalse("already covered");
			config.CoversShift(5).Should().BeTrue();
			config.IsOn().Should().BeTrue();

			config.SetShiftCovered(5, false).Should().BeTrue();
			config.SetShiftCovered(0, true).Should().BeFalse();
			config.ShiftIds.Should().BeEmpty();

			config.Enabled = false;
			config.SetShiftCovered(5, true);
			config.CoversShift(5).Should().BeFalse("off covers nothing");
		}
	}
}
