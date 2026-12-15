using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Services.Controllers;

namespace Resgrid.Tests.Services.DispatcherDesk;

[TestFixture, NonParallelizable]
public sealed class ExternalVoiceOccupancyTests
{
	private const int Department = 77;
	private const string Feed = "site-phones";
	private static readonly string Binding = Guid.NewGuid().ToString("N");
	private readonly byte[] _key = Enumerable.Repeat((byte)13, 32).ToArray();
	private readonly byte[] _previousKey = Enumerable.Repeat((byte)78, 32).ToArray();
	private (bool Enabled, string Keys) _settings;
	private Mock<IExternalVoiceOccupancyRepository> _rows;
	private DispatcherDeskConfig _desk;
	private ExternalVoiceOccupancyService _service;
	private Clock _clock;
	private List<ExternalVoiceLeg> _writes;

	[SetUp]
	public void SetUp()
	{
		_settings = (ExternalVoiceOccupancyConfig.Enabled, ExternalVoiceOccupancyConfig.FeedKeysJson);
		ExternalVoiceOccupancyConfig.Enabled = true;
		ExternalVoiceOccupancyConfig.FeedKeysJson = JsonSerializer.Serialize(new[]
		{
			new { departmentId = Department, feedId = Feed, key = Convert.ToBase64String(_key), previousKey = Convert.ToBase64String(_previousKey) }
		});
		_clock = new Clock();
		_desk = new DispatcherDeskConfig
		{
			ExternalVoiceFeedId = Feed,
			ExternalVoiceMappings = [new() { Extension = "ext-42", DispatcherUserId = "dispatcher", BindingId = Binding,
				BoundAtUnixMilliseconds = _clock.Now.AddMinutes(-10).ToUnixTimeMilliseconds() }]
		};
		_rows = new Mock<IExternalVoiceOccupancyRepository>();
		_writes = [];
		_rows.Setup(repo => repo.RecordAsync(It.IsAny<ExternalVoiceLeg>(), It.IsAny<CancellationToken>()))
			.Callback((ExternalVoiceLeg record, CancellationToken _) => _writes.Add(record)).Returns(Task.CompletedTask);
		var desks = new Mock<IDispatcherDeskConfigService>();
		desks.Setup(x => x.GetConfigAsync(Department, true)).ReturnsAsync(_desk);
		_service = new ExternalVoiceOccupancyService(desks.Object, _rows.Object, _clock);
	}

	[TearDown]
	public void Restore() => (ExternalVoiceOccupancyConfig.Enabled, ExternalVoiceOccupancyConfig.FeedKeysJson) = _settings;

	[Test]
	public async Task The_webhook_verifies_raw_bytes_recognizes_a_rotated_key_and_hashes_the_leg_identifier()
	{
		var body = Event("connected", 1);
		var timestamp = Timestamp(_clock.Now);
		var signature = Sign(_previousKey, Department, Feed, timestamp, body);
		var controller = Controller(body, timestamp, signature);

		(await controller.Receive(Department, Feed)).Should().BeOfType<NoContentResult>();

		var stored = _writes.Should().ContainSingle().Subject;
		stored.DepartmentId.Should().Be(Department);
		stored.BindingId.Should().Be(Binding);
		stored.LegKey.Should().Be(Convert.ToHexString(SHA256.HashData("outside-leg"u8)));
		stored.BusyUntilUtc.Should().Be(_clock.Now.AddSeconds(90).UtcDateTime);

		var altered = body.Concat(new byte[] { 32 }).ToArray();
		(await Controller(altered, timestamp, signature).Receive(Department, Feed)).Should().BeOfType<UnauthorizedResult>();
		(await Controller(body, timestamp, signature).Receive(Department + 1, Feed)).Should().BeOfType<UnauthorizedResult>();
		(await Controller(body, timestamp, signature).Receive(Department, "other-feed")).Should().BeOfType<UnauthorizedResult>();
		_writes.Should().ContainSingle();
	}

	[Test]
	public async Task A_misconfigured_key_shared_by_two_feeds_is_refused()
	{
		ExternalVoiceOccupancyConfig.FeedKeysJson = JsonSerializer.Serialize(new[]
		{
			new { departmentId = Department, feedId = Feed, key = Convert.ToBase64String(_key) },
			new { departmentId = Department + 1, feedId = "other", key = Convert.ToBase64String(_key) }
		});

		(await ReceiveFreshAsync(Event("connected", 1))).Should().Be(ExternalVoiceWebhookResult.Unauthorized);
		_writes.Should().BeEmpty();
	}

