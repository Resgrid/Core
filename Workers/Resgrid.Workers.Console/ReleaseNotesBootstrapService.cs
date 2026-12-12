using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Resgrid.Config;
using Resgrid.Services.ReleaseNotes;
using Resgrid.Workers.Framework;

namespace Resgrid.Workers.Console;

internal sealed class ReleaseNotesBootstrapService(DatabaseUpgradeState databaseUpgrade,
	ILogger<ReleaseNotesBootstrapService> logger) : BackgroundService
{
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		if (!ReleaseNotesConfig.UseCatalog || (!ReleaseNotesService.IsMode("Mirror") && !ReleaseNotesService.IsMode("Snapshot")))
			return;
		await databaseUpgrade.WaitForCompletionAsync(stoppingToken);
		try
		{
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			await scope.Resolve<ReleaseNoteSyncService>().ImportEmbeddedAsync(stoppingToken);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			logger.LogWarning(ex, "The embedded release notes could not be imported.");
		}
	}
}
