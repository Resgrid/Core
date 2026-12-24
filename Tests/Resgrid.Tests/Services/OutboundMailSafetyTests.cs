using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MimeKit;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture, NonParallelizable]
	public class SharedMessageMailTests
	{
		private bool _doNotBroadcast;
		private Mock<IEmailProvider> _provider;
		private Mock<IAmazonEmailSender> _listSender;
		private EmailService _service;

		[SetUp]
		public void SetUp()
		{
			_doNotBroadcast = SystemBehaviorConfig.DoNotBroadcast;
			SystemBehaviorConfig.DoNotBroadcast = false;
			_provider = new Mock<IEmailProvider>();
			_listSender = new Mock<IAmazonEmailSender>();
			_service = new EmailService(Mock.Of<IUserProfileService>(), Mock.Of<IUsersService>(), Mock.Of<IGeoLocationProvider>(), _provider.Object,
				Mock.Of<IDepartmentsService>(), Mock.Of<ICallEmailProvider>(), Mock.Of<IEmailSender>(), _listSender.Object, Mock.Of<IDepartmentProfileMediaService>());
		}

		[TearDown]
		public void TearDown() => SystemBehaviorConfig.DoNotBroadcast = _doNotBroadcast;

		[Test]
		public async Task Every_member_gets_the_protocol_codes_once()
		{
			var natures = new List<string>();
			_provider.Setup(p => p.SendCallMail(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DepartmentEmailBranding>()))
				.Callback(new InvocationAction(i => natures.Add((string)i.Arguments[4])))
				.ReturnsAsync(true);
			var call = new Call
			{
				CallId = 1, DepartmentId = 7, Name = "Fall", NatureOfCall = "Fall from a ladder", Address = "1 Main St", LoggedOn = DateTime.UtcNow,
				Protocols = new List<CallProtocol> { new CallProtocol { Data = "17D" } }
			};

			// The broadcast hands every recipient the same call.
			foreach (var member in new[] { "a", "b", "c" })
				await _service.SendCallAsync(call, new CallDispatch { UserId = member, User = new IdentityUser { Email = member + "@example.org" } },
					new UserProfile { UserId = member, SendEmail = true, EmailVerified = true });

			natures.Should().Equal("Fall from a ladder (17D)", "Fall from a ladder (17D)", "Fall from a ladder (17D)");
			call.NatureOfCall.Should().Be("Fall from a ladder");
		}

		[Test]
		public async Task A_list_message_carries_only_its_own_recipient()
		{
			var sent = new List<(int ReturnPaths, string ReturnPath, int Copies)>();
			_listSender.Setup(s => s.SendDistributionListEmail(It.IsAny<MimeMessage>()))
				.Callback((MimeMessage m) => sent.Add((m.Headers.Count(h => h.Id == HeaderId.ReturnPath), m.Headers[HeaderId.ReturnPath], m.Cc.Count + m.Bcc.Count)))
				.ReturnsAsync(true);
			var message = new MimeMessage { Subject = "Drill", Body = new TextPart("plain") { Text = "Tonight" } };
			message.Cc.Add(new MailboxAddress("Everyone", "everyone@example.org"));

			await _service.SendDistributionListEmail(message, "first@example.org", "First", "crew", "crew@lists.example.org");
			await _service.SendDistributionListEmail(message, "second@example.org", "Second", "crew", "crew@lists.example.org");

			sent.Should().HaveCount(2).And.OnlyContain(x => x.ReturnPaths == 1 && x.Copies == 0);
			sent[1].ReturnPath.Should().Contain("second=example.org").And.NotContain("first=example.org");
		}
	}

	[TestFixture]
	public class InboundSenderAuthenticationTests
	{
		private const string From = "dispatch@county.example";

		private static KeyValuePair<string, string>[] Headers(params string[] namesAndValues) =>
			Enumerable.Range(0, namesAndValues.Length / 2).Select(i => new KeyValuePair<string, string>(namesAndValues[i * 2], namesAndValues[i * 2 + 1])).ToArray();

		[TestCase("Pass (sender SPF authorized) identity=mailfrom; client-ip=192.0.2.1; envelope-from=dispatch@county.example; receiver=x", true)]
		[TestCase("Pass (sender SPF authorized) identity=mailfrom; envelope-from=bounce@mail.county.example; receiver=x", true)]
		[TestCase("Pass (sender SPF authorized) identity=mailfrom; envelope-from=me@attacker.example; receiver=x", false)]
		[TestCase("Fail (sender SPF unauthorized) identity=mailfrom; envelope-from=dispatch@county.example; receiver=x", false)]
		[TestCase("None (no SPF record) identity=mailfrom; envelope-from=dispatch@county.example; receiver=x", false)]
		public void Spf_counts_only_when_it_passed_for_the_from_domain(string spf, bool expected)
		{
			InboundSenderAuthentication.IsAuthenticated(From, Headers("Received-SPF", spf)).Should().Be(expected);
		}

		[Test]
		public void A_signature_of_the_from_domain_is_enough()
		{
			InboundSenderAuthentication.IsAuthenticated(From, Headers("X-Spam-Tests", "DKIM_SIGNED,DKIM_VALID,DKIM_VALID_AU,SPF_PASS",
				"Received-SPF", "None envelope-from=x@forwarder.example")).Should().BeTrue();
			InboundSenderAuthentication.IsAuthenticated(From, Headers("X-Spam-Tests", "DKIM_SIGNED,DKIM_VALID")).Should().BeFalse("another domain signed it");
		}

		[Test]
		public void A_header_the_sender_added_does_not_outvote_the_mail_services_own()
		{
			InboundSenderAuthentication.IsAuthenticated(From, Headers("Received-SPF", "Fail envelope-from=dispatch@county.example",
				"Received-SPF", "Pass envelope-from=dispatch@county.example")).Should().BeFalse();
		}

		[TestCase("Fail envelope-from=dispatch@county.example")]
		[TestCase("Pass envelope-from=me@attacker.example")]
		public void Tests_the_sender_wrote_do_not_count_when_the_mail_service_skipped_its_scan(string spf)
		{
			InboundSenderAuthentication.IsAuthenticated(From, Headers("Received-SPF", spf, "X-Spam-Tests", "DKIM_VALID_AU")).Should().BeFalse();
			InboundSenderAuthentication.IsAuthenticated(From, Headers("X-Spam-Tests", "DKIM_VALID_AU")).Should().BeFalse("nothing shows who wrote it");
		}

		[Test]
		public void The_desk_keeps_an_answerable_address_only_for_an_authenticated_sender()
		{
			InboundSenderAuthentication.ReplyableSender(From, Headers("Received-SPF", "Pass envelope-from=dispatch@county.example")).Should().Be(From);
			InboundSenderAuthentication.ReplyableSender(From, null).Should().Be(From, "nothing says the sender was checked");

			var spoofed = InboundSenderAuthentication.ReplyableSender(From, Headers("Received-SPF", "SoftFail envelope-from=me@attacker.example"));
			spoofed.Should().NotContain("@").And.Contain("dispatch at county.example");
		}
	}

	[TestFixture, NonParallelizable]
	public class OutsideMailCapTests
	{
		private int _newCap, _allCap, _perAddress, _perDepartment;
		private Dictionary<string, long> _counts;
		private Mock<ICacheProvider> _cache;
		private Mock<ISubscriptionsService> _subscriptions;
		private DepartmentAbuseLimiter _limiter;

		[SetUp]
		public void SetUp()
		{
			_newCap = AbuseProtectionConfig.NewDepartmentExternalEmailsPerDay;
			_allCap = AbuseProtectionConfig.DepartmentExternalEmailsPerDay;
			_perAddress = AbuseProtectionConfig.LearnerAccountEmailsPerDestinationPerDay;
			_perDepartment = AbuseProtectionConfig.DepartmentLearnerAccountEmailsPerDay;
			AbuseProtectionConfig.NewDepartmentExternalEmailsPerDay = 2;
			AbuseProtectionConfig.DepartmentExternalEmailsPerDay = 100;
			AbuseProtectionConfig.LearnerAccountEmailsPerDestinationPerDay = 2;
			AbuseProtectionConfig.DepartmentLearnerAccountEmailsPerDay = 3;

			_counts = new Dictionary<string, long>();
			_cache = new Mock<ICacheProvider>();
			_cache.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync((string key, TimeSpan _) => Add(key, 1));
			_cache.Setup(c => c.IncrementByAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<TimeSpan>())).ReturnsAsync((string key, long amount, TimeSpan _) => Add(key, amount));
			_subscriptions = new Mock<ISubscriptionsService>();
			_limiter = new DepartmentAbuseLimiter(_cache.Object, new Lazy<ISubscriptionsService>(() => _subscriptions.Object));
		}

		[TearDown]
		public void TearDown()
		{
			AbuseProtectionConfig.NewDepartmentExternalEmailsPerDay = _newCap;
			AbuseProtectionConfig.DepartmentExternalEmailsPerDay = _allCap;
			AbuseProtectionConfig.LearnerAccountEmailsPerDestinationPerDay = _perAddress;
			AbuseProtectionConfig.DepartmentLearnerAccountEmailsPerDay = _perDepartment;
		}

		private long Add(string key, long amount) => _counts[key] = _counts.GetValueOrDefault(key) + amount;

		private static readonly Department Old = new Department { DepartmentId = 40, CreatedOn = DateTime.UtcNow.AddYears(-2) };

		[TestCase(TextAndVoiceAccess.NotIncluded, false)]
		[TestCase(TextAndVoiceAccess.Included, true)]
		[TestCase(TextAndVoiceAccess.Unknown, true)]
		public async Task Age_does_not_raise_the_outside_mail_cap_of_a_department_known_to_be_on_the_free_plan(TextAndVoiceAccess access, bool thirdAllowed)
		{
			_subscriptions.Setup(s => s.GetTextAndVoiceAccessAsync(40)).ReturnsAsync(access);

			(await _limiter.TryAcquireExternalEmailAsync(Old)).Should().BeTrue();
			(await _limiter.TryAcquireExternalEmailAsync(Old)).Should().BeTrue();
			(await _limiter.TryAcquireExternalEmailAsync(Old)).Should().Be(thirdAllowed);
		}

		[Test]
		public async Task Learner_account_mail_is_capped_per_address_and_per_department_apart_from_invitations()
		{
			(await _limiter.TryAcquireLearnerAccountEmailAsync(Old, "a@example.org")).Should().BeTrue();
			(await _limiter.TryAcquireLearnerAccountEmailAsync(Old, "A@example.org")).Should().BeTrue();
			(await _limiter.TryAcquireLearnerAccountEmailAsync(Old, "a@example.org")).Should().BeFalse("two a day for one address");
			(await _limiter.TryAcquireLearnerAccountEmailAsync(Old, "b@example.org")).Should().BeTrue("the refused one did not use up the department's cap");
			(await _limiter.TryAcquireLearnerAccountEmailAsync(Old, "c@example.org")).Should().BeFalse("three a day for the department");

			(await _limiter.TryAcquireExternalEmailAsync(Old)).Should().BeTrue();
		}
	}

	[TestFixture]
	public class MessageWithoutRecipientRowTests
	{
		private Message _notice;
		private Mock<IMessageRepository> _messages;
		private MessageService _service;

		[SetUp]
		public void SetUp()
		{
			_notice = new Message { MessageId = 7, DepartmentId = 9, ReceivingUserId = "reader", SystemGenerated = true, Subject = "Notice", Body = "Body", SentOn = DateTime.UtcNow };
			_messages = new Mock<IMessageRepository>();
			_messages.Setup(m => m.GetMessagesByMessageIdAsync(7)).ReturnsAsync(_notice);
			_messages.Setup(m => m.SaveOrUpdateAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((Message m, CancellationToken _, bool __) => m);
			var writes = new Mock<IProtectedWriteService>();
			writes.Setup(x => x.PrepareMessageWriteAsync(It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ProtectedWriteResult.Allowed());
			_service = new MessageService(_messages.Object, null, null, null, null, Mock.Of<IMessageRecipientRepository>(), new Lazy<IProtectedWriteService>(() => writes.Object), null);
		}

		[Test]
		public async Task Its_reader_can_delete_a_notice_that_has_no_recipient_row()
		{
			await _service.MarkMessageRecipientAsDeletedAsync(7, "reader");

			_notice.IsDeleted.Should().BeTrue();
		}

		[Test]
		public async Task Anyone_else_deletes_nothing()
		{
			(await _service.MarkMessageRecipientAsDeletedAsync(7, "someone-else")).Should().BeNull();

			_notice.IsDeleted.Should().BeFalse();
		}
	}
}
