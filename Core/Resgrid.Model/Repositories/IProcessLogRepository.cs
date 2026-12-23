namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Interface IProcessLogRepository
	/// Implements the <see cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.ProcessLog}" />
	/// </summary>
	/// <seealso cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.ProcessLog}" />
	public interface IProcessLogRepository: IRepository<ProcessLog>
	{
		/// <summary>The log rows of one type for these sources, oldest first. A failed read throws: "not logged" would run the work again.</summary>
		System.Threading.Tasks.Task<System.Collections.Generic.IEnumerable<ProcessLog>> GetByTypeAndSourcesAsync(ProcessLogTypes type,
			System.Collections.Generic.IEnumerable<int> sourceIds, System.Threading.CancellationToken cancellationToken = default);
	}
}
