using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using FluentFTP;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Providers.Workflow.Executors;
using Resgrid.Services;
using Scriban;

namespace Resgrid.Tests.Providers
{
	/// <summary>
	/// What a department's workflow can reach: only public addresses (checked when the connection is opened, so neither a DNS
	/// answer that changes nor a redirect gets through), bounded time and response size, no unauthenticated or port-25 SMTP
	/// on the free plan, never Resgrid's own mail server, and no storage endpoint or FTP data address of its choosing.
	/// </summary>
	[TestFixture]
	public class WorkflowExecutorSsrfTests
	{
		[TestCase("127.0.0.1")]
		[TestCase("10.1.2.3")]
		[TestCase("172.20.0.1")]
		[TestCase("192.168.1.1")]
		[TestCase("169.254.169.254")]
		[TestCase("100.100.100.200")]
		[TestCase("0.0.0.0")]
		[TestCase("192.0.0.170")]
		[TestCase("198.18.0.1")]
		[TestCase("224.0.0.1")]
		[TestCase("240.0.0.1")]
		[TestCase("255.255.255.255")]
		[TestCase("::")]
		[TestCase("::1")]
		[TestCase("::ffff:10.0.0.1")]
		[TestCase("::10.0.0.1")]
		[TestCase("64:ff9b::a9fe:a9fe")]
		[TestCase("2002:a00:1::1")]
		[TestCase("2001:0:4136:e378:8000:63bf:3fff:fdd2")]
		[TestCase("fd00:ec2::254")]
		[TestCase("fe80::1")]
		[TestCase("fec0::1")]
		[TestCase("ff02::1")]
		public void Private_reserved_and_tunnelled_addresses_are_blocked(string address)
		{
			SsrfGuard.GetBlockedReason(IPAddress.Parse(address)).Should().NotBeNull();
		}

		[TestCase("8.8.8.8")]
		[TestCase("1.1.1.1")]
		[TestCase("2606:4700:4700::1111")]
		[TestCase("2002:808:808::1")]
		public void Public_addresses_are_allowed(string address)
		{
			SsrfGuard.GetBlockedReason(IPAddress.Parse(address)).Should().BeNull();
		}

		[TestCase("localhost")]
		[TestCase("api.localhost")]
		[TestCase("127.0.0.1")]
		[TestCase("[::1]")]
		[TestCase("169.254.169.254")]
		public async Task Loopback_names_and_literals_resolve_to_nothing_allowed(string host)
		{
			var (addresses, reason) = await SsrfGuard.ResolveAllowedAsync(host, CancellationToken.None);

			addresses.Should().BeNull();
			reason.Should().NotBeNullOrEmpty();
		}

		[Test]
		public async Task A_url_with_embedded_credentials_is_refused()
		{
			var (allowed, _) = await SsrfGuard.ValidateUrlAsync("https://user:pass@8.8.8.8/");

			allowed.Should().BeFalse();
		}

		[Test]
		public async Task The_guarded_connect_never_opens_a_socket_to_a_blocked_address()
		{
			var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();
			try
			{
				var port = ((IPEndPoint)listener.LocalEndpoint).Port;

				Func<Task> connect = () => SsrfGuard.ConnectAsync("127.0.0.1", port, CancellationToken.None);

				await connect.Should().ThrowAsync<Resgrid.Framework.PublicNetworkBlockedException>();
				listener.Pending().Should().BeFalse("the guard refuses before any connection is made");
			}
			finally
			{
				listener.Stop();
			}
		}

