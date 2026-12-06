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

			// Validate all values first (against the raw input so callers see all errors)
			var errors = ValidateVisibleFieldValues(fields, values, isDepartmentAdmin, isGroupAdmin);
			if (errors.Count > 0)
				return errors;

			// Build a whitelist of field IDs that are both enabled AND visible to the caller.
			// Submitting a value for a field the caller cannot see is treated as an authorization
			// error and returned as a validation failure rather than silently persisted or dropped.
			var visibleFieldIds = fields
				.Where(f => !string.IsNullOrEmpty(f.UdfFieldId) && IsFieldVisibleToRole(f, isDepartmentAdmin, isGroupAdmin))
				.Select(f => f.UdfFieldId)
				.ToHashSet(StringComparer.Ordinal);

			// Reject any submitted field IDs that are not in the visible set.
			var visibilityErrors = (values ?? Enumerable.Empty<UdfFieldValue>())
				.Where(v => !string.IsNullOrEmpty(v.UdfFieldId) && !visibleFieldIds.Contains(v.UdfFieldId))
				.Select(v => v.UdfFieldId)
				.Distinct(StringComparer.Ordinal)
				.ToList();

			if (visibilityErrors.Count > 0)
			{
				var rejectionErrors = new Dictionary<string, List<string>>();
				foreach (var fieldId in visibilityErrors)
					rejectionErrors[fieldId] = new List<string> { "Field is not visible to the current caller." };
				return rejectionErrors;
			}

			// Normalize: drop null/unknown field IDs, then deduplicate by keeping the last
			// occurrence of each UdfFieldId (deterministic: last value submitted wins).
			var normalizedValues = (values ?? Enumerable.Empty<UdfFieldValue>())
				.Where(v => !string.IsNullOrEmpty(v.UdfFieldId) && visibleFieldIds.Contains(v.UdfFieldId))
				.GroupBy(v => v.UdfFieldId, StringComparer.Ordinal)
				.Select(g => g.Last())
				.ToList();

			// A combo box entry naming an option is stored as the option's key, the way a dropdown
			// stores its selection; free text is stored as typed.
			var fieldsById = fields
				.Where(f => !string.IsNullOrEmpty(f.UdfFieldId))
				.ToDictionary(f => f.UdfFieldId, StringComparer.Ordinal);

			foreach (var value in normalizedValues)
				value.Value = UdfValidationHelper.NormalizeFieldValue(fieldsById[value.UdfFieldId], value.Value);

			// The values stored now, read before the delete below while they still exist. Queried against THIS
			// definition rather than through the by-department accessor, which re-resolves whatever is active now.
			// An administrator publishing a new definition mid-save would otherwise return values keyed by the new
			// definition's field ids: no id would match, and the delete-then-reinsert below would drop the real
			// values on the floor.
			var storedValues = (await _valueRepository.GetFieldValuesByEntityAsync(entityType, entityId,
					definition.UdfDefinitionId))
				?.Where(v => !string.IsNullOrEmpty(v.UdfFieldId))
				.ToList() ?? new List<UdfFieldValue>();

			// Values for fields the caller could not have submitted (hidden from their role, or disabled) stay as
			// stored. This save is delete-then-reinsert, so without carrying them over a member saving the fields
			// they see would erase what only administrators can see.
			var keptValues = storedValues
				.Where(v => !visibleFieldIds.Contains(v.UdfFieldId))
				.GroupBy(v => v.UdfFieldId, StringComparer.Ordinal)
				.Select(g => g.Last())
				.ToList();

			// REDACTED-sentinel restoration (ADP plan 5.2). udffieldvalues.value is cataloged, and
			// the edit surfaces render it through SafeDisplay — so an editor without a grant sees
			// the placeholder and posts it straight back. This save is delete-then-reinsert, so
			// without the swap below the real value is deleted and the literal placeholder is
			// inserted in its place: the member's protected UDF value is gone, and no reveal can
			// bring it back.
			var submittedSentinels = normalizedValues
				.Where(v => v.Value == ProtectedDataEnvelope.RedactionValue)
				.ToList();

			if (submittedSentinels.Count > 0)
			{
				var stored = storedValues
					.GroupBy(v => v.UdfFieldId, StringComparer.Ordinal)
					.ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal);

				foreach (var value in submittedSentinels)
				{
					// No stored value means there is nothing behind the placeholder to keep, so the
					// field is cleared rather than having the literal word written into it.
					value.Value = stored.TryGetValue(value.UdfFieldId, out var existing) ? existing : null;
				}
			}

			// Delete existing values for this entity + definition version, then re-insert.
			// Wrap both operations in a single transaction so a failed insert cannot leave
			// the entity with no field values (partial data loss). A caller that already holds the
			// unit of work's transaction (the Department Import chunk) owns its commit; the values
			// join it instead of committing the caller's other writes early.
			var joinsCallerTransaction = effects.JoinCallerTransaction && _unitOfWork.Connection != null;
			if (!joinsCallerTransaction)
				_unitOfWork.CreateOrGetConnection();

			try
			{
				await _valueRepository.DeleteFieldValuesByEntityAndDefinitionAsync(
					entityType, entityId, definition.UdfDefinitionId, cancellationToken);

				var now = DateTime.UtcNow;
				foreach (var value in normalizedValues)
				{
					value.UdfFieldValueId = null;             // let RepositoryBase assign a new GUID
					value.UdfDefinitionId = definition.UdfDefinitionId;
					value.EntityId = entityId;
					value.EntityType = entityType;
					value.CreatedOn = now;
					value.CreatedBy = userId;

					await _valueRepository.SaveOrUpdateAsync(value, cancellationToken);
				}

				// Written back exactly as stored, who saved them and when included; only the row is new.
				foreach (var kept in keptValues)
				{
					kept.UdfFieldValueId = null;
					await _valueRepository.SaveOrUpdateAsync(kept, cancellationToken);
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
		private static Dictionary<string, List<string>> ValidateVisibleFieldValues(List<UdfField> fields, List<UdfFieldValue> values,
			bool isDepartmentAdmin, bool isGroupAdmin)
		{
			return UdfValidationHelper.ValidateAllFieldValues(fields.Where(f => IsFieldVisibleToRole(f, isDepartmentAdmin, isGroupAdmin)), values);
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


