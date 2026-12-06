using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Tests.Services
{
	namespace UserDefinedFieldsServiceTests
	{
		public class with_the_udf_service : TestBase
		{
			protected IUserDefinedFieldsService _udfService;

			protected override void Before_all_tests()
			{
				_udfService = Resolve<IUserDefinedFieldsService>();
			}
		}

		// ── Definition versioning ────────────────────────────────────────────────

		[TestFixture]
		public class when_saving_a_new_definition : with_the_udf_service
		{
			[Test]
			public async Task should_create_version_1_and_be_active()
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "incidentType", Label = "Incident Type", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true }
				};

				var definition = await _udfService.SaveDefinitionAsync(100, (int)UdfEntityType.Call, fields, "user1");

				definition.Should().NotBeNull();
				definition.Version.Should().Be(1);
				definition.IsActive.Should().BeTrue();
				definition.DepartmentId.Should().Be(100);
				definition.EntityType.Should().Be((int)UdfEntityType.Call);
			}

			[Test]
			public async Task should_increment_version_on_second_save()
			{
				var fields1 = new List<UdfField>
				{
					new UdfField { Name = "field1", Label = "Field 1", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true }
				};

				await _udfService.SaveDefinitionAsync(200, (int)UdfEntityType.Personnel, fields1, "user1");

				var fields2 = new List<UdfField>
				{
					new UdfField { Name = "field1", Label = "Field 1", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true },
					new UdfField { Name = "field2", Label = "Field 2", FieldDataType = (int)UdfFieldDataType.Number, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true }
				};

				var v2 = await _udfService.SaveDefinitionAsync(200, (int)UdfEntityType.Personnel, fields2, "user1");

				v2.Version.Should().Be(2);
				v2.IsActive.Should().BeTrue();

				var active = await _udfService.GetActiveDefinitionAsync(200, (int)UdfEntityType.Personnel);
				active.UdfDefinitionId.Should().Be(v2.UdfDefinitionId);
			}

			[Test]
			public async Task should_isolate_definitions_by_department()
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "customField", Label = "Custom Field", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true }
				};

				await _udfService.SaveDefinitionAsync(300, (int)UdfEntityType.Call, fields, "user1");
				await _udfService.SaveDefinitionAsync(301, (int)UdfEntityType.Call, fields, "user2");

				var dept300 = await _udfService.GetActiveDefinitionAsync(300, (int)UdfEntityType.Call);
				var dept301 = await _udfService.GetActiveDefinitionAsync(301, (int)UdfEntityType.Call);

				dept300.Should().NotBeNull();
				dept301.Should().NotBeNull();
				dept300.UdfDefinitionId.Should().NotBe(dept301.UdfDefinitionId);
			}
		}

		// ── Field values ─────────────────────────────────────────────────────────

		[TestFixture]
		public class when_saving_field_values : with_the_udf_service
		{
			[Test]
			public async Task should_save_and_retrieve_values_for_entity()
			{
				var fieldId = Guid.NewGuid().ToString();
				var fields = new List<UdfField>
				{
					new UdfField { UdfFieldId = fieldId, Name = "hazmat", Label = "Hazmat?", FieldDataType = (int)UdfFieldDataType.Boolean, IsEnabled = true, IsRequired = false, IsVisibleOnMobile = true, IsVisibleOnReports = true }
				};

				await _udfService.SaveDefinitionAsync(400, (int)UdfEntityType.Call, fields, "user1");
				fieldId = (await _udfService.GetFieldsForActiveDefinitionAsync(400, (int)UdfEntityType.Call)).Single().UdfFieldId;

				var values = new List<UdfFieldValue>
				{
					new UdfFieldValue { UdfFieldId = fieldId, Value = "true" }
				};

				var errors = await _udfService.SaveFieldValuesForEntityAsync(400, (int)UdfEntityType.Call, "call-abc", values, "user1");
				errors.Should().BeEmpty();

				var retrieved = await _udfService.GetFieldValuesForEntityAsync(400, (int)UdfEntityType.Call, "call-abc");
				retrieved.Should().NotBeNull();
				retrieved.Should().HaveCountGreaterThanOrEqualTo(1);
			}

			[Test]
			public void should_return_errors_for_invalid_required_field()
			{
				var fieldId = Guid.NewGuid().ToString();
				var fields = new List<UdfField>
				{
					new UdfField { UdfFieldId = fieldId, Name = "requiredField", Label = "Required Field", FieldDataType = (int)UdfFieldDataType.Text, IsRequired = true, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true }
				};

				var errors = _udfService.ValidateFieldValues(fields, new List<UdfFieldValue>
				{
					new UdfFieldValue { UdfFieldId = fieldId, Value = "" }
				});

				errors.Should().ContainKey(fieldId);
				errors[fieldId].Should().NotBeEmpty();
			}

			[Test]
			public async Task should_keep_a_protected_dropdown_value_posted_back_as_the_sentinel()
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "disposition", Label = "Disposition", FieldDataType = (int)UdfFieldDataType.Dropdown, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true,
						ValidationRules = JsonConvert.SerializeObject(new UdfValidationRules { Options = new List<UdfDropdownOption> { new UdfDropdownOption { Key = "transported", Label = "Transported" } } }) }
				};

				var definition = await _udfService.SaveDefinitionAsync(401, (int)UdfEntityType.Call, fields, "user1");
				var fieldId = (await _udfService.GetFieldsForActiveDefinitionAsync(401, (int)UdfEntityType.Call)).Single().UdfFieldId;

				// What ADP leaves in the row: an envelope, which the edit form and the mobile schema show as REDACTED.
				var sealedValue = ProtectedDataEnvelope.Prefix + "sealed-transported";
				await Resolve<IUdfFieldValueRepository>().SaveOrUpdateAsync(new UdfFieldValue
				{
					UdfFieldValueId = Guid.NewGuid().ToString(), UdfFieldId = fieldId, UdfDefinitionId = definition.UdfDefinitionId,
					EntityId = "call-sealed", EntityType = (int)UdfEntityType.Call, Value = sealedValue
				}, CancellationToken.None);

				var errors = await _udfService.SaveFieldValuesForEntityAsync(401, (int)UdfEntityType.Call, "call-sealed",
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = fieldId, Value = ProtectedDataEnvelope.RedactionValue } }, "user2");

				errors.Should().BeEmpty();
				(await _udfService.GetFieldValuesForEntityAsync(401, (int)UdfEntityType.Call, "call-sealed"))
					.Should().ContainSingle().Which.Value.Should().Be(sealedValue);
			}
		}

		// ── Combo box ────────────────────────────────────────────────────────────

		[TestFixture]
		public class when_saving_combo_box_values : with_the_udf_service
		{
			[TestCase("Transported", "tx")]
			[TestCase("tx", "tx")]
			[TestCase("  Referred to crisis line ", "Referred to crisis line")]
			public async Task should_store_an_option_as_its_key_and_free_text_as_typed(string entered, string stored)
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "outcome", Label = "Outcome", FieldDataType = (int)UdfFieldDataType.ComboBox, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true,
						ValidationRules = JsonConvert.SerializeObject(new UdfValidationRules { Options = new List<UdfDropdownOption> { new UdfDropdownOption { Key = "tx", Label = "Transported" } } }) }
				};

				await _udfService.SaveDefinitionAsync(403, (int)UdfEntityType.Call, fields, "user1");
				var fieldId = (await _udfService.GetFieldsForActiveDefinitionAsync(403, (int)UdfEntityType.Call)).Single().UdfFieldId;
				var callId = $"call-combo-{Guid.NewGuid()}";

				var errors = await _udfService.SaveFieldValuesForEntityAsync(403, (int)UdfEntityType.Call, callId,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = fieldId, Value = entered } }, "user1");

				errors.Should().BeEmpty();
				(await _udfService.GetFieldValuesForEntityAsync(403, (int)UdfEntityType.Call, callId))
					.Should().ContainSingle().Which.Value.Should().Be(stored);
			}

			[TestCase(" REDACTED ")]
			[TestCase("REDACTED")]
			public async Task should_keep_the_protected_value_behind_a_placeholder_the_entry_is_trimmed_to(string entered)
			{
				// Free text with no rules, so a padded placeholder passes the check. A combo box stores its free text trimmed, so it
				// would be stored as the placeholder itself: it means "unchanged" as the exact placeholder does.
				var fields = new List<UdfField>
				{
					new UdfField { Name = "outcome", Label = "Outcome", FieldDataType = (int)UdfFieldDataType.ComboBox, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true,
						ValidationRules = JsonConvert.SerializeObject(new UdfValidationRules { Options = new List<UdfDropdownOption> { new UdfDropdownOption { Key = "tx", Label = "Transported" } } }) }
				};

				var definition = await _udfService.SaveDefinitionAsync(404, (int)UdfEntityType.Call, fields, "user1");
				var fieldId = (await _udfService.GetFieldsForActiveDefinitionAsync(404, (int)UdfEntityType.Call)).Single().UdfFieldId;
				var callId = $"call-combo-{Guid.NewGuid()}";
				var sealedValue = ProtectedDataEnvelope.Prefix + "sealed-outcome";
				var rowId = Guid.NewGuid().ToString();
				await Resolve<IUdfFieldValueRepository>().SaveOrUpdateAsync(new UdfFieldValue
				{
					UdfFieldValueId = rowId, UdfFieldId = fieldId, UdfDefinitionId = definition.UdfDefinitionId,
					EntityId = callId, EntityType = (int)UdfEntityType.Call, Value = sealedValue, CreatedBy = "admin1"
				}, CancellationToken.None);

				var errors = await _udfService.SaveFieldValuesForEntityAsync(404, (int)UdfEntityType.Call, callId,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = fieldId, Value = entered } }, "user2");

				errors.Should().BeEmpty();
				var kept = (await _udfService.GetFieldValuesForEntityAsync(404, (int)UdfEntityType.Call, callId)).Should().ContainSingle().Which;
				kept.UdfFieldValueId.Should().Be(rowId);
				kept.Value.Should().Be(sealedValue);
				kept.CreatedBy.Should().Be("admin1");
			}
		}

		// ── Checking values before the entity is saved ───────────────────────────

		[TestFixture]
		public class when_checking_values_before_saving : with_the_udf_service
		{
			private string _referralId;
			private string _adminNotesId;

			// A required field everyone sees and a required one only department administrators see.
			private async Task SaveDefinitionAsync()
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "referral", Label = "Referral Source", FieldDataType = (int)UdfFieldDataType.Text, IsRequired = true, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true },
					new UdfField { Name = "adminNotes", Label = "Admin Notes", FieldDataType = (int)UdfFieldDataType.Text, IsRequired = true, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true, Visibility = (int)UdfFieldVisibility.DepartmentAdminsOnly }
				};

				await _udfService.SaveDefinitionAsync(410, (int)UdfEntityType.Call, fields, "user1");
				var saved = await _udfService.GetFieldsForActiveDefinitionAsync(410, (int)UdfEntityType.Call);
				_referralId = saved.Single(f => f.Name == "referral").UdfFieldId;
				_adminNotesId = saved.Single(f => f.Name == "adminNotes").UdfFieldId;
			}

			[Test]
			public async Task should_report_a_required_field_left_blank()
			{
				await SaveDefinitionAsync();

				var errors = await _udfService.ValidateFieldValuesForEntityAsync(410, (int)UdfEntityType.Call,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _referralId, Value = " " } });

				errors.Should().ContainKey(_referralId);
			}

			[Test]
			public async Task should_report_a_required_field_not_sent_at_all()
			{
				await SaveDefinitionAsync();

				var errors = await _udfService.ValidateFieldValuesForEntityAsync(410, (int)UdfEntityType.Call, new List<UdfFieldValue>());

				errors.Should().ContainKey(_referralId);
			}

			[Test]
			public async Task should_not_hold_a_member_to_a_required_field_only_administrators_see()
			{
				await SaveDefinitionAsync();

				var errors = await _udfService.ValidateFieldValuesForEntityAsync(410, (int)UdfEntityType.Call,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _referralId, Value = "988" } });

				errors.Should().BeEmpty();
			}

			[Test]
			public async Task should_hold_an_administrator_to_it()
			{
				await SaveDefinitionAsync();

				var errors = await _udfService.ValidateFieldValuesForEntityAsync(410, (int)UdfEntityType.Call,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _referralId, Value = "988" } }, isDepartmentAdmin: true);

				errors.Should().ContainKey(_adminNotesId);
				errors.Should().NotContainKey(_referralId);
			}

			[Test]
			public async Task should_accept_what_the_check_accepted_when_saving()
			{
				await SaveDefinitionAsync();

				var values = new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _referralId, Value = "988" } };

				(await _udfService.ValidateFieldValuesForEntityAsync(410, (int)UdfEntityType.Call, values)).Should().BeEmpty();

				var errors = await _udfService.SaveFieldValuesForEntityAsync(410, (int)UdfEntityType.Call, "call-410", values, "user1");
				errors.Should().BeEmpty();
				(await _udfService.GetFieldValuesForEntityAsync(410, (int)UdfEntityType.Call, "call-410"))
					.Should().Contain(v => v.UdfFieldId == _referralId && v.Value == "988");
			}
		}

		// ── Fields hidden from the caller ────────────────────────────────────────

		[TestFixture]
		public class when_a_member_saves_values_beside_admin_only_fields : with_the_udf_service
		{
			[Test]
			public async Task should_keep_the_admin_only_values_as_stored()
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "outcome", Label = "Outcome", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true },
					new UdfField { Name = "billing", Label = "Billing Code", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true, Visibility = (int)UdfFieldVisibility.DepartmentAdminsOnly }
				};

				await _udfService.SaveDefinitionAsync(411, (int)UdfEntityType.Call, fields, "user1");
				var saved = await _udfService.GetFieldsForActiveDefinitionAsync(411, (int)UdfEntityType.Call);
				var outcomeId = saved.Single(f => f.Name == "outcome").UdfFieldId;
				var billingId = saved.Single(f => f.Name == "billing").UdfFieldId;

				(await _udfService.SaveFieldValuesForEntityAsync(411, (int)UdfEntityType.Call, "call-411", new List<UdfFieldValue>
				{
					new UdfFieldValue { UdfFieldId = outcomeId, Value = "Transported" },
					new UdfFieldValue { UdfFieldId = billingId, Value = "B-77" }
				}, "admin1", isDepartmentAdmin: true)).Should().BeEmpty();

				// A member sees and saves only the outcome.
				(await _udfService.SaveFieldValuesForEntityAsync(411, (int)UdfEntityType.Call, "call-411", new List<UdfFieldValue>
				{
					new UdfFieldValue { UdfFieldId = outcomeId, Value = "Refused care" }
				}, "member1")).Should().BeEmpty();

				var stored = await _udfService.GetFieldValuesForEntityAsync(411, (int)UdfEntityType.Call, "call-411");
				stored.Should().ContainSingle(v => v.UdfFieldId == outcomeId).Which.Value.Should().Be("Refused care");
				var billing = stored.Should().ContainSingle(v => v.UdfFieldId == billingId).Which;
				billing.Value.Should().Be("B-77");
				billing.CreatedBy.Should().Be("admin1");
			}

			[Test]
			public async Task should_still_let_the_member_clear_a_field_they_see()
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "outcome", Label = "Outcome", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true },
					new UdfField { Name = "billing", Label = "Billing Code", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true, Visibility = (int)UdfFieldVisibility.DepartmentAdminsOnly }
				};

				await _udfService.SaveDefinitionAsync(412, (int)UdfEntityType.Call, fields, "user1");
				var saved = await _udfService.GetFieldsForActiveDefinitionAsync(412, (int)UdfEntityType.Call);
				var outcomeId = saved.Single(f => f.Name == "outcome").UdfFieldId;
				var billingId = saved.Single(f => f.Name == "billing").UdfFieldId;

				await _udfService.SaveFieldValuesForEntityAsync(412, (int)UdfEntityType.Call, "call-412", new List<UdfFieldValue>
				{
					new UdfFieldValue { UdfFieldId = outcomeId, Value = "Transported" },
					new UdfFieldValue { UdfFieldId = billingId, Value = "B-78" }
				}, "admin1", isDepartmentAdmin: true);

				await _udfService.SaveFieldValuesForEntityAsync(412, (int)UdfEntityType.Call, "call-412", new List<UdfFieldValue>
				{
					new UdfFieldValue { UdfFieldId = outcomeId, Value = "" }
				}, "member1");

				var stored = await _udfService.GetFieldValuesForEntityAsync(412, (int)UdfEntityType.Call, "call-412");
				stored.Where(v => v.UdfFieldId == outcomeId).Select(v => v.Value ?? string.Empty).Should().OnlyContain(v => v == string.Empty);
				stored.Should().ContainSingle(v => v.UdfFieldId == billingId).Which.Value.Should().Be("B-78");
			}
		}

		// ── Rows the caller cannot edit keep their identity ──────────────────────

		[TestFixture]
		public class when_a_save_leaves_rows_the_caller_cannot_edit : with_the_udf_service
		{
			private const int CallEntity = (int)UdfEntityType.Call;

			private string _outcomeId;
			private string _billingId;
			private string _retiredId;
			private UdfDefinition _definition;

			// A field everyone sees, one only department administrators see, and a disabled one.
			private async Task SaveDefinitionAsync(int departmentId)
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "outcome", Label = "Outcome", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true },
					new UdfField { Name = "billing", Label = "Billing Code", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true, Visibility = (int)UdfFieldVisibility.DepartmentAdminsOnly },
					new UdfField { Name = "retired", Label = "Retired Field", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = false, IsVisibleOnMobile = true, IsVisibleOnReports = true }
				};

				_definition = await _udfService.SaveDefinitionAsync(departmentId, CallEntity, fields, "admin1");
				var saved = (await Resolve<IUdfFieldRepository>().GetFieldsByDefinitionIdAsync(_definition.UdfDefinitionId)).ToList();
				_outcomeId = saved.Single(f => f.Name == "outcome").UdfFieldId;
				_billingId = saved.Single(f => f.Name == "billing").UdfFieldId;
				_retiredId = saved.Single(f => f.Name == "retired").UdfFieldId;
			}

			private async Task<UdfFieldValue> SeedAsync(string entityId, string fieldId, string value, string createdBy)
			{
				var row = new UdfFieldValue
				{
					UdfFieldValueId = Guid.NewGuid().ToString(), UdfFieldId = fieldId, UdfDefinitionId = _definition.UdfDefinitionId,
					EntityId = entityId, EntityType = CallEntity, Value = value, CreatedBy = createdBy, CreatedOn = DateTime.UtcNow.AddDays(-1)
				};
				await Resolve<IUdfFieldValueRepository>().SaveOrUpdateAsync(row, CancellationToken.None);
				return row;
			}

			private async Task<List<UdfFieldValue>> StoredAsync(string entityId) =>
				(await Resolve<IUdfFieldValueRepository>().GetFieldValuesByEntityAsync(CallEntity, entityId, _definition.UdfDefinitionId)).ToList();

			[Test]
			public async Task should_keep_the_hidden_and_disabled_rows_ids_and_values()
			{
				await SaveDefinitionAsync(4131);
				var callId = $"call-{Guid.NewGuid()}";
				var billing = await SeedAsync(callId, _billingId, ProtectedDataEnvelope.Prefix + "sealed-billing", "admin1");
				var retired = await SeedAsync(callId, _retiredId, "old answer", "admin1");
				// Read now: the in-memory repository hands back the stored objects themselves, which a save could re-key.
				var billingRowId = billing.UdfFieldValueId;
				var retiredRowId = retired.UdfFieldValueId;

				(await _udfService.SaveFieldValuesForEntityAsync(4131, CallEntity, callId,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _outcomeId, Value = "Refused care" } }, "member1")).Should().BeEmpty();

				var stored = await StoredAsync(callId);
				stored.Should().ContainSingle(v => v.UdfFieldId == _outcomeId).Which.Value.Should().Be("Refused care");

				// The protected value is bound to its row id: a copy under a new id could never be decrypted.
				var keptBilling = stored.Should().ContainSingle(v => v.UdfFieldId == _billingId).Which;
				keptBilling.UdfFieldValueId.Should().Be(billingRowId);
				keptBilling.Value.Should().Be(ProtectedDataEnvelope.Prefix + "sealed-billing");
				keptBilling.CreatedBy.Should().Be("admin1");

				var keptRetired = stored.Should().ContainSingle(v => v.UdfFieldId == _retiredId).Which;
				keptRetired.UdfFieldValueId.Should().Be(retiredRowId);
				keptRetired.Value.Should().Be("old answer");
			}

			[Test]
			public async Task should_keep_the_row_id_of_a_value_posted_back_as_the_sentinel()
			{
				await SaveDefinitionAsync(4132);
				var callId = $"call-{Guid.NewGuid()}";
				var outcomeRowId = (await SeedAsync(callId, _outcomeId, ProtectedDataEnvelope.Prefix + "sealed-outcome", "admin1")).UdfFieldValueId;

				(await _udfService.SaveFieldValuesForEntityAsync(4132, CallEntity, callId,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _outcomeId, Value = ProtectedDataEnvelope.RedactionValue } }, "member1")).Should().BeEmpty();

				var kept = (await StoredAsync(callId)).Should().ContainSingle().Which;
				kept.UdfFieldValueId.Should().Be(outcomeRowId);
				kept.Value.Should().Be(ProtectedDataEnvelope.Prefix + "sealed-outcome");
				kept.CreatedBy.Should().Be("admin1");
			}

			[Test]
			public async Task should_not_write_the_placeholder_when_nothing_is_stored_behind_it()
			{
				await SaveDefinitionAsync(4133);
				var callId = $"call-{Guid.NewGuid()}";

				(await _udfService.SaveFieldValuesForEntityAsync(4133, CallEntity, callId,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _outcomeId, Value = ProtectedDataEnvelope.RedactionValue } }, "member1")).Should().BeEmpty();

				(await StoredAsync(callId)).Should().NotContain(v => v.Value == ProtectedDataEnvelope.RedactionValue);
			}

			[Test]
			public async Task should_clear_only_the_fields_the_caller_sees_on_an_empty_submission()
			{
				await SaveDefinitionAsync(4134);
				var callId = $"call-{Guid.NewGuid()}";
				await SeedAsync(callId, _outcomeId, "Transported", "admin1");
				var billingRowId = (await SeedAsync(callId, _billingId, "B-79", "admin1")).UdfFieldValueId;

				(await _udfService.SaveFieldValuesForEntityAsync(4134, CallEntity, callId, new List<UdfFieldValue>(), "member1")).Should().BeEmpty();

				var stored = await StoredAsync(callId);
				stored.Should().NotContain(v => v.UdfFieldId == _outcomeId);
				stored.Should().ContainSingle(v => v.UdfFieldId == _billingId).Which.UdfFieldValueId.Should().Be(billingRowId);
			}

			[Test]
			public async Task should_not_undo_an_administrator_save_that_lands_while_a_member_saves()
			{
				await SaveDefinitionAsync(4135);
				var callId = $"call-{Guid.NewGuid()}";
				var oldBilling = await SeedAsync(callId, _billingId, "B-80", "admin1");

				var repository = (Resgrid.Tests.Mocks.MockUdfFieldValueRepository)Resolve<IUdfFieldValueRepository>();
				UdfFieldValue newBilling = null;
				repository.BeforeDelete = () =>
				{
					// The administrator's save of the hidden field commits after the member's save began, as a new row.
					repository.BeforeDelete = null;
					repository.DeleteAsync(oldBilling, CancellationToken.None).GetAwaiter().GetResult();
					newBilling = new UdfFieldValue
					{
						UdfFieldValueId = Guid.NewGuid().ToString(), UdfFieldId = _billingId, UdfDefinitionId = _definition.UdfDefinitionId,
						EntityId = callId, EntityType = CallEntity, Value = "B-81", CreatedBy = "admin2", CreatedOn = DateTime.UtcNow
					};
					repository.SaveOrUpdateAsync(newBilling, CancellationToken.None).GetAwaiter().GetResult();
				};

				try
				{
					(await _udfService.SaveFieldValuesForEntityAsync(4135, CallEntity, callId,
						new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _outcomeId, Value = "Refused care" } }, "member1")).Should().BeEmpty();
				}
				finally
				{
					repository.BeforeDelete = null;
				}

				newBilling.Should().NotBeNull("the administrator's save ran during the member's");
				var billing = (await StoredAsync(callId)).Should().ContainSingle(v => v.UdfFieldId == _billingId).Which;
				billing.UdfFieldValueId.Should().Be(newBilling.UdfFieldValueId);
				billing.Value.Should().Be("B-81");
			}

			[Test]
			public async Task should_refuse_a_value_for_a_field_the_caller_cannot_see_before_saving()
			{
				await SaveDefinitionAsync(4136);

				var values = new List<UdfFieldValue>
				{
					new UdfFieldValue { UdfFieldId = _outcomeId, Value = "Transported" },
					new UdfFieldValue { UdfFieldId = _billingId, Value = "B-82" }
				};

				// The check before the call is saved refuses what the save would refuse, so the call is never saved without them.
				var checkErrors = await _udfService.ValidateFieldValuesForEntityAsync(4136, CallEntity, values);
				checkErrors.Should().ContainKey(_billingId).WhoseValue.Should().Equal(new[] { "Field is not visible to the current caller." });
				checkErrors.Should().NotContainKey(_outcomeId);

				var callId = $"call-{Guid.NewGuid()}";
				(await _udfService.SaveFieldValuesForEntityAsync(4136, CallEntity, callId, values, "member1")).Should().ContainKey(_billingId);
				(await StoredAsync(callId)).Should().BeEmpty();

				// An administrator sees it, so the same values pass for them.
				(await _udfService.ValidateFieldValuesForEntityAsync(4136, CallEntity, values, isDepartmentAdmin: true)).Should().BeEmpty();
			}

			[Test]
			public async Task should_refuse_a_value_for_a_disabled_field_before_saving()
			{
				await SaveDefinitionAsync(4137);

				var errors = await _udfService.ValidateFieldValuesForEntityAsync(4137, CallEntity,
					new List<UdfFieldValue> { new UdfFieldValue { UdfFieldId = _retiredId, Value = "x" } }, isDepartmentAdmin: true);

				errors.Should().ContainKey(_retiredId);
			}
		}

		// ── Option lists ─────────────────────────────────────────────────────────

		[TestFixture]
		public class when_saving_a_definition_with_option_fields : with_the_udf_service
		{
			[Test]
			public async Task should_reject_a_dropdown_without_options()
			{
				var fields = new List<UdfField>
				{
					new UdfField { Name = "disposition", Label = "Disposition", FieldDataType = (int)UdfFieldDataType.Dropdown, IsEnabled = true }
				};

				Func<Task> save = () => _udfService.SaveDefinitionAsync(402, (int)UdfEntityType.Call, fields, "user1");

				await save.Should().ThrowAsync<InvalidOperationException>().WithMessage("*at least one option*");
			}
		}

		// ── Delete field creates new version ─────────────────────────────────────

		[TestFixture]
		public class when_deleting_a_field : with_the_udf_service
		{
			[Test]
			public async Task should_create_new_version_without_the_field()
			{
				var fieldToRemoveId = Guid.NewGuid().ToString();
				var fieldToKeepId = Guid.NewGuid().ToString();
				var fields = new List<UdfField>
				{
					new UdfField { UdfFieldId = fieldToRemoveId, Name = "fieldToRemove", Label = "Remove Me", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true },
					new UdfField { UdfFieldId = fieldToKeepId, Name = "keepField", Label = "Keep Me", FieldDataType = (int)UdfFieldDataType.Text, IsEnabled = true, IsVisibleOnMobile = true, IsVisibleOnReports = true }
				};

				var v1 = await _udfService.SaveDefinitionAsync(500, (int)UdfEntityType.Unit, fields, "user1");
				fieldToRemoveId = (await _udfService.GetFieldsForActiveDefinitionAsync(500, (int)UdfEntityType.Unit)).Single(f => f.Name == "fieldToRemove").UdfFieldId;

				var v2 = await _udfService.DeleteFieldFromDefinitionAsync(fieldToRemoveId, 500, "user1");

				v2.Should().NotBeNull();
				v2.Version.Should().BeGreaterThan(v1.Version);

				var remainingFields = await _udfService.GetFieldsForActiveDefinitionAsync(500, (int)UdfEntityType.Unit);
				remainingFields.Should().NotContain(f => f.Name == "fieldToRemove");
				remainingFields.Should().Contain(f => f.Name == "keepField");
			}
		}
	}
}


