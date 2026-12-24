using System;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model.Services;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Worker 110 (every minute): <see cref="IDepartmentAnnouncementsService.SendDuePushesAsync"/> pushes announcements that have started and
	/// asked for a push, each claimed first so two hosts never send one twice. One cross-department due-work query; no department sweep.
	/// </summary>
	public class DepartmentAnnouncementsLogic
	{
		public async Task<Tuple<bool, string>> Process(CancellationToken cancellationToken)
		{
			try
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				return await Process(scope.Resolve<IDepartmentAnnouncementsService>(), DateTime.UtcNow, cancellationToken);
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
		public static async Task<Tuple<bool, string>> Process(IDepartmentAnnouncementsService announcements, DateTime utcNow, CancellationToken cancellationToken)
		{
			try
			{
				var pushed = await announcements.SendDuePushesAsync(utcNow, cancellationToken);
				return new Tuple<bool, string>(true, pushed > 0 ? $"{pushed} pushed" : "");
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
