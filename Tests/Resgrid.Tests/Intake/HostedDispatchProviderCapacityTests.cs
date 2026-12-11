using System;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Web.Services.Twilio;

namespace Resgrid.Tests.Intake;

[TestFixture]
public sealed class HostedDispatchProviderCapacityTests
{
	[Test]
	public void Repeated_regional_failures_admit_one_recovery_request_without_blocking_other_providers()
	{
		var clock = new Clock();
		var capacity = new HostedDispatchProviderCapacity(clock);
		for (var attempt = 0; attempt < 3; attempt++)
		{
			using var lease = capacity.TryStart(HostedDispatchProvider.Recognition, "us");
			lease.Fail();
		}
		capacity.HasOpenCircuit.Should().BeTrue();
		capacity.TryStart(HostedDispatchProvider.Recognition, "us").Should().BeNull();
		using var independent = capacity.TryStart(HostedDispatchProvider.Recognition, "eu");
		independent.Should().NotBeNull();
		using var unrelated = capacity.TryStart(HostedDispatchProvider.Translator, "eastus2");
		unrelated.Should().NotBeNull();

		clock.Now = clock.Now.AddSeconds(31);
		using (var probe = capacity.TryStart(HostedDispatchProvider.Recognition, "us"))
		{
			probe.Should().NotBeNull();
			capacity.TryStart(HostedDispatchProvider.Recognition, "us").Should().BeNull();
			probe.Succeed();
		}
		capacity.HasOpenCircuit.Should().BeFalse();
		using var resumed = capacity.TryStart(HostedDispatchProvider.Recognition, "us");
		resumed.Should().NotBeNull();
	}

	private sealed class Clock : TimeProvider
	{
		public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
		public override DateTimeOffset GetUtcNow() => Now;
	}
}
