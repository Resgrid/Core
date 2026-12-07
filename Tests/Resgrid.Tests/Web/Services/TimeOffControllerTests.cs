using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.TimeOff;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Shifts SM4 time off v4: every action is 404 while the flag is off, department-local dates and times are read exactly
	/// (yyyy-MM-dd, HH:mm) and bad input is 400, recording for another member needs approver rights, and a request's type, reason, notes
	/// and documents never leave the API for a reader who does not see its details (D14).
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class TimeOffControllerTests
	{
		private const int DepartmentId = 31;
		private const string Member = "member-1";
		private const string Other = "member-2";

		private static readonly Department Department = new Department { DepartmentId = DepartmentId, Name = "Station 31", TimeZone = "Eastern Standard Time" };

		private Mock<ITimeOffService> _timeOff;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;

		[SetUp]
		public void SetUp()
		{
			_timeOff = new Mock<ITimeOffService>();
			_timeOff.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(Department);
			_groups = new Mock<IDepartmentGroupsService>();
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = null;

		[Test]
		public async Task Every_action_is_not_found_while_time_off_is_off()
		{
			_timeOff.Setup(x => x.IsEnabledAsync(DepartmentId)).ReturnsAsync(false);
			var controller = Build();
			var input = new TimeOffRequestInput { TimeOffTypeId = 1, StartDate = "2026-12-20" };

			(await controller.GetTimeOffTypes()).Result.Should().BeOfType<NotFoundResult>();
			(await controller.GetMyTimeOff()).Result.Should().BeOfType<NotFoundResult>();
			(await controller.PreviewTimeOff(input)).Result.Should().BeOfType<NotFoundResult>();
			(await controller.SubmitTimeOff(input, CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();
			(await controller.AttachTimeOffFile(1, Mock.Of<IFormFile>(), CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();
			(await controller.CancelTimeOff(new CancelTimeOffInput { TimeOffRequestId = 1 }, CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();
			(await controller.EndTimeOffEarly(new EndTimeOffEarlyInput { TimeOffRequestId = 1 }, CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();
			(await controller.GetTimeOffRequest(1)).Result.Should().BeOfType<NotFoundResult>();
			(await controller.GetTimeOffFile(1)).Should().BeOfType<NotFoundResult>();
			(await controller.GetTimeOffApprovalQueue()).Result.Should().BeOfType<NotFoundResult>();
			(await controller.DecideTimeOff(new DecideTimeOffInput { TimeOffRequestId = 1, Approve = true }, CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();
			(await controller.GetEmployeesOff()).Result.Should().BeOfType<NotFoundResult>();

			_timeOff.Verify(x => x.SubmitAsync(It.IsAny<TimeOffSubmitInput>(), It.IsAny<CancellationToken>()), Times.Never);
			_timeOff.Verify(x => x.DecideAsync(It.IsAny<TimeOffDecideInput>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task GetTimeOffTypes_seeds_the_defaults_once_and_lists_only_active_types()
		{
			_timeOff.Setup(x => x.EnsureDefaultTypesAsync(DepartmentId, Member, It.IsAny<CancellationToken>())).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 2, DepartmentId = DepartmentId, Name = "Sick", SortOrder = 2 },
				new TimeOffType { TimeOffTypeId = 1, DepartmentId = DepartmentId, Name = "Vacation", SortOrder = 1 },
				new TimeOffType { TimeOffTypeId = 3, DepartmentId = DepartmentId, Name = "Old", IsArchived = true }
			});

			var result = await Build().GetTimeOffTypes();

			var data = ((GetTimeOffTypesResult)((OkObjectResult)result.Result).Value).Data;
			data.Select(t => t.Name).Should().Equal("Vacation", "Sick");
			_timeOff.Verify(x => x.EnsureDefaultTypesAsync(DepartmentId, Member, It.IsAny<CancellationToken>()), Times.Once);
		}

		[TestCase("2026/12/20", null)]
		[TestCase("20-12-2026", null)]
		[TestCase("2026-12-20", "next week")]
		[TestCase("2026-12-20", "2026-12-19")]
		[TestCase("9999-12-31", null)]
		[TestCase("2026-12-20", "9999-12-31")]
		[TestCase("0001-01-01", "2026-12-20")]
		public async Task GetMyTimeOff_rejects_unreadable_or_backwards_dates(string from, string to)
		{
			var result = await Build().GetMyTimeOff(from, to);

			result.Result.Should().BeOfType<BadRequestObjectResult>();
			_timeOff.Verify(x => x.GetMemberRequestsAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);
		}

		[Test]
		public async Task GetMyTimeOff_reads_the_local_dates_as_whole_department_days_and_maps_the_row()
		{
			var request = new TimeOffRequest
			{
				TimeOffRequestId = 9, DepartmentId = DepartmentId, UserId = Member, TimeOffTypeId = 4, State = (int)TimeOffRequestStates.Pending,
				StartsOnUtc = TrainingDueDates.StartOfLocalDayUtc(new DateTime(2026, 12, 21), Department),
				EndsOnUtc = TrainingDueDates.StartOfLocalDayUtc(new DateTime(2026, 12, 23), Department), Hours = 24m, ShiftDays = 1,
				Reason = "private", SubmittedOn = new DateTime(2026, 12, 1, 12, 0, 0)
			};
			_timeOff.Setup(x => x.GetMemberRequestsAsync(DepartmentId, Member, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<TimeOffRequest> { request });
			_timeOff.Setup(x => x.GetTypesAsync(DepartmentId, true)).ReturnsAsync(new List<TimeOffType> { new TimeOffType { TimeOffTypeId = 4, DepartmentId = DepartmentId, Name = "Vacation", Color = "#00aa00" } });
			_timeOff.Setup(x => x.GetPolicyForMemberAsync(DepartmentId, Member)).ReturnsAsync(TimeOffPolicy.BuiltIn(DepartmentId));

			var result = await Build().GetMyTimeOff("2026-12-01", "2026-12-31");

			var data = ((GetMyTimeOffResult)((OkObjectResult)result.Result).Value).Data;
			_timeOff.Verify(x => x.GetMemberRequestsAsync(DepartmentId, Member,
				TrainingDueDates.StartOfLocalDayUtc(new DateTime(2026, 12, 1), Department), TrainingDueDates.StartOfLocalDayUtc(new DateTime(2027, 1, 1), Department)));
			data.Should().ContainSingle();
			var row = data[0];
			row.TimeOffTypeId.Should().Be(4);
			row.TypeName.Should().Be("Vacation");
			row.FirstLocalDate.Should().Be("2026-12-21");
			row.LastLocalDate.Should().Be("2026-12-22");
			row.StateName.Should().Be("Pending");
			row.CanWithdraw.Should().BeTrue();
			row.CanCancel.Should().BeFalse();
			row.StartsOnUtc.Kind.Should().Be(DateTimeKind.Utc);
			typeof(TimeOffRequestResultData).GetProperty("Reason").Should().BeNull("no list carries the reason (D14)");
		}

		[Test]
		public async Task SubmitTimeOff_reads_partial_hours_and_the_end_of_the_day()
		{
			TimeOffSubmitInput sent = null;
			_timeOff.Setup(x => x.SubmitAsync(It.IsAny<TimeOffSubmitInput>(), It.IsAny<CancellationToken>()))
				.Callback<TimeOffSubmitInput, CancellationToken>((input, _) => sent = input)
				.ReturnsAsync(TimeOffResult.Ok(new TimeOffRequest { TimeOffRequestId = 12, State = (int)TimeOffRequestStates.Approved }));

			var result = await Build().SubmitTimeOff(new TimeOffRequestInput
			{
				TimeOffTypeId = 3, StartDate = "2026-12-20", EndDate = "2026-12-28", IsPartial = true, FromTime = "13:30", ToTime = "24:00", Reason = "  "
			}, CancellationToken.None);

			var data = ((TimeOffActionResult)((OkObjectResult)result.Result).Value).Data;
			data.Success.Should().BeTrue();
			data.TimeOffRequestId.Should().Be(12);
			data.StateName.Should().Be("Approved");
			sent.UserId.Should().Be(Member);
			sent.ActingUserId.Should().Be(Member);
			sent.DepartmentId.Should().Be(DepartmentId);
			sent.StartLocalDate.Should().Be(new DateTime(2026, 12, 20));
			sent.EndLocalDate.Should().Be(new DateTime(2026, 12, 20), "a partial request is one day");
			sent.FromTime.Should().Be(new TimeSpan(13, 30, 0));
			sent.ToTime.Should().Be(TimeSpan.FromDays(1));
			sent.Reason.Should().BeNull();
		}

		[TestCase(null, null, false, null, null)]
		[TestCase("2026-12-20T00:00", null, false, null, null)]
		[TestCase("12/20/2026", null, false, null, null)]
		[TestCase("2026-12-20", "2026-13-01", false, null, null)]
		[TestCase("2026-12-20", null, true, "1pm", "15:00")]
		[TestCase("2026-12-20", null, true, "13:00", null)]
		[TestCase("2026-12-20", null, true, "13:00", "25:00")]
		[TestCase("9999-12-31", null, false, null, null)]
		[TestCase("2026-12-20", "9999-12-31", false, null, null)]
		[TestCase("9999-12-31", null, true, "13:00", "15:00")]
		public async Task SubmitTimeOff_rejects_unreadable_dates_and_times(string start, string end, bool partial, string fromTime, string toTime)
		{
			var input = new TimeOffRequestInput { TimeOffTypeId = 3, StartDate = start, EndDate = end, IsPartial = partial, FromTime = fromTime, ToTime = toTime };

			var result = await Build().SubmitTimeOff(input, CancellationToken.None);

			result.Result.Should().BeOfType<BadRequestObjectResult>();
			_timeOff.Verify(x => x.SubmitAsync(It.IsAny<TimeOffSubmitInput>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		/// <summary>The last representable days would overflow the default window (from + 13 days) or the end-exclusive next day: 400, never a 500.</summary>
		[TestCase("9999-12-31", null)]
		[TestCase("9999-12-25", null)]
		[TestCase("2026-12-20", "9999-12-31")]
		[TestCase("0001-01-01", null)]
		public async Task GetEmployeesOff_rejects_dates_outside_the_supported_range(string from, string to)
		{
			var result = await Build().GetEmployeesOff(from, to);

			result.Result.Should().BeOfType<BadRequestObjectResult>();
			_timeOff.Verify(x => x.GetEmployeesOffAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);
		}

		[Test]
		public async Task GetEmployeesOff_reads_an_explicit_end_on_the_last_supported_day()
		{
			_timeOff.Setup(x => x.GetEmployeesOffAsync(DepartmentId, Member, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<TimeOffOffEntry>());

			var result = await Build().GetEmployeesOff("9998-12-20", "9998-12-31");

			result.Result.Should().BeOfType<OkObjectResult>("the default end (from + 13 days) is only computed when to is absent");
			_timeOff.Verify(x => x.GetEmployeesOffAsync(DepartmentId, Member, new DateTime(9998, 12, 20), new DateTime(9998, 12, 31)), Times.Once);
		}

		[Test]
		public async Task Recording_for_another_member_needs_approver_rights()
		{
			_departments.Setup(x => x.GetDepartmentMemberAsync(Other, DepartmentId, It.IsAny<bool>())).ReturnsAsync(new DepartmentMember { UserId = Other, DepartmentId = DepartmentId });
			_timeOff.Setup(x => x.GetActorAsync(DepartmentId, Member)).ReturnsAsync(new TimeOffActor { UserId = Member });
			_timeOff.Setup(x => x.GetPolicyForMemberAsync(DepartmentId, Other)).ReturnsAsync(TimeOffPolicy.BuiltIn(DepartmentId));
			var input = new TimeOffRequestInput { TimeOffTypeId = 3, StartDate = "2026-12-20", ForUserId = Other };

			var submitted = await Build().SubmitTimeOff(input, CancellationToken.None);
			var previewed = await Build().PreviewTimeOff(input);

			((TimeOffActionResult)((OkObjectResult)submitted.Result).Value).Data.RefusalName.Should().Be("NotAllowed");
			((PreviewTimeOffResult)((OkObjectResult)previewed.Result).Value).Data.RefusalName.Should().Be("NotAllowed");
			_timeOff.Verify(x => x.SubmitAsync(It.IsAny<TimeOffSubmitInput>(), It.IsAny<CancellationToken>()), Times.Never);
			_timeOff.Verify(x => x.PreviewAsync(It.IsAny<TimeOffSubmitInput>()), Times.Never);
		}

		[Test]
		public async Task Recording_for_another_member_passes_them_as_the_member_when_the_caller_approves_for_them()
		{
			_departments.Setup(x => x.GetDepartmentMemberAsync(Other, DepartmentId, It.IsAny<bool>())).ReturnsAsync(new DepartmentMember { UserId = Other, DepartmentId = DepartmentId });
			_timeOff.Setup(x => x.GetActorAsync(DepartmentId, Member)).ReturnsAsync(new TimeOffActor { UserId = Member, HoldsApproveTimeOff = true });
			_timeOff.Setup(x => x.GetPolicyForMemberAsync(DepartmentId, Other)).ReturnsAsync(TimeOffPolicy.BuiltIn(DepartmentId));
			TimeOffSubmitInput sent = null;
			_timeOff.Setup(x => x.SubmitAsync(It.IsAny<TimeOffSubmitInput>(), It.IsAny<CancellationToken>()))
				.Callback<TimeOffSubmitInput, CancellationToken>((input, _) => sent = input)
				.ReturnsAsync(TimeOffResult.Refused(TimeOffRefusals.SlotsFull));

			var result = await Build().SubmitTimeOff(new TimeOffRequestInput { TimeOffTypeId = 3, StartDate = "2026-12-20", ForUserId = Other }, CancellationToken.None);

			sent.UserId.Should().Be(Other);
			sent.ActingUserId.Should().Be(Member);
			var reply = (TimeOffActionResult)((OkObjectResult)result.Result).Value;
			reply.Data.Success.Should().BeFalse();
			reply.Data.Refusal.Should().Be((int)TimeOffRefusals.SlotsFull);
			reply.Status.Should().Be("failure");
		}

		[Test]
		public async Task GetTimeOffRequest_keeps_the_type_reason_notes_and_files_from_a_reader_without_details()
		{
			var request = new TimeOffRequest
			{
				TimeOffRequestId = 5, DepartmentId = DepartmentId, UserId = Other, TimeOffTypeId = 2, HasDocument = true, State = (int)TimeOffRequestStates.Approved,
				StartsOnUtc = new DateTime(2026, 12, 21, 5, 0, 0), EndsOnUtc = new DateTime(2026, 12, 22, 5, 0, 0)
			};
			_timeOff.Setup(x => x.GetRequestViewAsync(DepartmentId, 5, Member)).ReturnsAsync(new TimeOffRequestView
			{
				Request = request, MemberName = "Gabriela Dawson", SeesDetails = false,
				// A view that wrongly carries details must still not leak them.
				Type = new TimeOffType { TimeOffTypeId = 2, Name = "Sick" }, Reason = "flu",
				History = new List<TimeOffDecisionView> { new TimeOffDecisionView { Decision = new TimeOffDecision { Outcome = (int)TimeOffDecisionOutcomes.Approved, Note = "get well" }, ActorName = "Chief" } },
				Files = new List<TimeOffRequestFile> { new TimeOffRequestFile { TimeOffRequestFileId = 1, FileName = "note.pdf" } }
			});

			var result = await Build().GetTimeOffRequest(5);

			var data = ((GetTimeOffRequestResult)((OkObjectResult)result.Result).Value).Data;
			data.SeesDetails.Should().BeFalse();
			data.TimeOffTypeId.Should().BeNull();
			data.TypeName.Should().BeNull();
			data.TypeColor.Should().BeNull();
			data.Reason.Should().BeNull();
			data.HasDocument.Should().BeFalse();
			data.Files.Should().BeEmpty();
			data.History.Should().ContainSingle().Which.Note.Should().BeNull();
			data.History[0].OutcomeName.Should().Be("Approved");
			data.MemberName.Should().Be("Gabriela Dawson");
			data.FirstLocalDate.Should().Be("2026-12-21");
		}

		[Test]
		public async Task GetTimeOffRequest_is_not_found_when_the_reader_may_not_see_it()
		{
			_timeOff.Setup(x => x.GetRequestViewAsync(DepartmentId, 5, Member)).ReturnsAsync((TimeOffRequestView)null);

			(await Build().GetTimeOffRequest(5)).Result.Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task GetTimeOffFile_is_not_found_when_the_service_withholds_it()
		{
			_timeOff.Setup(x => x.GetFileAsync(DepartmentId, 8, Member)).ReturnsAsync(((TimeOffRequestFile)null, (byte[])null));

			(await Build().GetTimeOffFile(8)).Should().BeOfType<NotFoundResult>();
		}

		[Test]
		public async Task GetEmployeesOff_reads_at_most_the_service_range()
		{
			var tooWide = await Build().GetEmployeesOff("2026-12-01", "2027-03-05");
			tooWide.Result.Should().BeOfType<BadRequestObjectResult>();

			_timeOff.Setup(x => x.GetEmployeesOffAsync(DepartmentId, Member, new DateTime(2026, 12, 1), new DateTime(2026, 12, 7)))
				.ReturnsAsync(new List<TimeOffOffEntry> { new TimeOffOffEntry { UserId = Other, MemberName = "Kelly Severide", State = 2, FirstLocalDate = new DateTime(2026, 12, 2), LastLocalDate = new DateTime(2026, 12, 3) } });

			var result = await Build().GetEmployeesOff("2026-12-01", "2026-12-07");

			var data = ((GetEmployeesOffResult)((OkObjectResult)result.Result).Value).Data;
			data.Should().ContainSingle();
			data[0].TypeName.Should().BeNull();
			data[0].TypeColor.Should().BeNull();
			data[0].StateName.Should().Be("Approved");
			data[0].FirstLocalDate.Should().Be("2026-12-02");
		}

		private TimeOffController Build()
		{
			var httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Member),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

			return new TimeOffController(_timeOff.Object, _departments.Object, _groups.Object, Mock.Of<IUserProfileService>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext }
			};
		}
	}
}
