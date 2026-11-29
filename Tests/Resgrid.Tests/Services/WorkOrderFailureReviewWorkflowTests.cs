using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.WorkOrders;
using Resgrid.Services;
using Scriban.Runtime;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Industrial ERT G12i: trigger 298 (WorkOrderFailureReviewResolved) carries the failure, its check and the outcome to Workflows, and the
	/// work-order context builds links from the GUID identifiers the routing whitelist emits.
	/// </summary>
	[TestFixture]
	public class WorkOrderFailureReviewWorkflowTests
	{
		private const string Intent = "6b0a3f1e-2c4d-4e5f-8a9b-0c1d2e3f4a5b";
		private const string Completion = "1f2e3d4c-5b6a-4978-8a1b-2c3d4e5f6a7b";
		private const string Item = "9a8b7c6d-5e4f-4321-8fed-cba987654321";
		private const string Order = "0c3a5b7d-9e1f-4a2b-8c4d-6e8f0a1b2c3d";

		private static JObject Payload(string workOrderId, FailureReviewResolution resolution) => JObject.FromObject(new
		{
			WorkOrderId = workOrderId, FailureIntentId = Intent, CompletionId = Completion, ItemId = Item, Resolution = (int)resolution,
			RecordedOn = new DateTime(2026, 10, 24, 23, 48, 2, DateTimeKind.Utc), Priority = 2, TargetUnitId = 1, TargetGroupId = (int?)null, InventoryAssetId = (string)null,
			Note = "Pump panel discharge gauge reads 0 with the pump engaged."
		});

		[Test]
		public void Trigger_298_is_a_readiness_work_order_trigger()
		{
			WorkOrderWorkflowPayload.IsWorkOrder((int)WorkflowTriggerEventType.WorkOrderFailureReviewResolved).Should().BeTrue();
			ChecklistWorkflowPayload.IsChecklist((int)WorkflowTriggerEventType.WorkOrderFailureReviewResolved).Should().BeTrue("readiness history protection and run display cover it");
		}

		[TestCase(FailureReviewResolution.WorkOrderCreated)]
		[TestCase(FailureReviewResolution.Dismissed)]
		public void Routing_keeps_the_failure_facts_and_never_free_text(FailureReviewResolution resolution)
		{
			var order = resolution == FailureReviewResolution.WorkOrderCreated ? Order : null;
			var safe = JObject.Parse(ChecklistWorkflowPayload.Routing(Payload(order, resolution).ToString(), Intent));
			safe["FailureIntentId"]!.Value<string>().Should().Be(Intent);
			safe["CompletionId"]!.Value<string>().Should().Be(Completion);
			safe["ItemId"]!.Value<string>().Should().Be(Item);
			safe["Resolution"]!.Value<int>().Should().Be((int)resolution);
			// Routing writes an ISO 8601 UTC instant; JObject.Parse turns it back into a date token.
			safe["RecordedOn"]!.Value<DateTime>().ToUniversalTime().Should().Be(new DateTime(2026, 10, 24, 23, 48, 2, DateTimeKind.Utc));
			safe["Priority"]!.Value<int>().Should().Be(2);
			safe["TargetUnitId"]!.Value<int>().Should().Be(1);
			if (order == null) safe["WorkOrderId"].Should().BeNull(); else safe["WorkOrderId"]!.Value<string>().Should().Be(Order);
			safe.ToString().Should().NotContain("Pump panel", "notes never cross the Workflow boundary");
		}

		[Test]
		public void Catalog_and_sample_data_describe_the_failure_variables()
		{
			var variables = WorkflowTemplateVariableCatalog.GetVariableCatalog(WorkflowTriggerEventType.WorkOrderFailureReviewResolved);
			foreach (var name in new[] { "work_order.failure_intent_id", "work_order.completion_id", "work_order.item_id", "work_order.recorded_on", "work_order.id" })
				variables.Should().Contain(v => v.Name == name && v.DataType == "string", name);
			variables.Should().Contain(v => v.Name == "work_order.resolution" && v.DataType == "int");
			var sample = (ScriptObject)((ScriptObject)WorkflowSampleDataGenerator.GenerateSampleData(WorkflowTriggerEventType.WorkOrderFailureReviewResolved))["work_order"];
			sample["failure_intent_id"].Should().NotBeNull(); sample["resolution"].Should().Be((int)FailureReviewResolution.WorkOrderCreated);
			// The live resolution event carries no order state, assignment or dues, so the preview gives them no value either.
			foreach (var absent in new[] { "revision", "status", "role_id", "due_on", "response_due_on", "repair_due_on" })
				sample[absent].Should().BeNull(absent);
		}
	}

	namespace WorkflowTemplateContextBuilderTests
	{
		[TestFixture]
		public class when_building_a_work_order_failure_review_context : with_the_context_builder
		{
			private static object Event(object payload) => new { DepartmentId = 1, EventId = Guid.NewGuid().ToString("D"), EventName = "x", AggregateType = "WorkOrderFailureIntent", AggregateId = "6b0a3f1e-2c4d-4e5f-8a9b-0c1d2e3f4a5b", Payload = payload };

			[Test]
			public async Task A_created_work_order_links_to_the_order_and_carries_the_failure()
			{
				var context = await BuildContext(WorkflowTriggerEventType.WorkOrderFailureReviewResolved, Event(new
				{
					WorkOrderId = "0c3a5b7d-9e1f-4a2b-8c4d-6e8f0a1b2c3d", FailureIntentId = "6b0a3f1e-2c4d-4e5f-8a9b-0c1d2e3f4a5b", CompletionId = "1f2e3d4c-5b6a-4978-8a1b-2c3d4e5f6a7b",
					ItemId = "9a8b7c6d-5e4f-4321-8fed-cba987654321", Resolution = 1, RecordedOn = "2026-10-24T23:48:02.0000000Z", Priority = 2, TargetUnitId = 1
				}));
				var order = (ScriptObject)context["work_order"];
				((string)order["url"]).Should().EndWith("/User/WorkOrders/Detail/0c3a5b7d-9e1f-4a2b-8c4d-6e8f0a1b2c3d");
				order["failure_intent_id"].Should().Be("6b0a3f1e-2c4d-4e5f-8a9b-0c1d2e3f4a5b");
				order["completion_id"].Should().Be("1f2e3d4c-5b6a-4978-8a1b-2c3d4e5f6a7b");
				Convert.ToInt32(order["resolution"]).Should().Be(1);
			}

			[Test]
			public async Task A_dismissed_failure_links_to_the_review_queue()
			{
				var context = await BuildContext(WorkflowTriggerEventType.WorkOrderFailureReviewResolved, Event(new
				{
					WorkOrderId = (string)null, FailureIntentId = "6b0a3f1e-2c4d-4e5f-8a9b-0c1d2e3f4a5b", Resolution = 2, Priority = 1
				}));
				((string)((ScriptObject)context["work_order"])["url"]).Should().EndWith("/User/WorkOrders/FailureReview");
			}

			[Test]
			public async Task Any_work_order_event_with_a_guid_id_builds_its_link()
			{
				// Regression: the builder read the routed GUID ids as numbers and threw for every real work-order event.
				var context = await BuildContext(WorkflowTriggerEventType.WorkOrderCreated, Event(new { WorkOrderId = "0c3a5b7d-9e1f-4a2b-8c4d-6e8f0a1b2c3d", Status = 0, Priority = 1 }));
				((string)((ScriptObject)context["work_order"])["url"]).Should().EndWith("/User/WorkOrders/Detail/0c3a5b7d-9e1f-4a2b-8c4d-6e8f0a1b2c3d");
				context = await BuildContext(WorkflowTriggerEventType.WorkOrderRecurrenceChanged, Event(new { RecurrenceId = "2d4f6a8c-0e2a-4c6e-8a0c-2e4a6c8e0a2c", InventoryAssetId = "29b8216e-a127-4687-8ade-e21d2241ad44" }));
				((string)((ScriptObject)context["work_order"])["url"]).Should().EndWith("/User/WorkOrders/Recurrence/2d4f6a8c-0e2a-4c6e-8a0c-2e4a6c8e0a2c");
			}
		}
	}
}
