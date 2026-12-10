using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	public interface INumberingSettingsTransaction
	{
		Task<T> SaveAsync<T>(int departmentId, Func<Task<T>> write, Func<T, bool> accepted, CancellationToken cancellationToken);
	}
}
