using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Tests.Helpers;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public class ExternalResourcePagingServiceTests
	{
		private const int DepartmentId = 7;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IDepartmentGroupsRepository> _groups;
		private Mock<IUnitsRepository> _units;
		private ExternalResourcePagingService _service;

		[SetUp]
		public void SetUp()
		{
			_settings = new Mock<IDepartmentSettingsService>();
			_groups = new Mock<IDepartmentGroupsRepository>();
			_units = new Mock<IUnitsRepository>();

			// An external organization with a station under it, and an own station.
			_groups.Setup(x => x.GetAllGroupsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new[]
			{
				new DepartmentGroup { DepartmentGroupId = 1, DepartmentId = DepartmentId, IsExternal = true },
				new DepartmentGroup { DepartmentGroupId = 2, DepartmentId = DepartmentId, ParentDepartmentGroupId = 1, Members = new List<DepartmentGroupMember> { new() { UserId = "Partner" } } },
				new DepartmentGroup { DepartmentGroupId = 3, DepartmentId = DepartmentId, Members = new List<DepartmentGroupMember> { new() { UserId = "own" } } }
			});
			_units.Setup(x => x.GetAllUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(new[]
			{
				new Unit { UnitId = 20, DepartmentId = DepartmentId, StationGroupId = 2 },
				new Unit { UnitId = 30, DepartmentId = DepartmentId, StationGroupId = 3 },
				new Unit { UnitId = 40, DepartmentId = DepartmentId }
			});
			_service = new ExternalResourcePagingService(_settings.Object, _groups.Object, _units.Object);
		}

		[Test]
		public async Task By_default_an_external_groups_units_and_people_are_held_back_and_nobody_else()
		{
			(await _service.IsUnitHeldBackAsync(DepartmentId, 20)).Should().BeTrue("its station sits under an external group");
			(await _service.IsUnitHeldBackAsync(DepartmentId, 30)).Should().BeFalse();
			(await _service.IsUnitHeldBackAsync(DepartmentId, 40)).Should().BeFalse("a unit with no station is the department's own");
			(await _service.IsMemberHeldBackAsync(DepartmentId, "partner")).Should().BeTrue();
			(await _service.IsMemberHeldBackAsync(DepartmentId, "own")).Should().BeFalse();
			(await _service.GetHeldBackGroupIdsAsync(DepartmentId)).Should().BeEquivalentTo(new[] { 1, 2 });
			_groups.Verify(x => x.GetAllGroupsByDepartmentIdAsync(DepartmentId), Times.Once, "a broadcast asks about every recipient");
		}

		[Test]
		public async Task With_the_setting_on_nobody_is_held_back()
		{
			_settings.Setup(x => x.GetPageExternalResourcesAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(true);

			(await _service.IsUnitHeldBackAsync(DepartmentId, 20)).Should().BeFalse();
			(await _service.IsMemberHeldBackAsync(DepartmentId, "Partner")).Should().BeFalse();
			(await _service.GetHeldBackGroupIdsAsync(DepartmentId)).Should().BeEmpty();
		}

		[Test]
		public async Task A_failed_read_pages_everyone()
		{
			_units.Setup(x => x.GetAllUnitsByDepartmentIdAsync(DepartmentId)).ThrowsAsync(new TimeoutException());

			(await _service.IsUnitHeldBackAsync(DepartmentId, 20)).Should().BeFalse();
			(await _service.IsMemberHeldBackAsync(DepartmentId, "Partner")).Should().BeFalse("half an answer is not used");
		}

		[Test, BroadcastEnabled]
		public async Task Nothing_about_a_call_is_sent_to_a_held_back_unit_or_member()
		{
			var push = new Mock<IPushService>();
			var sms = new Mock<ISmsService>();
			var email = new Mock<IEmailService>();
			var voice = new Mock<IOutboundVoiceProvider>();
			var chat = new Mock<IChatbotOutboundService>();
			var profiles = new Mock<IUserProfileService>();
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentMemberAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync(new DepartmentMember());
			var projection = new Mock<IProtectedProjectionService>();
			projection.Setup(x => x.BuildNotificationSafeCallAsync(It.IsAny<int>(), It.IsAny<Call>(), It.IsAny<ProtectedDataEgressChannel>(), It.IsAny<string>()))
				.Returns<int, Call, ProtectedDataEgressChannel, string>((_, c, _, _) => Task.FromResult(c));
			var communication = new CommunicationService(sms.Object, email.Object, push.Object, Mock.Of<IGeoLocationProvider>(), voice.Object, profiles.Object,
				_settings.Object, Mock.Of<ISubscriptionsService>(), Mock.Of<IUserStateService>(), chat.Object, departments.Object, projection.Object,
				new Lazy<IAdpReleaseService>(() => Mock.Of<IAdpReleaseService>()), null, _service);
			var call = new Call { CallId = 5, DepartmentId = DepartmentId, Name = "Test", NatureOfCall = "Test", Department = new Department { Code = "ABCD" } };
			var profile = new UserProfile { UserId = "Partner", SendPush = true, SendEmail = true, SendSms = true, VoiceForCall = true, VoiceCallMobile = true };
			var member = new CallDispatch { CallId = 5, UserId = "Partner" };
			var unit = new CallDispatchUnit { CallId = 5, UnitId = 20 };

			(await communication.SendCallAsync(call, member, null, DepartmentId, profile)).Should().BeFalse("a page not sent must not start reminders");
			(await communication.SendCallRenotificationAsync(call, "Partner", 1, 3, DispatchRenotifyConfig.AllChannels.Aggregate((a, b) => a | b), profile)).Should().BeFalse();
			(await communication.SendCancelCallAsync(call, member, null, DepartmentId, profile)).Should().BeFalse();
			(await communication.SendCallClosedAsync(call, "Partner", DepartmentId, null, call.Department, profile, true, true)).Should().BeFalse();
			(await communication.SendUnitCallAsync(call, unit, null)).Should().BeFalse();
			(await communication.SendUnitCallRenotificationAsync(call, unit, 1, 3, DispatchRenotifyChannels.Push)).Should().BeFalse();
			(await communication.SendCancelUnitCallAsync(call, unit, null)).Should().BeFalse();
			(await communication.SendCallClosedUnitAsync(call, 20, call.Department)).Should().BeFalse();

			push.VerifyNoOtherCalls();
			sms.VerifyNoOtherCalls();
			email.VerifyNoOtherCalls();
			voice.VerifyNoOtherCalls();
			chat.VerifyNoOtherCalls();

			// The same unit send goes out for the department's own.
			await communication.SendUnitCallAsync(call, new CallDispatchUnit { CallId = 5, UnitId = 30 }, null);
			push.Verify(x => x.PushCallUnit(It.IsAny<StandardPushCall>(), 30, It.IsAny<DepartmentCallPriority>()), Times.Once);
			await communication.SendCallClosedUnitAsync(call, 30, call.Department);
			push.Verify(x => x.PushNotificationUnit(It.IsAny<StandardPushMessage>(), 30), Times.Once);
		}
	}
}
