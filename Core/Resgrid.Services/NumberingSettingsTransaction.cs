using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public sealed class NumberingSettingsTransaction(IUnitOfWork unitOfWork, ICallNumberSequencesRepository numbers) : INumberingSettingsTransaction
	{
		public async Task<T> SaveAsync<T>(int departmentId, Func<Task<T>> write, Func<T, bool> accepted, CancellationToken cancellationToken)
		{
			if (unitOfWork.Transaction != null)
				return await write();

			try
			{
				await unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
				await numbers.LockDepartmentAsync(departmentId, cancellationToken);
				var result = await write();
				if (accepted(result))
					await unitOfWork.CommitChangesAsync(cancellationToken);
				return result;
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				using var departmentIdContext = Serilog.Context.LogContext.PushProperty("DepartmentId", departmentId);
				Logging.LogError(ex, "Could not save numbering settings.");
				throw;
			}
			finally
			{
				if (unitOfWork.Transaction != null)
					unitOfWork.DiscardChanges();
			}
		}
	}
}
