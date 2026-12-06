using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>
	/// Repository for <see cref="UdfFieldValue"/> entities.
	/// </summary>
	public interface IUdfFieldValueRepository : IRepository<UdfFieldValue>
	{
		/// <summary>
		/// Gets all field values for a specific entity pinned to a given definition version.
		/// </summary>
		Task<IEnumerable<UdfFieldValue>> GetFieldValuesByEntityAsync(int entityType, string entityId, string definitionId);

		/// <summary>
		/// Gets all field values for a set of entities of the same type pinned to a given definition version.
		/// Returns values for all supplied <paramref name="entityIds"/> in a single query (batch fetch).
		/// </summary>
		Task<IEnumerable<UdfFieldValue>> GetFieldValuesByEntitiesAsync(int entityType, IEnumerable<string> entityIds, string definitionId);

		/// <summary>
		/// Deletes all field values for an entity under a specific definition version.
		/// Used when re-saving values to replace the set cleanly.
		/// </summary>
		Task<bool> DeleteFieldValuesByEntityAndDefinitionAsync(int entityType, string entityId, string definitionId, CancellationToken cancellationToken);

		/// <summary>
		/// Deletes an entity's values for the given fields only, under a specific definition version. Every other row of the
		/// entity (fields the saver cannot see or edit) is left as stored, row id included: a protected value is bound to its
		/// row id, so a row rewritten under a new id can no longer be decrypted. An empty field list deletes nothing.
		/// </summary>
		Task<bool> DeleteFieldValuesByEntityDefinitionAndFieldsAsync(int entityType, string entityId, string definitionId,
			IEnumerable<string> fieldIds, CancellationToken cancellationToken);
	}
}

