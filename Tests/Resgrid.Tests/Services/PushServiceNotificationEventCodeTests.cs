using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// The event code is the only field that reaches the device with a caller-supplied value, and
	/// communication test push confirmation depends on it round-tripping the response token. The
	/// return value matters just as much: a caller that reports delivery cannot distinguish a real
	/// send from a swallowed provider failure unless this method says so.
	/// </summary>
	[TestFixture]
	public class PushServiceNotificationEventCodeTests
	{
		private const int DepartmentId = 23;
		private const string UserId = "event-code-user";
		private const string DepartmentCode = "DEPT";

		private Mock<INovuProvider> _novuProvider;
		private PushService _pushService;
		private bool _departmentWasAlreadyBypassed;

		[SetUp]
		public void SetUp()
		{
			_departmentWasAlreadyBypassed = SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Contains(DepartmentId);
			SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Add(DepartmentId);

			_novuProvider = new Mock<INovuProvider>();

			_novuProvider
				.Setup(x => x.SendUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>()))
				.ReturnsAsync(true);

			_pushService = new PushService(
				new Mock<IPushLogsService>().Object,
				new Mock<IUserProfileService>().Object,
				_novuProvider.Object,
				new Mock<IUnitsService>().Object,
				Mock.Of<ICacheProvider>());
		}

		[TearDown]
		public void TearDown()
		{
			if (!_departmentWasAlreadyBypassed)
				SystemBehaviorConfig.BypassDoNotBroadcastDepartments.Remove(DepartmentId);
		}

		private static UserProfile PushEnabledProfile()
		{
			return new UserProfile { UserId = UserId, SendNotificationPush = true };
		}

		private static StandardPushMessage Message(string id = null, string departmentCode = DepartmentCode)
		{
			return new StandardPushMessage
			{
				DepartmentId = DepartmentId,
				DepartmentCode = departmentCode,
				MessageId = 42,
				Title = "Communication Test",
				SubTitle = "Body",
				Id = id
			};
		}

		[Test]
		public async Task should_send_a_supplied_event_code_through_to_novu()
		{
			await _pushService.PushNotification(Message("CT:9f2c4a1b"), UserId, PushEnabledProfile());

			_novuProvider.Verify(x => x.SendUserNotification(It.IsAny<string>(), It.IsAny<string>(), UserId, DepartmentCode,
				"CT:9f2c4a1b", It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task should_fall_back_to_the_message_id_event_code_when_none_is_supplied()
		{
			await _pushService.PushNotification(Message(), UserId, PushEnabledProfile());

			// Existing notification callers set no Id and must keep their "N{MessageId}" codes.
			_novuProvider.Verify(x => x.SendUserNotification(It.IsAny<string>(), It.IsAny<string>(), UserId, DepartmentCode,
				"N42", It.IsAny<string>()), Times.Once);
		}

		[TestCase("W:5f0c1e2a-0000-4000-8000-000000000001", "W:5f0c1e2a-0000-4000-8000-000000000001")]
		[TestCase(null, "M42")]
		public async Task message_push_uses_a_supplied_event_code_and_otherwise_the_message_id(string id, string expected)
		{
			await _pushService.PushMessage(Message(id), UserId, new UserProfile { UserId = UserId, SendMessagePush = true });

			_novuProvider.Verify(x => x.SendUserMessage(It.IsAny<string>(), It.IsAny<string>(), UserId, DepartmentCode,
				expected, It.IsAny<string>()), Times.Once);
		}

		[Test]
		public async Task should_report_failure_when_the_user_has_push_turned_off()
		{
			var result = await _pushService.PushNotification(Message("CT:token"), UserId,
				new UserProfile { UserId = UserId, SendNotificationPush = false });

			result.Should().BeFalse();
			_novuProvider.Verify(x => x.SendUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
				It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task should_report_failure_when_novu_rejects_the_message()
		{
			_novuProvider
				.Setup(x => x.SendUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>()))
				.ReturnsAsync(false);

			var result = await _pushService.PushNotification(Message("CT:token"), UserId, PushEnabledProfile());

			// Previously this returned true unconditionally, so a communication test reported a send
			// that never happened.
			result.Should().BeFalse();
		}

		[Test]
		public async Task should_report_failure_when_novu_throws()
		{
			_novuProvider
				.Setup(x => x.SendUserNotification(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>()))
				.ThrowsAsync(new System.Exception("novu down"));

			var result = await _pushService.PushNotification(Message("CT:token"), UserId, PushEnabledProfile());

			result.Should().BeFalse();
		}

		[Test]
		public async Task should_report_failure_when_the_department_has_no_code()
		{
			// Novu subscribers are keyed by department code; without one there is no transport to send on.
			var result = await _pushService.PushNotification(Message("CT:token", departmentCode: null), UserId, PushEnabledProfile());

			result.Should().BeFalse();
		}

		[Test]
		public async Task should_report_success_when_novu_accepts()
		{
			var result = await _pushService.PushNotification(Message("CT:token"), UserId, PushEnabledProfile());

			result.Should().BeTrue();
		}
	}
}
