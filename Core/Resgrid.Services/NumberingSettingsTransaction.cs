using System;
using System.Threading;
using System.Threading.Tasks;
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

			await unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await numbers.LockDepartmentAsync(departmentId, cancellationToken);
				var result = await write();
				if (accepted(result))
					unitOfWork.CommitChanges();
				return result;
			}
			finally
			{
				if (unitOfWork.Transaction != null)
					unitOfWork.DiscardChanges();
			}
		}
	}
}
