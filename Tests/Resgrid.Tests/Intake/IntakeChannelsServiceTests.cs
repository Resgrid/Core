using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Intake;

namespace Resgrid.Tests.Intake
{
	/// <summary>Intake channel addresses are normalized per transport and unique per transport + address across departments.</summary>
	[TestFixture]
	public class IntakeChannelsServiceTests
	{
		private const int DepartmentId = 55;

		private Mock<IIntakeChannelsRepository> _repository;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<IEncryptionService> _encryption;
		private Mock<IDepartmentPhoneNumbersRepository> _numbers;
		private IntakeChannelsService _service;
		private IntakeChannel _saved;
		private Mock<IEventAggregator> _events;
		private List<AuditEvent> _audits;

		[SetUp]
		public void SetUp()
		{
			_saved = null;
			_audits = new List<AuditEvent>();
			_events = new Mock<IEventAggregator>();
			_events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback((AuditEvent audit) => _audits.Add(audit));
			_repository = new Mock<IIntakeChannelsRepository>();
			_repository.Setup(r => r.SaveOrUpdateAsync(It.IsAny<IntakeChannel>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((IntakeChannel c, CancellationToken _, bool __) =>
				{
					c.IntakeChannelId ??= "new-id";
					_saved = c;
					return c;
				});
			_settings = new Mock<IDepartmentSettingsService>();
			_numbers = new Mock<IDepartmentPhoneNumbersRepository>();
			Provisioned();
			_encryption = new Mock<IEncryptionService>();
			_encryption.Setup(e => e.Encrypt(It.IsAny<string>())).Returns((string s) => "E(" + s + ")");
			_encryption.Setup(e => e.Decrypt(It.IsAny<string>())).Returns((string s) => s.Substring(2, s.Length - 3));
			_service = new IntakeChannelsService(_repository.Object, _settings.Object, _encryption.Object, TimeProvider.System, _numbers.Object, _events.Object);
		}

		[TestCase(IntakeChannelTypes.Sms, "(775) 555-0100", "+17755550100")]
		[TestCase(IntakeChannelTypes.Sms, "17755550100", "+17755550100")]
		[TestCase(IntakeChannelTypes.Voice, "+44 20 7946 0958", "+442079460958")]
		[TestCase(IntakeChannelTypes.WhatsApp, "whatsapp:+14155238886", "+14155238886")]
		[TestCase(IntakeChannelTypes.Email, "Hospital.Line@dispatch.resgrid.com", "hospital.line")]
		[TestCase(IntakeChannelTypes.Email, " MutualAid ", "mutualaid")]
		[TestCase(IntakeChannelTypes.Slack, "t012abcde/c034fghij", "T012ABCDE/C034FGHIJ")]
		[TestCase(IntakeChannelTypes.Teams, "72F988BF-86F1-41AF-91AB-2D7CD011DB47/19:abc123@thread.tacv2;messageid=1700000000000", "72f988bf-86f1-41af-91ab-2d7cd011db47/19:abc123@thread.tacv2")]
		[TestCase(IntakeChannelTypes.Telegram, "-1001234567890", "-1001234567890")]
		[TestCase(IntakeChannelTypes.Discord, "1234567890123456789", "1234567890123456789")]
		[TestCase(IntakeChannelTypes.GoogleChat, "AAAAbCdEfGh", "spaces/AAAAbCdEfGh")]
		[TestCase(IntakeChannelTypes.GoogleChat, "spaces/AAAAbCdEfGh", "spaces/AAAAbCdEfGh")]
		public void addresses_normalize_per_transport(IntakeChannelTypes type, string input, string expected)
		{
			_service.NormalizeAddress(type, input).Should().Be(expected);
		}

		[TestCase(IntakeChannelTypes.Sms, "call me")]
		[TestCase(IntakeChannelTypes.Sms, "12")]
		[TestCase(IntakeChannelTypes.Email, "bad..name")]
		[TestCase(IntakeChannelTypes.Email, "has space")]
		[TestCase(IntakeChannelTypes.Slack, "C034FGHIJ")]
		[TestCase(IntakeChannelTypes.Slack, "T012ABCDE/D034FGHIJ")]
		[TestCase(IntakeChannelTypes.Teams, "not-a-guid/19:abc@thread.tacv2")]
		[TestCase(IntakeChannelTypes.Telegram, "@mygroup")]
		[TestCase(IntakeChannelTypes.Discord, "general")]
		[TestCase(IntakeChannelTypes.Webhook, "short")]
		[TestCase(IntakeChannelTypes.Sms, "")]
		public void invalid_addresses_are_rejected(IntakeChannelTypes type, string input)
		{
			_service.NormalizeAddress(type, input).Should().BeNull();
		}

		[Test]
		public async Task save_stores_the_normalized_address()
		{
			var saved = await _service.SaveChannelAsync(new IntakeChannel
			{
				DepartmentId = DepartmentId, Name = "  Mutual aid  ", ChannelType = (int)IntakeChannelTypes.Slack, Address = "t012abcde/c034fghij",
				ProcessingMode = (int)IntakeProcessingModes.Template, AllowedSenders = "U1, U2;;U1\nU3", IsEnabled = true
			}, "admin");

			saved.Address.Should().Be("T012ABCDE/C034FGHIJ");
			saved.Name.Should().Be("Mutual aid");
			saved.AllowedSenders.Should().Be("U1,U2,U3");
			saved.CreatedByUserId.Should().Be("admin");
		}

		[Test]
		public async Task an_address_another_channel_listens_on_is_refused()
		{
			_repository.Setup(r => r.GetLiveByAddressAsync((int)IntakeChannelTypes.Email, "transfers"))
				.ReturnsAsync(new IntakeChannel { IntakeChannelId = "other", DepartmentId = 99 });

			Func<Task> save = () => _service.SaveChannelAsync(new IntakeChannel
			{
				DepartmentId = DepartmentId, Name = "Transfers", ChannelType = (int)IntakeChannelTypes.Email, Address = "Transfers",
				ProcessingMode = (int)IntakeProcessingModes.Template
			}, "admin");

			(await save.Should().ThrowAsync<IntakeChannelValidationException>()).Which.Code.Should().Be("AddressInUse");
		}

		[Test]
		public async Task an_email_intake_address_cannot_be_a_departments_dispatch_address()
		{
			_settings.Setup(s => s.GetDepartmentIdForDispatchEmailAsync("springfieldfire")).ReturnsAsync(12);

			Func<Task> save = () => _service.SaveChannelAsync(new IntakeChannel
			{
				DepartmentId = DepartmentId, Name = "Email", ChannelType = (int)IntakeChannelTypes.Email, Address = "springfieldfire",
				ProcessingMode = (int)IntakeProcessingModes.Template
			}, "admin");

			(await save.Should().ThrowAsync<IntakeChannelValidationException>()).Which.Code.Should().Be("AddressInUse");
		}

		[Test]
		public async Task an_invalid_address_is_refused()
		{
			Func<Task> save = () => _service.SaveChannelAsync(new IntakeChannel
			{
				DepartmentId = DepartmentId, Name = "Text", ChannelType = (int)IntakeChannelTypes.Sms, Address = "not a number",
				ProcessingMode = (int)IntakeProcessingModes.Template
			}, "admin");

			(await save.Should().ThrowAsync<IntakeChannelValidationException>()).Which.Code.Should().Be("InvalidAddress");
		}

		private void Provisioned(params DepartmentPhoneNumber[] numbers) =>
			_numbers.Setup(n => n.GetAllByDepartmentIdAsync(DepartmentId)).ReturnsAsync(numbers);

		private static DepartmentPhoneNumber Number(DepartmentPhoneNumberStatuses status = DepartmentPhoneNumberStatuses.Active, bool sms = true, bool voice = true,
			DateTime? releasedOn = null, int departmentId = DepartmentId) => new DepartmentPhoneNumber
		{
			DepartmentPhoneNumberId = "n", DepartmentId = departmentId, PhoneNumber = "+17755550100", Status = (int)status, SmsCapable = sms, VoiceCapable = voice,
			ReleasedOn = releasedOn
		};

		private Task<IntakeChannel> SaveAsync(IntakeChannelTypes type, string address, string id = null, bool enabled = true) =>
			_service.SaveChannelAsync(new IntakeChannel
			{
				IntakeChannelId = id, DepartmentId = DepartmentId, Name = "Line", ChannelType = (int)type, Address = address,
				ProcessingMode = (int)IntakeProcessingModes.Template, IsEnabled = enabled
			}, "admin");

		private async Task RefusedAsync(Func<Task> act, string code)
		{
			(await act.Should().ThrowAsync<IntakeChannelValidationException>()).Which.Code.Should().Be(code);
			_saved.Should().BeNull();
		}

		[TestCase(IntakeChannelTypes.Sms)]
		[TestCase(IntakeChannelTypes.Voice)]
		public async Task a_phone_channel_listens_only_on_the_departments_provisioned_number(IntakeChannelTypes type)
		{
			await RefusedAsync(() => SaveAsync(type, "+17755550100"), "NumberNotProvisioned");

			Provisioned(Number());
			await RefusedAsync(() => SaveAsync(type, "+17755550199"), "NumberNotProvisioned");
			(await SaveAsync(type, "(775) 555-0100")).Address.Should().Be("+17755550100");
		}

		[Test]
		public async Task a_number_that_is_not_in_service_or_not_the_departments_is_refused()
		{
			foreach (var number in new[]
			{
				Number(DepartmentPhoneNumberStatuses.Provisioning), Number(DepartmentPhoneNumberStatuses.Lapsed), Number(DepartmentPhoneNumberStatuses.Released),
				Number(DepartmentPhoneNumberStatuses.Failed), Number(releasedOn: DateTime.UtcNow), Number(departmentId: 99)
			})
			{
				Provisioned(number);
				await RefusedAsync(() => SaveAsync(IntakeChannelTypes.Sms, "+17755550100"), "NumberNotProvisioned");
			}
		}

		[Test]
		public async Task the_number_must_be_able_to_do_the_transport()
		{
			Provisioned(Number(sms: false));
			await RefusedAsync(() => SaveAsync(IntakeChannelTypes.Sms, "+17755550100"), "NumberNotProvisioned");
			(await _service.GetProvisionedNumbersAsync(DepartmentId, IntakeChannelTypes.Voice)).Should().Equal("+17755550100");
			(await _service.GetProvisionedNumbersAsync(DepartmentId, IntakeChannelTypes.WhatsApp)).Should().BeEmpty();

			Provisioned(Number(voice: false));
			await RefusedAsync(() => SaveAsync(IntakeChannelTypes.Voice, "+17755550100"), "NumberNotProvisioned");
		}

		[Test]
		public async Task a_channel_without_a_provisioned_number_can_be_edited_or_turned_off_but_not_on()
		{
			var channel = new IntakeChannel { IntakeChannelId = "c", DepartmentId = DepartmentId, ChannelType = (int)IntakeChannelTypes.Sms, Address = "+17755550100", IsEnabled = false };
			_repository.Setup(r => r.GetByIdAsync("c")).ReturnsAsync(channel);

			await RefusedAsync(() => _service.SetEnabledAsync(DepartmentId, "c", true, "admin"), "NumberNotProvisioned");
			await RefusedAsync(() => SaveAsync(IntakeChannelTypes.Sms, "+17755550100", "c"), "NumberNotProvisioned");
			await RefusedAsync(() => SaveAsync(IntakeChannelTypes.Sms, "+17755550199", "c", enabled: false), "NumberNotProvisioned");
			channel.IsEnabled.Should().BeFalse();

			(await SaveAsync(IntakeChannelTypes.Sms, "+17755550100", "c", enabled: false)).Name.Should().Be("Line");
			channel.IsEnabled = true;
			(await _service.SetEnabledAsync(DepartmentId, "c", false, "admin")).IsEnabled.Should().BeFalse();

			Provisioned(Number());
			(await _service.SetEnabledAsync(DepartmentId, "c", true, "admin")).IsEnabled.Should().BeTrue();
		}

		[Test]
		public async Task an_email_channel_listens_only_on_the_resgrid_dispatch_domain()
		{
			var domain = Resgrid.Config.InboundEmailConfig.DispatchDomain;
			foreach (var address in new[] { "transfers@gmail.com", "transfers@", "transfers@evil@" + domain, "transfers@" + domain + ".evil.com", "transfers@" + Resgrid.Config.InboundEmailConfig.ListsDomain })
				await RefusedAsync(() => SaveAsync(IntakeChannelTypes.Email, address), "EmailDomainNotResgrid");

			(await SaveAsync(IntakeChannelTypes.Email, "Transfers")).Address.Should().Be("transfers");
			(await SaveAsync(IntakeChannelTypes.Email, "Transfers@" + domain.ToUpperInvariant())).Address.Should().Be("transfers");
			(await SaveAsync(IntakeChannelTypes.Email, "transfers@" + Resgrid.Config.InboundEmailConfig.DispatchTestDomain)).Address.Should().Be("transfers");
		}

		[Test]
		public async Task an_oversized_allowed_sender_is_refused_instead_of_opening_the_channel_to_anyone()
		{
			Func<Task> save = () => _service.SaveChannelAsync(new IntakeChannel
			{
				DepartmentId = DepartmentId, Name = "Text", ChannelType = (int)IntakeChannelTypes.Webhook, AllowedSenders = new string('a', 257),
				ProcessingMode = (int)IntakeProcessingModes.Template
			}, "admin");

			(await save.Should().ThrowAsync<IntakeChannelValidationException>()).Which.Code.Should().Be("InvalidSenders");
			_repository.Verify(r => r.SaveOrUpdateAsync(It.IsAny<IntakeChannel>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public void sender_lists_normalize_and_a_blank_list_means_anyone()
		{
			IntakeChannelsService.NormalizeSenders(" +17755550100 ; +17755550100,\n@mercy.org ").Should().Be("+17755550100,@mercy.org");
			IntakeChannelsService.NormalizeSenders("   ").Should().BeNull();
			IntakeChannelsService.NormalizeSenders(new string('a', 256)).Should().HaveLength(256);
			FluentActions.Invoking(() => IntakeChannelsService.NormalizeSenders("dispatch@county.gov," + new string('a', 257)))
				.Should().Throw<IntakeChannelValidationException>().Which.Code.Should().Be("InvalidSenders");
		}

		[Test]
		public void a_sender_list_that_would_lose_entries_is_refused_not_opened_to_anyone()
		{
			// Nothing but separators: saving it as "anyone" would open a restricted channel.
			FluentActions.Invoking(() => IntakeChannelsService.NormalizeSenders(" , ; "))
				.Should().Throw<IntakeChannelValidationException>().Which.Code.Should().Be("InvalidSenders");

			// 201 distinct senders: the 201st would be refused after a "successful" save.
			var tooMany = string.Join(",", Enumerable.Range(0, IntakeChannelsService.MaxSenderPatterns + 1).Select(i => $"user{i}@county.gov"));
			FluentActions.Invoking(() => IntakeChannelsService.NormalizeSenders(tooMany))
				.Should().Throw<IntakeChannelValidationException>().Which.Code.Should().Be("InvalidSenders");

			// Duplicates (any case) do not count toward the limit.
			var withDuplicates = string.Join(",", Enumerable.Range(0, IntakeChannelsService.MaxSenderPatterns).Select(i => $"user{i}@county.gov")) + ",USER0@county.gov";
			IntakeChannelsService.NormalizeSenders(withDuplicates).Split(',').Should().HaveCount(IntakeChannelsService.MaxSenderPatterns);
		}

		[Test]
		public async Task a_webhook_gets_a_generated_token_whatever_was_typed_and_a_secret_only_on_rotate()
		{
			var saved = await _service.SaveChannelAsync(new IntakeChannel
			{
				DepartmentId = DepartmentId, Name = "CAD bridge", ChannelType = (int)IntakeChannelTypes.Webhook, Address = "chosen-by-admin",
				ProcessingMode = (int)IntakeProcessingModes.EnhancedAi, IsEnabled = true
			}, "admin");

			saved.Address.Should().NotBe("chosen-by-admin");
			IntakeChannelAddresses.Normalize(IntakeChannelTypes.Webhook, saved.Address).Should().Be(saved.Address);
			saved.WebhookSecretProtected.Should().BeNull();

			_repository.Setup(r => r.GetByIdAsync("new-id")).ReturnsAsync(saved);
			var secret = await _service.RotateWebhookSecretAsync(DepartmentId, "new-id", "admin");

			secret.Should().StartWith("whsec_");
			saved.WebhookSecretProtected.Should().Be("enc1:E(" + secret + ")");
			_service.GetWebhookSecret(saved).Should().Be(secret);
		}

		[Test]
		public async Task another_departments_channel_is_invisible()
		{
			_repository.Setup(r => r.GetByIdAsync("x")).ReturnsAsync(new IntakeChannel { IntakeChannelId = "x", DepartmentId = 99 });

			(await _service.GetChannelByIdAsync(DepartmentId, "x")).Should().BeNull();
			(await _service.RotateWebhookSecretAsync(DepartmentId, "x", "admin")).Should().BeNull();
			(await _service.DeleteChannelAsync(DepartmentId, "x", "admin")).Should().BeFalse();
		}

		[Test]
		public async Task ensure_creates_once_and_re_enables_a_disabled_channel()
		{
			var created = await _service.EnsureChannelAsync(DepartmentId, IntakeChannelTypes.Sms, "7755550100", "Dedicated number", "admin");
			created.Address.Should().Be("+17755550100");
			created.IsEnabled.Should().BeTrue();
			created.ProcessingMode.Should().Be((int)IntakeProcessingModes.Template);

			created.IsEnabled = false;
			_repository.Setup(r => r.GetLiveByAddressAsync((int)IntakeChannelTypes.Sms, "+17755550100")).ReturnsAsync(created);
			var again = await _service.EnsureChannelAsync(DepartmentId, IntakeChannelTypes.Sms, "+1 775 555 0100", "Dedicated number", "admin");

			again.Should().BeSameAs(created);
			again.IsEnabled.Should().BeTrue();
		}

		[Test]
		public async Task ensure_refuses_a_number_another_department_holds()
		{
			_repository.Setup(r => r.GetLiveByAddressAsync((int)IntakeChannelTypes.Sms, "+17755550100"))
				.ReturnsAsync(new IntakeChannel { IntakeChannelId = "o", DepartmentId = 99, IsEnabled = true });

			Func<Task> ensure = () => _service.EnsureChannelAsync(DepartmentId, IntakeChannelTypes.Sms, "+17755550100", "x", "admin");

			(await ensure.Should().ThrowAsync<IntakeChannelValidationException>()).Which.Code.Should().Be("AddressInUse");
		}

		[Test]
		public async Task disable_for_address_only_touches_the_departments_channel()
		{
			var channel = new IntakeChannel { IntakeChannelId = "c", DepartmentId = DepartmentId, IsEnabled = true, ChannelType = (int)IntakeChannelTypes.Voice };
			_repository.Setup(r => r.GetLiveByAddressAsync((int)IntakeChannelTypes.Voice, "+17755550100")).ReturnsAsync(channel);

			await _service.DisableChannelsForAddressAsync(99, IntakeChannelTypes.Voice, "+17755550100", "admin");
			channel.IsEnabled.Should().BeTrue();

			await _service.DisableChannelsForAddressAsync(DepartmentId, IntakeChannelTypes.Voice, "+17755550100", "admin");
			channel.IsEnabled.Should().BeFalse();
		}

		private void Existing(params IntakeChannel[] channels) => _repository.Setup(r => r.GetLiveForDepartmentAsync(DepartmentId)).ReturnsAsync(channels.ToList());

		private Task<IntakeChannel> SaveEmailAsync(string name, string address, string id = null, string description = null) =>
			_service.SaveChannelAsync(new IntakeChannel
			{
				IntakeChannelId = id, DepartmentId = DepartmentId, Name = name, Description = description, ChannelType = (int)IntakeChannelTypes.Email, Address = address,
				ProcessingMode = (int)IntakeProcessingModes.Template, IsEnabled = true
			}, "admin");

		[Test]
		public async Task a_department_has_several_email_channels_each_on_its_own_address()
		{
			var first = new IntakeChannel { IntakeChannelId = "a", DepartmentId = DepartmentId, Name = "Site A", ChannelType = (int)IntakeChannelTypes.Email, Address = "sitea" };
			Existing(first);
			_repository.Setup(r => r.GetLiveByAddressAsync((int)IntakeChannelTypes.Email, "sitea")).ReturnsAsync(first);

			await RefusedAsync(() => SaveEmailAsync("Site B", "SiteA"), "AddressInUse");
			(await SaveEmailAsync("Site B", "siteb")).Address.Should().Be("siteb");
		}

		[Test]
		public async Task a_number_takes_one_channel_of_each_type()
		{
			Provisioned(Number());
			_repository.Setup(r => r.GetLiveByAddressAsync((int)IntakeChannelTypes.Sms, "+17755550100"))
				.ReturnsAsync(new IntakeChannel { IntakeChannelId = "text", DepartmentId = DepartmentId, Name = "Texts" });

			await RefusedAsync(() => SaveAsync(IntakeChannelTypes.Sms, "+17755550100"), "AddressInUse");
			(await SaveAsync(IntakeChannelTypes.Voice, "+17755550100")).Address.Should().Be("+17755550100");
		}

		[Test]
		public async Task channel_names_are_unique_in_the_department_and_the_description_is_kept()
		{
			Existing(new IntakeChannel { IntakeChannelId = "a", DepartmentId = DepartmentId, Name = "Site A" });

			await RefusedAsync(() => SaveEmailAsync(" site a ", "siteb"), "NameInUse");
			var saved = await SaveEmailAsync("Site B", "siteb", description: "  North gate  ");
			saved.Description.Should().Be("North gate");
		}

		[Test]
		public async Task a_channel_made_for_a_number_takes_a_free_name()
		{
			Existing(new IntakeChannel { IntakeChannelId = "a", DepartmentId = DepartmentId, Name = "Dedicated number" });

			var created = await _service.EnsureChannelAsync(DepartmentId, IntakeChannelTypes.Sms, "7755550100", "Dedicated number", "admin");

			created.Name.Should().StartWith("Dedicated number").And.NotBe("Dedicated number");
		}

		[Test]
		public async Task channels_made_and_turned_off_for_a_number_are_audited()
		{
			var created = await _service.EnsureChannelAsync(DepartmentId, IntakeChannelTypes.Sms, "7755550100", "Dedicated number", "admin");
			_repository.Setup(r => r.GetLiveByAddressAsync((int)IntakeChannelTypes.Sms, "+17755550100")).ReturnsAsync(created);
			await _service.DisableChannelsForAddressAsync(DepartmentId, IntakeChannelTypes.Sms, "+17755550100", null);

			_audits.Select(a => (a.Type, a.UserId)).Should().Equal((AuditLogTypes.IntakeChannelCreated, "admin"), (AuditLogTypes.IntakeChannelUpdated, DedicatedNumberActor.SystemUserId));
			_audits[1].Before.Should().Contain("\"IsEnabled\":true");
			_audits[1].After.Should().Contain("\"IsEnabled\":false");
		}

		[Test]
		public void the_audit_of_a_webhook_never_carries_its_secret_or_token()
		{
			var snapshot = IntakeChannelAudit.Snapshot(new IntakeChannel
				{ IntakeChannelId = "w", Name = "Hook", ChannelType = (int)IntakeChannelTypes.Webhook, Address = "url-token", WebhookSecretProtected = "enc1:secret" });

			snapshot.Should().Contain("Hook").And.NotContain("url-token").And.NotContain("enc1");
			IntakeChannelAudit.Event(DepartmentId, "admin", snapshot, null).Type.Should().Be(AuditLogTypes.IntakeChannelDeleted);
		}

		[Test]
		public async Task resolve_returns_only_enabled_channels()
		{
			var channel = new IntakeChannel { IntakeChannelId = "c", DepartmentId = DepartmentId, IsEnabled = false };
			_repository.Setup(r => r.GetLiveByAddressAsync((int)IntakeChannelTypes.Telegram, "-100123")).ReturnsAsync(channel);

			(await _service.ResolveChannelAsync(IntakeChannelTypes.Telegram, "-100123")).Should().BeNull();
			channel.IsEnabled = true;
			(await _service.ResolveChannelAsync(IntakeChannelTypes.Telegram, "-100123")).Should().BeSameAs(channel);
		}
	}
}
