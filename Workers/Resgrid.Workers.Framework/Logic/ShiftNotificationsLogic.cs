using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Worker 107 (Shifts SM1, every 5 minutes): <see cref="IShiftNotificationService.RunAsync"/> sends due held (quiet hours) notices, folds
	/// due digest notices into one per member, applies retention, and for days starting within the policy's lead time sends the lead
	/// reminder and publishes F1 ShiftDayStarting (356) once per day and start instant. Cross-department due-work queries only.
	/// </summary>
	public class ShiftNotificationsLogic
	{
		public async Task<Tuple<bool, string>> Process(CancellationToken cancellationToken)
		{
			try
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				return await Process(scope.Resolve<IShiftNotificationService>(), DateTime.UtcNow, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return new Tuple<bool, string>(false, ex.Message);
			}
		}

		/// <summary>The testable core: one pass with the given service and clock.</summary>
		public static async Task<Tuple<bool, string>> Process(IShiftNotificationService notices, DateTime utcNow, CancellationToken cancellationToken)
		{
			try
			{
				var handled = await notices.RunAsync(utcNow, cancellationToken);
				return new Tuple<bool, string>(true, handled > 0 ? $"{handled} handled" : "");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return new Tuple<bool, string>(false, ex.Message);
			}
		}
	}
}
