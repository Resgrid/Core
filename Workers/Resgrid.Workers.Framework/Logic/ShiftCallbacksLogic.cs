using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Worker 106 (Shifts SM5, every minute): callbacks and recall. <see cref="IVacancyService.RunAsync"/> sends due waves, times out
	/// offers, ends campaigns, expires vacancies, raises VacancyUnfilled, opens automatic vacancies and verifies offer logs weekly;
	/// <see cref="IRecallService.RunAsync"/> closes recalls and syncs deployment holds; <see cref="IDeploymentAlertsService.RunAsync"/> (Shifts SM9,
	/// free) sends the SAR/WL deployment rotation alerts due today, once per department-local day (it takes its own turn every 15 minutes). Each
	/// runs in its own lifetime scope, and a failure in one never stops the others.
	/// </summary>
	public class ShiftCallbacksLogic
	{
		public async Task<Tuple<bool, string>> Process(CancellationToken cancellationToken)
		{
			var now = DateTime.UtcNow;
			var vacancies = await RunAsync("vacancies", scope => scope.Resolve<IVacancyService>().RunAsync(now, cancellationToken), cancellationToken);
			var recalls = await RunAsync("recalls", scope => scope.Resolve<IRecallService>().RunAsync(now, cancellationToken), cancellationToken);
			var alerts = await RunAsync("deployment alerts", scope => scope.Resolve<IDeploymentAlertsService>().RunAsync(now, cancellationToken), cancellationToken);
			var waitlists = await RunAsync("waitlists", scope => scope.Resolve<IShiftsService>().RetryWaitlistPromotionsAsync(now, cancellationToken), cancellationToken);
			return Append(Append(Combine(vacancies, recalls), alerts), waitlists);
		}

		/// <summary>The testable core: both passes with the given services and clock; one failing never stops the other.</summary>
		public static async Task<Tuple<bool, string>> Process(IVacancyService vacancies, IRecallService recalls, DateTime utcNow, CancellationToken cancellationToken)
		{
			var vacancyResult = await RunOneAsync("vacancies", () => vacancies.RunAsync(utcNow, cancellationToken), cancellationToken);
			var recallResult = await RunOneAsync("recalls", () => recalls.RunAsync(utcNow, cancellationToken), cancellationToken);
			return Combine(vacancyResult, recallResult);
		}

		/// <summary>The testable core with the SM9 deployment alert pass: all three passes; one failing never stops the others.</summary>
		public static async Task<Tuple<bool, string>> Process(IVacancyService vacancies, IRecallService recalls, IDeploymentAlertsService deploymentAlerts, DateTime utcNow,
			CancellationToken cancellationToken)
		{
			var callbacks = await Process(vacancies, recalls, utcNow, cancellationToken);
			var alertResult = await RunOneAsync("deployment alerts", () => deploymentAlerts.RunAsync(utcNow, cancellationToken), cancellationToken);
			return Append(callbacks, alertResult);
		}

		private static async Task<Tuple<bool, string>> RunAsync(string name, Func<ILifetimeScope, Task<int>> pass, CancellationToken cancellationToken)
		{
			try
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				return await RunOneAsync(name, () => pass(scope), cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// Resolution failed (the container could not build the service): the other pass still runs.
				Logging.LogException(ex);
				return new Tuple<bool, string>(false, $"{name}: {ex.Message}");
			}
		}

		private static async Task<Tuple<bool, string>> RunOneAsync(string name, Func<Task<int>> pass, CancellationToken cancellationToken)
		{
			try
			{
				var changes = await pass();
				return new Tuple<bool, string>(true, $"{name}: {changes} changes");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return new Tuple<bool, string>(false, $"{name}: {ex.Message}");
			}
		}

		private static Tuple<bool, string> Combine(Tuple<bool, string> vacancies, Tuple<bool, string> recalls) =>
			new Tuple<bool, string>(vacancies.Item1 && recalls.Item1, $"Callbacks: {vacancies.Item2}; {recalls.Item2}");

		private static Tuple<bool, string> Append(Tuple<bool, string> first, Tuple<bool, string> next) =>
			new Tuple<bool, string>(first.Item1 && next.Item1, $"{first.Item2}; {next.Item2}");
	}
}
