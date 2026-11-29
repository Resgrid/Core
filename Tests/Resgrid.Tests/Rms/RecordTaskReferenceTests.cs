using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Services.Records;
using static Resgrid.Tests.Rms.RmsDefinitionHarness;

namespace Resgrid.Tests.Rms
{
	/// <summary>
	/// Workforce Pro SM10b: RmsFieldType.TaskReference (25). The cell holds a task id validated against the department through the Tasks seam, stores
	/// the task's number, and search and snapshots print that number. The corrective-action templates carry the field (free content).
	/// </summary>
	[TestFixture]
	public class RecordTaskReferenceTests
	{
		private RmsDefinitionHarness _h;
		private Mock<IRecordTaskReferenceSource> _tasks;

		[SetUp]
		public void SetUp()
		{
			_h = new RmsDefinitionHarness();
			_tasks = new Mock<IRecordTaskReferenceSource>();
			_tasks.Setup(t => t.TaskNumberAsync(Dept, "task-1", It.IsAny<CancellationToken>())).ReturnsAsync("TSK-2026-000014");
		}

		private RecordTypedValuesService Typed(bool withSource = true) => new RecordTypedValuesService(_h.Defs.ValuesRepo.Object, _h.Defs.GroupsRepo.Object, _h.Store.AttachmentsRepo.Object,
			_h.Departments.Object, _h.Units.Object, _h.Groups.Object, _h.Contacts.Object, _h.Calls.Object, _h.Inventory.Object, _h.Protection, null,
			withSource ? new Lazy<IRecordTaskReferenceSource>(() => _tasks.Object) : null);

		private static RecordDefinitionSchema ActionsSchema() => Schema(Rows("actions", "Corrective actions", null, 10,
			Field("action", RmsFieldType.ShortText, configure: f => f.Searchable = true), Field("task", RmsFieldType.TaskReference, configure: f => f.Searchable = true)));

		[Test]
		public void The_value_is_pinned_and_free()
		{
			((int)RmsFieldType.TaskReference).Should().Be(25, "24 is ChecklistWorkOrderReference, 26 ActivityDigest");
		}

		[Test]
		public async Task A_task_of_the_department_is_stored_with_its_number_and_prints_it()
		{
			var version = DetachedVersion("ca", ActionsSchema());
			var inputs = new List<RecordValueInput> { Value("actions", "action", "Replace the guard", "r1"), Reference("actions", "task", "task-1", rowKey: "r1") };
			var typed = Typed();
			(await typed.ValidateAsync(Dept, version, inputs, false)).IsValid.Should().BeTrue();

			var saved = await typed.SaveDraftValuesAsync(Dept, Author, "rec-1", version, inputs);
			var cell = saved.Section("actions").Rows.Single().Cell("task");
			cell.ReferenceType.Should().Be("task");
			cell.ReferenceId.Should().Be("task-1");
			cell.Display.Should().Be("TSK-2026-000014");
			typed.ToSearchText(version.Schema, saved).Should().Contain("TSK-2026-000014");
			typed.ToSnapshot(version.Schema, saved)["Corrective actions"].Should().BeAssignableTo<IEnumerable<Dictionary<string, object>>>()
				.Which.Single()["Task"].Should().Be("TSK-2026-000014", "the PDF and revision print the task number");
		}

		[Test]
		public async Task Another_departments_task_or_an_unknown_id_is_refused()
		{
			var version = DetachedVersion("ca", ActionsSchema());
			var validation = await Typed().ValidateAsync(Dept, version, new List<RecordValueInput> { Reference("actions", "task", "task-of-dept-8", rowKey: "r1") }, false);
			validation.IsValid.Should().BeFalse();
			validation.Issues.Should().Contain(i => i.Code == "unknown_task");
			_tasks.Verify(t => t.TaskNumberAsync(Dept, "task-of-dept-8", It.IsAny<CancellationToken>()), Times.Once, "validated against the record's own department");

			(await Typed(withSource: false).ValidateAsync(Dept, version, new List<RecordValueInput> { Reference("actions", "task", "task-1", rowKey: "r1") }, false))
				.Issues.Should().Contain(i => i.Code == "unknown_task", "without the Tasks module no task id is accepted");
			(await Typed().ValidateAsync(Dept, version, new List<RecordValueInput> { Reference("actions", "task", new string('x', 65), rowKey: "r1") }, false))
				.Issues.Should().Contain(i => i.Code == "bad_reference");
		}

		[TestCase("pack.industrial.incident-near-miss", "actions")]
		[TestCase("pack.exercise.aar-improvement-plan", "corrective_actions")]
		[TestCase("pack.incident-support.corrective-action", "action")]
		public void The_corrective_action_templates_carry_a_task_reference(string templateKey, string sectionKey)
		{
			var template = RecordTemplateCatalog.FindAny(templateKey);
			template.Should().NotBeNull(templateKey);
			var field = template.Schema.FindSection(sectionKey).Fields.Single(f => f.Type == RmsFieldType.TaskReference);
			field.Key.Should().Be("task");
			field.Classification.Should().Be(RmsFieldClassification.Standard);
			field.Searchable.Should().BeTrue("search prints the task number");
			field.RequiredToFinalize.Should().BeFalse("the cell stays empty without Workforce Pro");
		}
	}
}
