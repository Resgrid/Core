using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Resgrid.Console.Models;
using Resgrid.Services.ReleaseNotes;

namespace Resgrid.Console.Commands;

public sealed class ImportReleaseNotesCommand(ReleaseNoteSyncService sync, ILogger<ImportReleaseNotesCommand> logger) : ICommandService
{
	public async Task<ExitCode> ExecuteMainAsync(string[] args, CancellationToken token)
	{
		string path = null;
		var apply = false;
		foreach (var arg in args)
		{
			if (arg.StartsWith("--File=", StringComparison.OrdinalIgnoreCase))
				path = arg[7..];
			else if (arg.Equals("--Apply", StringComparison.OrdinalIgnoreCase))
				apply = true;
		}
		if (string.IsNullOrWhiteSpace(path))
		{
			logger.LogError("Specify --File=<verified release snapshot>. Add --Apply to replace the catalog.");
			return ExitCode.Failed;
		}

		await using var stream = File.OpenRead(path);
		var feed = await sync.ImportAsync(stream, apply, token);
		logger.LogInformation("{Operation} {Count} entries from {Source}, scope {Scope}, revision {Revision}.",
			apply ? "Imported" : "Validated", feed.Entries.Length, feed.Source, feed.Scope, feed.Through);
		return ExitCode.Success;
	}
}
