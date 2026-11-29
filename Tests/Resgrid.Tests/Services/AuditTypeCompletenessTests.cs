using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Workers.Framework.Logic;
using File = System.IO.File;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Shifts plan §12.3 rule 2: every audit type added from the Workforce Pro tasks slice on (DepartmentTaskCategoryChanged and every
	/// later value), and the two Workforce Pro add-on types whose rows used to read "No Data", ships an English name in
	/// AuditService.GetAuditLogTypeString, an AuditLogType{Name} string in every Security dictionary, and an AuditQueueLogic case that
	/// keeps the event's Before/After instead of saving "No Data". A value appended to AuditLogTypes without all three fails here.
	/// </summary>
	[TestFixture]
	public class AuditTypeCompletenessTests
	{
		private readonly AuditService _service = new AuditService(null, null);

		public static IEnumerable<AuditLogTypes> Guarded() =>
			Enum.GetValues<AuditLogTypes>().Where(t => (int)t >= (int)AuditLogTypes.DepartmentTaskCategoryChanged)
				.Concat(new[] { AuditLogTypes.WorkforceProSeatsChanged, AuditLogTypes.WorkforceProPacksChanged })
				.Distinct();

		/// <summary>The wellness, leave of absence and time report types whose senders already send a safe Before/After (§12.3 "Fix now").</summary>
		public static IEnumerable<AuditLogTypes> SnapshotSenders() => new[]
		{
			AuditLogTypes.MemberLeavePeriodChanged,
			AuditLogTypes.TimeReportCreated, AuditLogTypes.TimeReportUpdated, AuditLogTypes.TimeReportSubmitted, AuditLogTypes.TimeReportApproved,
			AuditLogTypes.TimeReportVoided, AuditLogTypes.TimeReportBilled,
			AuditLogTypes.ResponderExposureRecorded, AuditLogTypes.ResponderExposureUpdated, AuditLogTypes.ResponderExposureConfirmed,
			AuditLogTypes.ResponderExposureDismissed, AuditLogTypes.ResponderExposureVoided, AuditLogTypes.ResponderExposuresExported,
			AuditLogTypes.CallExposureFlagChanged, AuditLogTypes.ResponderScreeningFlagChanged, AuditLogTypes.ResponderFollowUpChanged,
			AuditLogTypes.WellnessSettingsChanged, AuditLogTypes.ExposureIncidentReported, AuditLogTypes.ExposureIncidentStageChanged,
			AuditLogTypes.ExposureIncidentUpdated, AuditLogTypes.ExposureIncidentFollowUpChanged, AuditLogTypes.MemberInjuryReported,
			AuditLogTypes.MemberInjuryUpdated, AuditLogTypes.MemberDutyStatusChanged, AuditLogTypes.MemberReturnedToDuty,
			AuditLogTypes.MemberInjuryVoided, AuditLogTypes.MedicalClearanceRecorded, AuditLogTypes.MedicalClearanceVoided, AuditLogTypes.OshaLogExported
		};

		[Test]
		public void The_guard_covers_the_tasks_slice_and_the_Workforce_Pro_add_on_types()
		{
			Guarded().Should().Contain(new[]
			{
				AuditLogTypes.DepartmentTaskCategoryChanged, AuditLogTypes.DepartmentTaskReassigned, AuditLogTypes.DepartmentTaskCancelledByManager,
				AuditLogTypes.DepartmentTaskReopened, AuditLogTypes.WorkforceProStateChanged, AuditLogTypes.WorkforceProSeatsChanged,
				AuditLogTypes.WorkforceProPacksChanged,
				// SM11 supervisor review.
				AuditLogTypes.ChecklistReviewPolicyChanged, AuditLogTypes.ChecklistReviewApproved, AuditLogTypes.ChecklistReviewReturned,
				AuditLogTypes.ChecklistReviewsBatchAcknowledged
			});
		}

		[TestCaseSource(nameof(Guarded))]
		public void A_guarded_audit_type_has_an_English_name(AuditLogTypes type)
		{
			_service.GetAuditLogTypeString(type).Should().NotStartWith("Unknown (", $"{type} needs a case in AuditService.GetAuditLogTypeString");
		}

		[TestCaseSource(nameof(Guarded))]
		public void A_guarded_audit_type_is_named_in_every_Security_dictionary(AuditLogTypes type)
		{
			var files = Directory.GetFiles(ResourceDirectory(), "Security.*.resx");
			files.Select(f => Path.GetFileNameWithoutExtension(f).Substring("Security.".Length))
				.Should().BeEquivalentTo(SupportedLocales.GetSupportedCultures(), "every supported language has its own Security dictionary");

			foreach (var file in files)
			{
				var resources = XDocument.Load(file).Root!.Elements("data")
					.ToDictionary(e => (string)e.Attribute("name")!, e => (string)e.Element("value") ?? string.Empty, StringComparer.Ordinal);
				resources.TryGetValue("AuditLogType" + type, out var value).Should().BeTrue($"{Path.GetFileName(file)} needs AuditLogType{type}");
				value.Should().NotBeNullOrWhiteSpace($"{Path.GetFileName(file)} AuditLogType{type}");
			}
		}

		[TestCaseSource(nameof(Guarded))]
		public async Task A_guarded_audit_type_keeps_its_change_through_the_audit_queue(AuditLogTypes type)
		{
			var log = await Build(type, JsonConvert.SerializeObject(new { id = "row-1", state = "Open", packs = 1 }),
				JsonConvert.SerializeObject(new { id = "row-1", state = "Done", packs = 2 }));

			log.Data.Should().NotBe("No Data", $"{type} needs an AuditQueueLogic case that stores its Before/After");
			log.Data.Should().Contain("Open").And.Contain("Done");
			log.Message.Should().NotBeNullOrWhiteSpace();
		}

		[TestCaseSource(nameof(SnapshotSenders))]
		public async Task Wellness_leave_and_time_report_audits_keep_their_snapshot_through_the_audit_queue(AuditLogTypes type)
		{
			var log = await Build(type, JsonConvert.SerializeObject(new { id = "row-1", status = "Open" }), JsonConvert.SerializeObject(new { id = "row-1", status = "Closed" }));

			log.Data.Should().NotBe("No Data", $"{type}'s sender puts a Before/After on the event");
			log.Data.Should().Contain("Open").And.Contain("Closed");
		}

		[Test]
		public async Task A_seat_change_names_the_member_and_records_the_switch()
		{
			var log = await Build(AuditLogTypes.WorkforceProSeatsChanged, "{\"enabled\":false,\"userId\":\"member-1\"}", "{\"enabled\":true,\"userId\":\"member-1\"}",
				target: "member-1", ip: "198.51.100.2");

			log.Message.Should().Be("Matt Casey switched Workforce Pro on for Sam Diaz");
			log.Data.Should().Be("userId: member-1" + Environment.NewLine + "enabled: false -> true");
			log.ObjectId.Should().Be("member-1");
			log.IpAddress.Should().Be("198.51.100.2");
		}

		[Test]
		public async Task A_pack_change_names_the_packs_before_and_after()
		{
			var log = await Build(AuditLogTypes.WorkforceProPacksChanged, "{\"packs\":1,\"monthly\":119.0}", "{\"packs\":3,\"monthly\":357.0,\"scheduledFor\":null,\"chargedNow\":158.67}");

			log.Message.Should().Be("Matt Casey changed the Workforce Pro packs from 1 to 3");
			log.Data.Should().Contain("packs: 1 -> 3");
		}

		[Test]
		public async Task A_leave_of_absence_audit_never_records_the_note_text()
		{
			var before = JsonConvert.SerializeObject(new { MemberLeavePeriodId = 4, UserId = "member-1", Kind = 1, Note = "Knee surgery, back in May", StartsOn = "2026-03-01T08:00:00Z" });
			var after = JsonConvert.SerializeObject(new { MemberLeavePeriodId = 4, UserId = "member-1", Kind = 2, Note = "Deployment with the reserve", StartsOn = "2026-03-01T08:00:00Z" });

			var log = await Build(AuditLogTypes.MemberLeavePeriodChanged, before, after);

			log.Message.Should().Be("Matt Casey changed a leave of absence for Sam Diaz");
			log.Data.Should().StartWith("MemberLeavePeriodId: 4");
			log.Data.Should().Contain("Kind: Medical -> Military").And.Contain("Note: (set) -> (changed)");
			log.Data.Should().NotContain("Knee").And.NotContain("reserve");
			log.ObjectId.Should().Be("member-1", "the member on leave is the row's subject");

			var removed = await Build(AuditLogTypes.MemberLeavePeriodChanged, before, null);
			removed.Message.Should().Be("Matt Casey removed a leave of absence for Sam Diaz");
			removed.Data.Should().NotContain("Knee");
		}

		[Test]
		public async Task A_wellness_audit_takes_the_member_it_is_about_as_its_subject()
		{
			var log = await Build(AuditLogTypes.MemberDutyStatusChanged, "{\"id\":\"inj-1\",\"user\":\"member-1\",\"duty\":\"FullDuty\"}",
				"{\"id\":\"inj-1\",\"user\":\"member-1\",\"duty\":\"LightDuty\"}");

			log.Data.Should().Be("id: inj-1" + Environment.NewLine + "duty: FullDuty -> LightDuty");
			log.ObjectId.Should().Be("member-1");
		}

		private static Task<AuditLog> Build(AuditLogTypes type, string before, string after, string target = null, string ip = null)
		{
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetProfileByUserIdAsync("actor", It.IsAny<bool>()))
				.ReturnsAsync(new UserProfile { UserId = "actor", FirstName = "Matt", LastName = "Casey" });
			profiles.Setup(x => x.GetProfileByUserIdAsync("member-1", It.IsAny<bool>()))
				.ReturnsAsync(new UserProfile { UserId = "member-1", FirstName = "Sam", LastName = "Diaz" });
			var audit = new Mock<IAuditService>();
			audit.Setup(a => a.GetAuditLogTypeString(It.IsAny<AuditLogTypes>())).Returns((AuditLogTypes t) => t.ToString());

			return AuditQueueLogic.BuildAuditLogAsync(
				new AuditEvent { DepartmentId = 1, UserId = "actor", Type = type, Before = before, After = after, TargetUserId = target, IpAddress = ip },
				profiles.Object, audit.Object);
		}

		private static string ResourceDirectory()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln"))) directory = directory.Parent;
			return Path.Combine(directory?.FullName ?? throw new DirectoryNotFoundException("Repository root unavailable."),
				"Core", "Resgrid.Localization", "Areas", "User", "Security");
		}
	}
}
