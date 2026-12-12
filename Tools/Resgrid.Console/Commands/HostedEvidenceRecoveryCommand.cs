using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Resgrid.Console.Models;
using Resgrid.Model.Repositories;

namespace Resgrid.Console.Commands;

public sealed class HostedEvidenceRecoveryCommand(ILogger<HostedEvidenceRecoveryCommand> logger,
	IHostedEvidenceLifecycleRepository evidence) : ICommandService
{
	public async Task<ExitCode> ExecuteMainAsync(string[] args, CancellationToken token)
	{
		var seed = args.Contains("--Seed", StringComparer.OrdinalIgnoreCase);
		var all = args.Contains("--All", StringComparer.OrdinalIgnoreCase);
		const string prefix = "--DepartmentId=";
		var value = args.FirstOrDefault(arg => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];
		if (all ? seed || value != null : !int.TryParse(value, out var parsed) || parsed <= 0)
		{
			logger.LogError("Specify --DepartmentId or --All. Use --Seed with a department on the live deployment.");
			return ExitCode.Failed;
		}

		if (seed)
		{
			var departmentId = int.Parse(value);
			await evidence.SeedRetentionJournalAsync(departmentId, token);
			logger.LogInformation("Seeded the recording retention journal for department {DepartmentId}.", departmentId);
			return ExitCode.Success;
		}

		var departments = all ? evidence.GetRecoveryJournalDepartments() : [int.Parse(value)];
		if (departments.Count == 0)
		{
			logger.LogError("The configured recording retention directory contains no department journals.");
			return ExitCode.Failed;
		}
		foreach (var department in departments)
		{
			var count = await evidence.ReplayRetentionJournalAsync(department, token);
			logger.LogInformation("Replayed {Count} recording retention changes for department {DepartmentId}.", count, department);
		}
		return ExitCode.Success;
	}
}
