using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM10 gaps closed 2026-12-07 (shifts plan §11.4, §15.1): Crew and OnDutyCrew audiences read from the SM3 rotations at the moment
	/// of use (a seat to assign, any member to receive, D33), per-crew recurrences, fire watches and impairments as task sources, and the tasks
	/// section of a member's GDPR export (titles plaintext, the description and notes through the display path with no grant).
	/// </summary>
	public partial class DepartmentTasksServiceTests
	{
		/// <summary>Shift 12 as a legacy row (start and end as text), the form the SM1 shift-day reads hand back.</summary>
		private static readonly Shift LegacyShift12 = new Shift { ShiftId = 12, StartTime = "07:00", EndTime = "19:00" };

		private Mock<IShiftRotationService> _rotations;
		private Mock<IFireProtectionService> _fire;
		private List<CrewSummary> _crews;
		private Dictionary<string, List<string>> _onDuty;

		/// <summary>Called at the end of <c>SetUp</c>. Crew A (shift 12, Member standing) is on duty now with SeatedMember on a sign-up; crew B
		/// (shift 12, Member2 standing) is off.</summary>
		private void SetUpCrewsAndFire()
		{
			_crews = new List<CrewSummary>
			{
				new CrewSummary { Crew = "A", ShiftId = 12, ShiftName = "24 on", OnDutyNow = true, WorksToday = true, MemberUserIds = new List<string> { Member } },
				new CrewSummary { Crew = "B", ShiftId = 12, ShiftName = "24 on", OnDutyNow = false, NextWorkDay = new DateTime(2026, 11, 29), MemberUserIds = new List<string> { Member2 } }
			};
			_onDuty = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase) { [""] = new List<string> { Member, SeatedMember }, ["A"] = new List<string> { Member, SeatedMember } };
			_rotations = new Mock<IShiftRotationService>();
			_rotations.Setup(r => r.GetCrewsAsync(Dept, It.IsAny<DateTime>())).ReturnsAsync(() => _crews.ToList());
			_rotations.Setup(r => r.ResolveCrewAsync(Dept, It.IsAny<string>(), true, It.IsAny<DateTime>()))
				.ReturnsAsync((int _, string crew, bool _, DateTime _) => _onDuty.TryGetValue(crew ?? "", out var users) ? users.ToList() : new List<string>());
			_fire = new Mock<IFireProtectionService>();
			_fire.Setup(f => f.WatchAsync(It.IsAny<FireProtectionActor>(), It.IsAny<string>())).ThrowsAsync(new FireProtectionException(404, "NotFound"));
			_fire.Setup(f => f.ImpairmentAsync(It.IsAny<FireProtectionActor>(), It.IsAny<string>())).ThrowsAsync(new FireProtectionException(404, "NotFound"));
		}

		private DepartmentTasksService Crewed()
		{
			_records ??= new Mock<IRecordsService>();
			_recordsAuthorization ??= new Mock<IRecordsAuthorizationService>();
			return new DepartmentTasksService(_rows, _workforcePro.Object, _flags.Object, _permissions.Object, _departments.Object, _groups.Object,
				_roles.Object, _units.Object, _audiences.Object, _profiles.Object, _settings.Object, _communication.Object, _uow.Object, _audit.Object, _events.Object,
				new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object), new Lazy<IRecordWorkAssignmentsService>(() => _recordWork.Object), _clock,
				new Lazy<IWorkOrdersService>(() => _workOrders.Object), new Lazy<IReadinessAccessService>(() => _readiness.Object), new Lazy<ISignatureService>(() => _signatures.Object),
				_scanner.Object, new Lazy<ICallsService>(() => _calls.Object), new Lazy<IAuthorizationService>(() => _authorization.Object),
				new Lazy<IRecordsInspectionsService>(() => _inspections.Object), new Lazy<IRmsViolationsRepository>(() => _violations.Object),
				new Lazy<IRecordsService>(() => _records.Object), new Lazy<IRecordsAuthorizationService>(() => _recordsAuthorization.Object),
				new Lazy<IShiftRotationService>(() => _rotations.Object), new Lazy<IFireProtectionService>(() => _fire.Object));
		}

		private static DepartmentTaskInput ForCrew(string crew, string title = "Restock the rescue") =>
			new DepartmentTaskInput { Title = title, AudienceKind = (int)DepartmentTaskAudienceKinds.Crew, AudienceId = crew };

		private static DepartmentTaskInput ForOnDuty(string id = null, string title = "Check the apparatus floor") =>
			new DepartmentTaskInput { Title = title, AudienceKind = (int)DepartmentTaskAudienceKinds.OnDutyCrew, AudienceId = id };

		private async Task<List<string>> AudienceLane(DepartmentTasksService service, string user) =>
			(await service.ListAsync(As(user), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.MyAudiences })).Items.Select(i => i.Id).ToList();

		// ---------------------------------------------------------------- crew audiences

		[Test]
		public async Task A_crew_task_reaches_the_crew_standing_and_on_duty_now_and_any_of_them_claims_it()
		{
			var service = Crewed();
			var task = await service.CreateAsync(As(Manager), ForCrew("a"));
			Stored(task.Id).AudienceId.Should().Be("A", "stored with the binding's spelling");
			task.AudienceLabel.Should().Be("A");

			(await AudienceLane(service, Member)).Should().Contain(task.Id, "Member stands on crew A");
			(await AudienceLane(service, SeatedMember)).Should().Contain(task.Id, "SeatedMember is on duty for A on a sign-up");
			(await AudienceLane(service, Member2)).Should().NotContain(task.Id, "Member2 is on crew B");
			(await AudienceLane(service, Outsider)).Should().BeEmpty();
			_sent.Select(s => s.User).Should().Contain(new[] { Member, SeatedMember }).And.NotContain(Member2);

			(await Refused(() => service.ClaimAsync(As(Member2), task.Id, task.Revision))).StatusCode.Should().Be(404);
			var claimed = await service.ClaimAsync(As(Member), task.Id, task.Revision);
			claimed.ClaimedByUserId.Should().Be(Member, "receiving needs no seat (D33)");
		}

		[Test]
		public async Task Assigning_a_crew_needs_a_seat_and_a_crew_the_rotations_bind()
		{
			var service = Crewed();
			(await Refused(() => service.CreateAsync(As(Member), ForCrew("A")))).Code.Should().Be("SeatRequired");
			(await Refused(() => service.CreateAsync(As(Manager), ForCrew("Z")))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 400 && e.Code == "AudienceNotFound");
			(await Refused(() => service.CreateAsync(As(Manager), ForCrew(new string('A', 17))))).Code.Should().Be("AudienceNotFound");
			(await Refused(() => service.CreateAsync(As(Manager), ForOnDuty("A")))).Code.Should().Be("AudienceNotFound", "the on-duty crew's id is always *");
			_rows.Of<DepartmentTask>().Should().BeEmpty();
		}

		[Test]
		public async Task With_the_rotations_off_crew_tasks_are_refused_and_stored_ones_reach_nobody_until_they_return()
		{
			var service = Crewed();
			var task = await service.CreateAsync(As(Manager), ForCrew("A"));
			var saved = _crews;
			_crews = new List<CrewSummary>();

			(await Refused(() => service.CreateAsync(As(Manager), ForCrew("A")))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 400 && e.Code == "AudienceNotSupported");
			(await AudienceLane(service, Member)).Should().NotContain(task.Id);
			Stored(task.Id).AudienceId.Should().Be("A", "the stored audience is kept");

			_crews = saved;
			(await AudienceLane(service, Member)).Should().Contain(task.Id);
		}

		[Test]
		public async Task A_failed_rotation_read_is_no_crew_not_an_error()
		{
			_rotations.Setup(r => r.GetCrewsAsync(Dept, It.IsAny<DateTime>())).ThrowsAsync(new InvalidOperationException("rotations down"));
			var service = Crewed();
			(await Refused(() => service.CreateAsync(As(Manager), ForCrew("A")))).Code.Should().Be("AudienceNotSupported");
			(await service.ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.MyAudiences })).Items.Should().BeEmpty();
		}

		[Test]
		public async Task The_on_duty_crew_is_whoever_is_on_duty_at_the_moment_of_use()
		{
			var service = Crewed();
			var task = await service.CreateAsync(As(Manager), ForOnDuty());
			Stored(task.Id).AudienceId.Should().Be(DepartmentTaskAudiences.AnyCrew);
			task.AudienceLabel.Should().Be("A", "the crews on duty now");

			(await AudienceLane(service, Member)).Should().Contain(task.Id);
			(await AudienceLane(service, SeatedMember)).Should().Contain(task.Id);
			(await AudienceLane(service, Member2)).Should().NotContain(task.Id);

			// The tour changes: B comes on with Member2, A goes off.
			_crews[0].OnDutyNow = false; _crews[1].OnDutyNow = true;
			_onDuty[""] = new List<string> { Member2 }; _onDuty.Remove("A"); _onDuty["B"] = new List<string> { Member2 };
			(await AudienceLane(service, Member2)).Should().Contain(task.Id);
			(await AudienceLane(service, Member)).Should().NotContain(task.Id, "Member is off duty; the crew A task would still reach them, the on-duty one does not");
			(await AudienceLane(service, SeatedMember)).Should().NotContain(task.Id);
		}

		[Test]
		public async Task Crew_choices_list_each_label_once_with_its_shifts_and_whether_it_is_on_now()
		{
			var choices = await Crewed().GetCrewChoicesAsync(As(Member));
			choices.Select(c => c.Crew).Should().Equal("A", "B");
			choices[0].OnDutyNow.Should().BeTrue();
			choices[0].ShiftNames.Should().Equal("24 on");
			choices[1].NextWorkDay.Should().Be(new DateTime(2026, 11, 29));
			_crews.Clear();
			(await Crewed().GetCrewChoicesAsync(As(Member))).Should().BeEmpty();
		}

		[Test]
		public async Task Crew_audiences_are_refused_without_the_rotations_wired()
		{
			(await Refused(() => Service().CreateAsync(As(Manager), ForCrew("A")))).Code.Should().Be("AudienceNotSupported");
			(await Service().ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.MyAudiences })).Items.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- per-crew recurrence

		[Test]
		public async Task A_per_crew_recurrence_follows_the_days_of_the_shifts_the_crew_is_bound_to()
		{
			var input = Daily(Member);
			input.Frequency = (int)ChecklistScheduleFrequency.PerShift;
			input.Crew = "Z";
			(await Refused(() => Crewed().SaveRecurrenceAsync(As(Manager), null, input))).Code.Should().Be("InvalidSchedule", "no shift is bound to Z");
			input.Crew = "a"; input.ShiftId = 12;
			(await Refused(() => Crewed().SaveRecurrenceAsync(As(Manager), null, input))).Code.Should().Be("InvalidSchedule", "exactly one anchor");
			input.ShiftId = null;

			_rows.ShiftDayRows.Add(new ShiftDay { ShiftId = 12, Day = new DateTime(2026, 11, 30), Shift = LegacyShift12 });
			_rows.ShiftDayRows.Add(new ShiftDay { ShiftId = 12, Day = new DateTime(2026, 12, 2), Shift = LegacyShift12 });
			var saved = await Crewed().SaveRecurrenceAsync(As(Manager), null, input);
			_rows.Of<DepartmentTaskRecurrence>().Single().Crew.Should().Be("A");
			Occurrences(saved.Recurrence.Id).Select(t => t.OccurrenceKey).Should().Equal(
				DepartmentTaskRules.OccurrenceKey(new DateTime(2026, 11, 30, 7, 0, 0, DateTimeKind.Utc)), DepartmentTaskRules.OccurrenceKey(new DateTime(2026, 12, 2, 7, 0, 0, DateTimeKind.Utc)));

			// Unbound later: the crew's tours are no longer known, so nothing new is generated (and nothing fails).
			_crews.RemoveAll(c => c.Crew == "A");
			Advance(TimeSpan.FromDays(7));
			_rows.ShiftDayRows.Add(new ShiftDay { ShiftId = 12, Day = new DateTime(2026, 12, 6), Shift = LegacyShift12 });
			(await Crewed().SweepDepartmentAsync(Dept)).OccurrencesGenerated.Should().Be(0);
		}

		[Test]
		public async Task A_per_crew_recurrence_with_a_crew_audience_reaches_that_crew()
		{
			var input = Daily(Member);
			input.Frequency = (int)ChecklistScheduleFrequency.PerShift;
			input.Crew = "A"; input.AudienceKind = (int)DepartmentTaskAudienceKinds.Crew; input.AudienceId = "A";
			_rows.ShiftDayRows.Add(new ShiftDay { ShiftId = 12, Day = new DateTime(2026, 11, 30), Shift = LegacyShift12 });
			var saved = await Crewed().SaveRecurrenceAsync(As(Manager), null, input);
			saved.AudienceLabel.Should().Be("A");
			var occurrence = Occurrences(saved.Recurrence.Id).Single();
			(await AudienceLane(Crewed(), Member)).Should().Contain(occurrence.Id);
			(await AudienceLane(Crewed(), Member2)).Should().NotContain(occurrence.Id);
		}

		// ---------------------------------------------------------------- fire watch and impairment sources

		private void Watch(string id, string title, int? callId = null, int department = Dept) =>
			_fire.Setup(f => f.WatchAsync(It.Is<FireProtectionActor>(a => a.DepartmentId == Dept), id))
				.ReturnsAsync(new FireWatchView { Watch = new FireWatch { Id = id, DepartmentId = department, Title = title, CallId = callId, StartedOn = Now.AddHours(-2) } });

		private void Impairment(string id, string tag, string title, DateTime? expectedRestore = null) =>
			_fire.Setup(f => f.ImpairmentAsync(It.Is<FireProtectionActor>(a => a.DepartmentId == Dept), id))
				.ReturnsAsync(new FireImpairmentView { Impairment = new FireImpairment { Id = id, DepartmentId = Dept, TagNumber = tag, Title = title, ExpectedRestoreOn = expectedRestore } });

		[Test]
		public async Task A_fire_watch_task_takes_its_label_and_call_from_the_watch()
		{
			_calls.Setup(c => c.GetCallByIdAsync(501, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 501, DepartmentId = Dept, Number = "26-1144", Name = "Structure fire" });
			Watch("fw-1", "Hot work, bay 2", 501);
			var service = Crewed();

			var draft = await service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.FireWatch, "fw-1");
			draft.SourceLabel.Should().Be("Hot work, bay 2");
			draft.CallId.Should().Be(501);
			draft.Title.Should().Be("Fire watch follow-up: Hot work, bay 2");

			var input = For(Member, title: draft.Title);
			input.SourceKind = (int)DepartmentTaskSourceKinds.FireWatch; input.SourceRef = "fw-1"; input.SourceLabel = "forged";
			var task = await service.CreateAsync(As(Member), input);
			Stored(task.Id).SourceLabel.Should().Be("Hot work, bay 2", "the label comes from the watch, never the request");
			Stored(task.Id).CallId.Should().Be(501);
			(await service.GetLinkedTasksAsync(As(Member), (int)DepartmentTaskSourceKinds.FireWatch, "fw-1")).Items.Should().ContainSingle(t => t.Id == task.Id);
		}

		[Test]
		public async Task A_watch_whose_call_the_member_cannot_see_is_still_a_source_without_the_call()
		{
			_calls.Setup(c => c.GetCallByIdAsync(501, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 501, DepartmentId = Dept, Number = "26-1144" });
			_authorization.Setup(a => a.CanUserViewCallAsync(Member, 501)).ReturnsAsync(false);
			Watch("fw-1", null, 501);
			var service = Crewed();

			var draft = await service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.FireWatch, "fw-1");
			draft.CallId.Should().BeNull();
			draft.SourceLabel.Should().Be("FW-FW1", "no title: a short reference from the id");
			var input = For(Member);
			input.SourceKind = (int)DepartmentTaskSourceKinds.FireWatch; input.SourceRef = "fw-1";
			Stored((await service.CreateAsync(As(Member), input)).Id).CallId.Should().BeNull();

			input.CallId = 501;
			(await Refused(() => service.CreateAsync(As(Member), input))).Code.Should().Be("SourceNotFound", "a call the member names must be visible");
		}

		[Test]
		public async Task A_watch_the_member_cannot_read_or_of_another_department_is_404()
		{
			Watch("fw-x", "Elsewhere", department: 999);
			var service = Crewed();
			(await Refused(() => service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.FireWatch, "fw-missing"))).Should()
				.Match<DepartmentTaskException>(e => e.StatusCode == 404 && e.Code == "SourceNotFound");
			(await Refused(() => service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.FireWatch, "fw-x"))).Code.Should().Be("SourceNotFound");
			var input = For(Member);
			input.SourceKind = (int)DepartmentTaskSourceKinds.Impairment; input.SourceRef = "imp-missing";
			(await Refused(() => service.CreateAsync(As(Member), input))).Code.Should().Be("SourceNotFound");
			(await Refused(() => Service().GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.FireWatch, "fw-x"))).Code.Should().Be("SourceNotFound", "fire protection not wired");
		}

		[Test]
		public async Task An_impairment_task_is_due_when_the_system_is_expected_back()
		{
			Impairment("imp-1", "IMP-12", "Sprinkler riser 3", Now.AddDays(2));
			Impairment("imp-2", null, null, Now.AddDays(-1));
			var service = Crewed();

			var draft = await service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.Impairment, "imp-1");
			draft.SourceLabel.Should().Be("IMP-12 Sprinkler riser 3");
			draft.DueOn.Should().Be(Now.AddDays(2));
			draft.Title.Should().Be("Impairment follow-up: IMP-12 Sprinkler riser 3");

			var overdue = await service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.Impairment, "imp-2");
			overdue.DueOn.Should().BeNull("a restore target already passed is not a due date");
			overdue.SourceLabel.Should().Be("IMP-IMP2");

			var input = For(Member, title: draft.Title);
			input.SourceKind = (int)DepartmentTaskSourceKinds.Impairment; input.SourceRef = "imp-1";
			Stored((await service.CreateAsync(As(Member), input)).Id).SourceLabel.Should().Be("IMP-12 Sprinkler riser 3");
			DepartmentTasksService.IsCreatableSource((int)DepartmentTaskSourceKinds.Impairment).Should().BeTrue();
			DepartmentTasksService.IsCreatableSource((int)DepartmentTaskSourceKinds.Recurrence).Should().BeFalse();
		}

		// ---------------------------------------------------------------- GDPR export

		[Test]
		public async Task The_export_lists_every_task_the_member_is_on_with_their_own_notes_only()
		{
			var service = Crewed();
			var own = await service.CreateAsync(As(Member), For(Member, title: "Polish the chrome", description: "Use the blue cloth"));
			var shared = await service.CreateAsync(As(Manager), ForRole());
			var claimed = await service.ClaimAsync(As(Member), shared.Id, shared.Revision);
			await service.CommentAsync(As(Manager), shared.Id, "Manager's private remark");
			await service.CommentAsync(As(Member), shared.Id, "Done the left side");
			var done = await service.CompleteAsync(As(Member), shared.Id, Stored(shared.Id).Revision, "Hydrant flowed fine");
			var unrelated = await service.CreateAsync(As(Manager), For(Member2, title: "Not Member's"));
			var named = await service.CreateAsync(As(Manager), For(Member2, title: "Names Member"));
			_rows.All.Add(new DepartmentTaskEvent { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, TaskId = named.Id, Kind = (int)DepartmentTaskEventKinds.Assigned, CreatedBy = Manager, SubjectUserId = Member, CreatedOn = Now });
			_rows.All.Add(new DepartmentTask { Id = "other-dept", DepartmentId = 999, Title = "Elsewhere", CreatedBy = Member, AudienceKind = 1, AudienceId = Member, CreatedOn = Now, UpdatedOn = Now, State = 1 });

			var export = await service.GetMemberExportAsync(Dept, Member);

			export.Select(r => r.TaskId).Should().BeEquivalentTo(new[] { own.Id, shared.Id, named.Id });
			var mine = export.Single(r => r.TaskId == own.Id);
			mine.Relations.Should().Equal("Creator", "Owner");
			mine.Title.Should().Be("Polish the chrome");
			mine.Description.Should().Be("Use the blue cloth");
			mine.AudienceKind.Should().Be("Person");
			mine.Redacted.Should().BeFalse();

			var row = export.Single(r => r.TaskId == shared.Id);
			row.Relations.Should().Equal("Completer", "Owner");
			row.State.Should().Be(((DepartmentTaskStates)done.State).ToString());
			row.CompletionNote.Should().Be("Hydrant flowed fine");
			row.Timeline.Should().OnlyContain(e => e.ActorUserId == Member || e.SubjectUserId == Member, "only the member's own timeline rows");
			row.Timeline.Where(e => e.Note != null).Select(e => e.Note).Should().Contain("Done the left side").And.NotContain("Manager's private remark");

			var participant = export.Single(r => r.TaskId == named.Id);
			participant.Relations.Should().Equal("Participant");
			participant.Timeline.Should().ContainSingle(e => e.Kind == "Assigned" && e.SubjectUserId == Member && e.Note == null);
			export.Should().NotContain(r => r.TaskId == unrelated.Id);
			claimed.Should().NotBeNull();
		}

		[Test]
		public async Task Under_Advanced_Data_Protection_the_export_keeps_the_private_text_redacted_and_ignores_the_licence()
		{
			var service = Crewed();
			var task = await service.CreateAsync(As(Member), For(Member, description: "Locker combination 12-34"));
			await service.CommentAsync(As(Member), task.Id, "Private note");
			ReadReturns<DepartmentTask>(new ProtectedReadResult { IsProtected = true, RedactedFields = { "departmenttasks.content" } },
				rows => { foreach (var (r, _) in rows) r.Content = ProtectedDataEnvelope.RedactionValue; });
			ReadReturns<DepartmentTaskEvent>(new ProtectedReadResult { IsProtected = true, RedactedFields = { "departmenttaskevents.content" } },
				rows => { foreach (var (r, _) in rows) r.Content = ProtectedDataEnvelope.RedactionValue; });
			_access = Access(WorkforceProSubscriptionStates.None, false);
			_tasksFlag = false;

			var row = (await service.GetMemberExportAsync(Dept, Member)).Single();
			row.Redacted.Should().BeTrue();
			row.Description.Should().Be(ProtectedDataEnvelope.RedactionValue);
			row.Timeline.Single(e => e.Kind == "Commented").Should().Match<DepartmentTaskExportEvent>(e => e.NoteRedacted && e.Note == ProtectedDataEnvelope.RedactionValue);
			row.Title.Should().NotBeNull("the title is an operational column");
			(await service.GetMemberExportAsync(Dept, " ")).Should().BeEmpty();
		}

		[Test]
		public async Task The_tasks_GDPR_section_is_workforce_tasks_json()
		{
			var task = await Crewed().CreateAsync(As(Member), For(Member));
			var section = new DepartmentTasksGdprExportSection(Crewed());
			section.EntryName.Should().Be("workforce_tasks.json");
			((List<DepartmentTaskExportRow>)await section.BuildAsync(Member, Dept)).Should().ContainSingle(r => r.TaskId == task.Id);
			((List<DepartmentTaskExportRow>)await section.BuildAsync(Outsider, Dept)).Should().BeEmpty();
		}
	}
}
