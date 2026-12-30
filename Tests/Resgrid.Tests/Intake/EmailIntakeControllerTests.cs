using System;
using System.Net.Mail;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Intake;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Intake
{
	/// <summary>The SMTP relay's way into email intake: the address lookup and handing the email over.</summary>
	[TestFixture]
	[NonParallelizable]
	public class EmailIntakeControllerTests
	{
		private bool _enabled;
		private IHttpContextAccessor _accessor;
		private IntakeChannel _channel;
		private IntakeResult _outcome;
		private IntakeEnvelope _received;
		private Mock<IIntakeService> _intake;
		private Mock<IEmailSender> _sender;
		private EmailIntakeController _controller;

		[SetUp]
		public void SetUp()
		{
			_enabled = IntakeConfig.Enabled;
			IntakeConfig.Enabled = true;
			_received = null;
			_channel = new IntakeChannel { IntakeChannelId = "ch-1", DepartmentId = 42, ChannelType = (int)IntakeChannelTypes.Email, Address = "hospital" };
			_outcome = new IntakeResult { State = IntakeMessageStates.CallCreated, CallId = 900, DepartmentId = 42, Acknowledgement = "Received." };

			var channels = new Mock<IIntakeChannelsService>();
			channels.Setup(c => c.FindChannelAsync(IntakeChannelTypes.Email, "hospital")).ReturnsAsync(() => _channel);
			_intake = new Mock<IIntakeService>();
			_intake.Setup(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), It.IsAny<CancellationToken>()))
				.Callback((IntakeEnvelope e, CancellationToken _) => _received = e).ReturnsAsync(() => _outcome);
			_sender = new Mock<IEmailSender>();
			_sender.Setup(s => s.SendEmail(It.IsAny<MailMessage>())).ReturnsAsync(true);

			_controller = new EmailIntakeController(channels.Object, _intake.Object, _sender.Object, Resgrid.Tests.Mocks.AllowingAbuseLimiter.Instance)
			{
				ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(Array.Empty<Claim>(), "SystemApiKey")) } }
			};
			_accessor = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = _controller.HttpContext };
		}

		[TearDown]
		public void TearDown()
		{
			IntakeConfig.Enabled = _enabled;
			ClaimsAuthorizationHelper._httpContextAccessor = _accessor;
		}

		private static EmailIntakeInput Input(string code = "hospital") => new EmailIntakeInput
		{
			Code = code, MessageId = "msg-1@mercy.example", Sender = " nurse@mercy.example ", SenderName = "Dana Nurse", Subject = "Transfer request", Body = "Room 4."
		};

		private static T Value<T>(ActionResult<T> result) where T : class => (T)((ObjectResult)result.Result).Value;
		private static int? Status<T>(ActionResult<T> result) => (result.Result as IStatusCodeActionResult)?.StatusCode;

		[Test]
		public async Task the_lookup_names_the_channels_department()
		{
			var result = Value(await _controller.GetChannelByCode("hospital"));

			result.Data.DepartmentId.Should().Be("42");
			result.Data.IntakeChannelId.Should().Be("ch-1");
		}

		[Test]
		public async Task an_address_without_a_channel_or_with_intake_off_is_not_found()
		{
			Value(await _controller.GetChannelByCode("springfieldfire")).Status.Should().Be("not_found");
			Value(await _controller.Receive(Input("springfieldfire"), CancellationToken.None)).Status.Should().Be("not_found");

			IntakeConfig.Enabled = false;
			Value(await _controller.GetChannelByCode("hospital")).Status.Should().Be("not_found");
			_received.Should().BeNull();
		}

		[Test]
		public async Task another_departments_caller_is_refused()
		{
			_controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimaryGroupSid, "7") }, "Bearer"));

			Status(await _controller.GetChannelByCode("hospital")).Should().Be(401);
			Status(await _controller.Receive(Input(), CancellationToken.None)).Should().Be(401);
			_received.Should().BeNull();
		}

		[Test]
		public async Task a_department_caller_reaches_its_own_channel()
		{
			_controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimaryGroupSid, "42") }, "Bearer"));

			Value(await _controller.GetChannelByCode("hospital")).Data.DepartmentId.Should().Be("42");
			Value(await _controller.Receive(Input(), CancellationToken.None)).Data.State.Should().Be("CallCreated");
		}

		[Test]
		public async Task the_email_goes_to_its_channel_and_the_sender_is_told()
		{
			var result = Value(await _controller.Receive(Input(), CancellationToken.None));

			result.Data.State.Should().Be("CallCreated");
			result.Data.CallId.Should().Be("900");
			_received.ChannelType.Should().Be(IntakeChannelTypes.Email);
			_received.IntakeChannelId.Should().Be("ch-1");
			_received.ProviderMessageId.Should().Be("smtp:msg-1@mercy.example");
			_received.Sender.Should().Be("nurse@mercy.example");
			_received.Body.Should().Be("Room 4.");
			_sender.Verify(s => s.SendEmail(It.IsAny<MailMessage>()), Times.Once);
		}

		[Test]
		public async Task an_automatic_email_gets_no_acknowledgement()
		{
			var input = Input();
			input.AutoSubmitted = "auto-generated";

			await _controller.Receive(input, CancellationToken.None);

			_sender.Verify(s => s.SendEmail(It.IsAny<MailMessage>()), Times.Never);
		}

		[Test]
		public async Task a_long_message_id_is_hashed_rather_than_cut()
		{
			var input = Input();
			input.MessageId = new string('a', 300);

			await _controller.Receive(input, CancellationToken.None);

			_received.ProviderMessageId.Should().StartWith("smtp:sha256:").And.HaveLength(12 + 64);
		}

		[TestCase(IntakeMessageStates.Failed, null, 503)]
		[TestCase(IntakeMessageStates.Duplicate, IntakeResultReasons.DuplicateInProgress, 409)]
		[TestCase(IntakeMessageStates.Duplicate, IntakeResultReasons.Duplicate, 200)]
		[TestCase(IntakeMessageStates.SenderNotAllowed, null, 200)]
		public async Task only_an_outcome_a_retry_can_change_is_an_error(IntakeMessageStates state, string reason, int status)
		{
			_outcome = new IntakeResult { State = state, Reason = reason };

			Status(await _controller.Receive(Input(), CancellationToken.None)).Should().Be(status);
			_sender.Verify(s => s.SendEmail(It.IsAny<MailMessage>()), Times.Never);
		}
	}
}
