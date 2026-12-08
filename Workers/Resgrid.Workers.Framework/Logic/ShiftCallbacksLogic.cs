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
	/// <see cref="IRecallService.RunAsync"/> closes recalls and syncs deployment holds. Each runs in its own lifetime scope, and a failure in
	/// one never stops the other.
	/// </summary>
	public class ShiftCallbacksLogic
	{
		public async Task<Tuple<bool, string>> Process(CancellationToken cancellationToken)
		{
			var now = DateTime.UtcNow;
			var vacancies = await RunAsync("vacancies", scope => scope.Resolve<IVacancyService>().RunAsync(now, cancellationToken), cancellationToken);
			var recalls = await RunAsync("recalls", scope => scope.Resolve<IRecallService>().RunAsync(now, cancellationToken), cancellationToken);
			return Combine(vacancies, recalls);
		}

		/// <summary>The testable core: both passes with the given services and clock; one failing never stops the other.</summary>
		public static async Task<Tuple<bool, string>> Process(IVacancyService vacancies, IRecallService recalls, DateTime utcNow, CancellationToken cancellationToken)
		{
			var vacancyResult = await RunOneAsync("vacancies", () => vacancies.RunAsync(utcNow, cancellationToken), cancellationToken);
			var recallResult = await RunOneAsync("recalls", () => recalls.RunAsync(utcNow, cancellationToken), cancellationToken);
			return Combine(vacancyResult, recallResult);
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
	}
}
