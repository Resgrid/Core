using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Interface IPoisRepository
	/// Implements the <see cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.Poi}" />
	/// </summary>
	/// <seealso cref="Resgrid.Model.Repositories.IRepository{Resgrid.Model.Poi}" />
	public interface IPoisRepository: IRepository<Poi>
	{
		/// <summary>
		/// Deletes the POIs of one type whose ids are listed, with set-based statements in one transaction (unless the caller
		/// holds one), and returns the ids the statements actually deleted. Ids of other types are never touched, so a listed POI
		/// moved to another type meanwhile is kept and is not in the result.
		/// </summary>
		Task<IReadOnlyList<int>> DeleteForTypeAsync(int poiTypeId, IReadOnlyCollection<int> poiIds, CancellationToken cancellationToken = default);

		/// <summary>The department's POIs with these ids, each with its Type set (the type's own Pois list is left null).</summary>
		Task<List<Poi>> GetByIdsAsync(int departmentId, IReadOnlyCollection<int> poiIds, CancellationToken cancellationToken = default);
	}
}
