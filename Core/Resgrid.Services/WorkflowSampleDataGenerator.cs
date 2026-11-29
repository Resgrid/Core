using System;
using System.Collections.Generic;
using Resgrid.Model;
using Resgrid.Model.Inventories;
using Scriban.Runtime;

namespace Resgrid.Services
{
	/// <summary>
	/// Generates realistic sample Scriban ScriptObject data for every workflow trigger event type.
	/// Used for template preview, validation, and test triggering in the UI.
	/// </summary>
	public static class WorkflowSampleDataGenerator
	{
		public static object GenerateSampleData(WorkflowTriggerEventType eventType)
		{
			var obj = new ScriptObject();
			WorkflowTemplateFunctions.AddTo(obj);
			obj["run"] = new ScriptObject
			{
				["id"] = "00000000-0000-0000-0000-000000000000",
				["attempt"] = 1,
				["idempotency_key"] = "0123456789abcdef0123456789abcdef"
			};
			AddSampleDepartment(obj);
			AddSampleTimestamp(obj);
			AddSampleUser(obj);
			AddEventSpecificSamples(obj, eventType);
			// Protocols, Training/LMS, signing and knowledge (round 7C): the samples come from the same table as the catalog.
			ContentWorkflowContext.AddSample(obj, eventType);
			if (Resgrid.Model.IncidentLogistics.IncidentBackOfficeWorkflowPayload.IsIncident((int)eventType))
				IncidentLogistics.IncidentWorkflowContext.Apply(obj, eventType, IncidentLogistics.IncidentWorkflowContext.Sample);
			return obj;
		}

		/// <summary>
		/// Synthetic subject identifiers for a protected test send: every requested key (or the usual EHR keys when the
		/// whole field is released) with an obviously fake value. Never real data.
		/// </summary>
		public static ScriptObject SampleSubjectIdentifiers(IEnumerable<string> keys)
		{
			var ids = new ScriptObject();
			foreach (var key in keys ?? new[] { "ehr_client_id", "ehr_encounter_id" })
			{
				ids[key] = key switch
				{
					"ehr_client_id" => "SAMPLE-CLIENT-000123",
					"ehr_encounter_id" => "SAMPLE-ENCOUNTER-000456",
					"dynamics_case_id" => "SAMPLE-CAS-0042",
					_ => "SAMPLE-" + key.ToUpperInvariant()
				};
			}
			return ids;
		}

		/// <summary>A synthetic value for a released call custom field in a protected test send.</summary>
		public static string SampleCustomFieldValue(string fieldName) => $"SAMPLE {fieldName} (synthetic test data)";

		private static void AddSampleDepartment(ScriptObject obj)
		{
			var d = new ScriptObject();
			d["id"] = 1;
			d["name"] = "Sample Fire Department";
			d["code"] = "SFD1";
			d["type"] = "Fire";
			d["time_zone"] = "Eastern Standard Time";
			d["use_24_hour_time"] = false;
			d["created_on"] = new DateTime(2020, 1, 1);
			d["phone_number"] = "555-867-5309";
			d["display_name"] = "Sample Fire Department";
			d["logo_url"] = "https://app.resgrid.com/User/Department/PublicMasthead?key=sample";
			d["website"] = "https://www.samplefire.example";

			var addr = new ScriptObject();
			addr["street"] = "100 Main Street";
			addr["city"] = "Springfield";
			addr["state"] = "IL";
			addr["postal_code"] = "62701";
			addr["country"] = "US";
			addr["full"] = "100 Main Street Springfield IL 62701 US";
			d["address"] = addr;
			obj["department"] = d;
		}

		private static void AddSampleTimestamp(ScriptObject obj)
		{
			var now = DateTime.Now;
			var ts = new ScriptObject();
			ts["utc_now"] = DateTime.UtcNow;
			ts["department_now"] = now;
			ts["date"] = now.ToString("yyyy-MM-dd");
			ts["time"] = now.ToString("HH:mm:ss");
			ts["day_of_week"] = now.DayOfWeek.ToString();
			obj["timestamp"] = ts;
		}

		private static void AddSampleUser(ScriptObject obj)
		{
			var u = new ScriptObject();
			u["id"] = "00000000-0000-0000-0000-000000000001";
			u["first_name"] = "John";
			u["last_name"] = "Smith";
			u["full_name"] = "John Smith";
			u["email"] = "john.smith@samplefire.org";
			u["mobile_number"] = "555-123-4567";
			u["home_number"] = "555-987-6543";
			u["identification_number"] = "FF-0042";
			u["username"] = "jsmith";
			u["time_zone"] = "Eastern Standard Time";
			obj["user"] = u;
		}

