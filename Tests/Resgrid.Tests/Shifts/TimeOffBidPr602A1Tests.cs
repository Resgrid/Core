using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review pass (fork A1) on TimeOffService.GrantBidAsync, the time off a vacation bid pick books: a type that needs a document is
	/// refused (ordinary approval refuses it without a completed file); when the policy counts per-shift-day places the roster read is strict
	/// (a failed read throws before anything is written, so the pick stays retryable), and otherwise a failed read still grants on the window.
	/// </summary>
	[TestFixture]
	public class TimeOffBidPr602A1Tests
	{
		private const int Dept = 7;
		private const string Member = "member-1";
		private const string Admin = "admin";

		private Mock<ITimeOffTypesRepository> _types;
		private Mock<ITimeOffRequestsRepository> _requests;
		private Mock<ITimeOffSlotClaimsRepository> _slots;
		private Mock<IShiftsService> _shifts;
		private Mock<IMemberLeaveService> _leave;
		private TimeOffPolicy _policy;
		private TimeOffService _service;

		private static readonly DateTime First = DateTime.UtcNow.Date.AddDays(30);

		[SetUp]
		public void SetUp()
		{
			_types = new Mock<ITimeOffTypesRepository>();
			var policies = new Mock<ITimeOffPoliciesRepository>();
			_requests = new Mock<ITimeOffRequestsRepository>();
			var decisions = new Mock<ITimeOffDecisionsRepository>();
			_slots = new Mock<ITimeOffSlotClaimsRepository>();
			var departments = new Mock<IDepartmentsService>();
			var groups = new Mock<IDepartmentGroupsService>();
			_shifts = new Mock<IShiftsService>();
			_leave = new Mock<IMemberLeaveService>();
			var flags = new Mock<IFeatureToggleService>();
			TimeOffService.ResetSweepCursor();

			flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsTimeOff, Dept, It.IsAny<bool>(), It.IsAny<IDictionary<string, string>>())).ReturnsAsync(true);
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "Eastern Standard Time", ManagingUserId = Admin });
			departments.Setup(d => d.GetDepartmentMemberAsync(Member, Dept, It.IsAny<bool>())).ReturnsAsync(new DepartmentMember { DepartmentId = Dept, UserId = Member });
			groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, int>());
			groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember>());

			_policy = new TimeOffPolicy { TimeOffPolicyId = 3, DepartmentId = Dept, ApprovalMode = (int)TimeOffApprovalModes.Supervisors, MaxOffPerShiftDay = 1 };
			policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(() => new List<TimeOffPolicy> { _policy });
			_types.Setup(t => t.GetForDepartmentAsync(Dept)).ReturnsAsync(new List<TimeOffType>
			{
				new TimeOffType { TimeOffTypeId = 1, DepartmentId = Dept, Name = "Vacation", RequiresApproval = true },
				new TimeOffType { TimeOffTypeId = 2, DepartmentId = Dept, Name = "Medical", RequiresApproval = true, RequiresDocumentation = true }
			});

			_requests.Setup(r => r.InsertAsync(It.IsAny<TimeOffRequest>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((TimeOffRequest r, CancellationToken c, bool f) => { r.TimeOffRequestId = 55; return r; });
			_requests.Setup(r => r.GetOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<string>()))
				.ReturnsAsync(new List<TimeOffRequest>());
			decisions.Setup(d => d.InsertAsync(It.IsAny<TimeOffDecision>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((TimeOffDecision d, CancellationToken c, bool f) => d);
			_slots.Setup(s => s.TryClaimAsync(Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(true);
			_leave.Setup(l => l.SyncTimeOffAsync(Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>())).ReturnsAsync(new MemberLeavePeriod { DepartmentId = Dept, Source = (int)MemberLeaveSources.TimeOff });
			// The roster cannot be read.
			_shifts.Setup(s => s.GetShiftDaySchedulesOverlappingAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>()))
				.ThrowsAsync(new InvalidOperationException("The roster could not be read."));

			_service = new TimeOffService(_types.Object, policies.Object, new Mock<ITimeOffBlackoutsRepository>().Object, _requests.Object, decisions.Object,
				new Mock<ITimeOffRequestFilesRepository>().Object, _slots.Object, departments.Object, groups.Object, new Mock<IPersonnelRolesService>().Object,
				new Mock<IPermissionsService>().Object, _shifts.Object, _leave.Object, new Mock<IUserStateService>().Object, flags.Object, new Mock<IApprovalGateService>().Object,
				new Lazy<IApprovalChainService>(() => new Mock<IApprovalChainService>().Object), new Lazy<IProtectedWriteService>(() => new Mock<IProtectedWriteService>().Object),
				new Lazy<IProtectedReadService>(() => new Mock<IProtectedReadService>().Object), new Mock<IProtectedGrantContext>().Object,
				new Lazy<ICommunicationService>(() => new Mock<ICommunicationService>().Object), new Mock<IDepartmentSettingsService>().Object,
				new Mock<IUserProfileService>().Object, new Mock<IEventAggregator>().Object, new Lazy<IAuthorizationService>(() => new Mock<IAuthorizationService>().Object),
				new Mock<IUnitOfWork>().Object);
		}

		[TearDown]
		public void TearDown() => TimeOffService.ResetSweepCursor();

		private Task<TimeOffResult> Grant(int typeId) => _service.GrantBidAsync(Dept, Member, typeId, First, First.AddDays(2), "bid:pick-1", Admin);

		private void VerifyNothingWritten() =>
			_requests.Verify(r => r.InsertAsync(It.IsAny<TimeOffRequest>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);

		[Test]
		public async Task A_type_that_needs_a_document_is_refused()
		{
			var result = await Grant(2);

			result.Refusal.Should().Be(TimeOffRefusals.DocumentRequired);
			VerifyNothingWritten();
		}

		[Test]
		public async Task With_per_shift_day_places_a_roster_that_cannot_be_read_stops_the_grant_before_anything_is_written()
		{
			Func<Task> grant = () => Grant(1);

			await grant.Should().ThrowAsync<InvalidOperationException>("the pick is retried instead of approving leave whose shift days nobody counted");
			VerifyNothingWritten();
		}

		[Test]
		public async Task Without_per_shift_day_places_a_roster_that_cannot_be_read_still_grants_on_the_window()
		{
			_policy.MaxOffPerShiftDay = null;

			var result = await Grant(1);

			result.Success.Should().BeTrue(result.Refusal.ToString());
			result.Request.State.Should().Be((int)TimeOffRequestStates.Approved);
		}
	}
}
