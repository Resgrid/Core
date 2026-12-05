using System;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Moq;
using NUnit.Framework;
using Resgrid.Config;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// The Protected Data Broker decides whether to call UseSentry while CreateHostBuilder runs, so the static
	/// configuration must already be loaded by then. The DSN arrives from the broker-env Secret as the environment
	/// variable RESGRID__ExternalErrorConfig__ExternalErrorServiceUrlForBroker. Loading it in a ConfigureAppConfiguration
	/// callback was too late: those only run in Build(), after the web host delegate has already checked the DSN.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class BrokerHostConfigurationTests
	{
		private const string DsnVariable = "RESGRID__ExternalErrorConfig__ExternalErrorServiceUrlForBroker";

		[Test]
		public void CreateHostBuilder_LoadsTheSentryDsnBeforeTheHostIsBuilt()
		{
			const string dsn = "https://public@sentry.example.invalid/42";
			var originalDsn = ExternalErrorConfig.ExternalErrorServiceUrlForBroker;
			var originalVariable = Environment.GetEnvironmentVariable(DsnVariable);

			try
			{
				ExternalErrorConfig.ExternalErrorServiceUrlForBroker = "";
				Environment.SetEnvironmentVariable(DsnVariable, dsn);

				// Not built: building would run Startup and initialize the Sentry SDK for the whole test process.
				global::Resgrid.Web.Broker.Program.CreateHostBuilder(Array.Empty<string>());

				ExternalErrorConfig.ExternalErrorServiceUrlForBroker.Should().Be(dsn);
			}
			finally
			{
				Environment.SetEnvironmentVariable(DsnVariable, originalVariable);
				ExternalErrorConfig.ExternalErrorServiceUrlForBroker = originalDsn;
			}
		}

		/// <summary>
		/// PR #597 review: moving the static configuration load out of ConfigureAppConfiguration dropped the command line, which the
		/// default host configuration had carried. An operator's --RESGRID:DataProtectionConfig:BrokerRunsMigrations=false was ignored
		/// and the migration sweep ran anyway. Both configuration passes (Program and Startup) take the command line again.
		/// </summary>
		[Test]
		public void CreateHostBuilder_AndStartup_KeepCommandLineValues()
		{
			const string key = "RESGRID:DataProtectionConfig:BrokerRunsMigrations";
			var original = DataProtectionConfig.BrokerRunsMigrations;

			try
			{
				DataProtectionConfig.BrokerRunsMigrations = true;

				// Not built: building would run Startup and initialize the Sentry SDK for the whole test process.
				global::Resgrid.Web.Broker.Program.CreateHostBuilder(new[] { "--" + key + "=false" });

				DataProtectionConfig.BrokerRunsMigrations.Should().BeFalse("the command line reaches the first configuration pass");

				var environment = new Mock<IWebHostEnvironment>();
				environment.SetupGet(e => e.ContentRootPath).Returns(TestContext.CurrentContext.TestDirectory);
				environment.SetupGet(e => e.EnvironmentName).Returns("Test");
				var startup = new global::Resgrid.Web.Broker.Startup(environment.Object);

				startup.Configuration[key].Should().Be("false", "Startup loads the static configuration again and must not lose the command line");
			}
			finally
			{
				global::Resgrid.Web.Broker.Program.CreateHostBuilder(Array.Empty<string>());
				DataProtectionConfig.BrokerRunsMigrations = original;
			}
		}
	}
}
