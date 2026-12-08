using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Shifts SM3 crews as a message audience (web compose and v4 SendMessage share <see cref="CrewAudience"/>): a crew label is the crew's
	/// members and "*" whoever is on duty, at send time; recipients are current members only, never the sender or an excluded member.
	/// </summary>
	[TestFixture]
	public class MessageCrewAudienceTests
	{
		private const int Department = 10;
		private static readonly DateTime SentAt = new DateTime(2026, 12, 7, 6, 45, 0, DateTimeKind.Utc);

		[TestCase("C:A platoon", "A platoon")]
		[TestCase(" c:* ", "*")]
		[TestCase("C: B shift ", "B shift")]
		[TestCase("C:", null)]
		[TestCase("G:12", null)]
		[TestCase("P:user", null)]
		[TestCase(null, null)]
		public void A_recipient_id_names_a_crew_only_with_the_crew_prefix(string id, string expected) =>
			CrewAudience.FromRecipientId(id).Should().Be(expected);

		[Test]
		public void Recipient_ids_round_trip_and_labels_are_distinct_without_case()
		{
			CrewAudience.FromRecipientId(CrewAudience.ToRecipientId(CrewAudience.OnDutyCrew)).Should().Be(CrewAudience.OnDutyCrew);
			CrewAudience.Labels(new[]
			{
				new CrewSummary { Crew = "B platoon" }, new CrewSummary { Crew = " A platoon " }, new CrewSummary { Crew = "a platoon" }, new CrewSummary { Crew = " " }, null
			}).Should().Equal("A platoon", "B platoon");
			CrewAudience.Labels(null).Should().BeEmpty();
		}

		[Test]
		public async Task Crews_expand_at_send_time_to_current_members_without_the_sender_or_excluded_members()
		{
			var rotations = new Mock<IShiftRotationService>();
			rotations.Setup(r => r.ResolveCrewAsync(Department, "A platoon", false, SentAt))
				.ReturnsAsync(new List<string> { "member-1", "SENDER", "disabled", "dormant", "foreign", "excluded" });
			rotations.Setup(r => r.ResolveCrewAsync(Department, null, true, SentAt))
				.ReturnsAsync(new List<string> { "MEMBER-1", "member-2" });
			var members = new List<DepartmentMember>
			{
				new DepartmentMember { DepartmentId = Department, UserId = "member-1" },
				new DepartmentMember { DepartmentId = Department, UserId = "member-2", IsHidden = true },
				new DepartmentMember { DepartmentId = Department, UserId = "sender" },
				new DepartmentMember { DepartmentId = Department, UserId = "disabled", IsDisabled = true },
				new DepartmentMember { DepartmentId = Department, UserId = "dormant", ImportActivationState = (int)Resgrid.Model.Onboarding.ImportActivationState.Dormant },
				new DepartmentMember { DepartmentId = 99, UserId = "foreign" },
				new DepartmentMember { DepartmentId = Department, UserId = "excluded" }
			};

			var recipients = await CrewAudience.ResolveRecipientsAsync(rotations.Object, members, Department, new[] { "A platoon", "*", "a platoon" }, SentAt,
				"sender", new[] { "EXCLUDED" });

			recipients.Should().Equal(new[] { "member-1", "member-2" },
				"a hidden member is messaged as a picked person would be; ids keep the department's spelling and each member is added once");
			rotations.Verify(r => r.ResolveCrewAsync(Department, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<DateTime>()), Times.Exactly(2),
				"a label repeated in another case is resolved once");
		}

		[Test]
		public async Task Nothing_resolves_without_crews_or_a_rotation_service()
		{
			var rotations = new Mock<IShiftRotationService>();
			rotations.Setup(r => r.ResolveCrewAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<DateTime>())).ReturnsAsync(new List<string>());
			var members = new List<DepartmentMember> { new DepartmentMember { DepartmentId = Department, UserId = "member-1" } };

			(await CrewAudience.ResolveRecipientsAsync(rotations.Object, members, Department, new[] { "A platoon" }, SentAt, "sender")).Should().BeEmpty();
			(await CrewAudience.ResolveRecipientsAsync(null, members, Department, new[] { "A platoon" }, SentAt, "sender")).Should().BeEmpty();
			(await CrewAudience.ResolveAsync(rotations.Object, Department, null, SentAt)).Should().BeEmpty();
		}

		[Test]
		public async Task A_label_can_resolve_to_its_on_duty_members_only()
		{
			var rotations = new Mock<IShiftRotationService>();
			rotations.Setup(r => r.ResolveCrewAsync(Department, "A platoon", true, SentAt)).ReturnsAsync(new List<string> { "member-1" });

			(await CrewAudience.ResolveAsync(rotations.Object, Department, new[] { "A platoon" }, SentAt, labelsOnDutyOnly: true)).Should().Equal("member-1");
		}
	}
}
