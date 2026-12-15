using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Quidjibo.Handlers;
using Quidjibo.Misc;
using Resgrid.Framework;
using Resgrid.Services.ReleaseNotes;
using Resgrid.Workers.Console.Commands;
using Resgrid.Workers.Framework;

namespace Resgrid.Workers.Console.Tasks;

public sealed class ReleaseNotesSyncTask : IQuidjiboHandler<ReleaseNotesSyncCommand>
{
	private static long _lastFailureLoggedUtcTicks;
	public string Name => "Release notes sync";
	public int Priority => 1;

	public async Task ProcessAsync(ReleaseNotesSyncCommand command, IQuidjiboProgress progress, CancellationToken cancellationToken)
	{
		try
		{
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			await scope.Resolve<ReleaseNoteSyncService>().SyncAsync(cancellationToken);
			Interlocked.Exchange(ref _lastFailureLoggedUtcTicks, 0);
			progress?.Report(100, "Release notes sync completed.");
		}
		// The sync's own 30-second deadline and HTTP timeout surface as cancellations too; only a requested shutdown escapes.
		catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
		{
			var now = DateTimeOffset.UtcNow.UtcTicks;
			var previous = Interlocked.Read(ref _lastFailureLoggedUtcTicks);
			if (previous == 0 || now - previous >= TimeSpan.FromDays(1).Ticks)
			{
				Interlocked.Exchange(ref _lastFailureLoggedUtcTicks, now);
				Logging.LogWarning($"Release notes mirror sync failed; keeping last good catalog: {ex.Message}");
			}
			progress?.Report(100, "Release notes sync deferred after error.");
		}
	}
}
