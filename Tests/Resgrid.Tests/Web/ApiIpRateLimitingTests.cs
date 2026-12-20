using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using AspNetCoreRateLimit;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// The API's IpRateLimiting rules (appsettings.json: registration, token, FitCheck and the rest) count the address
	/// UseResgridForwardedHeaders resolved, never a client address header any caller can send. AspNetCoreRateLimit 5.0.0 reads
	/// "X-Real-IP" by default when the setting is left out, which let a caller pick a new address on every request.
	/// </summary>
	[TestFixture]
	public class ApiIpRateLimitingTests
	{
		private const string ConnectionAddress = "198.51.100.10";

		[Test]
		public void The_shipped_settings_and_startup_count_the_connection_address_not_a_sent_real_ip_header()
		{
			var configuration = new ConfigurationBuilder()
				.AddJsonFile(Path.Combine(RepositoryRoot(), "Web", "Resgrid.Web.Services", "appsettings.json"))
				.Build();

			configuration.GetSection("IpRateLimiting").Get<IpRateLimitOptions>().RealIpHeader.Should().BeEmpty(
				"appsettings.json names no header; leaving the setting out keeps the library's X-Real-IP default");

			using var provider = Services(configuration);

			ResolveAddress(provider, ("X-Real-IP", "203.0.113.99")).Should().Be(ConnectionAddress);
		}

		[Test]
		public void A_real_ip_header_named_in_configuration_is_still_not_read()
		{
			using var provider = Services(InMemory(("IpRateLimiting:RealIpHeader", "X-Real-IP")));

			ResolveAddress(provider, ("X-Real-IP", "203.0.113.99")).Should().Be(ConnectionAddress,
				"Startup clears the header whatever the configuration says");
		}

		[Test]
		public async Task A_caller_sending_a_new_x_real_ip_on_every_request_is_still_limited()
		{
			using var provider = Services(InMemory(
				("IpRateLimiting:EnableEndpointRateLimiting", "true"),
				("IpRateLimiting:GeneralRules:0:Endpoint", "*:/DepartmentRegistration/Register"),
				("IpRateLimiting:GeneralRules:0:Period", "1h"),
				("IpRateLimiting:GeneralRules:0:Limit", "2")));
			var middleware = ActivatorUtilities.CreateInstance<IpRateLimitMiddleware>(provider, (RequestDelegate)(_ => Task.CompletedTask));

			var statuses = new List<int>();
			for (var i = 1; i <= 3; i++)
			{
				var context = Request(("X-Real-IP", $"203.0.113.{i}"));
				context.Request.Method = "POST";
				context.Request.Path = "/DepartmentRegistration/Register";
				context.RequestServices = provider;
				context.Response.Body = new MemoryStream();

				await middleware.Invoke(context);
				statuses.Add(context.Response.StatusCode);
			}

			statuses.Should().Equal(new[] { 200, 200, 429 }, "all three requests come from one connection address");
		}

		private static ServiceProvider Services(IConfiguration configuration)
		{
			var services = new ServiceCollection();
			services.AddLogging();
			services.AddMemoryCache();
			Resgrid.Web.ServicesCore.Startup.AddIpRateLimiting(services, configuration);

			return services.BuildServiceProvider();
		}

		/// <summary>Resolves the client address the way the rate limit middleware does: the first resolver that answers.</summary>
		private static string ResolveAddress(ServiceProvider provider, params (string Name, string Value)[] headers)
		{
			var rateLimitConfiguration = provider.GetRequiredService<IRateLimitConfiguration>();
			rateLimitConfiguration.RegisterResolvers();
			var context = Request(headers);

			return rateLimitConfiguration.IpResolvers.Select(r => r.ResolveIp(context)).FirstOrDefault(ip => !string.IsNullOrEmpty(ip));
		}

		private static DefaultHttpContext Request(params (string Name, string Value)[] headers)
		{
			var context = new DefaultHttpContext();
			context.Connection.RemoteIpAddress = IPAddress.Parse(ConnectionAddress);
			foreach (var (name, value) in headers)
				context.Request.Headers[name] = value;

			return context;
		}

		private static IConfiguration InMemory(params (string Key, string Value)[] values) =>
			new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string>(v.Key, v.Value))).Build();

		private static string RepositoryRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			directory.Should().NotBeNull("the repository root should be locatable from the test directory");
			return directory!.FullName;
		}
	}
}
