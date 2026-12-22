using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Providers.Messaging;

namespace Resgrid.Tests.Providers
{
	/// <summary>
	/// A native (iOS/Android) registration used to replace the subscriber's channel with its one token, so only the
	/// device that registered last on a person or unit received pushes: a phone went silent when the same person's
	/// tablet registered, and every device crewing a unit but the last one never rang. The channel now keeps every
	/// device, newest last, up to <see cref="ChatConfig.NovuNativeMaxTokensPerSubscriber"/>. Runs the provider against
	/// a small in-process stand-in for Novu's subscriber and integration endpoints.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class NovuNativePushTokensTests
	{
		private const string Code = "NAT";
		private const string UserId = "user-1";
		private const int UnitId = 42;

		private FakeNovu _novu;
		private NovuProvider _provider;
		private readonly Dictionary<string, object> _savedConfig = new Dictionary<string, object>();

		// Fresh identifiers per test: the provider caches integration ids by identifier for an hour, process-wide.
		private string _responderFcm;
		private string _responderApns;
		private string _unitFcm;
		private string _unitApns;
		private string _dispatchFcm;
		private string _responderWeb;
		private string _dispatchWeb;

		[SetUp]
		public void SetUp()
		{
			Save(nameof(ChatConfig.NovuBackendUrl), ChatConfig.NovuBackendUrl);
			Save(nameof(ChatConfig.NovuSecretKey), ChatConfig.NovuSecretKey);
			Save(nameof(ChatConfig.NovuResponderFcmProviderId), ChatConfig.NovuResponderFcmProviderId);
			Save(nameof(ChatConfig.NovuResponderApnsProviderId), ChatConfig.NovuResponderApnsProviderId);
			Save(nameof(ChatConfig.NovuUnitFcmProviderId), ChatConfig.NovuUnitFcmProviderId);
			Save(nameof(ChatConfig.NovuUnitApnsProviderId), ChatConfig.NovuUnitApnsProviderId);
			Save(nameof(ChatConfig.NovuNativeMaxTokensPerSubscriber), ChatConfig.NovuNativeMaxTokensPerSubscriber);
			Save(nameof(ChatConfig.NovuDispatchFcmProviderId), ChatConfig.NovuDispatchFcmProviderId);
			Save(nameof(ChatConfig.NovuDispatchApnsProviderId), ChatConfig.NovuDispatchApnsProviderId);
			Save(nameof(ChatConfig.NovuResponderWebFcmProviderId), ChatConfig.NovuResponderWebFcmProviderId);
			Save(nameof(ChatConfig.NovuDispatchWebFcmProviderId), ChatConfig.NovuDispatchWebFcmProviderId);

			var suffix = Guid.NewGuid().ToString("N");
			_responderFcm = $"respond-fcm-{suffix}";
			_responderApns = $"respond-apns-{suffix}";
			_unitFcm = $"unit-fcm-{suffix}";
			_unitApns = $"unit-apns-{suffix}";
			_dispatchFcm = $"dispatch-fcm-{suffix}";
			_responderWeb = $"respond-web-{suffix}";
			_dispatchWeb = $"dispatch-web-{suffix}";

			_novu = new FakeNovu(new Dictionary<string, string>
			{
				[_responderFcm] = "int-responder-fcm",
				[_responderApns] = "int-responder-apns",
				[_unitFcm] = "int-unit-fcm",
				[_unitApns] = "int-unit-apns",
				[_dispatchFcm] = "int-dispatch-fcm",
				[_responderWeb] = "int-responder-web",
				[_dispatchWeb] = "int-dispatch-web",
			});

			ChatConfig.NovuBackendUrl = _novu.BaseUrl;
			ChatConfig.NovuSecretKey = "test-secret";
			ChatConfig.NovuResponderFcmProviderId = _responderFcm;
			ChatConfig.NovuResponderApnsProviderId = _responderApns;
			ChatConfig.NovuUnitFcmProviderId = _unitFcm;
			ChatConfig.NovuUnitApnsProviderId = _unitApns;
			ChatConfig.NovuNativeMaxTokensPerSubscriber = 5;
			ChatConfig.NovuDispatchFcmProviderId = _dispatchFcm;
			ChatConfig.NovuDispatchApnsProviderId = "";
			ChatConfig.NovuResponderWebFcmProviderId = _responderWeb;
			ChatConfig.NovuDispatchWebFcmProviderId = _dispatchWeb;

			_provider = new NovuProvider();
		}

		[TearDown]
		public void TearDown()
		{
			_novu.Dispose();
			ChatConfig.NovuBackendUrl = (string)_savedConfig[nameof(ChatConfig.NovuBackendUrl)];
			ChatConfig.NovuSecretKey = (string)_savedConfig[nameof(ChatConfig.NovuSecretKey)];
			ChatConfig.NovuResponderFcmProviderId = (string)_savedConfig[nameof(ChatConfig.NovuResponderFcmProviderId)];
			ChatConfig.NovuResponderApnsProviderId = (string)_savedConfig[nameof(ChatConfig.NovuResponderApnsProviderId)];
			ChatConfig.NovuUnitFcmProviderId = (string)_savedConfig[nameof(ChatConfig.NovuUnitFcmProviderId)];
			ChatConfig.NovuUnitApnsProviderId = (string)_savedConfig[nameof(ChatConfig.NovuUnitApnsProviderId)];
			ChatConfig.NovuNativeMaxTokensPerSubscriber = (int)_savedConfig[nameof(ChatConfig.NovuNativeMaxTokensPerSubscriber)];
			ChatConfig.NovuDispatchFcmProviderId = (string)_savedConfig[nameof(ChatConfig.NovuDispatchFcmProviderId)];
			ChatConfig.NovuDispatchApnsProviderId = (string)_savedConfig[nameof(ChatConfig.NovuDispatchApnsProviderId)];
			ChatConfig.NovuResponderWebFcmProviderId = (string)_savedConfig[nameof(ChatConfig.NovuResponderWebFcmProviderId)];
			ChatConfig.NovuDispatchWebFcmProviderId = (string)_savedConfig[nameof(ChatConfig.NovuDispatchWebFcmProviderId)];
		}

		private void Save(string name, object value) => _savedConfig[name] = value;

		private string User => $"{Code}_User_{UserId}";
		private string Unit => $"{Code}_Unit_{UnitId}";
		private string DispatchUser => NovuSubscriberIds.DispatchUser(Code, UserId);

		[Test]
		public async Task A_second_android_device_is_added_beside_the_first()
		{
			(await _provider.UpdateUserSubscriberFcm(UserId, Code, "phone")).Should().BeTrue();
			(await _provider.UpdateUserSubscriberFcm(UserId, Code, "tablet")).Should().BeTrue();

			_novu.Tokens(User, "int-responder-fcm").Should().Equal("phone", "tablet");
		}

		[Test]
		public async Task Re_registering_the_newest_device_writes_nothing_and_an_older_one_moves_to_the_end()
		{
			await _provider.UpdateUserSubscriberFcm(UserId, Code, "phone");
			await _provider.UpdateUserSubscriberFcm(UserId, Code, "tablet");
			var writes = _novu.CredentialWrites;

			(await _provider.UpdateUserSubscriberFcm(UserId, Code, "tablet")).Should().BeTrue();
			_novu.CredentialWrites.Should().Be(writes);

			(await _provider.UpdateUserSubscriberFcm(UserId, Code, "phone")).Should().BeTrue();
			_novu.Tokens(User, "int-responder-fcm").Should().Equal("tablet", "phone");
		}

		[Test]
		public async Task The_oldest_devices_are_dropped_past_the_cap()
		{
			ChatConfig.NovuNativeMaxTokensPerSubscriber = 2;

			await _provider.UpdateUserSubscriberFcm(UserId, Code, "a");
			await _provider.UpdateUserSubscriberFcm(UserId, Code, "b");
			await _provider.UpdateUserSubscriberFcm(UserId, Code, "c");

			_novu.Tokens(User, "int-responder-fcm").Should().Equal("b", "c");
		}

		[Test]
		public async Task An_iphone_is_added_to_the_apns_channel_and_leaves_the_android_devices_alone()
		{
			await _provider.UpdateUserSubscriberFcm(UserId, Code, "android");
			(await _provider.UpdateUserSubscriberApns(UserId, Code, "iphone")).Should().BeTrue();
			(await _provider.UpdateUserSubscriberApns(UserId, Code, "ipad")).Should().BeTrue();

			_novu.Tokens(User, "int-responder-apns").Should().Equal("iphone", "ipad");
			_novu.Tokens(User, "int-responder-fcm").Should().Equal("android");
			_novu.ProvidersWritten.Should().Contain(new[] { "fcm", "apns" });
		}

		[Test]
		public async Task Every_device_crewing_a_unit_stays_on_the_unit_channel()
		{
			// An iOS Firebase token (Unit builds Nov 2025 to Jun 2026) goes to the unit FCM integration, which relays it to APNs.
			(await _provider.UpdateUnitSubscriberApns(UnitId, Code, "unit-ipad")).Should().BeTrue();
			(await _provider.UpdateUnitSubscriberFcm(UnitId, Code, "unit-android")).Should().BeTrue();

			_novu.Tokens(Unit, "int-unit-fcm").Should().Equal("unit-ipad", "unit-android");
			_novu.Tokens(Unit, "int-unit-apns").Should().BeEmpty();
		}

		private static readonly string RawApnsToken = new string('a', 32) + new string('0', 31) + "f";
		private const string IosFirebaseToken = "eXampleIosInstance:APA91bH-xyz_0123456789abcdefABCDEF0123456789abcdefABCDEF0123456789abcdef";

		[Test]
		public async Task A_raw_apns_token_from_a_unit_iphone_goes_on_the_unit_apns_channel()
		{
			// Unit builds since RU-T50 (Jun 2026) send the raw APNs device token on iOS; FCM refuses it, so it was never delivered.
			await _provider.UpdateUnitSubscriberFcm(UnitId, Code, "unit-android");

			(await _provider.UpdateUnitSubscriberApns(UnitId, Code, RawApnsToken)).Should().BeTrue();

			_novu.Tokens(Unit, "int-unit-apns").Should().Equal(RawApnsToken);
			_novu.Tokens(Unit, "int-unit-fcm").Should().Equal("unit-android");
		}

		[Test]
		public async Task A_raw_apns_token_an_earlier_registration_left_on_the_unit_fcm_channel_is_moved_to_apns()
		{
			await _provider.UpdateUnitSubscriberFcm(UnitId, Code, "unit-android");
			await _provider.UpdateUnitSubscriberFcm(UnitId, Code, RawApnsToken);

			(await _provider.UpdateUnitSubscriberApns(UnitId, Code, RawApnsToken)).Should().BeTrue();

			_novu.Tokens(Unit, "int-unit-apns").Should().Equal(RawApnsToken);
			_novu.Tokens(Unit, "int-unit-fcm").Should().Equal("unit-android");
		}

		[Test]
		public async Task An_ios_firebase_token_from_an_older_unit_build_stays_on_the_unit_fcm_channel()
		{
			(await _provider.UpdateUnitSubscriberApns(UnitId, Code, IosFirebaseToken)).Should().BeTrue();

			_novu.Tokens(Unit, "int-unit-fcm").Should().Equal(IosFirebaseToken);
			_novu.Tokens(Unit, "int-unit-apns").Should().BeEmpty();
		}

		[Test]
		public async Task A_raw_apns_token_is_refused_when_no_unit_apns_integration_is_configured()
		{
			ChatConfig.NovuUnitApnsProviderId = "";

			(await _provider.UpdateUnitSubscriberApns(UnitId, Code, RawApnsToken)).Should().BeFalse();

			_novu.Tokens(Unit, "int-unit-fcm").Should().BeEmpty();
		}

		[Test]
		public async Task Signing_a_unit_iphone_out_clears_its_token_from_both_unit_channels()
		{
			await _provider.UpdateUnitSubscriberApns(UnitId, Code, RawApnsToken);
			await _provider.UpdateUnitSubscriberApns(UnitId, Code, IosFirebaseToken);

			(await _provider.RemoveUnitSubscriberNativeToken(UnitId, Code, RawApnsToken)).Should().BeTrue();
			(await _provider.RemoveUnitSubscriberNativeToken(UnitId, Code, IosFirebaseToken)).Should().BeTrue();

			_novu.Tokens(Unit, "int-unit-apns").Should().BeEmpty();
			_novu.Tokens(Unit, "int-unit-fcm").Should().BeEmpty();
		}

		[TestCase("")]
		[TestCase("unit-ipad")]
		[TestCase("eXampleIosInstance:APA91bH-xyz_0123456789abcdefABCDEF0123456789abcdefABCDEF0123456789abcdef")]
		[TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
		[TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
		public void A_token_that_is_not_hex_of_a_whole_number_of_bytes_is_not_a_raw_apns_token(string token)
		{
			NovuSubscriberIntegrations.IsRawApnsDeviceToken(token).Should().BeFalse();
		}

		[TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
		[TestCase("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
		[TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
		public void A_hex_token_of_32_bytes_or_more_is_a_raw_apns_token(string token)
		{
			NovuSubscriberIntegrations.IsRawApnsDeviceToken(token).Should().BeTrue();
		}

		[Test]
		public async Task Signing_one_device_out_leaves_the_others()
		{
			await _provider.UpdateUserSubscriberFcm(UserId, Code, "phone");
			await _provider.UpdateUserSubscriberFcm(UserId, Code, "tablet");

			(await _provider.RemoveUserSubscriberNativeToken(UserId, Code, "phone")).Should().BeTrue();

			_novu.Tokens(User, "int-responder-fcm").Should().Equal("tablet");
		}

		[Test]
		public async Task A_registration_on_an_integration_novu_does_not_have_fails_without_writing()
		{
			ChatConfig.NovuResponderFcmProviderId = $"missing-{Guid.NewGuid():N}";

			(await _provider.UpdateUserSubscriberFcm(UserId, Code, "phone")).Should().BeFalse();
			_novu.CredentialWrites.Should().Be(0);
		}

		[Test]
		public async Task A_channel_that_cannot_be_read_is_never_written_over()
		{
			await _provider.UpdateUserSubscriberFcm(UserId, Code, "phone");
			_novu.FailSubscriberReads = true;

			(await _provider.UpdateUserSubscriberFcm(UserId, Code, "tablet")).Should().BeFalse();

			_novu.FailSubscriberReads = false;
			_novu.Tokens(User, "int-responder-fcm").Should().Equal("phone");
		}

		[Test]
		public async Task Signing_a_dispatch_device_out_also_clears_a_token_left_on_the_responder_integration()
		{
			// Before the Dispatch app had its own integrations its tokens went on the Dispatch subscriber's Responder channel.
			ChatConfig.NovuDispatchFcmProviderId = _responderFcm;
			await _provider.UpdateDispatchUserSubscriberFcm(UserId, Code, "legacy-phone");
			await _provider.UpdateDispatchUserSubscriberFcm(UserId, Code, "legacy-tablet");
			ChatConfig.NovuDispatchFcmProviderId = _dispatchFcm;
			await _provider.UpdateDispatchUserSubscriberFcm(UserId, Code, "new-phone");

			(await _provider.RemoveDispatchUserSubscriberNativeToken(UserId, Code, "legacy-phone")).Should().BeTrue();
			(await _provider.RemoveDispatchUserSubscriberNativeToken(UserId, Code, "new-phone")).Should().BeTrue();

			_novu.Tokens(DispatchUser, "int-responder-fcm").Should().Equal(new[] { "legacy-tablet" });
			_novu.Tokens(DispatchUser, "int-dispatch-fcm").Should().BeEmpty();
		}

		[Test]
		public async Task Signing_a_dispatch_browser_out_also_clears_a_token_left_on_the_responder_web_integration()
		{
			ChatConfig.NovuDispatchWebFcmProviderId = _responderWeb;
			await _provider.AddDispatchUserSubscriberWebPushToken(UserId, Code, "legacy-browser");
			await _provider.AddDispatchUserSubscriberWebPushToken(UserId, Code, "other-browser");
			ChatConfig.NovuDispatchWebFcmProviderId = _dispatchWeb;
			await _provider.AddDispatchUserSubscriberWebPushToken(UserId, Code, "new-browser");

			(await _provider.RemoveDispatchUserSubscriberWebPushToken(UserId, Code, "legacy-browser")).Should().BeTrue();
			(await _provider.RemoveDispatchUserSubscriberWebPushToken(UserId, Code, "new-browser")).Should().BeTrue();

			_novu.Tokens(DispatchUser, "int-responder-web").Should().Equal(new[] { "other-browser" });
			_novu.Tokens(DispatchUser, "int-dispatch-web").Should().BeEmpty();
		}

		[Test]
		public async Task A_dispatch_web_token_on_a_shared_integration_is_removed_with_one_write()
		{
			ChatConfig.NovuDispatchWebFcmProviderId = _responderWeb;
			await _provider.AddDispatchUserSubscriberWebPushToken(UserId, Code, "browser");
			var writes = _novu.CredentialWrites;

			(await _provider.RemoveDispatchUserSubscriberWebPushToken(UserId, Code, "browser")).Should().BeTrue();

			_novu.CredentialWrites.Should().Be(writes + 1);
			_novu.Tokens(DispatchUser, "int-responder-web").Should().BeEmpty();
		}

		[Test]
		public async Task A_dispatch_removal_fails_when_the_responder_channel_cannot_be_read()
		{
			ChatConfig.NovuDispatchFcmProviderId = _responderFcm;
			await _provider.UpdateDispatchUserSubscriberFcm(UserId, Code, "legacy-phone");
			ChatConfig.NovuDispatchFcmProviderId = _dispatchFcm;
			_novu.FailSubscriberReads = true;

			(await _provider.RemoveDispatchUserSubscriberNativeToken(UserId, Code, "legacy-phone")).Should().BeFalse();

			_novu.FailSubscriberReads = false;
			_novu.Tokens(DispatchUser, "int-responder-fcm").Should().Equal(new[] { "legacy-phone" });
		}

		/// <summary>
		/// Answers the three Novu calls a native token change makes: the integration list, the subscriber read and
		/// the replacing credential PUT. Keeps each subscriber's channels by integration id.
		/// </summary>
		private sealed class FakeNovu : IDisposable
		{
			private readonly HttpListener _listener = new HttpListener();
			private readonly Dictionary<string, string> _integrationIdsByIdentifier;
			private readonly Dictionary<string, Dictionary<string, List<string>>> _channels = new Dictionary<string, Dictionary<string, List<string>>>();
			private readonly object _gate = new object();
			private readonly CancellationTokenSource _stop = new CancellationTokenSource();
			private readonly Task _loop;
			private int _credentialWrites;

			public FakeNovu(Dictionary<string, string> integrationIdsByIdentifier)
			{
				_integrationIdsByIdentifier = integrationIdsByIdentifier;
				var port = FreePort();
				BaseUrl = $"http://localhost:{port}";
				_listener.Prefixes.Add($"{BaseUrl}/");
				_listener.Start();
				_loop = Task.Run(ServeAsync);
			}

			public string BaseUrl { get; }

			public int CredentialWrites => Volatile.Read(ref _credentialWrites);

			public List<string> ProvidersWritten { get; } = new List<string>();

			public bool FailSubscriberReads { get; set; }

			public IReadOnlyList<string> Tokens(string subscriberId, string integrationId)
			{
				lock (_gate)
				{
					return _channels.TryGetValue(subscriberId, out var channels) && channels.TryGetValue(integrationId, out var tokens) ? tokens.ToList() : new List<string>();
				}
			}

			private static int FreePort()
			{
				var probe = new TcpListener(IPAddress.Loopback, 0);
				probe.Start();
				var port = ((IPEndPoint)probe.LocalEndpoint).Port;
				probe.Stop();
				return port;
			}

			private async Task ServeAsync()
			{
				while (!_stop.IsCancellationRequested)
				{
					HttpListenerContext context;

					try
					{
						context = await _listener.GetContextAsync();
					}
					catch (Exception) when (_stop.IsCancellationRequested || !_listener.IsListening)
					{
						return;
					}

					try
					{
						Handle(context);
					}
					catch (Exception e)
					{
						Respond(context, 500, JsonConvert.SerializeObject(new { message = e.Message }));
					}
				}
			}

			private void Handle(HttpListenerContext context)
			{
				var path = context.Request.Url.AbsolutePath.TrimEnd('/');
				var method = context.Request.HttpMethod;

				if (method == "GET" && path == "/v1/integrations")
				{
					var data = _integrationIdsByIdentifier.Select(x => new { _id = x.Value, identifier = x.Key });
					Respond(context, 200, JsonConvert.SerializeObject(new { data }));
					return;
				}

				const string subscribers = "/v1/subscribers/";

				if (!path.StartsWith(subscribers, StringComparison.Ordinal))
				{
					Respond(context, 404, "{}");
					return;
				}

				var rest = Uri.UnescapeDataString(path.Substring(subscribers.Length));

				if (method == "GET" && !rest.Contains('/'))
				{
					if (FailSubscriberReads)
					{
						Respond(context, 400, "{}");
						return;
					}

					lock (_gate)
					{
						if (!_channels.TryGetValue(rest, out var channels))
						{
							Respond(context, 404, "{}");
							return;
						}

						var list = channels.Select(x => new { _integrationId = x.Key, credentials = new { deviceTokens = x.Value } });
						Respond(context, 200, JsonConvert.SerializeObject(new { data = new { subscriberId = rest, channels = list } }));
					}

					return;
				}

				if (method == "PUT" && rest.EndsWith("/credentials", StringComparison.Ordinal))
				{
					var subscriberId = rest.Substring(0, rest.Length - "/credentials".Length);
					string body;

					using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
						body = reader.ReadToEnd();

					var payload = JObject.Parse(body);
					var identifier = payload.Value<string>("integrationIdentifier") ?? "";

					if (!_integrationIdsByIdentifier.TryGetValue(identifier, out var integrationId))
					{
						Respond(context, 422, JsonConvert.SerializeObject(new { message = "unknown integration" }));
						return;
					}

					var tokens = payload.SelectToken("credentials.deviceTokens")?.Values<string>().ToList() ?? new List<string>();

					lock (_gate)
					{
						if (!_channels.TryGetValue(subscriberId, out var channels))
							_channels[subscriberId] = channels = new Dictionary<string, List<string>>();

						channels[integrationId] = tokens;
						ProvidersWritten.Add(payload.Value<string>("providerId"));
					}

					Interlocked.Increment(ref _credentialWrites);
					Respond(context, 200, "{\"data\":{}}");
					return;
				}

				Respond(context, 404, "{}");
			}

			private static void Respond(HttpListenerContext context, int status, string json)
			{
				var bytes = Encoding.UTF8.GetBytes(json);
				context.Response.StatusCode = status;
				context.Response.ContentType = "application/json";
				context.Response.ContentLength64 = bytes.Length;
				context.Response.OutputStream.Write(bytes, 0, bytes.Length);
				context.Response.Close();
			}

			public void Dispose()
			{
				_stop.Cancel();
				_listener.Stop();
				_listener.Close();

				try
				{
					_loop.Wait(TimeSpan.FromSeconds(5));
				}
				catch (AggregateException)
				{
					// The listener was closed under a pending accept.
				}
			}
		}
	}
}
