using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;
using Resgrid.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM10b (shifts plan §11.4): recurrence (parity with the checklist expansion, idempotent regeneration, no backfill after a lapse,
	/// a skipped occurrence kept), files (ERT-D13 scanning rules and the ADP binary field), the completion policy (photo, L1/L2 signature),
	/// promote to a Readiness Pro work order, the inspection-violation and call sources linked both ways, board bulk actions with partial
	/// failure, and the report carrying no private text.
	/// </summary>
	public partial class DepartmentTasksServiceTests
	{
		private sealed partial class Rows
		{
			public readonly List<DateTime> WorkshiftDays = new List<DateTime>();
			public readonly List<ShiftDay> ShiftDayRows = new List<ShiftDay>();

			public Task<List<int>> DepartmentsWithActiveRecurrencesAsync(int afterDepartmentId, int take = 500) => Task.FromResult(Of<DepartmentTaskRecurrence>()
				.Where(r => r.IsActive && r.DepartmentId > afterDepartmentId).Select(r => r.DepartmentId).Distinct().OrderBy(d => d).Take(take).ToList());
			public Task<List<DepartmentTaskFile>> FileMetadataForTaskAsync(int departmentId, string taskId) => Task.FromResult(Of<DepartmentTaskFile>()
				.Where(f => f.DepartmentId == departmentId && f.TaskId == taskId).OrderBy(f => f.CreatedOn).Select(f => { var copy = Copy(f); copy.Data = null; return copy; }).ToList());
			public Task<List<DateTime>> WorkshiftStartsAsync(int departmentId, string workshiftId, DateTime fromUtc, DateTime untilUtc) =>
				Task.FromResult(WorkshiftDays.Where(d => d >= fromUtc && d < untilUtc).OrderBy(d => d).ToList());
			public Task<bool> WorkshiftExistsAsync(int departmentId, string workshiftId) => Task.FromResult(workshiftId == "ws-1");
			public Task<List<ShiftDay>> ShiftDaysAsync(int departmentId, int shiftId, DateTime fromDay, DateTime untilDay) =>
				Task.FromResult(ShiftDayRows.Where(d => d.Day >= fromDay.Date && d.Day < untilDay.Date).ToList());
			public Task<bool> ShiftExistsAsync(int departmentId, int shiftId) => Task.FromResult(shiftId == 12);
			public Task<List<DepartmentTask>> TasksForReportAsync(int departmentId, DateTime fromUtc, DateTime untilUtc, int take)
			{
				bool Within(DateTime? v) => v.HasValue && v.Value >= fromUtc && v.Value < untilUtc;
				return Task.FromResult(Of<DepartmentTask>().Where(t => t.DepartmentId == departmentId && (Within(t.CreatedOn) || Within(t.DueOn) || Within(t.CompletedOn) || Within(t.CancelledOn)))
					.Select(t => { var copy = Copy(t); copy.Content = null; return copy; }).Take(take).ToList());
			}
		}

		private Mock<IWorkOrdersService> _workOrders;
		private Mock<IReadinessAccessService> _readiness;
		private Mock<ISignatureService> _signatures;
		private Mock<IRecordAttachmentScanner> _scanner;
		private Mock<ICallsService> _calls;
		private Mock<IAuthorizationService> _authorization;
		private Mock<IRecordsInspectionsService> _inspections;
		private Mock<IRmsViolationsRepository> _violations;
		private RmsAttachmentScanState _scanState;

		/// <summary>Called at the end of <c>SetUp</c> (NUnit does not order two [SetUp] methods of one class).</summary>
		private void SetUpSm10b()
		{
			_scanState = RmsAttachmentScanState.Skipped;
			_scanner = new Mock<IRecordAttachmentScanner>();
			_scanner.Setup(s => s.ScanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => new RecordAttachmentScanResult { State = _scanState });
			_workOrders = new Mock<IWorkOrdersService>();
			_readiness = new Mock<IReadinessAccessService>();
			_signatures = new Mock<ISignatureService>();
			_calls = new Mock<ICallsService>();
			_authorization = new Mock<IAuthorizationService>();
			_authorization.Setup(a => a.CanUserViewCallAsync(It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(true);
			_inspections = new Mock<IRecordsInspectionsService>();
			_violations = new Mock<IRmsViolationsRepository>();

			WriteReturns<DepartmentTaskFile>(ProtectedWriteResult.Allowed());
			WriteReturns<DepartmentTaskRecurrence>(ProtectedWriteResult.Allowed());
			ReadReturns<DepartmentTaskFile>(new ProtectedReadResult());
			ReadReturns<DepartmentTaskRecurrence>(new ProtectedReadResult());
			_write.Setup(w => w.PrepareRecordsBinaryWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Action<byte[]>>(), It.IsAny<Action>(),
				It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProtectedWriteResult.Allowed());
			_read.Setup(r => r.ResolveRecordsBinaryForReadAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Action<byte[]>>(),
				It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProtectedReadResult());
		}

		private DepartmentTasksService Full() => new DepartmentTasksService(_rows, _workforcePro.Object, _flags.Object, _permissions.Object, _departments.Object, _groups.Object,
			_roles.Object, _units.Object, _audiences.Object, _profiles.Object, _settings.Object, _communication.Object, _uow.Object, _audit.Object, _events.Object,
			new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object), new Lazy<IRecordWorkAssignmentsService>(() => _recordWork.Object), _clock,
			new Lazy<IWorkOrdersService>(() => _workOrders.Object), new Lazy<IReadinessAccessService>(() => _readiness.Object), new Lazy<ISignatureService>(() => _signatures.Object),
			_scanner.Object, new Lazy<ICallsService>(() => _calls.Object), new Lazy<IAuthorizationService>(() => _authorization.Object),
			new Lazy<IRecordsInspectionsService>(() => _inspections.Object), new Lazy<IRmsViolationsRepository>(() => _violations.Object));

		private static byte[] Png()
		{
			using var image = new Image<Rgba32>(4, 4);
			using var stream = new MemoryStream();
			image.SaveAsPng(stream);
			return stream.ToArray();
		}

		private static DepartmentTaskFileUpload Photo(string name = "after.png") => new DepartmentTaskFileUpload { FileName = name, ContentType = "image/png", Data = Png() };

		private DateTime Now => _clock.Now.UtcDateTime;

		private DepartmentTaskRecurrenceInput Daily(string audience = Member, string times = "08:00") => new DepartmentTaskRecurrenceInput
		{
			Title = "Daily SCBA check", Description = "Check the cylinders", AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = audience,
			Frequency = (int)ChecklistScheduleFrequency.Daily, TimeZoneId = "UTC", StartDate = new DateTime(2026, 11, 1), TimesOfDay = times, DueAfterMinutes = 60
		};

		private List<DepartmentTask> Occurrences(string recurrenceId) => _rows.Of<DepartmentTask>().Where(t => t.RecurrenceId == recurrenceId).OrderBy(t => t.OccurrenceKey).ToList();

		// ---------------------------------------------------------------- recurrence

		[TestCase(ChecklistScheduleFrequency.Daily, "America/New_York", "02:30,08:00", 127, 1, 1, 2027, 3, 10)]
		[TestCase(ChecklistScheduleFrequency.Weekly, "Europe/London", "07:00", (1 << 1) | (1 << 4), 1, 1, 2026, 12, 1)]
		[TestCase(ChecklistScheduleFrequency.Monthly, "UTC", "09:00", 127, 31, 1, 2027, 2, 25)]
		[TestCase(ChecklistScheduleFrequency.Quarterly, "Australia/Sydney", "06:00", 127, 2, 1, 2027, 3, 30)]
		[TestCase(ChecklistScheduleFrequency.Annual, "UTC", "12:00", 127, 4, 12, 2026, 11, 30)]
		public void Recurrence_expansion_matches_the_checklist_schedule(ChecklistScheduleFrequency frequency, string zone, string times, int weekdays, int dayOfMonth, int month,
			int year, int monthFrom, int dayFrom)
		{
			var minutes = string.Join(",", ChecklistRecurrence.ParseTimes(times));
			var recurrence = new DepartmentTaskRecurrence
			{
				Frequency = (int)frequency, TimeZoneId = zone, StartDate = new DateTime(2026, 1, 1), ClockMinutes = minutes, Weekdays = weekdays, DayOfMonth = dayOfMonth, MonthOfYear = month
			};
			var schedule = new ChecklistSchedule
			{
				Frequency = (int)frequency, TimeZoneId = zone, StartDate = new DateTime(2026, 1, 1), ClockMinutes = minutes, Weekdays = weekdays, DayOfMonth = dayOfMonth, MonthOfYear = month
			};
			var from = new DateTime(year, monthFrom, dayFrom, 0, 0, 0, DateTimeKind.Utc);
			var until = from.AddDays(7);

			DepartmentTasksService.ExpandRecurrence(recurrence, from, until).Should().Equal(ChecklistRecurrence.Expand(schedule, from, until));
		}

		[Test]
		public void A_workshift_anchor_and_a_shift_day_anchor_take_the_starts_they_are_given()
		{
			var starts = new[] { new DateTime(2026, 11, 29, 7, 0, 0, DateTimeKind.Utc), new DateTime(2026, 12, 1, 7, 0, 0, DateTimeKind.Utc) };
			var workshift = new DepartmentTaskRecurrence { Frequency = 1, TimeZoneId = "UTC", StartDate = new DateTime(2026, 1, 1), WorkshiftId = "ws-1" };
			var shift = new DepartmentTaskRecurrence { Frequency = 1, TimeZoneId = "UTC", StartDate = new DateTime(2026, 1, 1), ShiftId = 12 };
			var checklist = new ChecklistSchedule { Frequency = 1, TimeZoneId = "UTC", StartDate = new DateTime(2026, 1, 1), WorkshiftId = "ws-1", ClockMinutes = "0" };
			var from = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);

			DepartmentTasksService.ExpandRecurrence(workshift, from, from.AddDays(7), starts).Should().Equal(ChecklistRecurrence.Expand(checklist, from, from.AddDays(7), starts));
			DepartmentTasksService.ExpandRecurrence(shift, from, from.AddDays(7), starts).Should().Equal(starts);
			DepartmentTasksService.ToSchedule(shift).WorkshiftId.Should().Be("shift:12", "a shift-day anchor routes Expand to the given starts");
		}

		[Test]
		public async Task Saving_a_recurrence_needs_the_manage_permission_and_a_seat()
		{
			(await Refused(() => Full().SaveRecurrenceAsync(As(SeatedMember), null, Daily(Member)))).Code.Should().Be("PermissionRequired");
			(await Refused(() => Full().SaveRecurrenceAsync(As(Officer), null, Daily(Member)))).Code.Should().Be("SeatRequired");
			_rows.Of<DepartmentTaskRecurrence>().Should().BeEmpty();
		}

		[Test]
		public async Task A_saved_recurrence_generates_the_next_week_once_and_regeneration_is_idempotent()
		{
			var service = Full();
			var saved = await service.SaveRecurrenceAsync(As(Manager), null, Daily(Member));
			var id = saved.Recurrence.Id;

			var first = Occurrences(id);
			first.Should().HaveCount(7, "08:00 daily from 12:00 on the 28th for seven days: the 29th through the 5th");
			first.Should().OnlyContain(t => t.SourceKind == (int)DepartmentTaskSourceKinds.Recurrence && t.SourceRef == id && t.Content == null, "occurrences carry no private text");
			first.Select(t => t.OccurrenceKey).Should().OnlyHaveUniqueItems();
			first[0].OccurrenceKey.Should().Be(DepartmentTaskRules.OccurrenceKey(new DateTime(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc)));
			first[0].DueOn.Should().Be(new DateTime(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc));
			_rows.Of<DepartmentTaskRecurrence>().Single().Content.Should().Contain("Check the cylinders");

			(await service.SweepDepartmentAsync(Dept)).OccurrencesGenerated.Should().Be(0, "the week is already generated");
			Advance(TimeSpan.FromDays(1));
			(await service.SweepDepartmentAsync(Dept)).OccurrencesGenerated.Should().Be(1, "only the newly reached day");
			(await service.SweepDepartmentAsync(Dept)).OccurrencesGenerated.Should().Be(0);
			Occurrences(id).Select(t => t.OccurrenceKey).Should().OnlyHaveUniqueItems().And.HaveCount(8);
			(await service.SweepDepartmentsAsync(0)).Should().Contain(Dept);
		}

		[Test]
		public async Task Nothing_is_backfilled_after_a_lapse()
		{
			var service = Full();
			var id = (await service.SaveRecurrenceAsync(As(Manager), null, Daily(Member))).Recurrence.Id;
			_access = Access(WorkforceProSubscriptionStates.None, true);
			Advance(TimeSpan.FromDays(14));
			(await service.SweepDepartmentAsync(Dept)).OccurrencesGenerated.Should().Be(0, "nothing while unlicensed");

			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Manager, SeatedMember);
			await service.SweepDepartmentAsync(Dept);
			var occurrences = Occurrences(id);
			occurrences.Where(t => t.CreatedOn > _clock.Now.UtcDateTime.AddMinutes(-1)).Should().NotBeEmpty();
			occurrences.Select(t => DateTime.Parse(t.OccurrenceKey, null, System.Globalization.DateTimeStyles.RoundtripKind))
				.Where(start => start > new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc)).Should().OnlyContain(start => start >= Now, "the lapse's days are never generated");
			occurrences.Should().HaveCount(7 + 7, "the first week, then a week from the day the licence came back");
		}

		[Test]
		public async Task A_skipped_occurrence_is_kept_and_never_regenerated()
		{
			var service = Full();
			var id = (await service.SaveRecurrenceAsync(As(Manager), null, Daily(Member))).Recurrence.Id;
			var occurrence = Occurrences(id).First();
			(await Refused(() => service.SkipOccurrenceAsync(As(Officer), occurrence.Id, occurrence.Revision, null))).Code.Should().Be("SeatRequired", "the acting manager needs a seat (D33)");

			await service.SkipOccurrenceAsync(As(Manager), occurrence.Id, occurrence.Revision, "Station closed for training");
			var skipped = Stored(occurrence.Id);
			skipped.State.Should().Be((int)DepartmentTaskStates.Cancelled);
			skipped.CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Skipped);
			_published.Should().ContainSingle(e => e.TaskId == occurrence.Id && e.CancelKind == "Skipped");

			await service.SweepDepartmentAsync(Dept);
			Occurrences(id).Where(t => t.OccurrenceKey == occurrence.OccurrenceKey).Should().ContainSingle().Which.CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Skipped);
			(await Refused(() => service.SkipOccurrenceAsync(As(Manager), Stored(occurrence.Id).Id, Stored(occurrence.Id).Revision, null))).Code.Should().Be("InvalidTransition");
		}

		[Test]
		public async Task Editing_a_recurrence_moves_untouched_future_occurrences_and_pausing_cancels_them()
		{
			var service = Full();
			var saved = await service.SaveRecurrenceAsync(As(Manager), null, Daily(Member));
			var started = Occurrences(saved.Recurrence.Id).First();
			await service.StartAsync(As(Member), started.Id, started.Revision);

			var edit = Daily(Member, "18:00"); edit.Title = "Evening SCBA check"; edit.Revision = saved.Recurrence.Revision;
			var edited = await service.SaveRecurrenceAsync(As(Manager), saved.Recurrence.Id, edit);
			var open = Occurrences(saved.Recurrence.Id).Where(t => t.State == (int)DepartmentTaskStates.Open).ToList();
			open.Should().OnlyContain(t => t.Title == "Evening SCBA check" && t.OccurrenceKey.Contains("T18:00:00"), "the 08:00 occurrences were cancelled and 18:00 ones generated");
			Stored(started.Id).Title.Should().Be("Daily SCBA check", "a started occurrence is the member's now");
			Stored(started.Id).State.Should().Be((int)DepartmentTaskStates.InProgress);

			await service.SetRecurrenceActiveAsync(As(Manager), saved.Recurrence.Id, edited.Recurrence.Revision, false);
			Occurrences(saved.Recurrence.Id).Where(t => t.State == (int)DepartmentTaskStates.Open).Should().BeEmpty();
			(await service.SweepDepartmentAsync(Dept)).OccurrencesGenerated.Should().Be(0, "a paused recurrence generates nothing");
		}

		[Test]
		public async Task Per_shift_recurrences_need_one_existing_anchor_and_follow_the_shift_days()
		{
			var input = Daily(Member);
			input.Frequency = (int)ChecklistScheduleFrequency.PerShift;
			(await Refused(() => Full().SaveRecurrenceAsync(As(Manager), null, input))).Code.Should().Be("InvalidSchedule");
			input.ShiftId = 99;
			(await Refused(() => Full().SaveRecurrenceAsync(As(Manager), null, input))).Code.Should().Be("InvalidSchedule");

			var legacy = new Shift { ShiftId = 12, StartTime = "07:00", EndTime = "19:00" };
			_rows.ShiftDayRows.Add(new ShiftDay { ShiftId = 12, Day = new DateTime(2026, 11, 30), Shift = legacy });
			_rows.ShiftDayRows.Add(new ShiftDay { ShiftId = 12, Day = new DateTime(2026, 12, 2), Shift = legacy });
			input.ShiftId = 12;
			var saved = await Full().SaveRecurrenceAsync(As(Manager), null, input);
			Occurrences(saved.Recurrence.Id).Select(t => t.OccurrenceKey).Should().Equal(
				DepartmentTaskRules.OccurrenceKey(new DateTime(2026, 11, 30, 7, 0, 0, DateTimeKind.Utc)), DepartmentTaskRules.OccurrenceKey(new DateTime(2026, 12, 2, 7, 0, 0, DateTimeKind.Utc)));
		}

		[Test]
		public async Task Per_shift_recurrences_follow_stored_day_instants_then_the_shift_time_model()
		{
			var input = Daily(Member);
			input.Frequency = (int)ChecklistScheduleFrequency.PerShift;
			input.ShiftId = 12;

			// SM1: the start minute wins over the text (08:00, not 07:00), and a day that started before a time edit keeps its stored start.
			var shift = new Shift { ShiftId = 12, StartTime = "07:00", EndTime = "19:00", StartMinuteOfDay = 8 * 60, DurationMinutes = 48 * 60 };
			_rows.ShiftDayRows.Add(new ShiftDay { ShiftId = 12, Day = new DateTime(2026, 11, 30), Shift = shift,
				StartsOnUtc = new DateTime(2026, 11, 30, 6, 30, 0), EndsOnUtc = new DateTime(2026, 12, 2, 6, 30, 0) });
			_rows.ShiftDayRows.Add(new ShiftDay { ShiftId = 12, Day = new DateTime(2026, 12, 2), Shift = shift });

			var saved = await Full().SaveRecurrenceAsync(As(Manager), null, input);
			Occurrences(saved.Recurrence.Id).Select(t => t.OccurrenceKey).Should().Equal(
				DepartmentTaskRules.OccurrenceKey(new DateTime(2026, 11, 30, 6, 30, 0, DateTimeKind.Utc)), DepartmentTaskRules.OccurrenceKey(new DateTime(2026, 12, 2, 8, 0, 0, DateTimeKind.Utc)));
		}

		// ---------------------------------------------------------------- files and the completion policy

		[Test]
		public async Task Files_follow_the_scanning_rules()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Member), For(Member));

			var stored = await service.AttachFileAsync(As(Member), task.Id, Photo(), "Before");
			stored.NotScanned.Should().BeTrue("scanning off: accepted and marked Not scanned (ERT-D13)");
			_rows.Of<DepartmentTaskFile>().Single().ScanState.Should().Be((int)RmsAttachmentScanState.Skipped);
			_rows.Of<DepartmentTaskEvent>().Should().Contain(e => e.Kind == (int)DepartmentTaskEventKinds.FileAdded && e.Id == stored.EventId);

			_scanState = RmsAttachmentScanState.Pending;
			(await Refused(() => service.AttachFileAsync(As(Member), task.Id, Photo(), null))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 409 && e.Code == "ScanUnavailable");
			_scanState = RmsAttachmentScanState.Rejected;
			(await Refused(() => service.AttachFileAsync(As(Member), task.Id, Photo(), null))).Code.Should().Be("FileRejected");
			_scanState = RmsAttachmentScanState.Clean;
			(await Refused(() => service.AttachFileAsync(As(Member), task.Id, new DepartmentTaskFileUpload { FileName = "x.exe", ContentType = "application/x-msdownload", Data = new byte[] { 1 } }, null))).Code.Should().Be("InvalidFile");
			(await Refused(() => service.AttachFileAsync(As(Member), task.Id, new DepartmentTaskFileUpload { FileName = "fake.png", ContentType = "image/png", Data = Encoding.ASCII.GetBytes("not an image") }, null))).Code.Should().Be("InvalidFile");
			(await Refused(() => service.AttachFileAsync(As(Outsider), task.Id, Photo(), null))).Code.Should().Be("TaskNotFound");
			_rows.Of<DepartmentTaskFile>().Should().ContainSingle();
		}

		[Test]
		public async Task File_bytes_go_through_the_binary_ADP_field_and_download_only_through_the_reveal_path()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Member), For(Member));
			_write.Setup(w => w.PrepareRecordsBinaryWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Action<byte[]>>(), It.IsAny<Action>(),
				It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProtectedWriteResult.Allowed(isProtected: true));
			(await Refused(() => service.AttachFileAsync(As(Member), task.Id, Photo(), null))).Code.Should().Be("ProtectedDataRequired", "a protected department never stores plaintext bytes");
			_rows.Of<DepartmentTaskFile>().Should().BeEmpty();
			_write.Verify(w => w.PrepareRecordsBinaryWriteAsync(Dept, WorkforceTables.FileDataFieldId, It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Action<byte[]>>(), It.IsAny<Action>(),
				It.IsAny<string>(), Member, false, It.IsAny<CancellationToken>()), Times.Once);

			_write.Setup(w => w.PrepareRecordsBinaryWriteAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Action<byte[]>>(), It.IsAny<Action>(),
				It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ProtectedWriteResult.Allowed());
			var file = await service.AttachFileAsync(As(Member), task.Id, Photo("gauge.png"), null);
			var download = await service.GetFileAsync(As(Member), file.Id);
			download.FileName.Should().Be("gauge.png");
			download.ContentType.Should().Be("image/png");

			_read.Setup(r => r.ResolveRecordsBinaryForReadAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Action<byte[]>>(),
				It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProtectedReadResult { IsProtected = true, RedactedFields = { WorkforceTables.FileDataFieldId } });
			(await Refused(() => service.GetFileAsync(As(Member), file.Id))).Code.Should().Be("ProtectedDataRequired");
			(await Refused(() => service.GetFileAsync(As(Outsider), file.Id))).Code.Should().Be("FileNotFound");
		}

		[Test]
		public async Task A_photo_category_needs_a_photo_to_complete()
		{
			var service = Full();
			var category = await CategoryAsync(c => c.CompletionPhotoRequired = true);
			var task = await service.CreateAsync(As(Member), For(Member, category: category));

			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, "done"))).Code.Should().Be("PhotoRequired");
			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, new DepartmentTaskCompletionInput { File = new DepartmentTaskFileUpload { FileName = "a.pdf", ContentType = "application/pdf", Data = Encoding.ASCII.GetBytes("%PDF-1.4 test") } })))
				.Code.Should().Be("PhotoRequired", "a PDF is not a photo");

			var done = await service.CompleteAsync(As(Member), task.Id, task.Revision, new DepartmentTaskCompletionInput { Note = "Replaced", File = Photo() });
			done.State.Should().Be((int)DepartmentTaskStates.Done);
			var file = _rows.Of<DepartmentTaskFile>().Single();
			file.Purpose.Should().Be((int)DepartmentTaskFilePurposes.Completion);
			_rows.Of<DepartmentTaskEvent>().Single(e => e.Kind == (int)DepartmentTaskEventKinds.Completed).Id.Should().Be(file.EventId);
		}

		[Test]
		public async Task An_attached_photo_counts_for_completion()
		{
			var service = Full();
			var category = await CategoryAsync(c => c.CompletionPhotoRequired = true);
			var task = await service.CreateAsync(As(Member), For(Member, category: category));
			var attached = await service.AttachFileAsync(As(Member), task.Id, Photo(), null);
			var current = Stored(task.Id);

			(await service.CompleteAsync(As(Member), task.Id, current.Revision, new DepartmentTaskCompletionInput { FileId = attached.Id })).State.Should().Be((int)DepartmentTaskStates.Done);
		}

		[Test]
		public async Task A_signature_category_signs_the_completion_at_its_level()
		{
			var service = Full();
			var category = await CategoryAsync(c => c.CompletionSignatureLevel = (int)SignatureLevels.StepUp);
			var task = await service.CreateAsync(As(Member), For(Member, category: category));

			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, "done"))).Code.Should().Be("SignatureRequired");

			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>())).ReturnsAsync(SignatureResult.Of(SignatureOutcomes.StepUpRequired));
			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, new DepartmentTaskCompletionInput { Proof = SignatureProof.SessionOnly(Member) })))
				.Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "SignatureStepUpRequired");
			Stored(task.Id).State.Should().Be((int)DepartmentTaskStates.Open);

			SignatureRequest signed = null;
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Callback((SignatureRequest request, SignatureProof _, CancellationToken _) => signed = request)
				.ReturnsAsync(new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = new SignatureRecord { SignatureRecordId = 314 } });
			await service.CompleteAsync(As(Member), task.Id, task.Revision, new DepartmentTaskCompletionInput { Proof = SignatureProof.SessionOnly(Member) });

			Stored(task.Id).CompletionSignatureId.Should().Be("314");
			signed.Use.Should().BeSameAs(SignatureUse.DepartmentTaskCompletion);
			signed.Use.SubjectKind.Should().Be(SignatureSubjectKinds.DepartmentTaskCompletion);
			((int)SignatureSubjectKinds.DepartmentTaskCompletion).Should().Be(30, "29 is ShiftLogHandover (SM12)");
			signed.DepartmentLevel.Should().Be((int)SignatureLevels.StepUp);
			signed.SubjectId.Should().Be(task.Id);
			signed.ArtifactSha256.Should().Be(SignaturePolicy.HashArtifact(DepartmentTasksService.CompletionArtifact(new DepartmentTask
			{
				Id = task.Id, DepartmentId = Dept, DisplayNumber = task.DisplayNumber, Title = task.Title, Revision = task.Revision
			}, Member, null)));

			(await Refused(() => Full().CompleteAsync(As(Member), task.Id, Stored(task.Id).Revision, new DepartmentTaskCompletionInput { Proof = SignatureProof.SessionOnly(Member2) })))
				.Code.Should().Be("InvalidTransition");
		}

		// ---------------------------------------------------------------- promote

		[Test]
		public async Task Promote_needs_Readiness_Pro_and_a_seated_manager()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member));
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(false);
			(await Refused(() => service.PromoteAsync(As(Manager), task.Id, task.Revision, null))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 402 && e.Code == "MaintenanceRequired");
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(true);
			(await Refused(() => service.PromoteAsync(As(Officer), task.Id, task.Revision, null))).Code.Should().Be("SeatRequired");
			_workOrders.Verify(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>()), Times.Never);
			(await service.GetAsync(As(Manager), task.Id)).Can.CanPromote.Should().BeTrue();
		}

		[Test]
		public async Task Promote_refuses_without_a_grant_when_the_description_is_sealed()
		{
			var service = Full();
			var task = await service.CreateAsync(As(Manager), For(Member, description: "Leaking hose reel"));
			var row = _rows.All.OfType<DepartmentTask>().Single(t => t.Id == task.Id);
			row.Content = ProtectedDataEnvelope.Prefix + "1:1:sealed=="; row.IsProtected = true;
			ReadReturns<DepartmentTask>(new ProtectedReadResult { IsProtected = true, RedactedFields = { "departmenttasks.content" } });
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(true);

			(await Refused(() => service.PromoteAsync(As(Manager), task.Id, task.Revision, null))).Code.Should().Be("ProtectedDataRequired");
			_workOrders.Verify(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>()), Times.Never);
		}

		[Test]
		public async Task Promote_creates_the_work_order_and_closes_the_task_as_promoted()
		{
			var service = Full();
			var input = For(Member, title: "Pump panel gauge cracked", description: "Replace before Friday");
			input.Priority = (int)DepartmentTaskPriorities.Urgent;
			var task = await service.CreateAsync(As(Manager), input);
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(true);
			WorkOrderInput sent = null;
			_workOrders.Setup(w => w.CreateAsync(It.IsAny<ChecklistActor>(), It.IsAny<WorkOrderInput>())).Callback((ChecklistActor _, WorkOrderInput i) => sent = i)
				.ReturnsAsync(new WorkOrderDetail { Order = new WorkOrderSummary { Id = "wo-1", Number = "WO-2026-0007", Status = WorkOrderStatus.Requested } });
			_workOrders.Setup(w => w.GetAsync(It.IsAny<ChecklistActor>(), "wo-1")).ReturnsAsync(new WorkOrderDetail { Order = new WorkOrderSummary { Id = "wo-1", Number = "WO-2026-0007", Status = WorkOrderStatus.InProgress } });

			var result = await service.PromoteAsync(As(Manager), task.Id, task.Revision, null);

			result.WorkOrderId.Should().Be("wo-1");
			sent.Content.Title.Should().Be("Pump panel gauge cracked");
			sent.Content.Description.Should().Contain("Replace before Friday").And.Contain(task.DisplayNumber);
			sent.Priority.Should().Be(WorkOrderPriority.Emergency);
			sent.Type.Should().Be(WorkOrderType.Corrective);
			sent.RequestId.Should().Be(DepartmentTasksService.PromoteRequestId(task.Id), "a retried promote returns the same work order");
			var stored = Stored(task.Id);
			stored.State.Should().Be((int)DepartmentTaskStates.Cancelled);
			stored.CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Promoted);
			stored.PromotedWorkOrderId.Should().Be("wo-1");
			_rows.Of<DepartmentTaskEvent>().Should().Contain(e => e.TaskId == task.Id && e.Kind == (int)DepartmentTaskEventKinds.Promoted);
			_published.Should().Contain(e => e.TaskId == task.Id && e.CancelKind == "Promoted" && e.WorkOrderId == "wo-1");
			var detail = await service.GetAsync(As(Manager), task.Id);
			detail.WorkOrder.Number.Should().Be("WO-2026-0007");
			detail.WorkOrder.Status.Should().Be((int)WorkOrderStatus.InProgress, "the live status");
		}

		// ---------------------------------------------------------------- sources

		[Test]
		public async Task A_call_task_is_linked_both_ways()
		{
			_calls.Setup(c => c.GetCallByIdAsync(501, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 501, DepartmentId = Dept, Number = "26-1144", Name = "Structure fire" });
			_calls.Setup(c => c.GetCallByIdAsync(502, It.IsAny<bool>())).ReturnsAsync(new Call { CallId = 502, DepartmentId = 999, Number = "X", Name = "Elsewhere" });
			var service = Full();

			var draft = await service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.Call, "501");
			draft.CallId.Should().Be(501);
			draft.Title.Should().Contain("26-1144");
			var input = For(Member, title: draft.Title);
			input.SourceKind = (int)DepartmentTaskSourceKinds.Call; input.SourceRef = "501"; input.SourceLabel = "forged";
			var task = await service.CreateAsync(As(Member), input);

			Stored(task.Id).CallId.Should().Be(501);
			Stored(task.Id).SourceLabel.Should().Be("26-1144 Structure fire", "the label comes from the call, never the request");
			var linked = await service.GetLinkedTasksAsync(As(Member), (int)DepartmentTaskSourceKinds.Call, "501");
			linked.Offered.Should().BeTrue(); linked.CanCreate.Should().BeTrue();
			linked.Items.Should().ContainSingle(t => t.Id == task.Id);
			(await service.GetLinkedTasksAsync(As(Outsider), (int)DepartmentTaskSourceKinds.Call, "501")).Items.Should().BeEmpty("the outsider cannot see the member's task");

			input.SourceRef = "502";
			(await Refused(() => service.CreateAsync(As(Member), input))).Code.Should().Be("SourceNotFound");
			_tasksFlag = false;
			(await service.GetLinkedTasksAsync(As(Member), (int)DepartmentTaskSourceKinds.Call, "501")).Offered.Should().BeFalse("hidden while Tasks is off");
		}

		[Test]
		public async Task A_violation_task_takes_a_generic_title_and_the_corrective_action_only_when_revealed()
		{
			var violation = new RmsViolation { RmsViolationId = "a1b2c3d4-0000-0000-0000-000000000001", DepartmentId = Dept, RmsInspectionId = "insp-1", CorrectiveAction = "Clear the exit corridor", DueOn = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc) };
			_violations.Setup(v => v.GetByIdForDepartmentAsync(Dept, violation.RmsViolationId)).ReturnsAsync(violation);
			var aggregate = new InspectionAggregate { Violations = { violation } };
			_inspections.Setup(i => i.GetAsync(Dept, It.IsAny<string>(), "insp-1")).ReturnsAsync(() => aggregate);
			var service = Full();

			var draft = await service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.InspectionViolation, violation.RmsViolationId);
			draft.Title.Should().Be("Corrective action for violation V-A1B2C3D4").And.NotContain("exit corridor", "titles are plaintext metadata");
			draft.Description.Should().Be("Clear the exit corridor");
			draft.DueOn.Should().Be(violation.DueOn);

			var redacted = new RmsViolation { RmsViolationId = violation.RmsViolationId, DepartmentId = Dept, RmsInspectionId = "insp-1", CorrectiveAction = ProtectedDataEnvelope.RedactionValue };
			aggregate = new InspectionAggregate { Violations = { redacted } };
			var locked = await service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.InspectionViolation, violation.RmsViolationId);
			locked.Description.Should().BeNull(); locked.DescriptionRedacted.Should().BeTrue();

			var input = For(Member, title: draft.Title);
			input.SourceKind = (int)DepartmentTaskSourceKinds.InspectionViolation; input.SourceRef = violation.RmsViolationId;
			var task = await service.CreateAsync(As(Member), input);
			Stored(task.Id).SourceLabel.Should().Be("V-A1B2C3D4");
			(await service.GetLinkedTasksAsync(As(Member), (int)DepartmentTaskSourceKinds.InspectionViolation, violation.RmsViolationId)).Items.Should().ContainSingle(t => t.Id == task.Id);

			_inspections.Setup(i => i.GetAsync(Dept, It.IsAny<string>(), "insp-1")).ThrowsAsync(new UnauthorizedAccessException());
			(await Refused(() => service.GetSourceDraftAsync(As(Member), (int)DepartmentTaskSourceKinds.InspectionViolation, violation.RmsViolationId))).Code.Should().Be("SourceNotFound");
		}

		[Test]
		public async Task Recurrence_occurrences_cannot_be_forged_through_create()
		{
			var input = For(Member);
			input.SourceKind = (int)DepartmentTaskSourceKinds.Recurrence; input.SourceRef = "anything";
			(await Refused(() => Full().CreateAsync(As(Member), input))).Code.Should().Be("InvalidInput");
		}

		// ---------------------------------------------------------------- bulk

		[Test]
		public async Task Bulk_cancel_reports_a_stale_item_and_applies_the_rest()
		{
			var service = Full();
			var a = await service.CreateAsync(As(Manager), For(Member, title: "A"));
			var b = await service.CreateAsync(As(Manager), For(Member, title: "B"));
			var c = await service.CreateAsync(As(Manager), For(Member, title: "C"));
			await service.StartAsync(As(Member), b.Id, b.Revision); // b moved on: the board's revision is stale

			var result = await service.BulkAsync(As(Manager), new DepartmentTaskBulkInput
			{
				Action = (int)DepartmentTaskBulkActions.Cancel, Note = "Duplicate",
				Items = { new DepartmentTaskBulkItem { TaskId = a.Id, Revision = a.Revision }, new DepartmentTaskBulkItem { TaskId = b.Id, Revision = b.Revision }, new DepartmentTaskBulkItem { TaskId = c.Id, Revision = c.Revision } }
			});

			result.Succeeded.Should().BeEquivalentTo(new[] { a.Id, c.Id });
			result.Failed.Should().ContainSingle(f => f.TaskId == b.Id && f.Code == "Conflict" && f.StatusCode == 409);
			Stored(a.Id).State.Should().Be((int)DepartmentTaskStates.Cancelled);
			Stored(b.Id).State.Should().Be((int)DepartmentTaskStates.InProgress);
			(await Refused(() => service.BulkAsync(As(SeatedMember), new DepartmentTaskBulkInput { Action = 2, Items = { new DepartmentTaskBulkItem { TaskId = c.Id } } }))).Code.Should().Be("PermissionRequired");
		}

		[Test]
		public async Task Bulk_reassign_moves_each_item_through_the_single_task_path()
		{
			var service = Full();
			var a = await service.CreateAsync(As(Manager), For(Member, title: "A"));
			var b = await service.CreateAsync(As(Manager), For(Member, title: "B"));

			var result = await service.BulkAsync(As(Manager), new DepartmentTaskBulkInput
			{
				Action = (int)DepartmentTaskBulkActions.Reassign, AudienceKind = (int)DepartmentTaskAudienceKinds.Role, AudienceId = RoleId.ToString(),
				Items = { new DepartmentTaskBulkItem { TaskId = a.Id, Revision = a.Revision }, new DepartmentTaskBulkItem { TaskId = b.Id, Revision = b.Revision } }
			});

			result.Failed.Should().BeEmpty();
			Stored(a.Id).AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Role);
			_audits.Count(l => l.LogType == (int)AuditLogTypes.DepartmentTaskReassigned).Should().Be(2);
		}

		// ---------------------------------------------------------------- report

		[Test]
		public async Task The_report_counts_by_owner_and_category_and_carries_no_private_text()
		{
			var service = Full();
			var category = await CategoryAsync(c => c.Name = "Maintenance");
			var late = await service.CreateAsync(As(Manager), For(Member, title: "Late one", description: "SECRET-DESCRIPTION", category: category, due: Now.AddHours(1)));
			var onTime = await service.CreateAsync(As(Manager), For(Member, title: "On time", category: category, due: Now.AddDays(2)));
			var overdue = await service.CreateAsync(As(Manager), For(Member2, title: "Overdue", due: Now.AddHours(2)));
			await service.CompleteAsync(As(Member), onTime.Id, onTime.Revision, "SECRET-NOTE");
			Advance(TimeSpan.FromHours(3));
			await service.CompleteAsync(As(Member), late.Id, late.Revision, null);

			var report = await service.GetReportAsync(As(Manager), new DepartmentTaskReportQuery { FromUtc = Now.AddDays(-1), UntilUtc = Now.AddDays(3), GroupBy = (int)DepartmentTaskReportGroupings.Owner });
			report.Total.Created.Should().Be(3);
			report.Total.Completed.Should().Be(2);
			report.Total.CompletedOnTime.Should().Be(1);
			report.Total.CompletedLate.Should().Be(1);
			report.Total.Overdue.Should().Be(1);
			report.Rows.Should().HaveCount(2);

			var byCategory = await service.GetReportAsync(As(Manager), new DepartmentTaskReportQuery { FromUtc = Now.AddDays(-1), UntilUtc = Now.AddDays(3), GroupBy = (int)DepartmentTaskReportGroupings.Category });
			byCategory.Rows.Should().Contain(r => r.Label == "Maintenance" && r.Completed == 2);

			var headers = new[] { "Owner", "Created", "Due", "Completed", "On time", "Late", "Overdue", "Cancelled", "Hours" };
			var csv = Encoding.UTF8.GetString(DepartmentTaskReportDocuments.Csv(headers, DepartmentTaskReportDocuments.Rows(report)));
			var xlsx = DepartmentTaskReportDocuments.Xlsx(headers, DepartmentTaskReportDocuments.Rows(report), "Tasks");
			using var zip = new ZipArchive(new MemoryStream(xlsx));
			using var sheet = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml").Open());
			var sheetXml = sheet.ReadToEnd();
			foreach (var text in new[] { csv, sheetXml, JsonConvert.SerializeObject(report) })
			{
				text.Should().NotContain("SECRET-DESCRIPTION").And.NotContain("SECRET-NOTE");
				text.Should().NotContain("Late one", "the report is per owner or category, not per task title");
			}
			(await Refused(() => service.GetReportAsync(As(Member), new DepartmentTaskReportQuery { FromUtc = Now.AddDays(-1), UntilUtc = Now }))).Code.Should().Be("PermissionRequired");
			(await Refused(() => service.GetReportAsync(As(Manager), new DepartmentTaskReportQuery { FromUtc = Now, UntilUtc = Now.AddDays(400) }))).Code.Should().Be("InvalidRange");
		}

		[Test]
		public void Csv_cells_defuse_spreadsheet_formulas()
		{
			DepartmentTaskReportDocuments.Cell("=HYPERLINK(\"x\")").Should().StartWith("\"'=");
			DepartmentTaskReportDocuments.Cell("-5").Should().Be("-5");
			DepartmentTaskReportDocuments.Cell("Smith, J").Should().Be("\"Smith, J\"");
		}

		// ---------------------------------------------------------------- Admin Assist evidence

		[Test]
		public async Task Assist_evidence_counts_unowned_overdue_tasks_and_corrective_categories_without_verification()
		{
			var service = Full();
			var unverified = await CategoryAsync(c => { c.Name = "Fixes"; c.RequiresVerification = false; });
			var shared = await service.CreateAsync(As(Manager), new DepartmentTaskInput { Title = "Hydrant", AudienceKind = (int)DepartmentTaskAudienceKinds.Role, AudienceId = RoleId.ToString(), DueOn = Now.AddHours(1) });
			var owned = await service.CreateAsync(As(Manager), For(Member, due: Now.AddHours(1)));
			_rows.All.Add(new DepartmentTask { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Title = "From violation", SourceKind = (int)DepartmentTaskSourceKinds.InspectionViolation, SourceRef = "v", CategoryId = unverified, State = 1, CreatedOn = Now, UpdatedOn = Now, AudienceKind = 1, AudienceId = Member, NumberYear = 2026, NumberSequence = 99 });
			Advance(TimeSpan.FromHours(2));

			var evidence = await service.GetAssistEvidenceAsync(As(Admin));
			evidence.OverdueWithoutOwner.Should().Be(1, "the unclaimed role task; the member's own task has an active owner");
			evidence.CorrectiveCategoriesWithoutVerification.Should().Be(1);
			(await Refused(() => service.GetAssistEvidenceAsync(As(Member)))).Code.Should().Be("PermissionRequired");
			owned.Should().NotBeNull(); shared.Should().NotBeNull();
		}

		[Test]
		public async Task The_assist_evidence_source_reports_counts_and_reads_an_off_module_as_not_applicable()
		{
			var tasks = new Mock<IDepartmentTasksService>();
			tasks.Setup(t => t.GetAssistEvidenceAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DepartmentTaskAssistEvidence { OverdueWithoutOwner = 2, CorrectiveCategoriesWithoutVerification = 1 });
			var source = new Resgrid.Services.AdminAssist.DepartmentTasksEvidenceSource(tasks.Object);
			var actor = new Resgrid.Model.AdminAssist.AdminAssistActor(Dept, Admin);

			var known = await source.ReadAsync(actor, Now, CancellationToken.None);
			known.Select(e => e.Id).Should().BeEquivalentTo(source.EvidenceIds);
			known.Single(e => e.Id == "unownedOverdueTaskCount").Number.Should().Be(2);
			known.Should().OnlyContain(e => e.State == Resgrid.Model.AdminAssist.EvidenceState.Known);

			tasks.Setup(t => t.GetAssistEvidenceAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<CancellationToken>())).ThrowsAsync(new DepartmentTaskException(404, "TasksUnavailable"));
			(await source.ReadAsync(actor, Now, CancellationToken.None)).Should().OnlyContain(e => e.State == Resgrid.Model.AdminAssist.EvidenceState.NotApplicable);
			tasks.Setup(t => t.GetAssistEvidenceAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<CancellationToken>())).ThrowsAsync(new DepartmentTaskException(403, "PermissionRequired"));
			(await source.ReadAsync(actor, Now, CancellationToken.None)).Should().OnlyContain(e => e.State == Resgrid.Model.AdminAssist.EvidenceState.Redacted);
		}
	}
}
