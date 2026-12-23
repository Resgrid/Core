using System;
using System.Runtime.CompilerServices;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Config;

namespace Resgrid.Tests
{
	/// <summary>Npgsql reads the switch once per process, so the database tests get it before any of them connects, as the hosts do.</summary>
	internal static class PostgresTimestampSetup
	{
		internal const string Switch = "Npgsql.EnableLegacyTimestampBehavior";

		[ModuleInitializer]
		internal static void Set() => AppContext.SetSwitch(Switch, true);
	}

	[TestFixture, NonParallelizable]
	public class PostgresTimestampSetupTests
	{
		[TestCase(true)]
		[TestCase(false)]
		public void Loading_the_configuration_keeps_postgres_timestamps_in_utc(bool fromFile)
		{
			try
			{
				AppContext.SetSwitch(PostgresTimestampSetup.Switch, false);

				if (fromFile)
					ConfigProcessor.LoadAndProcessConfig("no-such-file.json");
				else
					ConfigProcessor.LoadAndProcessEnvVariables(Array.Empty<System.Collections.Generic.KeyValuePair<string, string>>());

				AppContext.TryGetSwitch(PostgresTimestampSetup.Switch, out var on).Should().BeTrue();
				on.Should().BeTrue("every host loads its configuration before it connects");
			}
			finally
			{
				PostgresTimestampSetup.Set();
			}
		}
	}
}
