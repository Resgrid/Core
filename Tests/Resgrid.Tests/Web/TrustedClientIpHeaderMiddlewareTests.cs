using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// Runs the pipeline every host now builds with UseResgridForwardedHeaders: the real ForwardedHeadersMiddleware with
	/// the shared options, then TrustedClientIpHeaderMiddleware. CF-Connecting-IP may name the caller only when the
	/// connection came from the ingress proxy network and X-Forwarded-For left the address inside it.
	/// </summary>
	[TestFixture]
	public sealed class TrustedClientIpHeaderMiddlewareTests
	{
		private const string Network = "10.42.0.0";
		private const int Cidr = 16;
		private const string Proxy = "10.42.3.0";
		private const string XffClient = "198.51.100.9";
		private const string CfClient = "198.51.100.10";
		private const string Xff = "X-Forwarded-For";
		private const string Cf = "CF-Connecting-IP";

		[Test]
		public void TrustedClientIpHeaders_ShouldDefaultToCloudflare()
		{
			Assert.That(WebConfig.TrustedClientIpHeaders, Is.EqualTo("CF-Connecting-IP"));
		}

		[TestCase(Proxy)]
		[TestCase("::ffff:10.42.3.0")]
		public async Task TwoTrustedHops_ShouldResolveToTheClient(string peer)
		{
			var pipeline = Build();

			var context = await Send(pipeline, peer, (Xff, $"{XffClient}, 10.42.7.12"), (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(XffClient)));
			Assert.That(pipeline.Reports, Is.Empty);
		}

		[TestCase("203.0.113.66")]
		[TestCase("10.42.9.9")]
		public async Task SpoofedLeadingXffEntry_ShouldBeIgnored(string spoofed)
		{
			var pipeline = Build();

			var context = await Send(pipeline, Proxy, (Xff, $"{spoofed}, {XffClient}, 10.42.7.12"), (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(XffClient)));
		}

		[TestCase("203.0.113.5")]
		[TestCase("::ffff:203.0.113.5")]
		[TestCase("10.43.0.1")]
		public async Task UntrustedConnection_ShouldIgnoreXffAndTheClientIpHeader(string peer)
		{
			var pipeline = Build();

			var context = await Send(pipeline, peer, (Xff, XffClient), (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(peer)));
			Assert.That(pipeline.Reports, Is.Empty);
		}

		[TestCase("203.0.113.5")]
		[TestCase("127.0.0.1")]
		public async Task ConnectionOutsideTheIngressNetwork_ShouldNotUseTheClientIpHeader(string peer)
		{
			var pipeline = Build();

			var context = await Send(pipeline, peer, (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(peer)));
			Assert.That(pipeline.Reports, Is.Empty);
		}

		[TestCase(Proxy)]
		[TestCase("::ffff:10.42.3.0")]
		public async Task ClientIpHeader_ShouldBeUsed_WhenThereIsNoXForwardedFor(string peer)
		{
			var pipeline = Build();

			var context = await Send(pipeline, peer, (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(CfClient)));
			Assert.That(context.Connection.RemotePort, Is.EqualTo(0));
			Assert.That(pipeline.Reports, Is.Empty);
		}

		[Test]
		public async Task ClientIpHeader_ShouldBeUsed_WhenXForwardedForHoldsOnlyProxies()
		{
			var pipeline = Build();

			var context = await Send(pipeline, Proxy, (Xff, "10.42.7.12"), (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(CfClient)));
		}

		[Test]
		public async Task ClientIpHeader_ShouldNotOverrideAClientFoundInXForwardedFor()
		{
			var pipeline = Build();

			var context = await Send(pipeline, Proxy, (Xff, XffClient), (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(XffClient)));
		}

		[Test]
		public async Task Ipv6ClientIpHeader_ShouldBeUsed()
		{
			var pipeline = Build();

			var context = await Send(pipeline, Proxy, (Cf, "2001:db8::5"));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse("2001:db8::5")));
		}

		[TestCase("198.51.100.10, 198.51.100.11")]
		[TestCase("198.51.100.10 203.0.113.1")]
		[TestCase("not-an-ip")]
		[TestCase("")]
		[TestCase("   ")]
		[TestCase("10")]
		[TestCase("0x0a.0.0.1")]
		[TestCase("010.0.0.1")]
		[TestCase("198.51.100")]
		[TestCase("198.51.100.10:443")]
		[TestCase("[2001:db8::1]:443")]
		[TestCase("[2001:db8::1]")]
		[TestCase("fe80::1%eth0")]
		[TestCase("0.0.0.0")]
		[TestCase("::")]
		[TestCase("::ffff:0.0.0.0")]
		[TestCase("::ffff:255.255.255.255")]
		public async Task InvalidClientIpHeader_ShouldBeIgnored(string value)
		{
			var pipeline = Build();

			var context = await Send(pipeline, Proxy, (Cf, value));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(Proxy)));
		}

		[Test]
		public async Task RepeatedClientIpHeader_ShouldBeIgnored()
		{
			var pipeline = Build();

			var context = await Send(pipeline, Proxy, (Cf, CfClient), (Cf, "198.51.100.11"));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(Proxy)));
		}

		[TestCase("")]
		[TestCase("   ")]
		[TestCase(" , ")]
		[TestCase("none")]
		[TestCase(" NONE ")]
		public async Task EmptyOrNoneTrustedClientIpHeaders_ShouldDisableTheFallback(string configured)
		{
			var pipeline = Build(configured);

			var context = await Send(pipeline, Proxy, (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(Proxy)));
		}

		[Test]
		public async Task ClientIpHeaders_ShouldBeReadInTheConfiguredOrder()
		{
			var pipeline = Build("True-Client-IP, CF-Connecting-IP");

			var firstInvalid = await Send(pipeline, Proxy, ("True-Client-IP", "garbage"), (Cf, CfClient));
			var bothValid = await Send(pipeline, Proxy, ("True-Client-IP", "198.51.100.20"), (Cf, CfClient));

			Assert.That(firstInvalid.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(CfClient)));
			Assert.That(bothValid.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse("198.51.100.20")));
		}

		[TestCase("10.42.5.5")]
		[TestCase("::ffff:10.42.5.5")]
		public async Task ClientIpHeader_NamingAProxyAddress_ShouldBePassedOverForTheNextHeader(string proxyAddress)
		{
			// A hop that fills X-Real-IP with its own peer names a proxy, not the client: the next configured header is read.
			var pipeline = Build("X-Real-IP, CF-Connecting-IP");

			var context = await Send(pipeline, Proxy, ("X-Real-IP", proxyAddress), (Cf, CfClient));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(CfClient)));
			Assert.That(pipeline.Reports, Is.Empty);
		}

		[Test]
		public async Task ClientIpHeaders_NamingOnlyProxyAddresses_ShouldReportTheLostClientIp()
		{
			var pipeline = Build("X-Real-IP, CF-Connecting-IP");

			var context = await Send(pipeline, Proxy, ("X-Real-IP", "10.42.5.5"), (Cf, "10.42.5.6"));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(Proxy)));
			Assert.That(pipeline.Reports, Has.Count.EqualTo(1));
		}

		[Test]
		public async Task UnconfiguredHeader_ShouldNotBeRead()
		{
			var pipeline = Build();

			var context = await Send(pipeline, Proxy, ("True-Client-IP", "198.51.100.20"), ("X-Real-IP", "198.51.100.21"));

			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(Proxy)));
		}

		[Test]
		public async Task LostClientIp_ShouldBeReportedOnce_NamingHeadersButNeverTheirValues()
		{
			var pipeline = Build("none");

			await Send(pipeline, Proxy, (Xff, "10.42.7.12"), (Cf, CfClient));
			await Send(pipeline, "10.42.3.1", (Xff, "10.42.7.13"), (Cf, "198.51.100.30"));

			Assert.That(pipeline.Reports, Has.Count.EqualTo(1));
			var report = pipeline.Reports[0];
			Assert.That(report, Does.Contain("X-Original-For"));
			Assert.That(report, Does.Contain(Cf));
			Assert.That(report, Does.Contain("10.42.0.0/16"));
			Assert.That(report, Does.Not.Contain("10.42.7.12"));
			Assert.That(report, Does.Not.Contain(CfClient));
			Assert.That(report, Does.Not.Contain(Proxy));
		}

		[Test]
		public async Task Request_WithoutForwardingHeaders_ShouldNotSpendTheReport()
		{
			var pipeline = Build();

			// A kubelet probe or an in-cluster call: from the pod network, through no proxy.
			await Send(pipeline, Proxy);
			Assert.That(pipeline.Reports, Is.Empty);

			await Send(pipeline, Proxy, (Cf, "garbage"));
			Assert.That(pipeline.Reports, Has.Count.EqualTo(1));
		}

		[Test]
		public async Task ThrowingReport_ShouldNotFailTheRequest()
		{
			var pipeline = Build("none", _ => throw new InvalidOperationException("sink down"));

			var context = await Send(pipeline, Proxy, (Cf, CfClient));

			Assert.That(pipeline.NextCalls, Is.EqualTo(1));
			Assert.That(context.Connection.RemoteIpAddress, Is.EqualTo(IPAddress.Parse(Proxy)));
		}

		[Test]
		public void ParseHeaderNames_ShouldTrimDropBlanksAndDuplicates()
		{
			Assert.That(TrustedClientIpHeaderMiddleware.ParseHeaderNames(" CF-Connecting-IP ,, True-Client-IP, cf-connecting-ip "),
				Is.EqualTo(new[] { "CF-Connecting-IP", "True-Client-IP" }));
		}

		private sealed class Pipeline
		{
			public readonly List<string> Reports = new List<string>();
			public RequestDelegate App;
			public int NextCalls;
		}

		private static Pipeline Build(string trustedClientIpHeaders = Cf, Action<string> report = null)
		{
			var services = new ServiceCollection();
			services.AddLogging();
			services.AddOptions();
			services.Configure<ForwardedHeadersOptions>(options => ForwardedHeadersSetup.Configure(options, Network, Cidr));

			var pipeline = new Pipeline();
			var app = new ApplicationBuilder(services.BuildServiceProvider());
			app.UseResgridForwardedHeaders(Network, Cidr, trustedClientIpHeaders, report ?? pipeline.Reports.Add);
			app.Run(_ =>
			{
				pipeline.NextCalls++;
				return Task.CompletedTask;
			});
			pipeline.App = app.Build();

			return pipeline;
		}

		private static async Task<HttpContext> Send(Pipeline pipeline, string peer, params (string Name, string Value)[] headers)
		{
			var context = new DefaultHttpContext();
			context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
			context.Connection.RemotePort = 41000;

			foreach (var (name, value) in headers)
				context.Request.Headers.Append(name, value);

			await pipeline.App(context);

			return context;
		}
	}
}
