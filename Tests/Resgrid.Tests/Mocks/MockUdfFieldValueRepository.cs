using Resgrid.Model;
using Resgrid.Model.Repositories;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Tests.Mocks
{
	public sealed class MockUdfFieldValueRepository : IUdfFieldValueRepository
	{
		private readonly List<UdfFieldValue> _values = new List<UdfFieldValue>();

		/// <summary>
		/// Runs just before either delete, to stand in for another writer committing between a save's start and its write
		/// (set it in a test and clear it in a finally: the instance is shared by the test container).
		/// </summary>
		public System.Action BeforeDelete { get; set; }

		public Task<IEnumerable<UdfFieldValue>> GetFieldValuesByEntityAsync(int entityType, string entityId, string definitionId)
		{
			var result = _values.Where(v => v.EntityType == entityType && v.EntityId == entityId && v.UdfDefinitionId == definitionId);
			return Task.FromResult<IEnumerable<UdfFieldValue>>(result.ToList());
		}

		public Task<IEnumerable<UdfFieldValue>> GetFieldValuesByEntitiesAsync(int entityType, IEnumerable<string> entityIds, string definitionId)
		{
			var idSet = new HashSet<string>(entityIds);
			var result = _values.Where(v => v.EntityType == entityType && idSet.Contains(v.EntityId) && v.UdfDefinitionId == definitionId);
			return Task.FromResult<IEnumerable<UdfFieldValue>>(result.ToList());
		}

		public Task<bool> DeleteFieldValuesByEntityAndDefinitionAsync(int entityType, string entityId, string definitionId, CancellationToken cancellationToken)
		{
			BeforeDelete?.Invoke();
			_values.RemoveAll(v => v.EntityType == entityType && v.EntityId == entityId && v.UdfDefinitionId == definitionId);
			return Task.FromResult(true);
		}

		public Task<bool> DeleteFieldValuesByEntityDefinitionAndFieldsAsync(int entityType, string entityId, string definitionId,
			IEnumerable<string> fieldIds, CancellationToken cancellationToken)
		{
			BeforeDelete?.Invoke();
			var fieldIdSet = new HashSet<string>(fieldIds ?? Enumerable.Empty<string>());
			_values.RemoveAll(v => v.EntityType == entityType && v.EntityId == entityId && v.UdfDefinitionId == definitionId &&
				fieldIdSet.Contains(v.UdfFieldId));
			return Task.FromResult(true);
		}

		public Task<IEnumerable<UdfFieldValue>> GetAllAsync() => Task.FromResult<IEnumerable<UdfFieldValue>>(_values);

		public Task<UdfFieldValue> GetByIdAsync(object id)
		{
			var result = _values.FirstOrDefault(v => v.UdfFieldValueId == (string)id);
			return Task.FromResult(result);
		}

		public Task<IEnumerable<UdfFieldValue>> GetAllByDepartmentIdAsync(int departmentId) => Task.FromResult<IEnumerable<UdfFieldValue>>(new List<UdfFieldValue>());
		public Task<IEnumerable<UdfFieldValue>> GetAllByUserIdAsync(string userId) => Task.FromResult<IEnumerable<UdfFieldValue>>(new List<UdfFieldValue>());

		public Task<UdfFieldValue> InsertAsync(UdfFieldValue entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			_values.Add(entity);
			return Task.FromResult(entity);
		}

		public Task<UdfFieldValue> UpdateAsync(UdfFieldValue entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			var index = _values.FindIndex(v => v.UdfFieldValueId == entity.UdfFieldValueId);
			if (index < 0)
				return Task.FromResult<UdfFieldValue>(null);

			_values[index] = entity;
			return Task.FromResult(entity);
		}

		public Task<bool> DeleteAsync(UdfFieldValue entity, CancellationToken cancellationToken)
		{
			_values.Remove(entity);
			return Task.FromResult(true);
		}

		public Task<UdfFieldValue> SaveOrUpdateAsync(UdfFieldValue entity, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			// As RepositoryBase does: a row without an id is new and gets a GUID, rather than replacing another new row.
			if (string.IsNullOrWhiteSpace(entity.UdfFieldValueId))
				entity.UdfFieldValueId = System.Guid.NewGuid().ToString();

			var existing = _values.FirstOrDefault(v => v.UdfFieldValueId == entity.UdfFieldValueId);
			if (existing != null) _values.Remove(existing);
			_values.Add(entity);
			return Task.FromResult(entity);
		}

		public Task<bool> DeleteMultipleAsync(UdfFieldValue entity, string parentKeyName, object parentKeyId, List<object> ids, CancellationToken cancellationToken) => Task.FromResult(true);
	}
}

