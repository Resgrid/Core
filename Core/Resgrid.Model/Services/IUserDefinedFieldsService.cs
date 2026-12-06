using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Service for managing User Defined Field definitions, fields, and values.
	/// </summary>
	public interface IUserDefinedFieldsService
	{
		/// <summary>Gets the currently active UDF definition for a department and entity type.</summary>
		Task<UdfDefinition> GetActiveDefinitionAsync(int departmentId, int entityType);

		/// <summary>Gets the fields for the active definition for a department and entity type, ordered by SortOrder.</summary>
		Task<List<UdfField>> GetFieldsForActiveDefinitionAsync(int departmentId, int entityType);

		/// <summary>
		/// Gets the fields for the active definition that are visible to the caller based on their role.
		/// Fields are filtered by their <see cref="UdfFieldVisibility"/> setting:
		/// <list type="bullet">
		///   <item><see cref="UdfFieldVisibility.Everyone"/> — always included.</item>
		///   <item><see cref="UdfFieldVisibility.DepartmentAndGroupAdmins"/> — included when <paramref name="isDepartmentAdmin"/> or <paramref name="isGroupAdmin"/> is true.</item>
		///   <item><see cref="UdfFieldVisibility.DepartmentAdminsOnly"/> — included only when <paramref name="isDepartmentAdmin"/> is true.</item>
		/// </list>
		/// </summary>
		Task<List<UdfField>> GetVisibleFieldsForActiveDefinitionAsync(int departmentId, int entityType,
			bool isDepartmentAdmin, bool isGroupAdmin);

		/// <summary>
		/// Keeps only the values a caller may read: none when <paramref name="canViewUdfFields"/> is false (the caller
		/// lacks the Udf_View claim that ViewUdfFields grants), otherwise the values whose field belongs to the active
		/// definition and is visible to the caller's role under
		/// <see cref="GetVisibleFieldsForActiveDefinitionAsync"/>. Values of disabled or superseded fields are dropped.
		/// Use it on every read that returns stored values next to an entity, so the entity endpoint shows no more
		/// than the custom-field endpoints do.
		/// </summary>
		Task<List<UdfFieldValue>> FilterValuesVisibleToUserAsync(int departmentId, int entityType, IEnumerable<UdfFieldValue> values,
			bool canViewUdfFields, bool isDepartmentAdmin, bool isGroupAdmin);

		/// <summary>
		/// Saves a new UDF definition version with the supplied fields.
		/// The previous active definition is marked inactive (history preserved).
		/// </summary>
		Task<UdfDefinition> SaveDefinitionAsync(int departmentId, int entityType, List<UdfField> fields,
			string userId, CancellationToken cancellationToken = default);

		/// <summary>Gets all stored UDF field values for a specific entity under its active definition.</summary>
		Task<List<UdfFieldValue>> GetFieldValuesForEntityAsync(int departmentId, int entityType, string entityId);

		/// <summary>
		/// Batch-fetches all stored UDF field values for multiple entities of the same type under the active definition.
		/// Results are returned as a flat list; callers should group by <see cref="UdfFieldValue.EntityId"/> as needed.
		/// Returns an empty list when no active definition exists or <paramref name="entityIds"/> is empty.
		/// </summary>
		Task<List<UdfFieldValue>> GetFieldValuesForEntitiesAsync(int departmentId, int entityType, IEnumerable<string> entityIds);

		/// <summary>
		/// Validates and saves field values for an entity against the active definition.
		/// Only fields visible to the caller (based on <paramref name="isDepartmentAdmin"/> and
		/// <paramref name="isGroupAdmin"/>) are accepted; values submitted for non-visible fields are
		/// rejected with an error entry.
		/// Returns a dictionary of fieldId → error list; empty dict means all values are valid and were saved.
		/// </summary>
		Task<Dictionary<string, List<string>>> SaveFieldValuesForEntityAsync(int departmentId, int entityType,
			string entityId, List<UdfFieldValue> values, string userId,
			bool isDepartmentAdmin = false, bool isGroupAdmin = false,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Department Import quiet overload: with the import policy the values join the caller's open unit-of-work
		/// transaction (never committing it) and the search projection is left to the run's department rebuild.
		/// </summary>
		Task<Dictionary<string, List<string>>> SaveFieldValuesForEntityAsync(int departmentId, int entityType,
			string entityId, List<UdfFieldValue> values, string userId, bool isDepartmentAdmin, bool isGroupAdmin,
			Onboarding.ImportEffectPolicy effects, CancellationToken cancellationToken);

		/// <summary>
		/// Validates field values for an entity against the active definition by the same rules
		/// <see cref="SaveFieldValuesForEntityAsync(int, int, string, List{UdfFieldValue}, string, bool, bool, CancellationToken)"/>
		/// applies, without saving anything, so a caller can refuse an incomplete entity (a call missing a required
		/// field) before saving the entity itself. Only fields visible to the caller are checked: a required field the
		/// caller cannot see cannot be filled in by them. Returns fieldId → error list; empty means the save will accept them.
		/// </summary>
		Task<Dictionary<string, List<string>>> ValidateFieldValuesForEntityAsync(int departmentId, int entityType,
			List<UdfFieldValue> values, bool isDepartmentAdmin = false, bool isGroupAdmin = false);

		/// <summary>
		/// Creates a new definition version without the specified field, preserving history.
		/// </summary>
		Task<UdfDefinition> DeleteFieldFromDefinitionAsync(string fieldId, int departmentId,
			string userId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Pure validation: validates the supplied values against the given field definitions.
		/// Returns a dictionary of fieldId → error messages. Empty means all valid.
		/// </summary>
		Dictionary<string, List<string>> ValidateFieldValues(List<UdfField> fields, List<UdfFieldValue> values);
	}
}

