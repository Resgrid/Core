using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Search;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class UserDefinedFieldsService : IUserDefinedFieldsService
	{
		private readonly IUdfDefinitionRepository _definitionRepository;
		private readonly IUdfFieldRepository _fieldRepository;
		private readonly IUdfFieldValueRepository _valueRepository;
		private readonly IUnitOfWork _unitOfWork;
		private readonly IProtectedWorkflowService _protectedWorkflows;
		private readonly Lazy<ISearchProjectionService> _searchProjections;

		public UserDefinedFieldsService(
			IUdfDefinitionRepository definitionRepository,
			IUdfFieldRepository fieldRepository,
			IUdfFieldValueRepository valueRepository,
			IUnitOfWork unitOfWork,
			IProtectedWorkflowService protectedWorkflows = null,
			Lazy<ISearchProjectionService> searchProjections = null)
		{
			_searchProjections = searchProjections;
			_protectedWorkflows = protectedWorkflows;
			_definitionRepository = definitionRepository;
			_fieldRepository = fieldRepository;
			_valueRepository = valueRepository;
			_unitOfWork = unitOfWork;
		}

		public async Task<UdfDefinition> GetActiveDefinitionAsync(int departmentId, int entityType)
		{
			if (entityType == (int)UdfEntityType.Record) throw new UnauthorizedAccessException("Record extensions require the RMS definition and record authorization workflow.");
			return await _definitionRepository.GetActiveDefinitionByDepartmentAndEntityTypeAsync(departmentId, entityType);
		}

		public async Task<List<UdfField>> GetFieldsForActiveDefinitionAsync(int departmentId, int entityType)
		{
			if (entityType == (int)UdfEntityType.Record) throw new UnauthorizedAccessException("Record extensions require the RMS definition and record authorization workflow.");
			var definition = await _definitionRepository.GetActiveDefinitionByDepartmentAndEntityTypeAsync(departmentId, entityType);
			if (definition == null)
				return new List<UdfField>();

			var fields = await _fieldRepository.GetFieldsByDefinitionIdAsync(definition.UdfDefinitionId);
			return fields?.Where(f => f.IsEnabled).OrderBy(f => f.SortOrder).ToList() ?? new List<UdfField>();
		}

		public async Task<List<UdfField>> GetVisibleFieldsForActiveDefinitionAsync(int departmentId, int entityType,
			bool isDepartmentAdmin, bool isGroupAdmin)
		{
			if (entityType == (int)UdfEntityType.Record) throw new UnauthorizedAccessException("Record extensions require the RMS definition and record authorization workflow.");
			var allFields = await GetFieldsForActiveDefinitionAsync(departmentId, entityType);

			return allFields.Where(f => IsFieldVisibleToRole(f, isDepartmentAdmin, isGroupAdmin)).ToList();
		}

		public async Task<List<UdfFieldValue>> FilterValuesVisibleToUserAsync(int departmentId, int entityType, IEnumerable<UdfFieldValue> values,
			bool canViewUdfFields, bool isDepartmentAdmin, bool isGroupAdmin)
		{
			var list = values?.Where(v => v != null && !string.IsNullOrEmpty(v.UdfFieldId)).ToList() ?? new List<UdfFieldValue>();
			if (!canViewUdfFields || list.Count == 0)
				return new List<UdfFieldValue>();

			var visibleFieldIds = (await GetVisibleFieldsForActiveDefinitionAsync(departmentId, entityType, isDepartmentAdmin, isGroupAdmin))
				.Where(f => !string.IsNullOrEmpty(f.UdfFieldId))
				.Select(f => f.UdfFieldId)
				.ToHashSet(StringComparer.Ordinal);

			return list.Where(v => visibleFieldIds.Contains(v.UdfFieldId)).ToList();
		}

		private static bool IsFieldVisibleToRole(UdfField field, bool isDepartmentAdmin, bool isGroupAdmin)
		{
			var visibility = (UdfFieldVisibility)field.Visibility;
			return visibility switch
			{
				UdfFieldVisibility.Everyone => true,
				UdfFieldVisibility.DepartmentAndGroupAdmins => isDepartmentAdmin || isGroupAdmin,
				UdfFieldVisibility.DepartmentAdminsOnly => isDepartmentAdmin,
				_ => false
			};
		}

		public async Task<UdfDefinition> SaveDefinitionAsync(int departmentId, int entityType,
			List<UdfField> fields, string userId, CancellationToken cancellationToken = default)
		{
			if (entityType == (int)UdfEntityType.Record) throw new UnauthorizedAccessException("Record extensions require the RMS definition and record authorization workflow.");
			// Enforce machine-name uniqueness at the service layer so callers (web, API, workers)
			// all get the same guarantee.
			if (fields != null && fields.Count > 0)
			{
				var nameErrors = Resgrid.Model.Helpers.UdfValidationHelper.ValidateFieldNamesUnique(fields);
				if (nameErrors.Count > 0)
					throw new InvalidOperationException(string.Join(" | ", nameErrors));

				var optionErrors = Resgrid.Model.Helpers.UdfValidationHelper.ValidateFieldOptions(fields);
				if (optionErrors.Count > 0)
					throw new InvalidOperationException(string.Join(" | ", optionErrors));
			}

			// Open a shared connection/transaction so the read, deactivation, and all inserts
			// are atomic. This prevents two concurrent callers from computing the same
			// nextVersion and/or leaving duplicate active definitions.
			_unitOfWork.CreateOrGetConnection();

			UdfDefinition definition;
			try
			{
				// Determine next version number (inside the transaction to get a consistent read)
				var existing = await _definitionRepository.GetActiveDefinitionByDepartmentAndEntityTypeAsync(departmentId, entityType);
				var nextVersion = (existing?.Version ?? 0) + 1;

				// Mark all current active definitions for this dept+type as inactive
				await _definitionRepository.DeactivateDefinitionsByDepartmentAndEntityTypeAsync(departmentId, entityType, cancellationToken);

				// Create new definition version
				definition = new UdfDefinition
				{
					DepartmentId = departmentId,
					EntityType = entityType,
					Version = nextVersion,
					IsActive = true,
					CreatedOn = DateTime.UtcNow,
					CreatedBy = userId
				};

				await _definitionRepository.SaveOrUpdateAsync(definition, cancellationToken);

				// A publication owns new field rows. A submitted ID must never move or update a field
				// from an older definition, another entity type (including RMS), or another department.
				if (fields != null)
				{
					for (int i = 0; i < fields.Count; i++)
					{
						var field = Newtonsoft.Json.JsonConvert.DeserializeObject<UdfField>(Newtonsoft.Json.JsonConvert.SerializeObject(fields[i]));
						field.UdfFieldId = null;
						field.UdfDefinitionId = definition.UdfDefinitionId;
						field.SortOrder = i;
						await _fieldRepository.SaveOrUpdateAsync(field, cancellationToken);
					}
				}

				_unitOfWork.CommitChanges();
			}
			catch
			{
				_unitOfWork.DiscardChanges();
				throw;
			}

			// A call custom field's Protected Workflows sensitivity tag (or the field itself) may have changed: every release
			// that allow-lists a custom field is re-fingerprinted and goes back for approval when it moved.
			if (entityType == (int)UdfEntityType.Call && _protectedWorkflows != null)
			{
				try { await _protectedWorkflows.OnCallCustomFieldsChangedAsync(departmentId, userId, cancellationToken); }
				catch (Exception ex) { Logging.LogError($"Protected workflow custom field hook failed for department {departmentId}: {ex.GetType().FullName}."); }
			}

			return definition;
		}

		public async Task<List<UdfFieldValue>> GetFieldValuesForEntityAsync(int departmentId, int entityType, string entityId)
		{
			if (entityType == (int)UdfEntityType.Record) throw new UnauthorizedAccessException("Record extensions require the RMS definition and record authorization workflow.");
			var definition = await _definitionRepository.GetActiveDefinitionByDepartmentAndEntityTypeAsync(departmentId, entityType);
			if (definition == null)
				return new List<UdfFieldValue>();

			var values = await _valueRepository.GetFieldValuesByEntityAsync(entityType, entityId, definition.UdfDefinitionId);
			return values?.ToList() ?? new List<UdfFieldValue>();
		}

		public async Task<List<UdfFieldValue>> GetFieldValuesForEntitiesAsync(int departmentId, int entityType, IEnumerable<string> entityIds)
		{
			if (entityType == (int)UdfEntityType.Record) throw new UnauthorizedAccessException("Record extensions require the RMS definition and record authorization workflow.");
			var idList = entityIds?.ToList() ?? new List<string>();
			if (idList.Count == 0)
				return new List<UdfFieldValue>();

			var definition = await _definitionRepository.GetActiveDefinitionByDepartmentAndEntityTypeAsync(departmentId, entityType);
			if (definition == null)
				return new List<UdfFieldValue>();

			var values = await _valueRepository.GetFieldValuesByEntitiesAsync(entityType, idList, definition.UdfDefinitionId);
			return values?.ToList() ?? new List<UdfFieldValue>();
		}

		public Task<Dictionary<string, List<string>>> SaveFieldValuesForEntityAsync(int departmentId, int entityType,
			string entityId, List<UdfFieldValue> values, string userId,
			bool isDepartmentAdmin = false, bool isGroupAdmin = false,
			CancellationToken cancellationToken = default)
			=> SaveFieldValuesForEntityAsync(departmentId, entityType, entityId, values, userId, isDepartmentAdmin, isGroupAdmin,
				Resgrid.Model.Onboarding.ImportEffectPolicy.Interactive, cancellationToken);

		public async Task<Dictionary<string, List<string>>> SaveFieldValuesForEntityAsync(int departmentId, int entityType,
			string entityId, List<UdfFieldValue> values, string userId, bool isDepartmentAdmin, bool isGroupAdmin,
			Resgrid.Model.Onboarding.ImportEffectPolicy effects, CancellationToken cancellationToken)
		{
			if (entityType == (int)UdfEntityType.Record) throw new UnauthorizedAccessException("Record extensions require the RMS definition and record authorization workflow.");
			var definition = await _definitionRepository.GetActiveDefinitionByDepartmentAndEntityTypeAsync(departmentId, entityType);
			if (definition == null)
				return new Dictionary<string, List<string>>();

			var fields = (await _fieldRepository.GetFieldsByDefinitionIdAsync(definition.UdfDefinitionId))
				?.Where(f => f.IsEnabled).ToList() ?? new List<UdfField>();

			// Validate all values first (against the raw input so callers see all errors). A value for a field the caller
			// cannot see (hidden from their role, or disabled) is refused here as an authorization error rather than
			// silently persisted or dropped, by the same rule the preflight check applies.
			var errors = ValidateVisibleFieldValues(fields, values, isDepartmentAdmin, isGroupAdmin);
			if (errors.Count > 0)
				return errors;

			// The fields the caller can submit: enabled and visible to their role. Only these fields' rows are replaced.
			var visibleFieldIds = VisibleFieldIds(fields, isDepartmentAdmin, isGroupAdmin);

			// Normalize: drop null/unknown field IDs, then deduplicate by keeping the last
			// occurrence of each UdfFieldId (deterministic: last value submitted wins).
			var normalizedValues = (values ?? Enumerable.Empty<UdfFieldValue>())
				.Where(v => v != null && !string.IsNullOrEmpty(v.UdfFieldId) && visibleFieldIds.Contains(v.UdfFieldId))
				.GroupBy(v => v.UdfFieldId, StringComparer.Ordinal)
				.Select(g => g.Last())
				.ToList();

			// A combo box entry naming an option is stored as the option's key, the way a dropdown
			// stores its selection; free text is stored as typed (trimmed). Done before the placeholder is
			// recognised below, so the check sees the value that would be stored: a combo box entry of
			// " REDACTED " is stored as the placeholder itself, and must mean "unchanged" as the exact
			// placeholder does rather than replace the protected value behind it with the literal word.
			var fieldsById = fields
				.Where(f => !string.IsNullOrEmpty(f.UdfFieldId))
				.ToDictionary(f => f.UdfFieldId, StringComparer.Ordinal);

			foreach (var value in normalizedValues)
				value.Value = UdfValidationHelper.NormalizeFieldValue(fieldsById[value.UdfFieldId], value.Value);

			// REDACTED sentinel (ADP plan 5.2). udffieldvalues.value is cataloged, and the edit surfaces render it through
			// SafeDisplay, so an editor without a grant sees the placeholder and posts it straight back. It means "unchanged":
			// the field is left out of both the delete and the insert below, so its stored row stays exactly as it is, row id
			// included (the protected value is bound to that id; a copy under a new id could not be decrypted). With no stored
			// row there is nothing behind the placeholder, so the field stays empty rather than holding the literal word.
			var unchangedFieldIds = normalizedValues
				.Where(v => v.Value == ProtectedDataEnvelope.RedactionValue)
				.Select(v => v.UdfFieldId)
				.ToHashSet(StringComparer.Ordinal);

			var insertedValues = normalizedValues.Where(v => !unchangedFieldIds.Contains(v.UdfFieldId)).ToList();

			// The submission replaces the values of the fields the caller sees (one left out is cleared). Every other row of
			// the entity, for a field hidden from the caller's role, disabled, or no longer in the definition, is not touched:
			// not read, rewritten or re-keyed, so neither a stale read nor a new row id can undo or orphan what an
			// administrator saved. The delete is scoped to this definition version and these field ids, so a definition
			// published mid-save cannot redirect it.
			var replacedFieldIds = visibleFieldIds.Where(id => !unchangedFieldIds.Contains(id)).ToList();

			// Delete the replaced fields' values, then insert the new ones, in a single transaction so a failed insert
			// cannot leave those fields empty (partial data loss). A caller that already holds the unit of work's
			// transaction (the Department Import chunk) owns its commit; the values join it instead of committing the
			// caller's other writes early.
			var joinsCallerTransaction = effects.JoinCallerTransaction && _unitOfWork.Connection != null;
			if (!joinsCallerTransaction)
				_unitOfWork.CreateOrGetConnection();

			try
			{
				await _valueRepository.DeleteFieldValuesByEntityDefinitionAndFieldsAsync(
					entityType, entityId, definition.UdfDefinitionId, replacedFieldIds, cancellationToken);

				var now = DateTime.UtcNow;
				foreach (var value in insertedValues)
				{
					value.UdfFieldValueId = null;             // let RepositoryBase assign a new GUID
					value.UdfDefinitionId = definition.UdfDefinitionId;
					value.EntityId = entityId;
					value.EntityType = entityType;
					value.CreatedOn = now;
					value.CreatedBy = userId;

					await _valueRepository.SaveOrUpdateAsync(value, cancellationToken);
				}

				if (!joinsCallerTransaction)
					_unitOfWork.CommitChanges();
			}
			catch
			{
				if (!joinsCallerTransaction)
					_unitOfWork.DiscardChanges();
				throw;
			}

			// Custom field values are part of the owning entity's search text; the entity was saved before its values.
			if (effects.ImmediateSearchProjection && _searchProjections != null && SearchFamily(entityType) is string family)
				await _searchProjections.Value.RefreshAsync(departmentId, family, entityId, cancellationToken);

			return new Dictionary<string, List<string>>();
		}

		public async Task<Dictionary<string, List<string>>> ValidateFieldValuesForEntityAsync(int departmentId, int entityType,
			List<UdfFieldValue> values, bool isDepartmentAdmin = false, bool isGroupAdmin = false)
		{
			var fields = await GetFieldsForActiveDefinitionAsync(departmentId, entityType);

			return ValidateVisibleFieldValues(fields, values, isDepartmentAdmin, isGroupAdmin);
		}

		// Holds the caller to the enabled fields they can see. A required field shown only to administrators cannot be
		// filled in by anyone else, so it must not refuse their save (or, after the entity is saved, drop every value).
		// A value sent for any other field (hidden from the caller's role, disabled, or not in the definition) is refused,
		// as the save refuses it: a check that let it through would pass a request the save then rejects whole.
		private static Dictionary<string, List<string>> ValidateVisibleFieldValues(List<UdfField> fields, List<UdfFieldValue> values,
			bool isDepartmentAdmin, bool isGroupAdmin)
		{
			var visibleFields = (fields ?? new List<UdfField>()).Where(f => IsFieldVisibleToRole(f, isDepartmentAdmin, isGroupAdmin)).ToList();
			var errors = UdfValidationHelper.ValidateAllFieldValues(visibleFields, values);

			var visibleFieldIds = VisibleFieldIds(visibleFields, isDepartmentAdmin, isGroupAdmin);
			foreach (var fieldId in (values ?? Enumerable.Empty<UdfFieldValue>())
				.Where(v => v != null && !string.IsNullOrEmpty(v.UdfFieldId) && !visibleFieldIds.Contains(v.UdfFieldId))
				.Select(v => v.UdfFieldId)
				.Distinct(StringComparer.Ordinal))
				errors[fieldId] = new List<string> { "Field is not visible to the current caller." };

			return errors;
		}

		/// <summary>The ids of the enabled fields (as given) the caller's role can see and so may submit.</summary>
		private static HashSet<string> VisibleFieldIds(IEnumerable<UdfField> fields, bool isDepartmentAdmin, bool isGroupAdmin)
		{
			return (fields ?? Enumerable.Empty<UdfField>())
				.Where(f => f != null && !string.IsNullOrEmpty(f.UdfFieldId) && IsFieldVisibleToRole(f, isDepartmentAdmin, isGroupAdmin))
				.Select(f => f.UdfFieldId)
				.ToHashSet(StringComparer.Ordinal);
		}

		private static string SearchFamily(int entityType)
		{
			switch ((UdfEntityType)entityType)
			{
				case UdfEntityType.Call: return SearchEntityTypes.Call;
				case UdfEntityType.Unit: return SearchEntityTypes.Unit;
				case UdfEntityType.Personnel: return SearchEntityTypes.Personnel;
				case UdfEntityType.Contact: return SearchEntityTypes.Contact;
				default: return null;
			}
		}

		public async Task<UdfDefinition> DeleteFieldFromDefinitionAsync(string fieldId, int departmentId,
			string userId, CancellationToken cancellationToken = default)
		{
			// Find the field to remove
			var fieldToRemove = await _fieldRepository.GetByIdAsync(fieldId) as UdfField;
			if (fieldToRemove == null)
				return null;

			var owningDefinition = await _definitionRepository.GetByIdAsync(fieldToRemove.UdfDefinitionId) as UdfDefinition;
			if (owningDefinition == null)
				return null;

			// Verify the definition belongs to the caller's department and is currently active.
			// Operating on a definition from another department or a superseded version would
			// silently corrupt data, so we abort and return null in either case.
			if (owningDefinition.DepartmentId != departmentId || !owningDefinition.IsActive)
				return null;

			var allFields = (await _fieldRepository.GetFieldsByDefinitionIdAsync(owningDefinition.UdfDefinitionId))?.ToList()
				?? new List<UdfField>();

			// Build new field set without the removed field.
			// UdfFieldId is left empty; SaveDefinitionAsync always assigns fresh IDs.
			var newFields = allFields
				.Where(f => f.UdfFieldId != fieldId)
				.Select(f => new UdfField
				{
					UdfDefinitionId = string.Empty, // will be set in SaveDefinitionAsync
					Name = f.Name,
					Label = f.Label,
					Description = f.Description,
					Placeholder = f.Placeholder,
					FieldDataType = f.FieldDataType,
					IsRequired = f.IsRequired,
					IsReadOnly = f.IsReadOnly,
					DefaultValue = f.DefaultValue,
					ValidationRules = f.ValidationRules,
					SortOrder = f.SortOrder,
					GroupName = f.GroupName,
					IsVisibleOnMobile = f.IsVisibleOnMobile,
					IsVisibleOnReports = f.IsVisibleOnReports,
					IsEnabled = f.IsEnabled,
					Visibility = f.Visibility,
					RmsClassification = f.RmsClassification,
					Sensitivity = f.Sensitivity
				}).ToList();

			return await SaveDefinitionAsync(owningDefinition.DepartmentId, owningDefinition.EntityType,
				newFields, userId, cancellationToken);
		}

		public Dictionary<string, List<string>> ValidateFieldValues(List<UdfField> fields, List<UdfFieldValue> values)
		{
			return UdfValidationHelper.ValidateAllFieldValues(fields, values);
		}
	}
}