		[Test]
		public async Task The_ordinary_http_handler_connects_only_through_the_guard()
		{
			// The handler is what makes the first request and every redirect hop: with the URL check skipped entirely, a request to
			// a local listener is still refused when the connection opens.
			var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();
			try
			{
				var port = ((IPEndPoint)listener.LocalEndpoint).Port;
				using var handler = (SocketsHttpHandler)HttpApiExecutor.CreateHandler(false);
				handler.ConnectCallback.Should().NotBeNull();
				handler.UseProxy.Should().BeFalse();
				handler.UseCookies.Should().BeFalse();
				handler.AllowAutoRedirect.Should().BeFalse("the executor follows redirects itself, checking each hop first");

				using var client = new HttpClient(handler, disposeHandler: false);
				Func<Task> send = () => client.GetAsync($"http://localhost:{port}/");

				var thrown = await send.Should().ThrowAsync<HttpRequestException>();
				thrown.Which.GetBaseException().Should().BeOfType<Resgrid.Framework.PublicNetworkBlockedException>();
				listener.Pending().Should().BeFalse();
			}
			finally
			{
				listener.Stop();
			}
		}

		[Test]
		public void The_protected_http_handler_connects_only_through_the_guard_too()
		{
			using var handler = (SocketsHttpHandler)HttpApiExecutor.CreateHandler(true);

			handler.ConnectCallback.Should().NotBeNull();
			handler.UseProxy.Should().BeFalse();
			handler.AllowAutoRedirect.Should().BeFalse();
		}

		[Test]
		public async Task A_redirect_or_dns_answer_the_guard_refuses_fails_the_step_as_blocked()
		{
			var executor = new HttpApiExecutor(_ => new ThrowingHandler(new HttpRequestException("connect failed", new Resgrid.Framework.PublicNetworkBlockedException("Host 'x' resolves to a blocked address (10.0.0.5)"))),
				url => Task.FromResult((true, (string)null)));

			var result = await executor.ExecuteAsync(HttpContext("https://hooks.example.org/x", freePlan: false), CancellationToken.None);

			result.Success.Should().BeFalse();
			result.ResultMessage.Should().Be("HTTP request blocked.");
			result.ErrorDetail.Should().Contain("10.0.0.5");
		}

		[TestCase(8443)]
		[TestCase(22)]
		[TestCase(6379)]
		public async Task A_free_plan_department_calls_only_https_on_port_443(int port)
		{
			var handler = new CountingHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
			var executor = new HttpApiExecutor(_ => handler, url => Task.FromResult((true, (string)null)));

			var result = await executor.ExecuteAsync(HttpContext($"https://api.example.org:{port}/x", freePlan: true), CancellationToken.None);

			result.Success.Should().BeFalse();
			result.ResultMessage.Should().Be("HTTP request blocked.");
			handler.Calls.Should().Be(0);
		}

		[Test]
		public async Task A_paid_department_may_call_another_https_port()
		{
			var handler = new CountingHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
			var executor = new HttpApiExecutor(_ => handler, url => Task.FromResult((true, (string)null)));

			var result = await executor.ExecuteAsync(HttpContext("https://api.example.org:8443/x", freePlan: false), CancellationToken.None);

			result.Success.Should().BeTrue();
			handler.Calls.Should().Be(1);
		}

		[TestCase(8443)]
		[TestCase(22)]
		public async Task A_free_plan_redirect_to_another_port_is_blocked_before_it_is_followed(int port)
		{
			var handler = new RoutingHandler(r => Redirect(HttpStatusCode.Found, $"https://api.example.org:{port}/probe"));
			var executor = new HttpApiExecutor(_ => handler, url => Task.FromResult((true, (string)null)));

			var result = await executor.ExecuteAsync(HttpContext("https://api.example.org/x", freePlan: true), CancellationToken.None);

			result.Success.Should().BeFalse();
			result.ResultMessage.Should().Be("HTTP request blocked.");
			result.ErrorDetail.Should().Contain($"port {port}");
			handler.Requests.Should().HaveCount(1, "the redirect target is never requested");
		}

		[Test]
		public async Task A_redirect_to_plain_http_is_blocked_before_it_is_followed()
		{
			var handler = new RoutingHandler(r => Redirect(HttpStatusCode.Found, "http://api.example.org/x"));
			var executor = new HttpApiExecutor(_ => handler, HttpsOnly);

			var result = await executor.ExecuteAsync(HttpContext("https://api.example.org/x", freePlan: false), CancellationToken.None);

			result.Success.Should().BeFalse();
			result.ResultMessage.Should().Be("HTTP request blocked.");
			result.ErrorDetail.Should().Contain("Only HTTPS");
			handler.Requests.Should().HaveCount(1);
		}

