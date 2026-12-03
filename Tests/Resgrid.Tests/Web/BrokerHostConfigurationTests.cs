using System;
using FluentAssertions;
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
	}
}