		private static void AddEventSpecificSamples(ScriptObject obj, WorkflowTriggerEventType eventType)
		{
			switch (eventType)
			{
				case WorkflowTriggerEventType.InvoiceCreated:
				case WorkflowTriggerEventType.InvoiceSent:
				case WorkflowTriggerEventType.InvoicePaymentRecorded:
				case WorkflowTriggerEventType.InvoicePaid:
				case WorkflowTriggerEventType.InvoiceOverdue:
				case WorkflowTriggerEventType.InvoiceVoided:
				case WorkflowTriggerEventType.InvoicePaymentRefunded:
				case WorkflowTriggerEventType.InvoicePaymentDisputed:
					obj["invoice"] = new ScriptObject { ["id"] = "7a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d", ["number"] = 1042, ["status"] = 1, ["contact_id"] = "c9e8d7f6-5a4b-4c3d-9e2f-1a0b9c8d7e6f", ["contact_name"] = "Acme Logistics", ["currency"] = "USD", ["sub_total"] = 1250.00m, ["discount_amount"] = 125.00m, ["tax_amount"] = 90.00m, ["total"] = 1215.00m, ["amount_paid"] = 0m, ["balance"] = 1215.00m, ["issued_on"] = "2026-09-18T15:00:00Z", ["due_on"] = "2026-10-18T15:00:00Z", ["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Invoicing/View/7a1d2c3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d" };
					var sampleInvoice = (ScriptObject)obj["invoice"];
					foreach (var variable in Resgrid.Model.Invoicing.InvoiceWorkflowPayload.Variables) if (!sampleInvoice.ContainsKey(variable.Variable)) sampleInvoice[variable.Variable] = null;
					if (eventType is WorkflowTriggerEventType.InvoicePaymentRecorded or WorkflowTriggerEventType.InvoicePaid or WorkflowTriggerEventType.InvoicePaymentRefunded or WorkflowTriggerEventType.InvoicePaymentDisputed) { sampleInvoice["payment_amount"] = 1215.00m; sampleInvoice["payment_method"] = "Online"; sampleInvoice["payment_id"] = "0b2c3d4e-5f6a-4b7c-8d9e-0f1a2b3c4d5e"; sampleInvoice["amount_paid"] = 1215.00m; sampleInvoice["balance"] = 0m; sampleInvoice["status"] = 3; }
					break;
				case WorkflowTriggerEventType.DeploymentCreated:
				case WorkflowTriggerEventType.DeploymentStatusChanged:
				case WorkflowTriggerEventType.DeploymentRosterChanged:
				case WorkflowTriggerEventType.DeploymentExpenseAdded:
				case WorkflowTriggerEventType.TimeReportSubmitted:
				case WorkflowTriggerEventType.TimeReportApproved:
				case WorkflowTriggerEventType.TimeReportCreated:
				case WorkflowTriggerEventType.TimeReportVoided:
				case WorkflowTriggerEventType.DeploymentAttachmentAdded:
					obj["deployment"] = new ScriptObject { ["id"] = "5d1e2f3a-4b5c-4d6e-8f7a-9b0c1d2e3f4a", ["name"] = "Ridge Fire strike team", ["status"] = 2, ["finance_mode"] = 2, ["call_id"] = 1042, ["incident_number"] = "CA-BTU-012345", ["resource_order_number"] = "O-1234", ["request_number"] = "E-12", ["cost_code"] = "CC-8891", ["start_on"] = "2026-09-18T14:00:00Z", ["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Deployments/View/5d1e2f3a-4b5c-4d6e-8f7a-9b0c1d2e3f4a" };
					var sampleDeployment = (ScriptObject)obj["deployment"];
					foreach (var variable in Resgrid.Model.Invoicing.DeploymentWorkflowPayload.Variables) if (!sampleDeployment.ContainsKey(variable.Variable)) sampleDeployment[variable.Variable] = null;
					if (eventType == WorkflowTriggerEventType.DeploymentStatusChanged) sampleDeployment["old_status"] = 1;
					if (eventType == WorkflowTriggerEventType.DeploymentRosterChanged) { sampleDeployment["subject_type"] = 0; sampleDeployment["subject_id"] = "8e7d6c5b-4a39-4281-9f0e-1d2c3b4a5968"; sampleDeployment["subject_name"] = "J. Alvarez"; sampleDeployment["roster_action"] = "Added"; }
					if (eventType == WorkflowTriggerEventType.DeploymentExpenseAdded) { sampleDeployment["expense_type"] = 1; sampleDeployment["expense_amount"] = 189.50m; sampleDeployment["expense_currency"] = "USD"; }
					if (eventType is WorkflowTriggerEventType.TimeReportSubmitted or WorkflowTriggerEventType.TimeReportApproved or WorkflowTriggerEventType.TimeReportCreated or WorkflowTriggerEventType.TimeReportVoided) { sampleDeployment["report_number"] = 57; sampleDeployment["report_date"] = "2026-09-18T00:00:00Z"; sampleDeployment["report_id"] = "2c3d4e5f-6a7b-4c8d-9e0f-1a2b3c4d5e6f"; sampleDeployment["report_status"] = eventType == WorkflowTriggerEventType.TimeReportCreated ? 0 : eventType == WorkflowTriggerEventType.TimeReportSubmitted ? 1 : eventType == WorkflowTriggerEventType.TimeReportApproved ? 2 : 4; }
					if (eventType == WorkflowTriggerEventType.DeploymentAttachmentAdded) { sampleDeployment["attachment_id"] = 312; sampleDeployment["attachment_type"] = 1; sampleDeployment["attachment_name"] = "Signed service request"; }
					break;
				case WorkflowTriggerEventType.BidCreated:
				case WorkflowTriggerEventType.BidSent:
				case WorkflowTriggerEventType.BidAccepted:
				case WorkflowTriggerEventType.BidDeclined:
				case WorkflowTriggerEventType.BidExpired:
					obj["bid"] = new ScriptObject { ["id"] = "7a6b5c4d-3e2f-4a1b-9c8d-7e6f5a4b3c2d", ["number"] = 12, ["title"] = "Type 6 engine, Ridge Fire", ["status"] = eventType == WorkflowTriggerEventType.BidCreated ? 0 : eventType == WorkflowTriggerEventType.BidSent ? 1 : eventType == WorkflowTriggerEventType.BidAccepted ? 2 : eventType == WorkflowTriggerEventType.BidDeclined ? 3 : 4, ["contact_id"] = "c1d2e3f4-5a6b-4c7d-8e9f-0a1b2c3d4e5f", ["contact_name"] = "Province Wildfire Service", ["incident_number"] = "CA-BTU-012345", ["valid_until"] = "2026-10-18T00:00:00Z", ["estimated_total"] = 18450.00m, ["currency"] = "USD", ["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Bids/View/7a6b5c4d-3e2f-4a1b-9c8d-7e6f5a4b3c2d" };
					var sampleBid = (ScriptObject)obj["bid"];
					foreach (var variable in Resgrid.Model.Invoicing.ContractorWorkflowPayload.BidVariables) if (!sampleBid.ContainsKey(variable.Variable)) sampleBid[variable.Variable] = null;
					if (eventType != WorkflowTriggerEventType.BidCreated) { sampleBid["old_status"] = eventType == WorkflowTriggerEventType.BidSent ? 0 : 1; sampleBid["sent_on"] = "2026-09-18T15:00:00Z"; }
					if (eventType == WorkflowTriggerEventType.BidAccepted) sampleBid["accepted_on"] = "2026-09-19T09:30:00Z";
					if (eventType == WorkflowTriggerEventType.BidDeclined) sampleBid["declined_on"] = "2026-09-19T09:30:00Z";
					break;
				case WorkflowTriggerEventType.ContractStatusChanged:
				case WorkflowTriggerEventType.ContractExpiring:
					obj["contract"] = new ScriptObject { ["id"] = "9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a", ["number"] = "WFS-2026-0417", ["name"] = "2026 wildfire standing arrangement", ["status"] = 1, ["contact_id"] = "c1d2e3f4-5a6b-4c7d-8e9f-0a1b2c3d4e5f", ["contact_name"] = "Province Wildfire Service", ["contract_type"] = 0, ["start_on"] = "2026-04-01T00:00:00Z", ["end_on"] = "2026-10-31T00:00:00Z", ["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Contracts/View/9f8e7d6c-5b4a-4392-8170-6f5e4d3c2b1a" };
					var sampleContract = (ScriptObject)obj["contract"];
					foreach (var variable in Resgrid.Model.Invoicing.ContractorWorkflowPayload.ContractVariables) if (!sampleContract.ContainsKey(variable.Variable)) sampleContract[variable.Variable] = null;
					if (eventType == WorkflowTriggerEventType.ContractStatusChanged) sampleContract["old_status"] = 0;
					if (eventType == WorkflowTriggerEventType.ContractExpiring) sampleContract["days_until_end"] = 21;
					break;
				case WorkflowTriggerEventType.FireImpairmentOpened:
				case WorkflowTriggerEventType.FireImpairmentThresholdExceeded:
				case WorkflowTriggerEventType.FireImpairmentRestored:
					obj["impairment"] = new ScriptObject
					{
						["id"] = "00000000-0000-0000-0000-000000000424", ["state"] = eventType == WorkflowTriggerEventType.FireImpairmentRestored ? 4 : 2, ["kind"] = 1, ["tag_number"] = "RT-2026-031",
						["systems"] = 2, ["out_of_service_minutes"] = eventType == WorkflowTriggerEventType.FireImpairmentOpened ? 0 : 612, ["threshold_minutes"] = 600,
						["measure"] = eventType == WorkflowTriggerEventType.FireImpairmentThresholdExceeded ? 0 : 1, ["watch_id"] = null, ["work_order_id"] = null,
						["coordinator_user_id"] = "00000000-0000-0000-0000-000000000001", ["started_on"] = "2026-11-28T07:30:00Z",
						["restored_on"] = eventType == WorkflowTriggerEventType.FireImpairmentRestored ? "2026-11-28T17:42:00Z" : null,
						["restoration_tested"] = eventType == WorkflowTriggerEventType.FireImpairmentRestored,
						["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/FireProtection/Impairment/00000000-0000-0000-0000-000000000424"
					};
					break;
				case WorkflowTriggerEventType.AssetServiceDue:
				case WorkflowTriggerEventType.AssetServiceFailed:
					obj["asset_service"] = new ScriptObject
					{
						["id"] = "00000000-0000-0000-0000-000000000427", ["asset_id"] = "00000000-0000-0000-0000-000000000428", ["item_id"] = "00000000-0000-0000-0000-000000000429",
						["class_id"] = "00000000-0000-0000-0000-000000000430", ["requirement_id"] = "00000000-0000-0000-0000-000000000431", ["requirement_code"] = "annual",
						["result"] = eventType == WorkflowTriggerEventType.AssetServiceFailed ? 2 : null, ["due_on"] = "2026-12-15T00:00:00Z", ["last_service_on"] = "2025-12-15T00:00:00Z", ["performer"] = 2,
						["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/AssetLifecycle/Asset/00000000-0000-0000-0000-000000000428"
					};
					break;
				case WorkflowTriggerEventType.FireWatchStarted:
				case WorkflowTriggerEventType.FireWatchRoundMissed:
				case WorkflowTriggerEventType.FireWatchClosed:
					obj["fire_watch"] = new ScriptObject
					{
						["id"] = "00000000-0000-0000-0000-000000000425", ["kind"] = 1, ["source"] = 1, ["state"] = eventType == WorkflowTriggerEventType.FireWatchClosed ? 2 : 1,
						["permit_id"] = "00000000-0000-0000-0000-000000000163", ["impairment_id"] = null, ["call_id"] = null, ["round_interval_minutes"] = 15,
						["rounds"] = eventType == WorkflowTriggerEventType.FireWatchClosed ? 16 : 3, ["missed_rounds"] = eventType == WorkflowTriggerEventType.FireWatchStarted ? 0 : 1,
						["escalation_step"] = eventType == WorkflowTriggerEventType.FireWatchRoundMissed ? 1 : 0, ["due_on"] = eventType == WorkflowTriggerEventType.FireWatchClosed ? null : "2026-11-28T15:45:00Z",
						["started_on"] = "2026-11-28T15:00:00Z", ["closed_on"] = eventType == WorkflowTriggerEventType.FireWatchClosed ? "2026-11-28T19:02:00Z" : null, ["watchers"] = 1,
						["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/FireProtection/Watch/00000000-0000-0000-0000-000000000425"
					};
					break;
				case WorkflowTriggerEventType.AdminAssistFindingOpened:
				case WorkflowTriggerEventType.AdminAssistFindingResolved:
				case WorkflowTriggerEventType.AdminAssistFindingReopened:
					obj["admin_assist"] = new ScriptObject { ["id"] = "00000000-0000-0000-0000-000000000001", ["rule_id"] = "admin-mfa", ["episode"] = 1,
						["result"] = eventType == WorkflowTriggerEventType.AdminAssistFindingResolved ? (int)Resgrid.Model.AdminAssist.RuleResult.Pass : (int)Resgrid.Model.AdminAssist.RuleResult.Fail,
						["severity"] = 2, ["review_status"] = 0, ["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/AdminAssist/Index" };
					break;
				case WorkflowTriggerEventType.WorkOrderCreated:
				case WorkflowTriggerEventType.WorkOrderStatusChanged:
				case WorkflowTriggerEventType.WorkOrderAssigned:
				case WorkflowTriggerEventType.WorkOrderOverdue:
				case WorkflowTriggerEventType.WorkOrderSafetyHoldApplied:
				case WorkflowTriggerEventType.WorkOrderSafetyHoldReleased:
				case WorkflowTriggerEventType.WorkOrderRecurrenceChanged:
				case WorkflowTriggerEventType.WorkOrderThresholdReached:
				case WorkflowTriggerEventType.WorkOrderDeferred:
				case WorkflowTriggerEventType.WorkOrderPartChanged:
				case WorkflowTriggerEventType.WorkOrderApprovalChanged:
				case WorkflowTriggerEventType.WorkOrderSlaBreached:
				case WorkflowTriggerEventType.WorkOrderVendorChargeChanged:
				case WorkflowTriggerEventType.WorkOrderPolicyChanged:
				case WorkflowTriggerEventType.WorkOrderFailureReviewResolved:

					obj["work_order"] = new ScriptObject { ["id"] = "00000000-0000-0000-0000-000000000123", ["revision"] = 2, ["status"] = 2, ["priority"] = 1, ["unit_id"] = 12, ["group_id"] = 3, ["role_id"] = 4, ["asset_id"] = null, ["due_on"] = "2026-09-09T08:00:00Z", ["title"] = ProtectedDataEnvelope.RedactionValue, ["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/WorkOrders/Detail/00000000-0000-0000-0000-000000000123" };
                    var sampleOrder = (ScriptObject)obj["work_order"];
                    foreach (var variable in Resgrid.Model.WorkOrders.WorkOrderWorkflowPayload.Variables) if (!sampleOrder.ContainsKey(variable.Variable)) sampleOrder[variable.Variable] = null;
                    if (eventType == WorkflowTriggerEventType.WorkOrderPolicyChanged) { sampleOrder["id"] = null; sampleOrder["policy_id"] = "00000000-0000-0000-0000-000000000001"; sampleOrder["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/WorkOrders/Policy"; }
                    if (eventType == WorkflowTriggerEventType.WorkOrderApprovalChanged) sampleOrder["approval_state"] = 1;
                    sampleOrder["response_due_on"] = "2026-09-09T09:00:00Z"; sampleOrder["repair_due_on"] = "2026-09-10T09:00:00Z";
                    if (eventType == WorkflowTriggerEventType.WorkOrderFailureReviewResolved)
                    {
                        sampleOrder["failure_intent_id"] = "00000000-0000-0000-0000-000000000298"; sampleOrder["completion_id"] = "00000000-0000-0000-0000-000000000299";
                        sampleOrder["item_id"] = "00000000-0000-0000-0000-000000000300"; sampleOrder["resolution"] = (int)Resgrid.Model.WorkOrders.FailureReviewResolution.WorkOrderCreated;
                        sampleOrder["recorded_on"] = "2026-10-24T16:48:00Z";
                        // The live resolution event (FailureReviewEventAsync) carries no order state, assignment or dues: the preview
                        // gives those variables no value either, so a condition sees the same inputs in preview and delivery.
                        foreach (var absent in new[] { "revision", "status", "role_id", "due_on", "response_due_on", "repair_due_on" }) sampleOrder[absent] = null;
                    }
					obj["protection"] = new ScriptObject { ["is_redacted"] = true, ["redacted_fields"] = new ScriptArray { "Title" }, ["catalog_version"] = Resgrid.Model.WorkOrders.WorkOrderTables.OperationsCatalogVersion };
					break;
				case WorkflowTriggerEventType.ChecklistCompleted:
				case WorkflowTriggerEventType.ChecklistFailed:
                case WorkflowTriggerEventType.ChecklistMissed:
                case WorkflowTriggerEventType.ChecklistScheduleChanged:
                case WorkflowTriggerEventType.ChecklistOccurrenceSkipped:
					obj["protection"] = new ScriptObject { ["is_redacted"] = false, ["redacted_fields"] = new ScriptArray(), ["catalog_version"] = 0 };
					var scheduled = eventType != WorkflowTriggerEventType.ChecklistCompleted && eventType != WorkflowTriggerEventType.ChecklistFailed;
					obj["checklist"] = new ScriptObject { ["completion_id"] = "11111111-1111-1111-1111-111111111111", ["definition_id"] = "22222222-2222-2222-2222-222222222222", ["version_id"] = "33333333-3333-3333-3333-333333333333", ["schedule_id"] = scheduled ? "55555555-5555-5555-5555-555555555555" : null, ["occurrence_id"] = "66666666-6666-6666-6666-666666666666", ["period_start_utc"] = "2026-09-08T08:00:00.0000000Z", ["window_end_utc"] = "2026-09-08T09:00:00.0000000Z", ["state"] = 4, ["revision"] = 2, ["is_active"] = true, ["target_type"] = 1, ["target_id"] = "12", ["score"] = 75m, ["passed"] = false, ["item_id"] = "44444444-4444-4444-4444-444444444444", ["url"] = $"{(Resgrid.Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/')}/User/Checklists/" + (scheduled ? "Due" : "CompletionDetail/11111111-1111-1111-1111-111111111111") };
					break;
				case WorkflowTriggerEventType.CallAdded:
				case WorkflowTriggerEventType.CallUpdated:
				case WorkflowTriggerEventType.CallClosed:
					var c = new ScriptObject();
					c["id"] = 1001;
					c["number"] = "2024-001001";
					c["name"] = "Structure Fire";
					c["nature"] = "Reported structure fire with smoke visible from the street.";
					c["notes"] = "Caller reports occupants may still be inside.";
					c["address"] = "456 Oak Avenue, Springfield, IL";
					c["geo_location"] = "39.7817,-89.6501";
					c["type"] = "Structure Fire";
					c["incident_number"] = "INC-2024-001";
					c["reference_number"] = "REF-9876";
					c["map_page"] = "Grid 12-B";
					c["priority"] = 3;
					c["priority_text"] = "Emergency";
					c["is_critical"] = true;
					c["state"] = 0;
					c["state_text"] = "Active";
					c["source"] = 0;
					c["external_id"] = "EXT-001001";
					c["logged_on"] = DateTime.Now.AddMinutes(-10);
					c["closed_on"] = eventType == WorkflowTriggerEventType.CallClosed ? (object)DateTime.Now : null;
					c["completed_notes"] = eventType == WorkflowTriggerEventType.CallClosed ? "Fire extinguished, no injuries." : "";
					c["contact_name"] = "Jane Doe";
					c["contact_number"] = "555-111-2222";
					c["w3w"] = "filled.count.soap";
					c["dispatch_count"] = 3;
					c["dispatch_on"] = DateTime.Now.AddMinutes(-8);
					c["form_data"] = "{}";
					c["part2_consent_on_file"] = false;
					c["determinant"] = "26-C-1";
					c["is_deleted"] = false;
					c["deleted_reason"] = "";
					obj["call"] = c;
					break;

				case WorkflowTriggerEventType.UnitStatusChanged:
					var us = new ScriptObject();
					us["id"] = 501;
					us["state"] = 2;
					us["state_text"] = "Committed";
					us["timestamp"] = DateTime.Now;
					us["note"] = "En route to scene";
					us["latitude"] = 39.7817m;
					us["longitude"] = -89.6501m;
					us["destination_id"] = 1001;
					obj["unit_status"] = us;
					var un = new ScriptObject();
					un["id"] = 10;
					un["name"] = "Engine 1";
					un["type"] = "Engine";
					un["vin"] = "1FTNX21L8NEA00001";
					un["plate_number"] = "IL-FIRE1";
					un["station_group_id"] = 1;
					obj["unit"] = un;
					var pus = new ScriptObject();
					pus["state"] = 0;
					pus["state_text"] = "Available";
					pus["timestamp"] = DateTime.Now.AddMinutes(-5);
					obj["previous_unit_status"] = pus;
					break;

				case WorkflowTriggerEventType.PersonnelStaffingChanged:
					var sf = new ScriptObject();
					sf["id"] = 301;
					sf["state"] = 1;
					sf["state_text"] = "Delayed";
					sf["timestamp"] = DateTime.Now;
					sf["note"] = "Running 15 minutes late";
					obj["staffing"] = sf;
					var psf = new ScriptObject();
					psf["state"] = 0;
					psf["state_text"] = "Available";
					psf["timestamp"] = DateTime.Now.AddHours(-1);
					obj["previous_staffing"] = psf;
					break;

				case WorkflowTriggerEventType.PersonnelStatusChanged:
					var st = new ScriptObject();
					st["id"] = 401;
					st["action_type"] = 1;
					st["action_text"] = "Responding";
					st["timestamp"] = DateTime.Now;
					st["geo_location"] = "39.7817,-89.6501";
					st["destination_id"] = 1001;
					st["note"] = "";
					obj["status"] = st;
					var pst = new ScriptObject();
					pst["action_type"] = 0;
					pst["action_text"] = "Standing By";
					pst["timestamp"] = DateTime.Now.AddMinutes(-2);
					obj["previous_status"] = pst;
					break;

				case WorkflowTriggerEventType.MessageSent:
					var msg = new ScriptObject();
					msg["id"] = 201;
					msg["subject"] = "Station Meeting Tonight";
					msg["body"] = "All personnel please report to the station for the monthly meeting at 1900 hours.";
					msg["is_broadcast"] = true;
					msg["sent_on"] = DateTime.Now;
					msg["type"] = 0;
					msg["recipients"] = "all";
					msg["expire_on"] = DateTime.Now.AddDays(1);
					obj["message"] = msg;
					break;

				case WorkflowTriggerEventType.TrainingAdded:
				case WorkflowTriggerEventType.TrainingUpdated:
					var tr = new ScriptObject();
					tr["id"] = 101;
					tr["name"] = "Hazmat Operations Level 1";
					tr["description"] = "Annual hazardous materials operations training for all first responders.";
					tr["training_text"] = "Complete all modules and pass the quiz with a minimum score of 80%.";
					tr["minimum_score"] = 80.0;
					tr["created_on"] = DateTime.Today;
					tr["to_be_completed_by"] = DateTime.Today.AddDays(30);
					obj["training"] = tr;
					break;

				case WorkflowTriggerEventType.InventoryAdjusted:
				case WorkflowTriggerEventType.InventoryTransferCompleted:
				case WorkflowTriggerEventType.InventoryIssued:
				case WorkflowTriggerEventType.InventoryReturned:
				case WorkflowTriggerEventType.InventoryAssetStatusChanged:
				case WorkflowTriggerEventType.InventoryPurchaseOrderReceived:
				case WorkflowTriggerEventType.InventoryLowStock:
				case WorkflowTriggerEventType.InventoryExpiring:
				case WorkflowTriggerEventType.InventoryCountCompleted:
				case WorkflowTriggerEventType.InventoryReturnOverdue:
				case WorkflowTriggerEventType.InventoryDepartedHolder:
				case WorkflowTriggerEventType.ControlledSubstanceRecorded:
					AddInventorySamples(obj, eventType);
					break;

				case WorkflowTriggerEventType.CertificationExpiring:
				case WorkflowTriggerEventType.CertificationRemoved:
				case WorkflowTriggerEventType.CertificationCreditAdded:
				case WorkflowTriggerEventType.CertificationAdded:
				case WorkflowTriggerEventType.CertificationRenewed:
				case WorkflowTriggerEventType.CertificationExpired:
				case WorkflowTriggerEventType.CertificationStatusChanged:
					var cert = new ScriptObject();
					cert["id"] = 701;
					cert["name"] = "EMT-Basic";
					cert["number"] = "EMT-2024-0042";
					cert["type"] = "EMS";
					cert["area"] = "Emergency Medical";
					cert["issued_by"] = "State EMS Authority";
					cert["expires_on"] = eventType == WorkflowTriggerEventType.CertificationExpired ? DateTime.Today.AddDays(-1) : DateTime.Today.AddDays(30);
					cert["received_on"] = DateTime.Today.AddYears(-2);
					cert["days_until_expiry"] = eventType == WorkflowTriggerEventType.CertificationExpired ? -1 : 30;
					cert["type_code"] = "STATE-EMT";
					cert["type_name"] = "State EMT License";
					cert["status"] = eventType == WorkflowTriggerEventType.CertificationExpired ? 1 : 0;
					cert["user_id"] = "sample-user-id";
					if (eventType == WorkflowTriggerEventType.CertificationRenewed)
						cert["previous_expires_on"] = DateTime.Today.AddDays(-5);
					if (eventType == WorkflowTriggerEventType.CertificationStatusChanged)
					{
						cert["old_status"] = 0;
						cert["new_status"] = 2;
						cert["reason"] = "Pending investigation";
					}
					if (eventType == WorkflowTriggerEventType.CertificationRemoved)
						cert["removed_by_user_id"] = "sample-admin-id";
					obj["certification"] = cert;
					if (eventType == WorkflowTriggerEventType.CertificationCreditAdded)
					{
						var credit = new ScriptObject();
						credit["id"] = 7101;
						credit["date"] = DateTime.Today;
						credit["hours"] = 4.0m;
						credit["category"] = "Continuing education";
						credit["added_by_user_id"] = "sample-admin-id";
						obj["credit"] = credit;
					}
					break;

				case WorkflowTriggerEventType.CertificationRoleRemoved:
					var removal = new ScriptObject();
					removal["user_id"] = "sample-user-id";
					removal["role_id"] = 12;
					removal["role_name"] = "Paramedic";
					removal["type_code"] = "NREMT-P";
					removal["type_name"] = "NREMT Paramedic";
					removal["expires_on"] = DateTime.Today.AddDays(-31);
					removal["grace_deadline"] = DateTime.Today.AddDays(-1);
					obj["removal"] = removal;
					break;

				case WorkflowTriggerEventType.UnitCertificationAdded:
				case WorkflowTriggerEventType.UnitCertificationStatusChanged:
				case WorkflowTriggerEventType.UnitCertificationRemoved:
				case WorkflowTriggerEventType.UnitCertificationExpiring:
				case WorkflowTriggerEventType.UnitCertificationExpired:
					var unitCert = new ScriptObject();
					unitCert["id"] = 901;
					unitCert["unit_id"] = 3;
					unitCert["unit_name"] = "Engine 1";
					unitCert["type_code"] = "DOT-INSPECTION";
					unitCert["type_name"] = "DOT Annual Vehicle Inspection";
					unitCert["number"] = "INSP-2026-118";
					unitCert["issued_on"] = DateTime.Today.AddMonths(-11);
					unitCert["expires_on"] = eventType == WorkflowTriggerEventType.UnitCertificationExpired ? DateTime.Today.AddDays(-1) : DateTime.Today.AddDays(14);
					unitCert["days_until_expiry"] = eventType == WorkflowTriggerEventType.UnitCertificationExpired ? -1 : 14;
					unitCert["status"] = eventType == WorkflowTriggerEventType.UnitCertificationExpired ? 1 : 0;
					if (eventType == WorkflowTriggerEventType.UnitCertificationStatusChanged) { unitCert["old_status"] = 0; unitCert["new_status"] = 2; unitCert["reason"] = "Out of service pending repair"; }
					if (eventType == WorkflowTriggerEventType.UnitCertificationRemoved) unitCert["removed_by_user_id"] = "sample-admin-id";
					obj["unit_certification"] = unitCert;
					break;

				case WorkflowTriggerEventType.FormSubmitted:
					var fm = new ScriptObject();
					fm["id"] = "form-001";
					fm["name"] = "Daily Apparatus Check";
					fm["type"] = 0;
					fm["submitted_data"] = "{\"apparatus\":\"Engine 1\",\"mileage\":\"45231\",\"condition\":\"Good\"}";
					fm["submitted_by_user_id"] = "00000000-0000-0000-0000-000000000001";
					fm["submitted_on"] = DateTime.Now;
					obj["form"] = fm;
					break;

				case WorkflowTriggerEventType.LogAdded:
					var log = new ScriptObject();
					log["id"] = 801;
					log["narrative"] = "Responded to structure fire at 456 Oak Ave. Fire was contained to kitchen. No injuries reported.";
					log["type"] = "Fire";
					log["log_type"] = 1;
					log["external_id"] = "";
					log["initial_report"] = "Smoke detector activation";
					log["course"] = "";
					log["course_code"] = "";
					log["instructors"] = "";
					log["cause"] = "Cooking fire";
					log["contact_name"] = "Jane Doe";
					log["contact_number"] = "555-111-2222";
					log["location"] = "456 Oak Avenue";
					log["started_on"] = DateTime.Now.AddHours(-2);
					log["ended_on"] = DateTime.Now.AddHours(-1);
					log["logged_on"] = DateTime.Now;
					log["other_agencies"] = "Police";
					log["other_units"] = "Ladder 2, Rescue 1";
					log["other_personnel"] = "";
					log["call_id"] = 1001;
					obj["log"] = log;
					break;

				case WorkflowTriggerEventType.DocumentAdded:
					var doc = new ScriptObject();
					doc["id"] = 901;
					doc["name"] = "2024 Standard Operating Guidelines";
					doc["category"] = "SOG";
					doc["description"] = "Updated standard operating guidelines for 2024.";
					doc["type"] = "application/pdf";
					doc["filename"] = "SOG-2024.pdf";
					doc["admins_only"] = false;
					doc["added_on"] = DateTime.Today;
					obj["document"] = doc;
					break;

				case WorkflowTriggerEventType.NoteAdded:
					var note = new ScriptObject();
					note["id"] = 1101;
					note["title"] = "Hydrant Out of Service";
					note["body"] = "Hydrant at 123 Main St is out of service for repairs until further notice.";
					note["color"] = "#FF0000";
					note["category"] = "Operations";
					note["is_admin_only"] = false;
					note["added_on"] = DateTime.Today;
					note["expires_on"] = DateTime.Today.AddDays(14);
					obj["note"] = note;
					break;

				case WorkflowTriggerEventType.CalendarEventAdded:
				case WorkflowTriggerEventType.CalendarEventUpdated:
					var cal = new ScriptObject();
					cal["id"] = 1201;
					cal["title"] = "Monthly Drill Night";
					cal["description"] = "Monthly training drill - all hands required.";
					cal["location"] = "Station 1";
					cal["start"] = DateTime.Today.AddDays(7).AddHours(19);
					cal["end"] = DateTime.Today.AddDays(7).AddHours(21);
					cal["is_all_day"] = false;
					cal["item_type"] = 0;
					cal["signup_type"] = 1;
					cal["is_public"] = false;
					obj["calendar"] = cal;
					break;

				case WorkflowTriggerEventType.ShiftCreated:
				case WorkflowTriggerEventType.ShiftUpdated:
					var shift = new ScriptObject();
					shift["id"] = 1301;
					shift["name"] = "A Shift";
					shift["code"] = "A";
					shift["schedule_type"] = 0;
					shift["assignment_type"] = 0;
					shift["color"] = "#0000FF";
					shift["start_day"] = DateTime.Today;
					shift["start_time"] = "07:00 AM";
					shift["end_time"] = "07:00 AM";
					shift["hours"] = 24;
					shift["department_number"] = "SFD1";
					obj["shift"] = shift;
					break;

				case WorkflowTriggerEventType.GroupAdded:
				case WorkflowTriggerEventType.GroupUpdated:
					var grp = new ScriptObject();
					grp["id"] = 1;
					grp["name"] = "Station 1";
					grp["type"] = 1;
					grp["dispatch_email"] = "station1@samplefire.org";
					grp["message_email"] = "station1-msg@samplefire.org";
					grp["latitude"] = "39.7817";
					grp["longitude"] = "-89.6501";
					grp["what3words"] = "filled.count.soap";
					var ga = new ScriptObject();
					ga["street"] = "100 Main Street";
					ga["city"] = "Springfield";
					ga["state"] = "IL";
					ga["postal_code"] = "62701";
					ga["country"] = "US";
					grp["address"] = ga;
					obj["group"] = grp;
					break;

				case WorkflowTriggerEventType.PersonnelRoleChanged:
					var rc = new ScriptObject();
					rc["user_id"] = "00000000-0000-0000-0000-000000000001";
					rc["role_id"] = 5;
					rc["role_name"] = "Driver/Operator";
					rc["role_description"] = "Certified apparatus driver and pump operator.";
					rc["action"] = "Added";
					obj["role_change"] = rc;
					break;

				case WorkflowTriggerEventType.UnitAdded:
					var ua = new ScriptObject();
					ua["id"] = 10;
					ua["name"] = "Engine 3";
					ua["type"] = "Engine";
					ua["vin"] = "1FTNX21L8NEA00003";
					ua["plate_number"] = "IL-FIRE3";
					ua["station_group_id"] = 1;
					ua["four_wheel"] = false;
					ua["special_permit"] = false;
					obj["unit"] = ua;
					break;

				case WorkflowTriggerEventType.UserCreated:
					var nu = new ScriptObject();
					nu["id"] = "00000000-0000-0000-0000-000000000002";
					nu["username"] = "ajenkins";
					nu["email"] = "a.jenkins@samplefire.org";
					nu["name"] = "Alex Jenkins";
					obj["new_user"] = nu;
					break;

				case WorkflowTriggerEventType.UserAssignedToGroup:
					var aug = new ScriptObject();
					aug["id"] = "00000000-0000-0000-0000-000000000001";
					aug["name"] = "John Smith";
					obj["assigned_user"] = aug;
					var aggp = new ScriptObject();
					aggp["id"] = 2;
					aggp["name"] = "Station 2";
					aggp["type"] = 1;
					aggp["dispatch_email"] = "station2@samplefire.org";
					obj["group"] = aggp;
					var apg = new ScriptObject();
					apg["id"] = 1;
					apg["name"] = "Station 1";
					obj["previous_group"] = apg;
					break;

				case WorkflowTriggerEventType.ResourceOrderAdded:
					var ro = new ScriptObject();
					ro["id"] = 1401;
					ro["title"] = "Type 3 Engine Request";
					ro["incident_number"] = "INC-2024-WILDFIRE";
					ro["incident_name"] = "Oak Creek Wildfire";
					ro["incident_address"] = "Forest Road 42, Springfield County";
					ro["summary"] = "Requesting mutual aid Type 3 engine for wildfire suppression.";
					ro["open_date"] = DateTime.Today;
					ro["needed_by"] = DateTime.Today.AddDays(1);
					ro["contact_name"] = "IC Jones";
					ro["contact_number"] = "555-999-8888";
					ro["special_instructions"] = "Crew must have red card certification.";
					ro["meetup_location"] = "Fire Camp, Hwy 66 Mile Marker 22";
					ro["financial_code"] = "FIN-2024-WF";
					obj["order"] = ro;
					break;

				case WorkflowTriggerEventType.ShiftTradeRequested:
				case WorkflowTriggerEventType.ShiftTradeFilled:
					var stt = new ScriptObject();
					stt["id"] = 1501;
					stt["filled_by_user_id"] = eventType == WorkflowTriggerEventType.ShiftTradeFilled ? "00000000-0000-0000-0000-000000000002" : "";
					stt["department_number"] = "SFD1";
					obj["shift_trade"] = stt;
					break;

				case WorkflowTriggerEventType.CommandEstablished:
				case WorkflowTriggerEventType.CommandTransferred:
				case WorkflowTriggerEventType.IncidentClosed:
				case WorkflowTriggerEventType.ResourceAssigned:
				case WorkflowTriggerEventType.ResourceReleased:
				case WorkflowTriggerEventType.ObjectiveCompleted:
				case WorkflowTriggerEventType.CriticalParDetected:
				case WorkflowTriggerEventType.IncidentRoleAssigned:
				case WorkflowTriggerEventType.AdHocResourceCreated:
				case WorkflowTriggerEventType.IncidentChannelOpened:
				case WorkflowTriggerEventType.PublicIncidentNoteAdded:
				case WorkflowTriggerEventType.InternalIncidentNoteAdded:
				case WorkflowTriggerEventType.PublicIncidentDocumentAdded:
				case WorkflowTriggerEventType.InternalIncidentDocumentAdded:
				case WorkflowTriggerEventType.IncidentNoteRemoved:
				case WorkflowTriggerEventType.IncidentDocumentRemoved:
				case WorkflowTriggerEventType.IncidentActionPlanUpdated:
				case WorkflowTriggerEventType.IncidentCommandPostUpdated:
				case WorkflowTriggerEventType.IncidentPublicSharingEnabled:
				case WorkflowTriggerEventType.IncidentPublicSharingDisabled:
					var incident = new ScriptObject();
					incident["command_id"] = "f0d7c9bd-c692-4c63-b714-111111111111";
					incident["call_id"] = 1001;
					incident["department_id"] = 1;
					incident["user_id"] = "00000000-0000-0000-0000-000000000001";
					incident["name"] = "Oak Creek Wildfire";
					incident["visibility"] = eventType == WorkflowTriggerEventType.PublicIncidentNoteAdded || eventType == WorkflowTriggerEventType.PublicIncidentDocumentAdded ? 1 : 0;
					incident["note_id"] = "98e7cbdd-b3fa-4725-8332-222222222222";
					incident["note_type"] = (int)IncidentNoteType.Containment;
					incident["title"] = "Containment update";
					incident["body"] = "Fire is 40% contained; forward progress has stopped on the east flank.";
					incident["containment_percent"] = 40m;
					incident["attachment_id"] = "35990439-23a1-43b5-a2dd-333333333333";
					incident["file_name"] = "public-situation-map.pdf";
					incident["content_type"] = "application/pdf";
					incident["content_length"] = 284123L;
					incident["sha256_hash"] = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
					incident["description"] = "Current public situation map";
					incident["action_plan"] = "Protect life, hold the east flank, and maintain evacuation routes.";
					incident["latitude"] = "39.7817";
					incident["longitude"] = "-89.6501";
					incident["enabled"] = eventType == WorkflowTriggerEventType.IncidentPublicSharingEnabled;
					obj["incident"] = incident;
					break;

				case WorkflowTriggerEventType.RunCardActivated:
					var runCard = new ScriptObject();
					runCard["call_id"] = 1001;
					runCard["run_card_id"] = 7;
					runCard["run_card_name"] = "Structure Fire - First Alarm";
					runCard["alarm_level"] = 1;
					runCard["mode"] = 1;
					runCard["was_auto_dispatched"] = true;
					runCard["unit_count"] = 3;
					runCard["personnel_count"] = 6;
					obj["run_card"] = runCard;
					break;

				case WorkflowTriggerEventType.CallAlarmEscalated:
					var escalation = new ScriptObject();
					escalation["call_id"] = 1001;
					escalation["previous_alarm_level"] = 1;
					escalation["new_alarm_level"] = 2;
					escalation["added_unit_count"] = 2;
					escalation["added_personnel_count"] = 4;
					obj["escalation"] = escalation;
					break;

				case WorkflowTriggerEventType.DispatchShortfallDetected:
					var shortfall = new ScriptObject();
					shortfall["call_id"] = 1001;
					shortfall["run_card_id"] = 7;
					shortfall["alarm_level"] = 1;
					shortfall["shortfall_count"] = 1;
					shortfall["summary"] = "Unit type Ladder: 0/1";
					obj["shortfall"] = shortfall;
					break;

				case WorkflowTriggerEventType.RecurringCallScheduleCreated:
				case WorkflowTriggerEventType.RecurringCallScheduleUpdated:
				case WorkflowTriggerEventType.RecurringCallSchedulePaused:
				case WorkflowTriggerEventType.RecurringCallScheduleResumed:
				case WorkflowTriggerEventType.RecurringCallScheduleDeleted:
					var recurringCall = new ScriptObject();
					recurringCall["id"] = 12;
					recurringCall["name"] = "Dialysis transfer - Mercy to Riverside";
					// The live event's change label for each trigger (RecurringCallScheduleChanges).
					recurringCall["change"] = eventType switch
					{
						WorkflowTriggerEventType.RecurringCallScheduleCreated => "Created",
						WorkflowTriggerEventType.RecurringCallSchedulePaused => "Paused",
						WorkflowTriggerEventType.RecurringCallScheduleResumed => "Resumed",
						WorkflowTriggerEventType.RecurringCallScheduleDeleted => "Deleted",
						_ => "Updated"
					};
					recurringCall["nature"] = "Scheduled interfacility transfer";
					recurringCall["address"] = "1200 Main St, Springfield";
					recurringCall["facility_name"] = "Mercy General Hospital";
					recurringCall["destination_name"] = "Riverside Dialysis Center";
					recurringCall["contact_name"] = "Pat Lee";
					recurringCall["contact_number"] = "555-0100";
					// One timeline from today, so the next occurrence (tomorrow) always falls between the start and the end.
					var sampleToday = DateTime.UtcNow.Date;
					recurringCall["starts_on"] = sampleToday.AddDays(-14).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
					recurringCall["ends_on"] = sampleToday.AddMonths(6).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
					recurringCall["times"] = "08:00,13:00,19:00";
					recurringCall["mode"] = "Automatic";
					recurringCall["use_run_card"] = false;
					recurringCall["is_active"] = eventType != WorkflowTriggerEventType.RecurringCallSchedulePaused && eventType != WorkflowTriggerEventType.RecurringCallScheduleDeleted;
					recurringCall["pause_reason"] = eventType == WorkflowTriggerEventType.RecurringCallSchedulePaused ? "Holiday week" : null;
					recurringCall["resume_on"] = eventType == WorkflowTriggerEventType.RecurringCallSchedulePaused
						? sampleToday.AddDays(14).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
						: null;
					// As live: a paused or deleted schedule has no next occurrence; a running one's is one of its times (13:00 tomorrow) in the
					// sample department's time zone.
					recurringCall["next_occurrence_on"] = eventType == WorkflowTriggerEventType.RecurringCallSchedulePaused || eventType == WorkflowTriggerEventType.RecurringCallScheduleDeleted
						? null
						: (object)SampleOccurrenceUtc();
					obj["recurring_call"] = recurringCall;
					break;

				case WorkflowTriggerEventType.RecurringCallOccurrenceCreated:
				case WorkflowTriggerEventType.RecurringCallOccurrenceSkipped:
				case WorkflowTriggerEventType.RecurringCallOccurrenceDispatched:
					var occurrence = new ScriptObject();
					occurrence["recurring_call_id"] = 12;
					occurrence["name"] = "Dialysis transfer - Mercy to Riverside";
					occurrence["change"] = eventType == WorkflowTriggerEventType.RecurringCallOccurrenceDispatched ? "Dispatched" : eventType == WorkflowTriggerEventType.RecurringCallOccurrenceSkipped ? "Skipped" : "Created";
					occurrence["occurrence_on"] = SampleOccurrenceUtc();
					occurrence["call_id"] = eventType == WorkflowTriggerEventType.RecurringCallOccurrenceSkipped ? 0 : 1001;
					occurrence["call_number"] = eventType == WorkflowTriggerEventType.RecurringCallOccurrenceSkipped ? null : "26-1001";
					// A skip is always a dispatcher's (the live event says so); the samples for creation and dispatch are the worker's.
					occurrence["by_dispatcher"] = eventType == WorkflowTriggerEventType.RecurringCallOccurrenceSkipped;
					// A skipped occurrence has no call, so nobody is assigned (the live event reports zero).
					occurrence["unit_count"] = eventType == WorkflowTriggerEventType.RecurringCallOccurrenceSkipped ? 0 : 1;
					occurrence["personnel_count"] = 0;
					occurrence["group_count"] = 0;
					occurrence["role_count"] = 0;
					occurrence["unavailable_count"] = 0;
					occurrence["run_card_applied"] = false;
					obj["occurrence"] = occurrence;
					break;

				case WorkflowTriggerEventType.RecurringCallAlertRaised:
				case WorkflowTriggerEventType.RecurringCallAlertResolved:
					var recurringAlert = new ScriptObject();
					recurringAlert["id"] = "3f2b6c1e-8a51-4d0b-9a7e-2c0f6f1d9b42";
					recurringAlert["recurring_call_id"] = 12;
					recurringAlert["name"] = "Dialysis transfer - Mercy to Riverside";
					recurringAlert["kind"] = "NoResources";
					recurringAlert["occurrence_on"] = DateTime.UtcNow.Date.AddDays(1).AddHours(16);
					recurringAlert["call_id"] = 1001;
					recurringAlert["reason"] = "NoneAvailable";
					recurringAlert["unavailable_unit_count"] = 1;
					recurringAlert["unavailable_personnel_count"] = 0;
					recurringAlert["resolution"] = eventType == WorkflowTriggerEventType.RecurringCallAlertResolved ? "Dispatched" : null;
					recurringAlert["raised"] = eventType == WorkflowTriggerEventType.RecurringCallAlertRaised;
					obj["alert"] = recurringAlert;
					break;

				case WorkflowTriggerEventType.SignatureRequested:
				case WorkflowTriggerEventType.SignatureCompleted:
				case WorkflowTriggerEventType.SignatureDeclined:
				case WorkflowTriggerEventType.SignatureExpired:
					var signature = new ScriptObject();
					signature["request_id"] = 42;
					signature["subject_kind"] = "TimeReport";
					signature["subject_id"] = "8d2f5a1c-4b6e-4f0a-9c3d-1e2f3a4b5c6d";
					signature["title"] = "DTR 2026-0042 2026-11-24";
					signature["channel"] = "Remote";
					signature["status"] = eventType == WorkflowTriggerEventType.SignatureCompleted ? "Completed" : eventType == WorkflowTriggerEventType.SignatureDeclined ? "Declined" : eventType == WorkflowTriggerEventType.SignatureExpired ? "Expired" : "Sent";
					signature["signer_count"] = 1;
					signature["signed_count"] = eventType == WorkflowTriggerEventType.SignatureCompleted ? 1 : 0;
					signature["content_code"] = "3F2A-91C0";
					signature["expires_on"] = DateTime.UtcNow.Date.AddDays(14);
					signature["sealed_document_id"] = eventType == WorkflowTriggerEventType.SignatureCompleted ? 7 : 0;
					obj["signature"] = signature;
					break;

				case WorkflowTriggerEventType.TrainingAssigned:
				case WorkflowTriggerEventType.TrainingCompleted:
				case WorkflowTriggerEventType.TrainingFailed:
				case WorkflowTriggerEventType.TrainingOverdue:
				case WorkflowTriggerEventType.RequirementAtRisk:
				case WorkflowTriggerEventType.RequirementEnforced:
					var trainingEvent = new ScriptObject();
					trainingEvent["change"] = eventType == WorkflowTriggerEventType.TrainingCompleted ? "Completed" : eventType == WorkflowTriggerEventType.TrainingFailed ? "Failed"
						: eventType == WorkflowTriggerEventType.TrainingOverdue ? "Overdue" : eventType == WorkflowTriggerEventType.RequirementAtRisk ? "AtRisk"
						: eventType == WorkflowTriggerEventType.RequirementEnforced ? "Enforced" : "Assigned";
					trainingEvent["user_id"] = "4b8e1c2d-7a90-4f3e-b1d2-6c5a4e3f2b1a";
					trainingEvent["subject"] = eventType == WorkflowTriggerEventType.TrainingFailed ? "Assessment" : "Requirement";
					trainingEvent["requirement_id"] = 12;
					trainingEvent["requirement_name"] = "Annual SCBA refresher";
					trainingEvent["requirement_kind"] = "Course";
					trainingEvent["course_id"] = 31;
					trainingEvent["path_id"] = 0;
					trainingEvent["training_name"] = "SCBA refresher 2026";
					trainingEvent["state"] = eventType == WorkflowTriggerEventType.TrainingCompleted ? "Compliant" : eventType == WorkflowTriggerEventType.RequirementAtRisk ? "AtRisk"
						: eventType == WorkflowTriggerEventType.TrainingAssigned ? "Pending" : "Overdue";
					trainingEvent["due_on"] = DateTime.UtcNow.Date.AddDays(eventType == WorkflowTriggerEventType.TrainingAssigned ? 30 : -7);
					trainingEvent["completed_on"] = eventType == WorkflowTriggerEventType.TrainingCompleted ? DateTime.UtcNow.Date : (DateTime?)null;
					trainingEvent["days"] = eventType == WorkflowTriggerEventType.TrainingOverdue || eventType == WorkflowTriggerEventType.RequirementEnforced ? 7
						: eventType == WorkflowTriggerEventType.RequirementAtRisk ? 10 : 0;
					trainingEvent["certification_type_id"] = eventType == WorkflowTriggerEventType.RequirementEnforced ? 5 : 0;
					trainingEvent["certification_type_name"] = eventType == WorkflowTriggerEventType.RequirementEnforced ? "SCBA" : null;
					trainingEvent["score"] = eventType == WorkflowTriggerEventType.TrainingFailed ? 60m : 0m;
					obj["training_event"] = trainingEvent;
					break;

				case WorkflowTriggerEventType.ApprovalRequested:
				case WorkflowTriggerEventType.ApprovalGranted:
				case WorkflowTriggerEventType.ApprovalRejected:
				case WorkflowTriggerEventType.ApprovalEscalated:
					var approval = new ScriptObject();
					approval["change"] = eventType == WorkflowTriggerEventType.ApprovalGranted ? "Granted" : eventType == WorkflowTriggerEventType.ApprovalRejected ? "Rejected"
						: eventType == WorkflowTriggerEventType.ApprovalEscalated ? "Escalated" : "Requested";
					approval["id"] = 42;
					approval["subject_kind"] = "PurchaseRequisitionApproval";
					approval["subject_id"] = "8f1c2d3e-4a5b-4c6d-8e7f-9a0b1c2d3e4f";
					approval["title"] = "REQ-12 Generator rental";
					approval["amount"] = 7500m;
					approval["currency"] = "USD";
					approval["submitted_by_user_id"] = "4b8e1c2d-7a90-4f3e-b1d2-6c5a4e3f2b1a";
					approval["user_id"] = eventType == WorkflowTriggerEventType.ApprovalRequested || eventType == WorkflowTriggerEventType.ApprovalEscalated ? null : "6c5a4e3f-2b1a-4b8e-9c2d-7a904f3eb1d2";
					approval["step_label"] = eventType == WorkflowTriggerEventType.ApprovalEscalated ? "Finance chief" : null;
					approval["reason"] = eventType == WorkflowTriggerEventType.ApprovalRejected ? "Quote missing" : null;
					approval["content_code"] = "3F2A-91C0";
					obj["approval"] = approval;
					break;

				case WorkflowTriggerEventType.ClassSessionScheduled:
				case WorkflowTriggerEventType.ClassSessionCancelled:
				case WorkflowTriggerEventType.ClassSessionSignedOff:
				case WorkflowTriggerEventType.ClassWaitlistPromoted:
					var trainingClass = new ScriptObject();
					trainingClass["change"] = eventType == WorkflowTriggerEventType.ClassSessionCancelled ? "Cancelled" : eventType == WorkflowTriggerEventType.ClassSessionSignedOff ? "SignedOff"
						: eventType == WorkflowTriggerEventType.ClassWaitlistPromoted ? "WaitlistPromoted" : "Scheduled";
					trainingClass["session_id"] = 57;
					trainingClass["title"] = "CPR and AED recertification";
					trainingClass["course_kind"] = "Course";
					trainingClass["course_id"] = 31;
					trainingClass["training_id"] = 0;
					trainingClass["starts_on"] = DateTime.UtcNow.Date.AddDays(7).AddHours(18);
					trainingClass["ends_on"] = DateTime.UtcNow.Date.AddDays(7).AddHours(21);
					trainingClass["capacity"] = 12;
					trainingClass["enrolled"] = 12;
					trainingClass["waitlisted"] = eventType == WorkflowTriggerEventType.ClassWaitlistPromoted ? 2 : 3;
					trainingClass["attended"] = eventType == WorkflowTriggerEventType.ClassSessionSignedOff ? 11 : 0;
					trainingClass["absent"] = eventType == WorkflowTriggerEventType.ClassSessionSignedOff ? 1 : 0;
					trainingClass["series_key"] = null;
					trainingClass["user_id"] = eventType == WorkflowTriggerEventType.ClassWaitlistPromoted ? "4b8e1c2d-7a90-4f3e-b1d2-6c5a4e3f2b1a" : null;
					trainingClass["is_external_learner"] = false;
					trainingClass["acting_user_id"] = eventType == WorkflowTriggerEventType.ClassWaitlistPromoted ? null : "6c5a4e3f-2b1a-4b8e-9c2d-7a904f3eb1d2";
					obj["training_class"] = trainingClass;
					break;

				case WorkflowTriggerEventType.TrainingCompletionRecorded:
					var recorded = new ScriptObject();
					recorded["id"] = 88;
					recorded["user_id"] = "4b8e1c2d-7a90-4f3e-b1d2-6c5a4e3f2b1a";
					recorded["is_external_learner"] = false;
					recorded["recorded_by_user_id"] = "6c5a4e3f-2b1a-4b8e-9c2d-7a904f3eb1d2";
					recorded["target_kind"] = "Course";
					recorded["target_id"] = 31;
					recorded["target_name"] = "CPR and AED recertification";
					recorded["source"] = "ClassSession";
					recorded["session_id"] = 57;
					recorded["learning_record_id"] = 1204;
					recorded["certification_id"] = 77;
					recorded["quiz_waived"] = false;
					recorded["attestation_version"] = TrainingCompletionAttestation.CurrentVersion;
					recorded["completed_on"] = DateTime.UtcNow.Date;
					obj["recorded_completion"] = recorded;
					break;

				case WorkflowTriggerEventType.ExternalLearnerRegistered:
				case WorkflowTriggerEventType.ExternalLearnerEnrolled:
				case WorkflowTriggerEventType.ExternalLearnerCompletedCourse:
					var learner = new ScriptObject();
					learner["change"] = eventType == WorkflowTriggerEventType.ExternalLearnerEnrolled ? "Enrolled" : eventType == WorkflowTriggerEventType.ExternalLearnerCompletedCourse ? "CompletedCourse" : "Registered";
					learner["id"] = 19;
					learner["user_id"] = "xl-5f0c2b7e9d1a4e3b8c6d0a1b2c3d4e5f";
					learner["source"] = "SelfRegistered";
					learner["subject"] = eventType == WorkflowTriggerEventType.ExternalLearnerRegistered ? null : eventType == WorkflowTriggerEventType.ExternalLearnerEnrolled ? "Class" : "Course";
					learner["session_id"] = eventType == WorkflowTriggerEventType.ExternalLearnerEnrolled ? 57 : 0;
					learner["course_id"] = eventType == WorkflowTriggerEventType.ExternalLearnerCompletedCourse ? 31 : 0;
					learner["title"] = eventType == WorkflowTriggerEventType.ExternalLearnerRegistered ? null : "CPR and AED recertification";
					learner["status"] = eventType == WorkflowTriggerEventType.ExternalLearnerEnrolled ? "Enrolled" : eventType == WorkflowTriggerEventType.ExternalLearnerCompletedCourse ? "Completed" : null;
					learner["fee"] = eventType == WorkflowTriggerEventType.ExternalLearnerEnrolled ? 45m : 0m;
					learner["currency"] = eventType == WorkflowTriggerEventType.ExternalLearnerEnrolled ? "USD" : null;
					learner["starts_on"] = eventType == WorkflowTriggerEventType.ExternalLearnerEnrolled ? DateTime.UtcNow.Date.AddDays(7).AddHours(18) : (DateTime?)null;
					learner["completed_on"] = eventType == WorkflowTriggerEventType.ExternalLearnerCompletedCourse ? DateTime.UtcNow.Date : (DateTime?)null;
					learner["learning_record_id"] = eventType == WorkflowTriggerEventType.ExternalLearnerCompletedCourse ? 1205 : 0;
					obj["external_learner"] = learner;
					break;

				case WorkflowTriggerEventType.StationCoverageGapDetected:
					var coverageGap = new ScriptObject();
					coverageGap["call_id"] = 1001;
					coverageGap["gap_count"] = 1;
					coverageGap["summary"] = "Station 1: 0/1 Engine";
					obj["coverage_gap"] = coverageGap;
					break;

				case WorkflowTriggerEventType.RecordCreated:
				case WorkflowTriggerEventType.RecordSubmittedForReview:
				case WorkflowTriggerEventType.RecordReturnedForCorrection:
				case WorkflowTriggerEventType.RecordFinalized:
				case WorkflowTriggerEventType.RecordAmended:
				case WorkflowTriggerEventType.RecordVoided:
				case WorkflowTriggerEventType.RecordCancelled:
				// The submission and obligation triggers build their own blocks inside AddRecordsSamples; without
				// these cases the template preview advertises submission.* and obligation.* variables that never
				// render.
				case WorkflowTriggerEventType.RecordSubmissionQueued:
				case WorkflowTriggerEventType.RecordSubmissionAccepted:
				case WorkflowTriggerEventType.RecordSubmissionRejected:
				case WorkflowTriggerEventType.RecordSubmissionFailed:
				case WorkflowTriggerEventType.RecordOverdue:
				case WorkflowTriggerEventType.RecordApproved:
				case WorkflowTriggerEventType.RecordAttachmentAdded:
				case WorkflowTriggerEventType.RecordDisclosureRequested:
				case WorkflowTriggerEventType.RecordDisclosureProduced:
				case WorkflowTriggerEventType.RecordDisclosureReleased:
				case WorkflowTriggerEventType.RecordDisclosureClosed:
				case WorkflowTriggerEventType.RecordLegalHoldPlaced:
				case WorkflowTriggerEventType.RecordLegalHoldReleased:
				case WorkflowTriggerEventType.RecordEvidenceCaptured:
				case WorkflowTriggerEventType.RecordPurged:
				case WorkflowTriggerEventType.RecordExportScheduled:
				case WorkflowTriggerEventType.RecordInspectionCompleted:
				case WorkflowTriggerEventType.RecordViolationOverdue:
				case WorkflowTriggerEventType.RecordPermitExpiring:
				case WorkflowTriggerEventType.RecordDefinitionPublished:
				case WorkflowTriggerEventType.RecordDefinitionRetired:
					AddRecordsSamples(obj, eventType);
					break;
			}
		}

		/// <summary>
		/// Inventory previews use the same variable mapping and permanently withheld content as dispatched events.
		/// </summary>
		/// <summary>
		/// The sample schedule's next occurrence: 13:00 tomorrow (one of its "08:00,13:00,19:00" times) in the sample department's time
		/// zone, as UTC, the way a live event reports it.
		/// </summary>
		public static DateTime SampleOccurrenceUtc()
		{
			var department = new Department { TimeZone = "Eastern Standard Time" };
			var localTomorrow = RecurringCallRecurrence.ToLocal(DateTime.UtcNow, department).Date.AddDays(1);
			return RecurringCallRecurrence.ToUtc(localTomorrow.AddHours(13), department);
		}

		private static void AddInventorySamples(ScriptObject obj, WorkflowTriggerEventType eventType)
		{
			const string transactionId = "11111111-1111-1111-1111-111111111111";
			const string itemId = "22222222-2222-2222-2222-222222222222";
			const string assetId = "33333333-3333-3333-3333-333333333333";
			const string lotId = "44444444-4444-4444-4444-444444444444";
			const string transferId = "55555555-5555-5555-5555-555555555555";
			const string issuanceId = "66666666-6666-6666-6666-666666666666";
			const string sourceId = "77777777-7777-7777-7777-777777777777";
			const string destinationId = "88888888-8888-8888-8888-888888888888";
			var occurred = new DateTime(2026, 9, 9, 8, 0, 0, DateTimeKind.Utc);
			var serialized = eventType is WorkflowTriggerEventType.InventoryIssued or WorkflowTriggerEventType.InventoryReturned or WorkflowTriggerEventType.InventoryAssetStatusChanged;
			var statusChange = eventType == WorkflowTriggerEventType.InventoryAssetStatusChanged;
			var recordUsage = eventType == WorkflowTriggerEventType.InventoryAdjusted;
			var transactionType = eventType switch
			{
				WorkflowTriggerEventType.InventoryTransferCompleted => InventoryTransactionType.Transfer,
				WorkflowTriggerEventType.InventoryIssued => InventoryTransactionType.Issue,
				WorkflowTriggerEventType.InventoryReturned => InventoryTransactionType.Return,
				WorkflowTriggerEventType.InventoryAssetStatusChanged => InventoryTransactionType.StatusChange,
				WorkflowTriggerEventType.ControlledSubstanceRecorded or WorkflowTriggerEventType.InventoryAdjusted => InventoryTransactionType.Consume,
				_ => InventoryTransactionType.Adjust
			};
			var referenceType = eventType switch
			{
				WorkflowTriggerEventType.InventoryTransferCompleted => InventoryReferenceType.Transfer,
				WorkflowTriggerEventType.InventoryIssued => InventoryReferenceType.Deployment,
				WorkflowTriggerEventType.InventoryReturned => InventoryReferenceType.Issuance,
				WorkflowTriggerEventType.InventoryAssetStatusChanged => InventoryReferenceType.WorkOrder,
				WorkflowTriggerEventType.ControlledSubstanceRecorded or WorkflowTriggerEventType.InventoryAdjusted => InventoryReferenceType.RmsRecord,
				_ => InventoryReferenceType.None
			};
			var quantity = statusChange ? 0m : serialized ? 1m : 2m;
			var payload = new Dictionary<string, object>
			{
				["TransactionId"] = transactionId, ["ItemId"] = itemId, ["AssetId"] = serialized ? assetId : null, ["LotId"] = serialized ? null : lotId,
				["UsageId"] = recordUsage ? "cccccccc-cccc-cccc-cccc-cccccccccccc" : null,
				["UsageType"] = recordUsage ? (int?)InventoryUsageType.Used : null,
				["TransferId"] = eventType == WorkflowTriggerEventType.InventoryTransferCompleted ? transferId : null,
				["IssuanceId"] = eventType is WorkflowTriggerEventType.InventoryIssued or WorkflowTriggerEventType.InventoryReturned ? issuanceId : null,
				["TransactionType"] = (int)transactionType, ["Quantity"] = quantity, ["FromLocationId"] = sourceId,
				["ToLocationId"] = statusChange ? sourceId : transactionType is InventoryTransactionType.Transfer or InventoryTransactionType.Issue or InventoryTransactionType.Return ? destinationId : null,
				["FromQuantityBefore"] = serialized ? null : (decimal?)14m, ["FromQuantityAfter"] = serialized ? null : (decimal?)(14m - quantity),
				["ToQuantityBefore"] = transactionType == InventoryTransactionType.Transfer ? (decimal?)3m : null,
				["ToQuantityAfter"] = transactionType == InventoryTransactionType.Transfer ? (decimal?)(3m + quantity) : null,
				["OldStatus"] = !serialized ? null : (int?)(eventType == WorkflowTriggerEventType.InventoryReturned ? InventoryAssetStatus.Issued : InventoryAssetStatus.InService),
				["NewStatus"] = !serialized ? null : (int?)(eventType == WorkflowTriggerEventType.InventoryIssued ? InventoryAssetStatus.Issued : statusChange ? InventoryAssetStatus.OutForRepair : InventoryAssetStatus.InService),
				["ReferenceType"] = (int)referenceType,
				["ReferenceId"] = referenceType switch { InventoryReferenceType.None => null, InventoryReferenceType.Transfer => transferId, InventoryReferenceType.Issuance => issuanceId, InventoryReferenceType.WorkOrder => "123", _ => "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb" },
				["ReversesTransactionId"] = null, ["OccurredOn"] = occurred, ["ItemName"] = ProtectedDataEnvelope.RedactionValue
			};
			if (eventType == WorkflowTriggerEventType.InventoryPurchaseOrderReceived)
				payload = new Dictionary<string, object> { ["PurchaseOrderId"] = "dddddddd-dddd-dddd-dddd-dddddddddddd", ["VendorId"] = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
					["ReceiptId"] = "ffffffff-ffff-ffff-ffff-ffffffffffff", ["PurchaseOrderStatus"] = 2, ["LineCount"] = 2, ["CurrencyCode"] = "USD", ["OccurredOn"] = occurred, ["ItemName"] = ProtectedDataEnvelope.RedactionValue };
			if (eventType == WorkflowTriggerEventType.InventoryCountCompleted)
				payload = new Dictionary<string, object> { ["CountId"] = "dddddddd-dddd-dddd-dddd-dddddddddddd", ["LocationId"] = sourceId,
					["LineCount"] = 12, ["VarianceLineCount"] = 2, ["VarianceValue"] = ProtectedDataEnvelope.RedactionValue, ["OccurredOn"] = occurred };
			if (eventType is WorkflowTriggerEventType.InventoryLowStock or WorkflowTriggerEventType.InventoryExpiring or WorkflowTriggerEventType.InventoryReturnOverdue or WorkflowTriggerEventType.InventoryDepartedHolder)
				payload = new Dictionary<string, object> { ["AlertId"] = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee", ["ItemId"] = itemId,
					["AlertType"] = eventType == WorkflowTriggerEventType.InventoryLowStock ? 0 : eventType == WorkflowTriggerEventType.InventoryExpiring ? 1 : eventType == WorkflowTriggerEventType.InventoryDepartedHolder ? 4 : 3,
					["LocationId"] = eventType == WorkflowTriggerEventType.InventoryLowStock ? null : sourceId, ["Quantity"] = 2m,
					["IssuanceId"] = eventType == WorkflowTriggerEventType.InventoryReturnOverdue ? issuanceId : null,
					["DueOn"] = eventType is WorkflowTriggerEventType.InventoryLowStock or WorkflowTriggerEventType.InventoryDepartedHolder ? null : occurred, ["OccurredOn"] = occurred };
			var inventory = new ScriptObject();
			foreach (var pair in InventoryWorkflowPayload.Variables) inventory[pair.Variable] = payload.TryGetValue(pair.Property, out var value) ? value : null;
			if (eventType == WorkflowTriggerEventType.InventoryAdjusted)
			{
				inventory["id"] = transactionId; inventory["type_name"] = ProtectedDataEnvelope.RedactionValue; inventory["type_description"] = ProtectedDataEnvelope.RedactionValue;
				inventory["unit_of_measure"] = string.Empty; inventory["batch"] = ProtectedDataEnvelope.RedactionValue; inventory["note"] = ProtectedDataEnvelope.RedactionValue;
				inventory["location"] = sourceId; inventory["amount"] = 12m; inventory["previous_amount"] = 14m; inventory["timestamp"] = occurred; inventory["group_id"] = 0;
			}
			obj["inventory"] = inventory;
			obj["event"] = new ScriptObject
			{
				["id"] = "99999999-9999-9999-9999-999999999999", ["name"] = eventType.ToString(), ["schema_version"] = 1, ["occurred_on"] = occurred,
				["correlation_id"] = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", ["causation_id"] = string.Empty, ["sequence"] = 1L, ["is_replay"] = false, ["origin_client"] = "Web"
			};
			obj["protection"] = new ScriptObject { ["is_redacted"] = true, ["redacted_fields"] = new ScriptArray { "ItemName", "Note", "SerialNumber", "WitnessUserId", "VarianceValue" }, ["catalog_version"] = InventoryWorkflowPayload.CatalogVersion };
		}

		/// <summary>Records snapshots match the event, record and change catalogs; state pairs follow the trigger.</summary>
		private static void AddRecordsSamples(ScriptObject obj, WorkflowTriggerEventType eventType)
		{
			var previousState = "Draft";
			var currentState = "Draft";
			var reasonCode = "";
			var recordNumber = "";
			var revisionNumber = 0;
			string revisionId = null;
			string priorRevisionId = null;
			DateTime? finalizedOn = null;

			switch (eventType)
			{
				case WorkflowTriggerEventType.RecordSubmittedForReview:
					currentState = "ReadyForReview";
					break;
				case WorkflowTriggerEventType.RecordReturnedForCorrection:
					previousState = "ReadyForReview";
					currentState = "Returned";
					reasonCode = "incomplete";
					break;
				case WorkflowTriggerEventType.RecordFinalized:
					currentState = "Finalized";
					recordNumber = "TRN-2026-0042";
					revisionNumber = 1;
					revisionId = "0f3c1d2e-5b6a-4c7d-8e9f-0a1b2c3d4e5f";
					finalizedOn = DateTime.Now;
					break;
				case WorkflowTriggerEventType.RecordAmended:
					previousState = "Finalized";
					currentState = "Amended";
					recordNumber = "TRN-2026-0042";
					revisionNumber = 2;
					priorRevisionId = "0f3c1d2e-5b6a-4c7d-8e9f-0a1b2c3d4e5f";
					revisionId = "1a2b3c4d-6e7f-4a8b-9c0d-1e2f3a4b5c6d";
					reasonCode = "correction";
					finalizedOn = DateTime.Now.AddDays(-1);
					break;
				case WorkflowTriggerEventType.RecordVoided:
					previousState = "Finalized";
					currentState = "Voided";
					recordNumber = "TRN-2026-0042";
					revisionNumber = 2;
					priorRevisionId = "0f3c1d2e-5b6a-4c7d-8e9f-0a1b2c3d4e5f";
					revisionId = "2b3c4d5e-7f8a-4b9c-0d1e-2f3a4b5c6d7e";
					reasonCode = "duplicate";
					finalizedOn = DateTime.Now.AddDays(-1);
					break;
				case WorkflowTriggerEventType.RecordCancelled:
					currentState = "Cancelled";
					break;
				case WorkflowTriggerEventType.RecordApproved:
					previousState = "ReadyForReview";
					currentState = "Approved";
					break;
				case WorkflowTriggerEventType.RecordAttachmentAdded:
				case WorkflowTriggerEventType.RecordEvidenceCaptured:
				case WorkflowTriggerEventType.RecordLegalHoldPlaced:
				case WorkflowTriggerEventType.RecordLegalHoldReleased:
					recordNumber = "TRN-2026-0042";
					revisionNumber = 1;
					revisionId = "0f3c1d2e-5b6a-4c7d-8e9f-0a1b2c3d4e5f";
					currentState = "Finalized";
					previousState = "Finalized";
					finalizedOn = DateTime.Now.AddDays(-1);
					break;
				case WorkflowTriggerEventType.RecordPurged:
					previousState = "Finalized";
					currentState = "Purged";
					break;
			}

			var e = new ScriptObject();
			e["id"] = "5f1c0f0e-9a2b-4c3d-8e4f-6a7b8c9d0e1f";
			e["name"] = eventType.ToString();
			e["schema_version"] = 1;
			e["occurred_on"] = DateTime.Now;
			e["correlation_id"] = "9d8c7b6a-5f4e-4d3c-b2a1-0f9e8d7c6b5a";
			e["causation_id"] = "";
			e["sequence"] = revisionNumber + 1;
			e["is_replay"] = false;
			e["origin_client"] = "Web";
			obj["event"] = e;

			var r = new ScriptObject();
			r["id"] = "9d8c7b6a-5f4e-4d3c-b2a1-0f9e8d7c6b5a";
			r["kind"] = "Operational";
			r["record_number"] = recordNumber;
			r["draft_reference"] = "D-7Q2MX";
			r["definition_key"] = "system.training";
			r["definition_version"] = 1;
			r["type_key"] = "Training";
			r["state"] = currentState;
			r["lifecycle_preset"] = "QuickEntry";
			r["department_id"] = 1;
			r["station_group_id"] = 12;
			r["call_id"] = 1001;
			r["external_id"] = "";
			r["author_user_id"] = "00000000-0000-0000-0000-000000000001";
			r["owner_user_id"] = "00000000-0000-0000-0000-000000000001";
			r["started_on"] = DateTime.Now.AddHours(-3);
			r["ended_on"] = DateTime.Now.AddHours(-1);
			r["created_on"] = DateTime.Now.AddHours(-1);
			r["finalized_on"] = finalizedOn;
			r["revision_id"] = revisionId ?? "";
			r["revision_number"] = revisionNumber;
			r["checksum"] = revisionId == null ? "" : "3a7bd3e2360a3d29eea436fcfb7e44c735d117c42d1c1835420b6b9942dd4f1b";
			r["summary"] = "Pump Operations — Hose evolutions";
			r["url"] = "https://resgrid.local/User/Records/Details/9d8c7b6a-5f4e-4d3c-b2a1-0f9e8d7c6b5a";
			obj["record"] = r;

			var c = new ScriptObject();
			c["previous_state"] = previousState;
			c["current_state"] = currentState;
			c["prior_revision_id"] = priorRevisionId ?? "";
			c["current_revision_id"] = revisionId ?? "";
			c["reason_code"] = reasonCode;
			if (eventType == WorkflowTriggerEventType.RecordCancelled)
				c["number_disposition"] = "none";
			obj["record_change"] = c;

			if (eventType >= WorkflowTriggerEventType.RecordSubmissionQueued && eventType <= WorkflowTriggerEventType.RecordSubmissionFailed)
			{
				r["kind"] = "IncidentReport";
				r["incident_number"] = "2026-000123";
				r["neris_incident_id"] = eventType == WorkflowTriggerEventType.RecordSubmissionQueued ? "" : "FD24027000I2026000123";
				var s = new ScriptObject();
				s["id"] = "7c1e2a9b-3d4f-4e5a-8b6c-1d2e3f4a5b6c";
				s["destination"] = "NERIS";
				s["destination_version"] = "1.4.78";
				s["state"] = eventType == WorkflowTriggerEventType.RecordSubmissionQueued ? "Queued" : eventType == WorkflowTriggerEventType.RecordSubmissionAccepted ? "Accepted" : eventType == WorkflowTriggerEventType.RecordSubmissionRejected ? "Rejected" : "Failed";
				s["external_id"] = eventType == WorkflowTriggerEventType.RecordSubmissionQueued ? "" : "FD24027000I2026000123";
				s["external_status"] = eventType == WorkflowTriggerEventType.RecordSubmissionAccepted ? "APPROVED" : eventType == WorkflowTriggerEventType.RecordSubmissionRejected ? "REJECTED" : "";
				s["attempts"] = eventType == WorkflowTriggerEventType.RecordSubmissionFailed ? 5 : 1;
				s["max_attempts"] = 5;
				s["error_summary"] = eventType == WorkflowTriggerEventType.RecordSubmissionRejected ? "dispatch.call_answered (missing)" : eventType == WorkflowTriggerEventType.RecordSubmissionFailed ? "Delivery exhausted its retries: NERIS returned 503." : "";
				s["queued_on"] = DateTime.Now.AddMinutes(-30);
				s["sent_on"] = DateTime.Now.AddMinutes(-1);
				s["completed_on"] = eventType == WorkflowTriggerEventType.RecordSubmissionQueued ? (DateTime?)null : DateTime.Now;
				obj["submission"] = s;
			}

			if (eventType == WorkflowTriggerEventType.RecordOverdue)
			{
				r["kind"] = "Operational";
				var o = new ScriptObject();
				o["type"] = "Review";
				o["due_on"] = DateTime.Now.AddHours(-30);
				o["overdue_hours"] = 30;
				o["responsible_user_id"] = "00000000-0000-0000-0000-000000000000";
				o["overdue_count"] = 1;
				obj["obligation"] = o;
			}

			var protection = new ScriptObject();
			protection["is_protected"] = false;
			protection["is_redacted"] = false;
			protection["redacted_fields"] = new ScriptArray();
			protection["protected_catalog_version"] = 0;
			obj["protection"] = protection;

			// definition.* and fields.* (RMS-1B): shown for every Records trigger so a department-definition template previews.
			var isDefinitionTrigger = eventType == WorkflowTriggerEventType.RecordDefinitionPublished || eventType == WorkflowTriggerEventType.RecordDefinitionRetired;
			var definition = new ScriptObject();
			definition["id"] = "2b3c4d5e-6f70-4a81-9b92-a3b4c5d6e7f8";
			definition["key"] = "security-patrol";
			definition["name"] = "Security Patrol Log";
			definition["category"] = "Security";
			definition["owner"] = "Department";
			definition["version"] = 2;
			definition["previous_version"] = eventType == WorkflowTriggerEventType.RecordDefinitionPublished ? 1 : (int?)null;
			definition["state"] = eventType == WorkflowTriggerEventType.RecordDefinitionRetired ? "Retired" : "Published";
			definition["lifecycle_preset"] = "QuickEntry";
			definition["template_key"] = "template.security-patrol";
			definition["jurisdiction_profile_key"] = "us";
			definition["minimum_client_capability"] = "records.v1b";
			definition["schema_checksum"] = "9f2c1e0d8b7a6f5e4d3c2b1a0f9e8d7c6b5a4f3e2d1c0b9a8f7e6d5c4b3a2f1e";
			definition["published_on"] = DateTime.Now.AddDays(-7);
			definition["retired"] = eventType == WorkflowTriggerEventType.RecordDefinitionRetired;
			definition["reason"] = eventType == WorkflowTriggerEventType.RecordDefinitionRetired ? "Replaced by security-patrol-v2" : "";
			definition["exposed_field_keys"] = new ScriptArray { "client_site", "officer", "exception_reported" };
			definition["section_keys"] = new ScriptArray { "assignment", "checkpoints", "observations", "exceptions", "handoff" };
			obj["definition"] = definition;
			if (!isDefinitionTrigger)
			{
				var fields = new ScriptObject();
				fields["client_site"] = "Harbor Logistics — Pier 4";
				fields["officer"] = "J. Alvarez";
				fields["exception_reported"] = true;
				var checkpoint = new ScriptObject();
				checkpoint["checkpoint"] = "Gate B";
				checkpoint["status"] = "Exception";
				fields["checkpoints"] = new ScriptArray { checkpoint };
				fields["checkpoints_count"] = 1;
				obj["fields"] = fields;
			}

			if (eventType == WorkflowTriggerEventType.RecordApproved)
			{
				var approval = new ScriptObject();
				approval["reviewer_user_id"] = "00000000-0000-0000-0000-000000000002";
				approval["approver_user_id"] = "00000000-0000-0000-0000-000000000002";
				approval["approved_on"] = DateTime.Now;
				approval["submitted_for_review_on"] = DateTime.Now.AddHours(-5);
				approval["review_due_on"] = DateTime.Now.AddHours(43);
				approval["return_count"] = 0;
				obj["review"] = approval;
			}

			if (eventType == WorkflowTriggerEventType.RecordAttachmentAdded)
			{
				var a = new ScriptObject();
				a["id"] = "4e5f6a7b-8c9d-4e0f-a1b2-c3d4e5f6a7b8";
				a["content_type"] = "application/pdf";
				a["byte_size"] = 184320;
				a["checksum"] = "9b74c9897bac770ffc029102a200c5de7cbb3d8bd2e6f9a5c14f1f2f8a1d0c11";
				a["classification"] = "Unrestricted";
				a["scan_state"] = "Clean";
				a["uploaded_by_user_id"] = "00000000-0000-0000-0000-000000000001";
				a["uploaded_on"] = DateTime.Now;
				a["count"] = 2;
				obj["attachment"] = a;
			}

			if (eventType >= WorkflowTriggerEventType.RecordDisclosureRequested && eventType <= WorkflowTriggerEventType.RecordDisclosureClosed)
			{
				r["kind"] = "Disclosure";
				var produced = eventType != WorkflowTriggerEventType.RecordDisclosureRequested;
				var d = new ScriptObject();
				d["request_id"] = "6d7e8f9a-0b1c-4d2e-8f3a-4b5c6d7e8f9a";
				d["request_number"] = "PRR-2026-0007";
				d["state"] = eventType == WorkflowTriggerEventType.RecordDisclosureRequested ? "Received" : eventType == WorkflowTriggerEventType.RecordDisclosureProduced ? "Produced" : eventType == WorkflowTriggerEventType.RecordDisclosureReleased ? "Released" : "Closed";
				d["received_on"] = DateTime.Now.AddDays(-6);
				d["statutory_due_on"] = DateTime.Now.AddDays(4);
				d["jurisdiction_profile"] = "State public records act";
				d["redaction_profile"] = "Standard";
				d["assigned_to_user_id"] = "00000000-0000-0000-0000-000000000003";
				d["closed_on"] = eventType == WorkflowTriggerEventType.RecordDisclosureClosed || eventType == WorkflowTriggerEventType.RecordDisclosureReleased ? DateTime.Now : (DateTime?)null;
				d["disposition"] = eventType == WorkflowTriggerEventType.RecordDisclosureClosed ? "Withdrawn" : eventType == WorkflowTriggerEventType.RecordDisclosureReleased ? "Released" : "";
				d["production_id"] = produced ? "7e8f9a0b-1c2d-4e3f-9a4b-5c6d7e8f9a0b" : "";
				d["production_number"] = produced ? 1 : (int?)null;
				d["record_count"] = produced ? 3 : (int?)null;
				d["withheld_field_count"] = produced ? 4 : (int?)null;
				d["checksum"] = produced ? "2c26b46b68ffc68ff99b453c1d30413413422d706483bfa0f98a5e886266e7ae" : "";
				d["byte_size"] = produced ? 512000 : (int?)null;
				d["released_on"] = eventType == WorkflowTriggerEventType.RecordDisclosureReleased ? DateTime.Now : (DateTime?)null;
				d["released_by_user_id"] = eventType == WorkflowTriggerEventType.RecordDisclosureReleased ? "00000000-0000-0000-0000-000000000003" : "";
				d["delivery_method"] = eventType == WorkflowTriggerEventType.RecordDisclosureReleased ? "Secure email" : "";
				obj["disclosure"] = d;
			}

			if (eventType == WorkflowTriggerEventType.RecordLegalHoldPlaced || eventType == WorkflowTriggerEventType.RecordLegalHoldReleased)
			{
				r["kind"] = "Operational";
				var released = eventType == WorkflowTriggerEventType.RecordLegalHoldReleased;
				var h = new ScriptObject();
				h["id"] = "8f9a0b1c-2d3e-4f4a-8b5c-6d7e8f9a0b1c";
				h["record_id"] = "9d8c7b6a-5f4e-4d3c-b2a1-0f9e8d7c6b5a";
				h["definition_key"] = "";
				h["period_start"] = (DateTime?)null;
				h["period_end"] = (DateTime?)null;
				h["reason"] = "Litigation";
				h["placed_by_user_id"] = "00000000-0000-0000-0000-000000000003";
				h["placed_on"] = DateTime.Now.AddDays(released ? -30 : 0);
				h["released_by_user_id"] = released ? "00000000-0000-0000-0000-000000000003" : "";
				h["released_on"] = released ? DateTime.Now : (DateTime?)null;
				h["is_released"] = released;
				obj["legal_hold"] = h;
			}

			if (eventType == WorkflowTriggerEventType.RecordEvidenceCaptured)
			{
				r["kind"] = "Operational";
				var ev = new ScriptObject();
				ev["id"] = "0b1c2d3e-4f5a-4b6c-8d7e-8f9a0b1c2d3e";
				ev["record_id"] = "9d8c7b6a-5f4e-4d3c-b2a1-0f9e8d7c6b5a";
				ev["record_kind"] = "Operational";
				ev["kind"] = "RunCardActivation";
				ev["source_subsystem"] = "Dispatch";
				ev["source_entity_type"] = "RunCardActivation";
				ev["source_entity_id"] = "4471";
				ev["classification"] = "Unrestricted";
				ev["checksum"] = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
				ev["byte_size"] = 2048;
				ev["source_item_count"] = 3;
				ev["coverage_start"] = DateTime.Now.AddHours(-3);
				ev["coverage_end"] = DateTime.Now.AddHours(-1);
				ev["captured_by_user_id"] = "00000000-0000-0000-0000-000000000001";
				ev["captured_on"] = DateTime.Now;
				obj["evidence"] = ev;
			}

			if (eventType == WorkflowTriggerEventType.RecordPurged)
			{
				r["kind"] = "Operational";
				var p = new ScriptObject();
				p["purged_on"] = DateTime.Now;
				p["attachments_purged"] = 2;
				p["search_erasure_pending"] = true;
				p["reason"] = "Retention period elapsed (7 years)";
				obj["purge"] = p;
			}

			if (eventType == WorkflowTriggerEventType.RecordExportScheduled)
			{
				r["kind"] = "Export";
				var x = new ScriptObject();
				x["run_id"] = "1c2d3e4f-5a6b-4c7d-8e9f-0a1b2c3d4e5f";
				x["template_id"] = "2d3e4f5a-6b7c-4d8e-9f0a-1b2c3d4e5f6a";
				x["template_key"] = "state-monthly-runs";
				x["template_name"] = "State monthly run report";
				x["format"] = "Csv";
				x["scope"] = "Window";
				x["window_start"] = DateTime.Now.AddMonths(-1);
				x["window_end"] = DateTime.Now;
				x["record_count"] = 127;
				x["file_name"] = "state-monthly-runs-20260901-0600.csv";
				x["content_type"] = "text/csv";
				x["byte_size"] = 48213;
				x["checksum"] = "a7ffc6f8bf1ed76651c14756a061d662f580ff4de43b49fa82d80a4b80f8434a";
				x["redacted"] = false;
				x["generated_on"] = DateTime.Now;
				x["expires_on"] = DateTime.Now.AddDays(30);
				obj["export"] = x;
			}

			if (eventType == WorkflowTriggerEventType.RecordInspectionCompleted)
			{
				r["kind"] = "Prevention";
				var i = new ScriptObject();
				i["id"] = "3e4f5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b7";
				i["number"] = "INSP-2026-0031";
				i["occupancy_id"] = "4f5a6b7c-8d9e-4f0a-b1c2-d3e4f5a6b7c8";
				i["occupancy_number"] = "OCC-2026-0012";
				i["occupancy_name"] = "Riverside Assisted Living";
				i["program_id"] = "5a6b7c8d-9e0f-4a1b-c2d3-e4f5a6b7c8d9";
				i["program_name"] = "Annual life-safety inspection";
				i["state"] = "ReinspectionRequired";
				i["result"] = "Fail";
				i["scheduled_on"] = DateTime.Now.AddDays(-3);
				i["completed_on"] = DateTime.Now;
				i["inspector_user_id"] = "00000000-0000-0000-0000-000000000003";
				i["violation_count"] = 2;
				i["critical_violation_count"] = 1;
				i["is_reinspection"] = false;
				obj["inspection"] = i;
			}

			if (eventType == WorkflowTriggerEventType.RecordViolationOverdue)
			{
				r["kind"] = "Prevention";
				var v = new ScriptObject();
				v["id"] = "6b7c8d9e-0f1a-4b2c-d3e4-f5a6b7c8d9e0";
				v["inspection_id"] = "3e4f5a6b-7c8d-4e9f-a0b1-c2d3e4f5a6b7";
				v["occupancy_id"] = "4f5a6b7c-8d9e-4f0a-b1c2-d3e4f5a6b7c8";
				v["occupancy_number"] = "OCC-2026-0012";
				v["occupancy_name"] = "Riverside Assisted Living";
				v["code_set_id"] = "7c8d9e0f-1a2b-4c3d-e4f5-a6b7c8d9e0f1";
				v["code_section_id"] = "8d9e0f1a-2b3c-4d4e-f5a6-b7c8d9e0f1a2";
				v["code_section_number"] = "IFC 1031.2";
				v["severity"] = "Serious";
				v["state"] = "Open";
				v["due_on"] = DateTime.Now.AddDays(-4);
				v["days_overdue"] = 4;
				obj["violation"] = v;
			}

			if (eventType == WorkflowTriggerEventType.RecordPermitExpiring)
			{
				r["kind"] = "Prevention";
				var p = new ScriptObject();
				p["id"] = "9e0f1a2b-3c4d-4e5f-a6b7-c8d9e0f1a2b3";
				p["number"] = "PRM-2026-0107";
				p["type_id"] = "0f1a2b3c-4d5e-4f6a-b7c8-d9e0f1a2b3c4";
				p["type_name"] = "Hot work";
				p["type_code"] = "HW";
				p["occupancy_id"] = "4f5a6b7c-8d9e-4f0a-b1c2-d3e4f5a6b7c8";
				p["occupancy_number"] = "OCC-2026-0012";
				p["occupancy_name"] = "Riverside Assisted Living";
				p["state"] = "Issued";
				p["issued_on"] = DateTime.Now.AddDays(-335);
				p["effective_on"] = DateTime.Now.AddDays(-335);
				p["expires_on"] = DateTime.Now.AddDays(30);
				p["days_until_expiry"] = 30;
				p["fee_paid"] = true;
				obj["permit"] = p;
			}

			if (eventType == WorkflowTriggerEventType.RecordSubmittedForReview || eventType == WorkflowTriggerEventType.RecordReturnedForCorrection)
			{
				var returned = eventType == WorkflowTriggerEventType.RecordReturnedForCorrection;
				var review = new ScriptObject();
				review["reviewer_user_id"] = returned ? "00000000-0000-0000-0000-000000000002" : "";
				review["submitted_for_review_on"] = DateTime.Now.AddHours(-2);
				review["review_due_on"] = DateTime.Now.AddHours(46);
				review["returned_on"] = returned ? DateTime.Now : (DateTime?)null;
				review["return_count"] = returned ? 1 : 0;
				review["reason_code"] = returned ? "incomplete" : "";
				review["reason_text"] = returned ? "Unit times are missing for Engine 1." : "";
				obj["review"] = review;
			}
		}
	}
}