		[Test]
		public async Task The_credential_and_step_headers_go_to_the_configured_origin_only()
		{
			var handler = new RoutingHandler(r => r.RequestUri.AbsolutePath switch
			{
				"/start" => Redirect(HttpStatusCode.TemporaryRedirect, "/same-origin"),
				"/same-origin" => Redirect(HttpStatusCode.TemporaryRedirect, "https://other.example.net/elsewhere"),
				_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") }
			});
			var executor = new HttpApiExecutor(_ => handler, HttpsOnly);
			var context = HttpContext("https://api.example.org/start", freePlan: false, headers: new Dictionary<string, string> { ["X-Custom-Secret"] = "s3" },
				credentialJson: JsonConvert.SerializeObject(new HttpCredential { AuthType = "apikey", ApiKey = "key-1", ApiKeyHeader = "X-Api-Key" }));

			var result = await executor.ExecuteAsync(context, CancellationToken.None);

			result.Success.Should().BeTrue();
			handler.Requests.Select(r => r.Uri.AbsoluteUri).Should().Equal("https://api.example.org/start", "https://api.example.org/same-origin", "https://other.example.net/elsewhere");
			handler.Requests[0].Headers.Should().Contain("X-Api-Key").And.Contain("X-Custom-Secret");
			handler.Requests[1].Headers.Should().Contain("X-Api-Key").And.Contain("X-Custom-Secret");
			handler.Requests[2].Headers.Should().NotContain("X-Api-Key").And.NotContain("X-Custom-Secret");
		}

		[Test]
		public async Task A_303_is_followed_with_get_and_a_307_keeps_the_method_and_body()
		{
			var handler = new RoutingHandler(r => r.RequestUri.AbsolutePath switch
			{
				"/see-other" => Redirect(HttpStatusCode.SeeOther, "/after-303"),
				"/temporary" => Redirect(HttpStatusCode.TemporaryRedirect, "/after-307"),
				_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") }
			});
			var executor = new HttpApiExecutor(_ => handler, HttpsOnly);

			(await executor.ExecuteAsync(HttpContext("https://api.example.org/see-other", freePlan: false), CancellationToken.None)).Success.Should().BeTrue();
			(await executor.ExecuteAsync(HttpContext("https://api.example.org/temporary", freePlan: false), CancellationToken.None)).Success.Should().BeTrue();

			handler.Requests[1].Method.Should().Be(HttpMethod.Get);
			handler.Requests[1].Body.Should().BeNull();
			handler.Requests[3].Method.Should().Be(HttpMethod.Post);
			handler.Requests[3].Body.Should().Be("{}");
		}

		[Test]
		public async Task Redirects_past_the_limit_end_the_step_with_the_redirect()
		{
			var handler = new RoutingHandler(r => Redirect(HttpStatusCode.Found, r.RequestUri.AbsolutePath + "x"));
			var executor = new HttpApiExecutor(_ => handler, HttpsOnly);

			var result = await executor.ExecuteAsync(HttpContext("https://api.example.org/x", freePlan: false), CancellationToken.None);

			result.Success.Should().BeFalse();
			result.ResultMessage.Should().Be("HTTP 302");
			handler.Requests.Should().HaveCount(HttpApiExecutor.MaxRedirects + 1);
		}

		[Test]
		public async Task A_response_larger_than_the_cap_fails_the_step_instead_of_filling_memory()
		{
			var big = new string('x', HttpApiExecutor.MaxResponseBytes + 1024);
			var handler = new CountingHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(big) });
			var executor = new HttpApiExecutor(_ => handler, url => Task.FromResult((true, (string)null)));

			var result = await executor.ExecuteAsync(HttpContext("https://api.example.org/x", freePlan: false), CancellationToken.None);

