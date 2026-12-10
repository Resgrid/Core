using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Resgrid.Console.Models;
using Resgrid.Model;
using Resgrid.Model.Repositories;

namespace Resgrid.Console.Commands
{
	public sealed class ReconcileDepartmentNumbersCommand(ILogger<ReconcileDepartmentNumbersCommand> logger,
		IDepartmentNumberClaimsRepository numbers) : ICommandService
	{
		public async Task<ExitCode> ExecuteMainAsync(string[] args, CancellationToken cancellationToken)
		{
			var department = Argument(args, "--DepartmentId=");
			var family = Argument(args, "--Family=")?.ToLowerInvariant();
			if (!int.TryParse(department, out var departmentId) || departmentId <= 0 ||
				(family != "call" && family != "rms-record" && DocumentNumberKinds.Find(family) == null))
			{
				logger.LogError("Specify --DepartmentId and --Family. Use call, rms-record or a document kind.");
				return ExitCode.Failed;
			}

			if (args.Contains("--ListDisputes", StringComparer.OrdinalIgnoreCase))
			{
				foreach (var dispute in await numbers.ListDisputesAsync(departmentId, family, cancellationToken))
					logger.LogInformation("Disputed number key {NumberKey} owner {SourceTable}/{OwnerId}", dispute.NumberKey, dispute.SourceTable, dispute.OwnerId);
				return ExitCode.Success;
			}

			var apply = args.Contains("--Apply", StringComparer.OrdinalIgnoreCase);
			var activate = args.Contains("--Activate", StringComparer.OrdinalIgnoreCase);
			var result = activate
				? await numbers.ActivateAsync(departmentId, family, cancellationToken)
				: await numbers.ReconcileAsync(departmentId, family, apply, cancellationToken);
			logger.LogInformation("{Mode} department {DepartmentId} family {NumberFamily}. Rows {Rows}, unassigned {Unassigned}, duplicate assignments {Duplicates}, newly reserved {Reserved}.",
				activate ? "Activated" : apply ? "Applied" : "Dry run", departmentId, family, result.Rows, result.Unassigned, result.DuplicateAssignments, result.Reserved);
			return ExitCode.Success;
		}

		private static string Argument(string[] args, string prefix) => args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];
	}
}
