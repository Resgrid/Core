using Resgrid.Model;
using Resgrid.Model.Services;
using System;
using System.Linq;
using System.Threading.Tasks;
using Autofac;

namespace Resgrid.Workers.Framework.Logic
{
	public class CallPruneLogic
	{
		/// <summary>How long after its dispatch time a scheduled call that still has not gone out is left for the dispatch worker or a dispatcher.</summary>
		private static readonly TimeSpan LateDispatchGrace = TimeSpan.FromHours(1);

		/// <summary>
		/// Whether the call is older than the department's prune interval. A scheduled call ages from its dispatch time, not from when it
		/// was typed in: closed before that, it would never page anyone.
		/// </summary>
		public static bool IsDue(Call call, int intervalMinutes, DateTime utcNow)
		{
			var since = call.DispatchOn.HasValue && call.DispatchOn.Value > call.LoggedOn ? call.DispatchOn.Value : call.LoggedOn;

			if (call.DispatchOn.HasValue && call.HasBeenDispatched != true && call.DispatchOn.Value.Add(LateDispatchGrace) > utcNow)
				return false;

			return since.AddMinutes(intervalMinutes) < utcNow;
		}

		public async Task<Tuple<bool, string>> Process(CallPruneQueueItem item)
		{
			bool success = true;
			string result = "";

			if (item != null && item.PruneSettings != null)
			{
				try
				{
					// Own scope per item: root-scope services would share the process-wide root unit of work.
					using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
					var callsService = scope.Resolve<ICallsService>();
					var callClosureService = scope.Resolve<ICallClosureService>();

					async Task PruneCallAsync(Call call, int intervalMinutes)
					{
						// One call that cannot be closed must not keep the rest open.
						try
						{
							if (!IsDue(call, intervalMinutes, DateTime.UtcNow))
								return;

							// An incident command is still running the call; it closes from the command.
							if (await callClosureService.GetBlockingIncidentCommandAsync(call.DepartmentId, call.CallId) != null)
								return;

							call.State = (int)CallStates.Closed;
							call.ClosedOn = DateTime.UtcNow;
							call.CompletedNotes = "Call automatically closed by the system.";
							call.ClosedByUserId = item.PruneSettings.Department.ManagingUserId;

							await callsService.SaveCallAsync(call);
						}
						catch (Exception ex)
						{
							Resgrid.Framework.Logging.LogException(ex, $"Call prune: call {call.CallId} could not be closed.");
							success = false;
							result = ex.ToString();
						}
					}

					var calls = await callsService.GetActiveCallsByDepartmentAsync(item.PruneSettings.DepartmentId);

					if (calls != null && calls.Count > 0)
					{
						var emailImportCalls = calls.Where(x => x.CallSource == (int)CallSources.EmailImport || x.CallSource == (int)CallSources.AudioImport);
						var userCalls = calls.Where(x => x.CallSource == (int)CallSources.User);

						if (item.PruneSettings.PruneEmailImportedCalls.HasValue &&
								item.PruneSettings.PruneEmailImportedCalls.Value & item.PruneSettings.EmailImportCallPruneInterval.HasValue)
						{
							if (emailImportCalls.Any())
							{
								foreach (var call in emailImportCalls)
									await PruneCallAsync(call, item.PruneSettings.EmailImportCallPruneInterval.Value);
							}
						}

						if (item.PruneSettings.PruneUserEnteredCalls.HasValue &&
								item.PruneSettings.PruneUserEnteredCalls.Value & item.PruneSettings.UserCallPruneInterval.HasValue)
						{
							if (userCalls.Any())
							{
								foreach (var call in userCalls)
									await PruneCallAsync(call, item.PruneSettings.UserCallPruneInterval.Value);
							}
						}
					}
				}
				catch (Exception ex)
				{
					success = false;
					result = ex.ToString();
				}
			}

			return new Tuple<bool, string>(success, result);
		}
	}
}