	[Test]
	public async Task Signed_null_is_invalid_and_a_failed_storage_write_is_retryable()
	{
		(await ReceiveFreshAsync("null"u8.ToArray())).Should().Be(ExternalVoiceWebhookResult.InvalidEvent);
		_rows.Setup(repo => repo.RecordAsync(It.IsAny<ExternalVoiceLeg>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new InvalidOperationException("Synthetic storage failure"));
		var body = Event("connected", 1);
		var timestamp = Timestamp(_clock.Now);
		var response = await Controller(body, timestamp, Sign(_key, Department, Feed, timestamp, body)).Receive(Department, Feed);
		response.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(503);
	}

	[Test]
	public async Task Replayed_requests_stale_events_and_events_for_a_previous_mapping_cannot_extend_a_lease()
	{
		var body = Event("ringing", 1);
		var oldTimestamp = Timestamp(_clock.Now.AddMinutes(-4));
		var replay = Controller(body, oldTimestamp, Sign(_key, Department, Feed, oldTimestamp, body));
		(await replay.Receive(Department, Feed)).Should().BeOfType<UnauthorizedResult>();

		(await ReceiveFreshAsync(Event("connected", 1, _clock.Now.AddSeconds(-91)))).Should().Be(ExternalVoiceWebhookResult.Accepted);
		_desk.ExternalVoiceMappings[0] = _desk.ExternalVoiceMappings[0] with { BoundAtUnixMilliseconds = _clock.Now.ToUnixTimeMilliseconds() };
		(await ReceiveFreshAsync(Event("held", 3, _clock.Now.AddSeconds(-1)))).Should().Be(ExternalVoiceWebhookResult.Accepted);
		_writes.Should().BeEmpty();
		(await ReceiveFreshAsync(Event("ended", 4))).Should().Be(ExternalVoiceWebhookResult.Accepted);
		_writes.Should().ContainSingle(leg => leg.BusyUntilUtc == null && leg.Sequence == 4);
	}

	[Test]
	public async Task An_unavailable_store_and_a_disabled_feed_allow_ordinary_dispatch_routing()
	{
		_rows.Setup(repo => repo.GetBusyBindingsAsync(Department, It.IsAny<string[]>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new TimeoutException());
		(await _service.GetBusyUsersAsync(Department, _desk, _clock.Now.UtcDateTime)).Should().BeEmpty();

		ExternalVoiceOccupancyConfig.Enabled = false;
		(await _service.GetBusyUsersAsync(Department, _desk, _clock.Now.UtcDateTime)).Should().BeEmpty();
		(await ReceiveFreshAsync(Event("connected", 2))).Should().Be(ExternalVoiceWebhookResult.Disabled);
		_rows.Verify(repo => repo.GetBusyBindingsAsync(Department, It.IsAny<string[]>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
		_writes.Should().BeEmpty();
	}

	[Test]
	public async Task Mapping_saves_keep_existing_bindings_and_start_a_new_binding_when_the_dispatcher_changes()
	{
		var store = new Mock<IDepartmentSettingsRepository>();
		var persistence = new Mock<IDepartmentSettingsService>();
		var row = new DepartmentSetting { Setting = Resgrid.Framework.ObjectSerialization.Serialize(_desk) };
		store.Setup(x => x.GetDepartmentSettingByIdTypeAsync(Department, DepartmentSettingTypes.DispatcherDeskConfig)).ReturnsAsync(row);
		persistence.Setup(x => x.SaveOrUpdateSettingAsync(Department, It.IsAny<string>(), DepartmentSettingTypes.DispatcherDeskConfig, It.IsAny<CancellationToken>()))
			.ReturnsAsync((int _, string value, DepartmentSettingTypes _, CancellationToken _) =>
			{
				row.Setting = value;
				return row;
			});
		var settings = new DispatcherDeskConfigService(store.Object, persistence.Object, Mock.Of<Resgrid.Model.Providers.ICacheProvider>(), _clock);
		var input = new DispatcherDeskConfig
		{
			ExternalVoiceFeedId = Feed,
			ExternalVoiceMappings = [new() { Extension = "EXT-42", DispatcherUserId = "dispatcher" }]
		};

		var same = await settings.SaveConfigAsync(Department, input, "admin");
		same.ExternalVoiceMappings.Single().BindingId.Should().Be(Binding);
		input.ExternalVoiceMappings = [new() { Extension = "ext-42", DispatcherUserId = "another-dispatcher", BindingId = Binding }];
		var changed = await settings.SaveConfigAsync(Department, input, "admin");

		var binding = changed.ExternalVoiceMappings.Single();
		binding.BindingId.Should().NotBe(Binding);
		binding.BoundAtUnixMilliseconds.Should().Be(_clock.Now.ToUnixTimeMilliseconds());
	}

	private Task<ExternalVoiceWebhookResult> ReceiveFreshAsync(byte[] body)
	{
		var timestamp = Timestamp(_clock.Now);
		return _service.ReceiveAsync(Department, Feed, timestamp, Sign(_key, Department, Feed, timestamp, body), body, CancellationToken.None);
	}

	private byte[] Event(string state, long sequence, DateTimeOffset? occurredOn = null) => JsonSerializer.SerializeToUtf8Bytes(new
	{
		extension = "Ext-42", legId = "outside-leg", sequence, state, occurredAtUnixMs = (occurredOn ?? _clock.Now).ToUnixTimeMilliseconds()
	});

	private static string Timestamp(DateTimeOffset when) => when.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

	private static string Sign(byte[] key, int departmentId, string feed, string timestamp, byte[] body)
	{
		var context = Encoding.UTF8.GetBytes(FormattableString.Invariant($"resgrid-external-voice-v1\n{departmentId}\n{feed}\n{timestamp}\n"));
		return "sha256=" + Convert.ToHexString(HMACSHA256.HashData(key, context.Concat(body).ToArray()));
	}

	private ExternalVoiceOccupancyController Controller(byte[] body, string timestamp, string signature)
	{
		var http = new DefaultHttpContext();
		http.Request.ContentType = "application/json";
		http.Request.Body = new MemoryStream(body);
		http.Request.Headers["X-Resgrid-Timestamp"] = timestamp;
		http.Request.Headers["X-Resgrid-Signature"] = signature;
		return new ExternalVoiceOccupancyController(_service) { ControllerContext = new ControllerContext { HttpContext = http } };
	}

	private sealed class Clock : TimeProvider
	{
		public DateTimeOffset Now { get; } = new(2026, 12, 10, 22, 0, 0, TimeSpan.Zero);
		public override DateTimeOffset GetUtcNow() => Now;
	}
}
