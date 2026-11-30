using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.Records;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM10b part 2 (shifts plan §11.4): tasks opened by failed checklist items (one per item, licensed only, idempotent, the note sealed),
	/// the Records row source and the TaskReference seam (another department's task refused; the draft title only from an open column), the calendar
	/// layer, recurrence occurrences announced once, verifying a completion signature through the text-id artifact source, and the scheduled report.
	/// </summary>
	public partial class DepartmentTasksServiceTests
	{
		private Mock<IRecordsService> _records;
		private Mock<IRecordsAuthorizationService> _recordsAuthorization;
		private const string CompletionId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
		private const string ItemA = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
		private const string ItemB = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
		private const string RecordId = "rec-9f1";

		private DepartmentTasksService Sm10c()
		{
			_records ??= new Mock<IRecordsService>();
			_recordsAuthorization ??= new Mock<IRecordsAuthorizationService>();
			return new DepartmentTasksService(_rows, _workforcePro.Object, _flags.Object, _permissions.Object, _departments.Object, _groups.Object,
				_roles.Object, _units.Object, _audiences.Object, _profiles.Object, _settings.Object, _communication.Object, _uow.Object, _audit.Object, _events.Object,
				new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object), new Lazy<IRecordWorkAssignmentsService>(() => _recordWork.Object), _clock,
				new Lazy<IWorkOrdersService>(() => _workOrders.Object), new Lazy<IReadinessAccessService>(() => _readiness.Object), new Lazy<ISignatureService>(() => _signatures.Object),
				_scanner.Object, new Lazy<ICallsService>(() => _calls.Object), new Lazy<IAuthorizationService>(() => _authorization.Object),
				new Lazy<IRecordsInspectionsService>(() => _inspections.Object), new Lazy<IRmsViolationsRepository>(() => _violations.Object),
				new Lazy<IRecordsService>(() => _records.Object), new Lazy<IRecordsAuthorizationService>(() => _recordsAuthorization.Object));
		}

		private static DepartmentTaskChecklistFailure Failure(params DepartmentTaskChecklistFailedItem[] items) => new DepartmentTaskChecklistFailure
		{
			DepartmentId = Dept, CompletionId = CompletionId, SubmitterUserId = Member, ChecklistName = "Engine 1 daily check", Items = items.ToList()
		};

		private static DepartmentTaskChecklistFailedItem Failed(string itemId, string name, ChecklistTaskAudience audience = ChecklistTaskAudience.Submitter, string note = null,
			string category = null, string role = null) =>
			new DepartmentTaskChecklistFailedItem { ItemId = itemId, ItemName = name, Audience = (int)audience, Note = note, CategoryId = category, RoleId = role };

		// ---------------------------------------------------------------- failed checklist items

		[Test]
		public async Task Each_failed_item_with_the_option_opens_exactly_one_task_and_a_replay_opens_none()
		{
			var category = await CategoryAsync(c => { c.Name = "Corrective action"; c.DefaultPriority = (int)DepartmentTaskPriorities.High; });
			var failure = Failure(Failed(ItemA, "Pump pressure", note: "Gauge reads 40 psi low", category: category), Failed(ItemB, "Ladder latch", ChecklistTaskAudience.Role, role: RoleId.ToString()));

			(await Sm10c().CreateFromChecklistFailureAsync(failure)).Should().Be(2);
			(await Sm10c().CreateFromChecklistFailureAsync(failure)).Should().Be(0, "a replayed submit or a retried hook opens nothing again");

			var tasks = _rows.Of<DepartmentTask>().OrderBy(t => t.SourceRef).ToList();
			tasks.Should().HaveCount(2);
			var pump = tasks[0];
			pump.SourceKind.Should().Be((int)DepartmentTaskSourceKinds.ChecklistItem);
			pump.SourceRef.Should().Be(CompletionId + ":" + ItemA);
			pump.SourceLabel.Should().Be("Engine 1 daily check — Pump pressure");
			pump.Title.Should().Be("Pump pressure: failed check");
			pump.CategoryId.Should().Be(category); pump.Priority.Should().Be((int)DepartmentTaskPriorities.High);
			pump.DueOn.Should().BeNull("categories carry no default due date");
			pump.AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Person); pump.AudienceId.Should().Be(Member);
			pump.CreatedBy.Should().Be(DepartmentTasksService.SystemUserId);
			pump.Content.Should().Contain("Gauge reads 40 psi low", "the failed answer's note is the private description");
			tasks[1].AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Role); tasks[1].AudienceId.Should().Be(RoleId.ToString());
			tasks[1].Content.Should().BeNull();

			_published.Where(e => e.Change == DepartmentTaskWorkflowChanges.Assigned).Should().HaveCount(2);
			_sent.Select(s => s.User).Should().BeEquivalentTo(new[] { Member2 }, "the role's members are told, never the submitter who just saw it");
		}

		[TestCase(WorkforceProSubscriptionStates.None, true)]
		[TestCase(WorkforceProSubscriptionStates.Active, false)]
		public async Task Nothing_is_opened_or_queued_while_unlicensed_or_with_the_flag_off(WorkforceProSubscriptionStates state, bool flag)
		{
			_access = Access(state, true, Admin, Manager, SeatedMember);
			_tasksFlag = flag;
			(await Sm10c().CreateFromChecklistFailureAsync(Failure(Failed(ItemA, "Pump pressure", note: "low")))).Should().Be(0);
			_rows.All.Should().BeEmpty("no intent is stored for a later activation (no backfill)");

			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Manager, SeatedMember);
			_tasksFlag = true;
			_rows.Of<DepartmentTask>().Should().BeEmpty("activating later opens nothing for the earlier run");
		}

		[Test]
		public async Task The_note_is_sealed_through_ADP_like_any_task_text()
		{
			_write.Setup(w => w.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<DepartmentTask>(), It.IsAny<DepartmentTask>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<DepartmentTask, string> Get, Action<DepartmentTask, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback((int _, DepartmentTask row, DepartmentTask _, string _, IReadOnlyDictionary<string, (Func<DepartmentTask, string> Get, Action<DepartmentTask, string> Set)> fields, Action mark, string _, string _, bool _, CancellationToken _) =>
				{
					foreach (var field in fields.Values) if (!string.IsNullOrEmpty(field.Get(row))) field.Set(row, ProtectedDataEnvelope.Prefix + "sealed");
					mark();
				})
				.ReturnsAsync(ProtectedWriteResult.Allowed(isProtected: true));

			(await Sm10c().CreateFromChecklistFailureAsync(Failure(Failed(ItemA, "Pump pressure", note: "Engineer reported chest pain")))).Should().Be(1);

			var task = _rows.Of<DepartmentTask>().Single();
			task.IsProtected.Should().BeTrue();
			task.Content.Should().StartWith(ProtectedDataEnvelope.Prefix).And.NotContain("chest pain");
			task.Title.Should().Be("Pump pressure: failed check", "the title is the definition's operational item name");
		}

		[Test]
		public async Task A_sealing_failure_is_logged_and_never_reaches_the_submitter()
		{
			WriteReturns<DepartmentTask>(ProtectedWriteResult.Blocked("step_up_required"));
			(await Sm10c().CreateFromChecklistFailureAsync(Failure(Failed(ItemA, "Pump pressure", note: "private")))).Should().Be(0);
			_rows.Of<DepartmentTask>().Should().BeEmpty();
		}

		[Test]
		public async Task The_checklist_assignee_audience_follows_the_schedule_and_falls_back_to_the_submitter()
		{
			var failure = Failure(Failed(ItemA, "Pump pressure", ChecklistTaskAudience.ChecklistAssignee), Failed(ItemB, "Ladder latch", ChecklistTaskAudience.Role, role: "999"));
			failure.AssigneeType = (int)ChecklistAssignmentType.Group; failure.AssigneeId = GroupId.ToString();
			await Sm10c().CreateFromChecklistFailureAsync(failure);

			var byRef = _rows.Of<DepartmentTask>().ToDictionary(t => t.SourceRef);
			byRef[CompletionId + ":" + ItemA].AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Group);
			byRef[CompletionId + ":" + ItemB].AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Person, "a role that no longer exists falls back to the submitter");
			byRef[CompletionId + ":" + ItemB].AudienceId.Should().Be(Member);
		}

		[Test]
		public async Task A_completion_page_lists_the_tasks_its_failed_items_opened()
		{
			await Sm10c().CreateFromChecklistFailureAsync(Failure(Failed(ItemA, "Pump pressure"), Failed(ItemB, "Ladder latch")));
			var refs = new[] { DepartmentTaskRules.ChecklistItemSourceRef(CompletionId, ItemA), DepartmentTaskRules.ChecklistItemSourceRef(CompletionId, ItemB) };

			var linked = await Sm10c().GetLinkedTasksAsync(As(Member), (int)DepartmentTaskSourceKinds.ChecklistItem, refs);
			linked.Offered.Should().BeTrue();
			linked.Items.Should().HaveCount(2).And.OnlyContain(t => t.SourceRef.StartsWith(CompletionId + ":"));
			linked.CanCreate.Should().BeFalse("a failed item's task is opened by the submit, never from the page");

			_tasksFlag = false;
			(await Sm10c().GetLinkedTasksAsync(As(Member), (int)DepartmentTaskSourceKinds.ChecklistItem, refs)).Offered.Should().BeFalse();
		}

		// ---------------------------------------------------------------- Records rows

		[Test]
		public async Task A_task_reference_must_be_a_task_of_the_same_department()
		{
			var task = await Service().CreateAsync(As(Member), For(Member));
			(await Sm10c().TaskNumberAsync(Dept, task.Id)).Should().Be(task.DisplayNumber);
			(await Sm10c().TaskNumberAsync(Dept + 1, task.Id)).Should().BeNull("another department's task is refused");
			(await Sm10c().TaskNumberAsync(Dept, Guid.NewGuid().ToString("D"))).Should().BeNull();
		}

		private RecordAggregate CorrectiveActions(RmsFieldClassification actionClassification = RmsFieldClassification.Standard, bool actionWithheld = false)
		{
			var schema = new RecordDefinitionSchema
			{
				Sections = new List<RecordSectionSchema>
				{
					new RecordSectionSchema
					{
						Key = "actions", Label = "Corrective actions", Repeating = true,
						Fields = new List<RecordFieldSchema>
						{
							new RecordFieldSchema { Key = "action", Label = "Action", Type = RmsFieldType.ShortText, Classification = actionClassification },
							new RecordFieldSchema { Key = "owner", Label = "Owner", Type = RmsFieldType.Person },
							new RecordFieldSchema { Key = "due", Label = "Due", Type = RmsFieldType.Date },
							new RecordFieldSchema { Key = "task", Label = "Task", Type = RmsFieldType.TaskReference }
						}
					}
				}
			};
			RecordValueCell Cell(string key, RmsFieldType type, string display = null, string value = null, string reference = null) => new RecordValueCell
			{
				SectionKey = "actions", FieldKey = key, Type = type, RowKey = "row-1", GroupId = "g-1", Display = display, Value = value, ReferenceId = reference,
				Classification = key == "action" ? actionClassification : RmsFieldClassification.Standard, Withheld = key == "action" && actionWithheld
			};
			var values = new RecordValueSet();
			values.Sections.Add(new RecordValueSectionSet
			{
				SectionKey = "actions", Label = "Corrective actions", Repeating = true,
				Rows = { new RecordValueRow { RowKey = "row-1", GroupId = "g-1", Ordinal = 1, Cells = { Cell("action", RmsFieldType.ShortText, actionWithheld ? "REDACTED" : "Replace the cracked guard"),
					Cell("owner", RmsFieldType.Person, "Member Two", reference: Member2), Cell("due", RmsFieldType.Date, "2026-12-05", "2026-12-05"), Cell("task", RmsFieldType.TaskReference) } } }
			});
			return new RecordAggregate
			{
				Record = new RmsOperationalRecord { RmsOperationalRecordId = RecordId, DepartmentId = Dept, RecordNumber = "INM-2026-0042" },
				DefinitionVersionRow = new RmsRecordDefinitionVersion { Schema = schema }, Values = values
			};
		}

		private void Records(RecordAggregate aggregate, bool canView = true)
		{
			_records = new Mock<IRecordsService>();
			_records.Setup(r => r.GetAsync(Dept, RecordId, It.IsAny<bool>())).ReturnsAsync(aggregate);
			_recordsAuthorization = new Mock<IRecordsAuthorizationService>();
			_recordsAuthorization.Setup(a => a.CanUserViewRecordAsync(It.IsAny<string>(), RecordId, Dept)).ReturnsAsync(canView);
		}

		private static string RowRef => DepartmentTaskRules.RecordRowSourceRef(RecordId, "actions", "row-1");

		[Test]
		public async Task A_row_draft_takes_its_title_due_and_owner_from_the_row_when_the_columns_are_open()
		{
			Records(CorrectiveActions());
			var draft = await Sm10c().GetSourceDraftAsync(As(Manager), (int)DepartmentTaskSourceKinds.RecordRow, RowRef);

			draft.Title.Should().Be("Replace the cracked guard");
			draft.OwnerUserId.Should().Be(Member2);
			draft.DueOn.Should().Be(new DateTime(2026, 12, 5, 23, 59, 0, DateTimeKind.Utc), "the end of the due day in the department's zone (UTC here)");
			draft.SourceLabel.Should().Be("INM-2026-0042 · Corrective actions #2");
			draft.SourceRef.Should().Be(RowRef);
		}

		[TestCase(RmsFieldClassification.Protected, false)]
		[TestCase(RmsFieldClassification.Restricted, false)]
		[TestCase(RmsFieldClassification.Standard, true)]
		public async Task A_protected_or_withheld_action_column_leaves_a_generic_title(RmsFieldClassification classification, bool withheld)
		{
			Records(CorrectiveActions(classification, withheld));
			var draft = await Sm10c().GetSourceDraftAsync(As(Manager), (int)DepartmentTaskSourceKinds.RecordRow, RowRef);
			draft.Title.Should().Be("Corrective action from INM-2026-0042");
			draft.Title.Should().NotContain("guard");
		}

		[Test]
		public async Task A_row_task_is_linked_by_its_reference_and_refused_for_a_row_the_member_cannot_read()
		{
			Records(CorrectiveActions());
			var created = await Sm10c().CreateAsync(As(Manager), new DepartmentTaskInput
			{
				Title = "Replace the cracked guard", AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = Member, SourceKind = (int)DepartmentTaskSourceKinds.RecordRow,
				SourceRef = RowRef, SourceLabel = "forged label"
			});
			Stored(created.Id).SourceRef.Should().Be(RowRef);
			Stored(created.Id).SourceLabel.Should().Be("INM-2026-0042 · Corrective actions #2", "the label comes from the record, never the request");
			(await Sm10c().GetLinkedTasksAsync(As(Manager), (int)DepartmentTaskSourceKinds.RecordRow, new[] { RowRef })).Items.Single().Id.Should().Be(created.Id);

			Records(CorrectiveActions(), canView: false);
			(await Refused(() => Sm10c().GetSourceDraftAsync(As(Manager), (int)DepartmentTaskSourceKinds.RecordRow, RowRef))).Code.Should().Be("SourceNotFound");
			Records(CorrectiveActions());
			(await Refused(() => Sm10c().GetSourceDraftAsync(As(Manager), (int)DepartmentTaskSourceKinds.RecordRow, DepartmentTaskRules.RecordRowSourceRef(RecordId, "actions", "row-9"))))
				.Code.Should().Be("SourceNotFound");
		}

		[Test]
		public async Task Task_references_render_live_tasks_the_member_may_see()
		{
			var mine = await Service().CreateAsync(As(Member), For(Member, "Mine"));
			var theirs = await Service().CreateAsync(As(Member2), For(Member2, "Theirs"));
			var shown = await Sm10c().GetTasksByIdAsync(As(Member), new[] { mine.Id, theirs.Id });
			shown.Offered.Should().BeTrue(); shown.CanCreate.Should().BeTrue();
			shown.Items.Select(t => t.Id).Should().Equal(mine.Id);

			_access = Access(WorkforceProSubscriptionStates.Active, false);
			(await Sm10c().GetTasksByIdAsync(As(Member), new[] { mine.Id })).Offered.Should().BeFalse("without Workforce Pro the cell shows the stored number and no button");
		}

		// ---------------------------------------------------------------- calendar

		[Test]
		public async Task The_calendar_layer_lists_the_members_due_tasks_and_is_gated()
		{
			var due = await Service().CreateAsync(As(Member), For(Member, "Due Tuesday", due: Now.AddDays(3)));
			await Service().CreateAsync(As(Member), For(Member, "Undated"));
			await Service().CreateAsync(As(Member2), For(Member2, "Someone else's", due: Now.AddDays(2)));
			await Service().CreateAsync(As(Member), For(Member, "Next quarter", due: Now.AddDays(100)));
			var role = await Service().CreateAsync(As(Manager), new DepartmentTaskInput { Title = "Role work", AudienceKind = (int)DepartmentTaskAudienceKinds.Role, AudienceId = RoleId.ToString(), DueOn = Now.AddDays(1) });

			var entries = await Sm10c().GetCalendarAsync(As(Member), Now, Now.AddDays(30));
			entries.Select(e => e.TaskId).Should().Equal(role.Id, due.Id);
			entries[1].Id.Should().Be("task:" + due.Id);
			entries[1].DisplayNumber.Should().Be(due.DisplayNumber);

			_tasksFlag = false;
			(await Sm10c().GetCalendarAsync(As(Member), Now, Now.AddDays(30))).Should().BeEmpty();
			_tasksFlag = true; _access = Access(WorkforceProSubscriptionStates.Active, false);
			(await Sm10c().GetCalendarAsync(As(Member), Now, Now.AddDays(30))).Should().BeEmpty();
			(await Refused(() => Sm10c().GetCalendarAsync(As(Member), Now, Now.AddDays(120)))).Code.Should().Be("CalendarRange");
		}

		// ---------------------------------------------------------------- recurrence notices

		[Test]
		public async Task Each_generated_occurrence_is_assigned_and_announced_once()
		{
			var service = Full();
			var saved = await service.SaveRecurrenceAsync(As(Manager), null, new DepartmentTaskRecurrenceInput
			{
				Title = "Daily SCBA check", AudienceKind = (int)DepartmentTaskAudienceKinds.Role, AudienceId = RoleId.ToString(), Frequency = (int)ChecklistScheduleFrequency.Daily,
				TimeZoneId = "UTC", StartDate = new DateTime(2026, 11, 1), TimesOfDay = "08:00", DueAfterMinutes = 60
			});
			var occurrences = _rows.Of<DepartmentTask>().Where(t => t.RecurrenceId == saved.Recurrence.Id).ToList();
			occurrences.Should().HaveCount(7);
			_published.Where(e => e.Change == DepartmentTaskWorkflowChanges.Assigned).Select(e => e.TaskId).Should().BeEquivalentTo(occurrences.Select(t => t.Id));
			_published.Should().OnlyContain(e => e.RecurrenceId == saved.Recurrence.Id && e.ActorUserId == null);
			_sent.Should().HaveCount(14, "seven occurrences to the role's two active members");
			_rows.Of<DepartmentTaskEvent>().Count(e => e.Kind == (int)DepartmentTaskEventKinds.Assigned).Should().Be(7);

			_published.Clear(); _sent.Clear();
			await service.SweepDepartmentAsync(Dept);
			_published.Where(e => e.Change == DepartmentTaskWorkflowChanges.Assigned).Should().BeEmpty("regeneration of existing occurrences announces nothing");
			Advance(TimeSpan.FromDays(1));
			await service.SweepDepartmentAsync(Dept);
			_published.Count(e => e.Change == DepartmentTaskWorkflowChanges.Assigned).Should().Be(1, "only the newly reached day");

			_published.Clear();
			_access = Access(WorkforceProSubscriptionStates.None, true);
			Advance(TimeSpan.FromDays(3));
			await service.SweepDepartmentAsync(Dept);
			_published.Should().BeEmpty("nothing is generated or announced while unlicensed");
		}

		// ---------------------------------------------------------------- completion signature verification

		private (SignatureService Service, Dictionary<int, SignatureRecord> Stored) RealSignatures()
		{
			var stored = new Dictionary<int, SignatureRecord>();
			var records = new Mock<ISignatureRecordsRepository>();
			records.Setup(x => x.InsertAsync(It.IsAny<SignatureRecord>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((SignatureRecord r, CancellationToken _, bool __) => { r.SignatureRecordId = 900 + stored.Count; stored[r.SignatureRecordId] = r; return r; });
			records.Setup(x => x.GetByIdForDepartmentAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync((int department, int id) => stored.TryGetValue(id, out var r) && r.DepartmentId == department ? r : null);
			records.Setup(x => x.GetForSubjectAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>()))
				.ReturnsAsync((int department, int kind, string subject) => stored.Values.Where(r => r.DepartmentId == department && r.SubjectKind == kind && r.SubjectId == subject).ToList());
			var service = new SignatureService(records.Object, Mock.Of<IProtocolVersionsRepository>(), Mock.Of<IPersonnelCertificationRepository>(), _profiles.Object, _roles.Object,
				Mock.Of<IEventAggregator>(), Mock.Of<IProtocolVersionFilesRepository>(), Resgrid.Tests.Security.StepUpTestPolicies.Strict(),
				new Lazy<IEnumerable<ISignatureArtifactSource>>(() => new ISignatureArtifactSource[] { new DepartmentTaskCompletionArtifactSource(_rows) }));
			return (service, stored);
		}

		[Test]
		public async Task A_task_completion_signature_verifies_against_the_stored_task_by_its_text_id()
		{
			var (signatures, stored) = RealSignatures();
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Returns((SignatureRequest request, SignatureProof proof, CancellationToken ct) => signatures.SignAsync(request, proof, ct));
			var category = await CategoryAsync(c => c.CompletionSignatureLevel = (int)SignatureLevels.Attest);
			var task = await Full().CreateAsync(As(Member), For(Member, category: category));
			await Full().CompleteAsync(As(Member), task.Id, task.Revision, new DepartmentTaskCompletionInput { Note = "done", File = Photo(), Proof = SignatureProof.SessionOnly(Member) });

			var recordId = int.Parse(Stored(task.Id).CompletionSignatureId);
			stored[recordId].SubjectId.Should().Be(task.Id, "the subject is the task's GUID, not a number");
			(await signatures.VerifyAsync(Dept, recordId)).State.Should().Be(SignatureVerificationStates.Valid, "the completion photo is still on the task");
			(await signatures.GetVerifiedForSubjectAsync(Dept, SignatureSubjectKinds.DepartmentTaskCompletion, task.Id)).Single().State.Should().Be(SignatureVerificationStates.Valid);

			var current = Stored(task.Id);
			await Full().ReopenAsync(As(Manager), task.Id, current.Revision, "redo");
			(await signatures.VerifyAsync(Dept, recordId)).State.Should().Be(SignatureVerificationStates.ArtifactChanged, "a reopened task no longer carries the signed completion");

			_rows.All.RemoveAll(r => r is DepartmentTask);
			(await signatures.VerifyAsync(Dept, recordId)).State.Should().Be(SignatureVerificationStates.SubjectMissing);
		}

		// ---------------------------------------------------------------- scheduled report

		[Test]
		public async Task The_scheduled_report_is_built_for_a_manager_and_refused_for_a_member_without_the_report()
		{
			await Service().CreateAsync(As(Member), For(Member, "Overdue work", due: Now.AddHours(-2)));
			var scheduled = new Mock<IScheduledTasksService>();
			ScheduledTask Task(string user) => new ScheduledTask { ScheduledTaskId = 5, DepartmentId = Dept, UserId = user, Active = true, TaskType = (int)TaskTypes.ReportDelivery, Data = "18" };
			var users = new Mock<IUsersService>();
			users.Setup(u => u.GetUserById(It.IsAny<string>(), It.IsAny<bool>())).Returns((string id, bool _) => new Resgrid.Model.Identity.IdentityUser { Id = id, Email = id + "@example.test" });
			string html = null;
			var pdf = new Mock<IPdfProvider>();
			pdf.Setup(p => p.ConvertHtmlToPdf(It.IsAny<string>())).Callback((string h) => html = h).Returns(System.Text.Encoding.ASCII.GetBytes("%PDF-1.7 test"));
			var report = new DepartmentTaskScheduledReportService(Service(), scheduled.Object, users.Object, _profiles.Object, _departments.Object, pdf.Object);

			scheduled.Setup(s => s.GetScheduledTaskByIdAsync(5)).ReturnsAsync(Task(Manager));
			var email = await report.BuildScheduledAsync(Task(Manager));
			email.To.Should().Be(Manager + "@example.test");
			email.AttachmentName.Should().EndWith(".pdf");
			html.Should().Contain("Task completion and overdue").And.Contain("Total");

			scheduled.Setup(s => s.GetScheduledTaskByIdAsync(5)).ReturnsAsync(Task(SeatedMember));
			(await Refused(() => report.BuildScheduledAsync(Task(SeatedMember)))).Code.Should().Be("PermissionRequired", "the subscriber passes the Tasks report gate on every run");
			_tasksFlag = false;
			scheduled.Setup(s => s.GetScheduledTaskByIdAsync(5)).ReturnsAsync(Task(Manager));
			(await Refused(() => report.BuildScheduledAsync(Task(Manager)))).StatusCode.Should().Be(404);
		}
	}
}
