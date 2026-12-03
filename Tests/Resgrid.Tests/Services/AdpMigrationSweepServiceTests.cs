using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Web.Broker.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// The broker's migration sweep is a hosted service registered in Startup.ConfigureServices, so the host starts it
	/// before Startup.Configure has set ServiceLocator. QueryList builds every query through ServiceLocator.Current; a
	/// sweep that resolved its repositories that early got a QueryList without SelectAllQuery and failed with
	/// "Query ...SelectAllQuery not found." on every pod start. The first sweep must wait for ApplicationStarted.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class AdpMigrationSweepServiceTests
	{
		private bool _originalRunsMigrations;

		[SetUp]
		public void SetUp()
		{
			_originalRunsMigrations = DataProtectionConfig.BrokerRunsMigrations;
			DataProtectionConfig.BrokerRunsMigrations = true;
		}

		[TearDown]
		public void TearDown()
		{
			DataProtectionConfig.BrokerRunsMigrations = _originalRunsMigrations;
		}

		[Test]
		public async Task FirstSweep_WaitsForApplicationStarted()
		{
			using var applicationStarted = new CancellationTokenSource();
			var lifetime = new Mock<IHostApplicationLifetime>();
			lifetime.Setup(l => l.ApplicationStarted).Returns(applicationStarted.Token);

			var sweepBegan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var rootScope = new Mock<ILifetimeScope>();
			rootScope.Setup(s => s.BeginLifetimeScope())
				.Callback(() => sweepBegan.TrySetResult())
				.Throws(new InvalidOperationException("test: no container"));

			var service = new AdpMigrationSweepService(rootScope.Object, lifetime.Object);
			try
			{
				await service.StartAsync(CancellationToken.None);
				await Task.Delay(TimeSpan.FromMilliseconds(250));

				rootScope.Verify(s => s.BeginLifetimeScope(), Times.Never, "no sweep may resolve anything before the host has started");

				applicationStarted.Cancel();

				var first = await Task.WhenAny(sweepBegan.Task, Task.Delay(TimeSpan.FromSeconds(10)));
				first.Should().BeSameAs(sweepBegan.Task, "the first sweep runs once ApplicationStarted fires");
			}
			finally
			{
				await service.StopAsync(CancellationToken.None);
			}
		}

		[Test]
		public async Task HostStoppingBeforeItStarted_EndsWithoutASweep()
		{
			var lifetime = new Mock<IHostApplicationLifetime>();
			lifetime.Setup(l => l.ApplicationStarted).Returns(CancellationToken.None);

			var rootScope = new Mock<ILifetimeScope>();
			var service = new AdpMigrationSweepService(rootScope.Object, lifetime.Object);

			await service.StartAsync(CancellationToken.None);
			await service.StopAsync(CancellationToken.None);

			service.ExecuteTask.Should().NotBeNull();
			service.ExecuteTask.IsCompletedSuccessfully.Should().BeTrue();
			rootScope.Verify(s => s.BeginLifetimeScope(), Times.Never);
		}

		[Test]
		public async Task ApplicationAlreadyStarted_SweepsWithoutWaiting()
		{
			using var applicationStarted = new CancellationTokenSource();
			applicationStarted.Cancel();
			var lifetime = new Mock<IHostApplicationLifetime>();
			lifetime.Setup(l => l.ApplicationStarted).Returns(applicationStarted.Token);

			var sweepBegan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			var rootScope = new Mock<ILifetimeScope>();
			rootScope.Setup(s => s.BeginLifetimeScope())
				.Callback(() => sweepBegan.TrySetResult())
				.Throws(new InvalidOperationException("test: no container"));

			var service = new AdpMigrationSweepService(rootScope.Object, lifetime.Object);
			try
			{
				await service.StartAsync(CancellationToken.None);

				var first = await Task.WhenAny(sweepBegan.Task, Task.Delay(TimeSpan.FromSeconds(10)));
				first.Should().BeSameAs(sweepBegan.Task);
			}
			finally
			{
				await service.StopAsync(CancellationToken.None);
			}
		}
	}
}