			result.Success.Should().BeFalse();
		}

		[Test]
		public void A_free_plan_smtp_server_must_be_signed_in_to_and_not_on_port_25()
		{
			var signedIn = new SmtpCredential { Host = "smtp.example.org", Username = "u", Password = "p" };
			var anonymous = new SmtpCredential { Host = "smtp.example.org" };

			SmtpEmailExecutor.ServerPolicyError(signedIn, 25, isFreePlan: true).Should().NotBeNull("port 25 reaches any domain's inbound server");
			SmtpEmailExecutor.ServerPolicyError(anonymous, 587, isFreePlan: true).Should().NotBeNull("an open relay would send as Resgrid");
			SmtpEmailExecutor.ServerPolicyError(signedIn, 587, isFreePlan: true).Should().BeNull();
			SmtpEmailExecutor.ServerPolicyError(signedIn, 465, isFreePlan: true).Should().BeNull();
			SmtpEmailExecutor.ServerPolicyError(anonymous, 25, isFreePlan: false).Should().BeNull();
		}

		[Test]
		public void No_workflow_may_send_through_resgrids_own_mail_server()
		{
			var saved = OutboundEmailServerConfig.Host;
			OutboundEmailServerConfig.Host = "mail.resgrid.internal";
			try
			{
				var cred = new SmtpCredential { Host = "MAIL.resgrid.internal.", Username = "u", Password = "p" };

				SmtpEmailExecutor.ServerPolicyError(cred, 587, isFreePlan: false).Should().NotBeNull();
			}
			finally
			{
				OutboundEmailServerConfig.Host = saved;
			}
		}

		[TestCase("smtp.resgrid.example", "203.0.113.10", true)]
		[TestCase("smtp.resgrid.example", "::ffff:203.0.113.10", true)]
		[TestCase("203.0.113.10", "203.0.113.10", true)]
		[TestCase("smtp.resgrid.example", "198.51.100.7", false)]
		public async Task Resgrids_own_mail_server_is_refused_by_address_whatever_name_reached_it(string ownHost, string connected, bool refused)
		{
			// An IP literal, or another DNS name for the same server, gets past the name check; the address the connection reached does not.
			var saved = OutboundEmailServerConfig.Host;
			OutboundEmailServerConfig.Host = ownHost;
			try
			{
				Task<IPAddress[]> Resolve(string host, CancellationToken _) =>
					Task.FromResult(host == "smtp.resgrid.example" ? new[] { IPAddress.Parse("203.0.113.10"), IPAddress.Parse("2001:db8::10") } : Array.Empty<IPAddress>());

				(await SmtpEmailExecutor.IsOwnMailServerAddressAsync(IPAddress.Parse(connected), Resolve, CancellationToken.None)).Should().Be(refused);
			}
			finally
			{
				OutboundEmailServerConfig.Host = saved;
			}
		}

		[Test]
		public async Task An_own_mail_server_name_that_cannot_be_resolved_leaves_the_name_check_in_charge()
		{
			var saved = OutboundEmailServerConfig.Host;
			OutboundEmailServerConfig.Host = "smtp.resgrid.example";
			try
			{
				Task<IPAddress[]> Fails(string host, CancellationToken _) => throw new SocketException((int)SocketError.HostNotFound);

				(await SmtpEmailExecutor.IsOwnMailServerAddressAsync(IPAddress.Parse("203.0.113.10"), Fails, CancellationToken.None)).Should().BeFalse();
			}
			finally
			{
				OutboundEmailServerConfig.Host = saved;
			}
		}

		[Test]
		public async Task A_client_connection_falls_back_across_the_checked_addresses_but_not_past_a_server_answer()
		{
			var addresses = new[] { IPAddress.Parse("2001:db8::1"), IPAddress.Parse("198.51.100.1"), IPAddress.Parse("198.51.100.2") };
			var tried = new List<IPAddress>();

			var reached = await SsrfGuard.ConnectFirstReachableAsync(addresses, address =>
			{
				tried.Add(address);
				return address.AddressFamily == AddressFamily.InterNetworkV6
					? throw new SocketException((int)SocketError.NetworkUnreachable)
					: Task.FromResult(address);
			}, SsrfGuard.IsUnreachable, CancellationToken.None);

			reached.Should().Be(IPAddress.Parse("198.51.100.1"));
			tried.Should().HaveCount(2);

			tried.Clear();
			Func<Task> refusedLogin = () => SsrfGuard.ConnectFirstReachableAsync<IPAddress>(addresses, address =>
			{
				tried.Add(address);
				throw new InvalidOperationException("530 Login incorrect");
			}, SsrfGuard.IsUnreachable, CancellationToken.None);

			await refusedLogin.Should().ThrowAsync<InvalidOperationException>();
			tried.Should().HaveCount(1, "a server that answered is not retried on another address");

			Func<Task> noneAnswer = () => SsrfGuard.ConnectFirstReachableAsync<IPAddress>(addresses,
				_ => throw new TimeoutException("no answer"), SsrfGuard.IsUnreachable, CancellationToken.None);
			await noneAnswer.Should().ThrowAsync<TimeoutException>();
		}

		[Test]
		public void An_sftp_connect_timeout_counts_as_unreachable()
		{
			SftpFileExecutor.IsUnreachable(new Renci.SshNet.Common.SshOperationTimeoutException("timed out")).Should().BeTrue();
			SftpFileExecutor.IsUnreachable(new Renci.SshNet.Common.SshAuthenticationException("denied")).Should().BeFalse();
		}

		[TestCase("127.0.0.1", 587)]
		[TestCase("10.0.0.25", 587)]
		[TestCase("localhost", 2525)]
		public async Task Smtp_never_connects_to_a_private_server(string host, int port)
		{
			var result = await new SmtpEmailExecutor().ExecuteAsync(new WorkflowActionContext
			{
				ActionType              = (int)WorkflowActionType.SendEmail,
				ActionConfigJson        = JsonConvert.SerializeObject(new { To = "someone@example.org", Subject = "s" }),
				DecryptedCredentialJson = JsonConvert.SerializeObject(new SmtpCredential { Host = host, Port = port, FromAddress = "a@example.org", Username = "u", Password = "p" }),
				RenderedContent         = "body"
			}, CancellationToken.None);

			result.Success.Should().BeFalse();
			result.ResultMessage.Should().Be("SMTP send blocked.");
		}

		[Test]
		public void The_ftp_data_connection_always_goes_to_the_checked_control_address()
		{
			var config = new FtpConfig();

			FtpFileExecutor.ApplyGuardedConfig(config);

			config.DataConnectionType.Should().Be(FtpDataConnectionType.PASVEX, "a PASV reply could otherwise point the upload at an internal host");
			config.ConnectTimeout.Should().BeGreaterThan(0);
		}

		[TestCase("10.0.0.21")]
		[TestCase("localhost")]
		public async Task Ftp_never_connects_to_a_private_server(string host)
		{
			var result = await new FtpFileExecutor().ExecuteAsync(new WorkflowActionContext
			{
				ActionType              = (int)WorkflowActionType.UploadFileFtp,
				ActionConfigJson        = "{}",
				DecryptedCredentialJson = JsonConvert.SerializeObject(new FtpCredential { Host = host, Username = "u", Password = "p" }),
				RenderedContent         = "body"
			}, CancellationToken.None);

			result.Success.Should().BeFalse();
			result.ResultMessage.Should().Be("FTP upload blocked.");
		}

		[TestCase("UseDevelopmentStorage=true")]
		[TestCase("DefaultEndpointsProtocol=https;AccountName=acct;AccountKey=a2V5;BlobEndpoint=https://169.254.169.254/")]
		[TestCase("DefaultEndpointsProtocol=https;AccountName=acct;AccountKey=a2V5;BlobEndpoint=https://localhost:10000/acct")]
		[TestCase("DefaultEndpointsProtocol=http;AccountName=acct;AccountKey=a2V5;BlobEndpoint=http://storage.example.org/")]
		public async Task An_azure_connection_string_cannot_name_a_private_or_plain_http_endpoint(string connectionString)
		{
			var result = await new AzureBlobExecutor().ExecuteAsync(new WorkflowActionContext
			{
				ActionType              = (int)WorkflowActionType.UploadFileAzureBlob,
				ActionConfigJson        = "{}",
				DecryptedCredentialJson = JsonConvert.SerializeObject(new AzureBlobCredential { ConnectionString = connectionString, ContainerName = "c" }),
				RenderedContent         = "body"
			}, CancellationToken.None);

			result.Success.Should().BeFalse();
			result.ResultMessage.Should().Be("Azure Blob upload blocked.");
		}

		private static WorkflowActionContext HttpContext(string url, bool freePlan, Dictionary<string, string> headers = null, string credentialJson = null) => new WorkflowActionContext
		{
			ActionType              = (int)WorkflowActionType.CallApiPost,
			ActionConfigJson        = JsonConvert.SerializeObject(new { Url = url, Headers = headers }),
			DecryptedCredentialJson = credentialJson,
			RenderedContent         = "{}",
			IsFreePlanDepartment    = freePlan
		};

		/// <summary>The real SSRF guard's https rule, without its DNS lookup.</summary>
		private static Task<(bool, string)> HttpsOnly(string url) =>
			Task.FromResult(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? (true, (string)null) : (false, "Only HTTPS URLs are permitted."));

		private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
		{
			var response = new HttpResponseMessage(status);
			response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
			return response;
		}

		/// <summary>Answers each request from a function of it, and records what was sent (before the request is disposed).</summary>
		private sealed class RoutingHandler : HttpMessageHandler
		{
			private readonly Func<HttpRequestMessage, HttpResponseMessage> _route;
			public readonly List<(Uri Uri, HttpMethod Method, List<string> Headers, string Body)> Requests = new List<(Uri, HttpMethod, List<string>, string)>();

			public RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> route) => _route = route;

			protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
				Requests.Add((request.RequestUri, request.Method, request.Headers.Select(h => h.Key).ToList(), body));
				return _route(request);
			}
		}

		private sealed class CountingHandler : HttpMessageHandler
		{
			private readonly HttpResponseMessage _response;
			public int Calls;

			public CountingHandler(HttpResponseMessage response) => _response = response;

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Interlocked.Increment(ref Calls);
				return Task.FromResult(_response);
			}
		}

		private sealed class ThrowingHandler : HttpMessageHandler
		{
			private readonly Exception _exception;

			public ThrowingHandler(Exception exception) => _exception = exception;

			protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw _exception;
		}
	}

	/// <summary>
	/// A department administrator sets the SSO authority and anyone can start its sign-in, so discovery never reaches a private
	/// address unless a self-hosted installation allows its own network.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class OidcProviderClientSsrfTests
	{
		[Test]
		public async Task Discovery_never_connects_to_a_private_authority()
		{
			var saved = SsoConfig.AllowPrivateNetworkIdentityProviders;
			SsoConfig.AllowPrivateNetworkIdentityProviders = false;
			var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();
			try
			{
				var port = ((IPEndPoint)listener.LocalEndpoint).Port;

				var metadata = await new Resgrid.Providers.Authentication.OidcProviderClient().GetMetadataAsync($"https://127.0.0.1:{port}", forceRefresh: true);

				metadata.Should().BeNull();
				listener.Pending().Should().BeFalse("the guard refuses before any connection is made");
			}
			finally
			{
				listener.Stop();
				SsoConfig.AllowPrivateNetworkIdentityProviders = saved;
			}
		}

		[Test]
		public async Task A_self_hosted_installation_may_allow_its_own_network()
		{
			var saved = SsoConfig.AllowPrivateNetworkIdentityProviders;
			SsoConfig.AllowPrivateNetworkIdentityProviders = true;
			var listener = new TcpListener(IPAddress.Loopback, 0);
			listener.Start();
			try
			{
				var port = ((IPEndPoint)listener.LocalEndpoint).Port;
				var accepted = false;
				// Accept and hang up at once, so the TLS handshake fails fast instead of waiting for the client's timeout.
				var server = Task.Run(async () => { using var client = await listener.AcceptTcpClientAsync(); accepted = true; });

				var metadata = await new Resgrid.Providers.Authentication.OidcProviderClient().GetMetadataAsync($"https://127.0.0.1:{port}/allowed", forceRefresh: true);

				metadata.Should().BeNull("the listener speaks no TLS");
				await server.WaitAsync(TimeSpan.FromSeconds(5));
				accepted.Should().BeTrue("the connection was allowed to open");
			}
			finally
			{
				listener.Stop();
				SsoConfig.AllowPrivateNetworkIdentityProviders = saved;
			}
		}
	}

	/// <summary>A department writes its workflow templates: a render is bounded in time, recursion and string size, and cannot include files.</summary>
	[TestFixture]
	public class WorkflowTemplateSandboxTests
	{
		private int _timeout;

		[SetUp]
		public void SetUp()
		{
			_timeout = WorkflowConfig.ScribanRenderTimeoutSeconds;
			WorkflowConfig.ScribanRenderTimeoutSeconds = 1;
		}

		[TearDown]
		public void TearDown() => WorkflowConfig.ScribanRenderTimeoutSeconds = _timeout;

		[Test]
		public async Task A_render_that_never_ends_is_stopped_at_the_deadline()
		{
			// 2^40 calls: within the recursion limit and outside the loop limit, so only the deadline stops it.
			var template = Template.Parse("{{ func f(n)\n if n > 0\n f(n - 1)\n f(n - 1)\n end\n end\n f(40) }}");
			using var deadline = WorkflowTemplateSandbox.StartDeadline();
			var context = WorkflowTemplateSandbox.CreateContext(false, deadline.Token);
			var watch = Stopwatch.StartNew();

			Func<Task> render = async () => await template.RenderAsync(context);

			await render.Should().ThrowAsync<Exception>();
			watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
		}

		[Test]
		public async Task A_timed_context_stops_on_its_own_deadline()
		{
			var template = Template.Parse("{{ func f(n)\n if n > 0\n f(n - 1)\n f(n - 1)\n end\n end\n f(40) }}");

			Func<Task> render = async () => await template.RenderAsync(WorkflowTemplateSandbox.CreateTimedContext(false));

			await render.Should().ThrowAsync<Exception>();
		}

		[Test]
		public async Task Deep_recursion_is_refused()
		{
			var template = Template.Parse("{{ func f(n)\n f(n + 1)\n end\n f(0) }}");
			using var deadline = WorkflowTemplateSandbox.StartDeadline();

			Func<Task> render = async () => await template.RenderAsync(WorkflowTemplateSandbox.CreateContext(false, deadline.Token));

			await render.Should().ThrowAsync<Exception>();
		}

		[Test]
		public async Task A_huge_string_is_refused()
		{
			var template = Template.Parse("{{ \"x\" | string.pad_left 100000000 | string.size }}");
			using var deadline = WorkflowTemplateSandbox.StartDeadline();

			Func<Task> render = async () => await template.RenderAsync(WorkflowTemplateSandbox.CreateContext(false, deadline.Token));

			await render.Should().ThrowAsync<Exception>();
		}

		[Test]
		public async Task Include_cannot_read_anything()
		{
			var template = Template.Parse("{{ include 'C:/Windows/win.ini' }}");
			using var deadline = WorkflowTemplateSandbox.StartDeadline();

			Func<Task> render = async () => await template.RenderAsync(WorkflowTemplateSandbox.CreateContext(false, deadline.Token));

			await render.Should().ThrowAsync<Exception>();
		}

		[Test]
		public async Task An_ordinary_template_still_renders()
		{
			var template = Template.Parse("{{ for i in 1..3 }}{{ i }}{{ end }} {{ 'abc' | string.upcase }}");
			using var deadline = WorkflowTemplateSandbox.StartDeadline();

			var output = await template.RenderAsync(WorkflowTemplateSandbox.CreateContext(false, deadline.Token));

			output.Should().Be("123 ABC");
		}
	}
}
