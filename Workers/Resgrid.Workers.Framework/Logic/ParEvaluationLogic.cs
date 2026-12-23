using Resgrid.Model.Services;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Periodic personnel accountability (PAR) sweep. For every active call that has check-in timers enabled,
	/// asks the incident-command service to raise <c>CriticalParDetectedEvent</c> for any member newly overdue.
	/// The service is idempotent (timeline-deduped), so running this frequently only alerts on real transitions
	/// into Critical. This worker is the backstop for when nobody is viewing the board — the board read path runs
	/// the same sweep on demand. The per-call evaluation short-circuits cheaply when a call has no active command.
	/// </summary>
	public class ParEvaluationLogic
	{
		public async Task<Tuple<bool, string>> Process(CancellationToken cancellationToken = default)
		{
			try
			{
				// Own scope per sweep: root-scope services would share the process-wide root unit of work.
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				var callsService = scope.Resolve<ICallsService>();
				var incidentCommandService = scope.Resolve<IIncidentCommandService>();

				int callsSwept = 0;
				int membersFlagged = 0;

				// One query over all departments: this runs every minute and nearly all of them have nothing to sweep.
				foreach (var (departmentId, callId) in await callsService.GetOpenCallIdsWithCheckInTimersAsync(cancellationToken))
				{
					if (cancellationToken.IsCancellationRequested)
						break;

					// EvaluateCriticalParAsync no-ops cheaply when the call has no active incident command,
					// so we can sweep every check-in-enabled active call without pre-filtering by command.
					var flagged = await incidentCommandService.EvaluateCriticalParAsync(departmentId, callId, cancellationToken);

					callsSwept++;
					membersFlagged += flagged?.Count ?? 0;
				}

				return new Tuple<bool, string>(true, $"Swept {callsSwept} call(s); flagged {membersFlagged} member(s) critical.");
			}
			catch (Exception ex)
			{
				Resgrid.Framework.Logging.LogException(ex);
				return new Tuple<bool, string>(false, ex.ToString());
			}
		}
	}
}
