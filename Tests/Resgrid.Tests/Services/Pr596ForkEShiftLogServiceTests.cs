using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review (fork E), on the ShiftLogServiceTests harness: the next crew is the immediate successor window's, the sweep rechecks the
	/// anchor under the lock, a repaired draft raises its Opened event once, a withheld summary is never replaced, an interrupted finalize or
	/// reopen completes on retry, the sign-off binds the Records version it read, anchor saves see every row, an open amendment never shows an
	/// empty "frozen" digest, and logs list under their own group's name.
	/// </summary>
	public partial class ShiftLogServiceTests
	{
		private ShiftLogAnchor StoredAnchor() => _rows.Of<ShiftLogAnchor>().Single();

		// ---------------------------------------------------------------- CR35 next crew

		[Test]
		public async Task Pr596_the_next_crew_is_the_immediate_successor_windows_even_when_a_later_window_was_opened()
		{
			var shift = await _shifts.Object.GetShiftByIdAsync(ShiftId);
			_shifts.Setup(s => s.GetShiftDaySchedulesForDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), ShiftId)).ReturnsAsync(() => new List<ShiftDaySchedule>
			{
				Schedule(shift, 801, new DateTime(2026, 11, 28), Lead, Crew2), Schedule(shift, 802, new DateTime(2026, 11, 29), Next), Schedule(shift, 803, new DateTime(2026, 11, 30), Outsider)
			});
			var link = await OpenLogAsync();
			// W2 (the 29th) was scheduled but never opened; W3 (the 30th) was opened with its own crew.
			_rows.All.Add(new ShiftLogLink
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, CreatedOn = Utc(30, 12), CreatedBy = ShiftLogService.SystemUserId, RecordId = Guid.NewGuid().ToString("D"),
				AnchorId = link.AnchorId, GroupId = GroupId, ShiftId = ShiftId, WindowStartUtc = Utc(30, 12), WindowEndUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
				RosterUserIdsJson = ShiftLogRules.WriteIds(new[] { Outsider }), UpdatedOn = Utc(30, 12)
			});
			await _sut.SignHandoverAsync(As(Lead), link.Id, SignatureProof.SessionOnly(Lead, null, null), null);

			(await Refused(() => _sut.AcknowledgeHandoverAsync(As(Outsider), link.Id))).StatusCode.Should().Be(404, "W3's crew is not the next crew of W1, so it does not see the log");
			var acknowledged = await _sut.AcknowledgeHandoverAsync(As(Next), link.Id);
			acknowledged.Log.AcknowledgedByUserId.Should().Be(Next, "W2's scheduled crew acknowledges W1");
		}

		// ---------------------------------------------------------------- CR37 anchor recheck under the lock

		[Test]
		public async Task Pr596_the_sweep_opens_nothing_from_an_anchor_switched_off_after_it_was_read()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			var shift = await _shifts.Object.GetShiftByIdAsync(ShiftId);
			// The administrator switches the anchor off after the sweep read it and before it takes the lock (while it resolves the windows).
			_shifts.Setup(s => s.GetShiftDaySchedulesForDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), ShiftId))
				.Callback(() => { var anchor = StoredAnchor(); anchor.IsActive = false; anchor.Revision++; })
				.ReturnsAsync(() => new List<ShiftDaySchedule> { Schedule(shift, 801, new DateTime(2026, 11, 28), Lead, Crew2) });

			var result = await _sut.SweepDepartmentAsync(Dept);
			result.Opened.Should().Be(0);
			result.Skipped.Should().Be(1);
			_rows.Of<ShiftLogLink>().Should().BeEmpty();
			Logs.Should().BeEmpty();
			_published.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- CR36 Opened on repair

		[Test]
		public async Task Pr596_a_draft_made_on_a_retry_raises_the_logs_opened_event_once()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			// The link commits, then the draft create fails (no Records writer for the moment).
			_h.Departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = null, TimeZone = "Eastern Standard Time" });
			(await _sut.SweepDepartmentAsync(Dept)).Failed.Should().Be(1);
			_rows.Of<ShiftLogLink>().Should().ContainSingle();
			Logs.Should().BeEmpty();
			_published.Should().BeEmpty();

			_h.Departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "Eastern Standard Time" });
			(await _sut.SweepDepartmentAsync(Dept)).AlreadyOpen.Should().Be(1);
			Logs.Should().ContainSingle();
			_published.Should().ContainSingle(e => e.Trigger == (WorkflowTriggerEventType)321, "the log became usable on the retry: its Opened event goes out then");

			(await _sut.SweepDepartmentAsync(Dept)).AlreadyOpen.Should().Be(1);
			await _sut.GetLogAsync(As(Lead), _rows.Of<ShiftLogLink>().Single().Id);
			_published.Should().HaveCount(1, "raised once");
		}

		// ---------------------------------------------------------------- CR42 withheld summary

		/// <summary>Seals the stored handover summary as a reader without the grant sees it (envelope kept, plaintext gone).</summary>
		private RmsRecordValue SealSummary()
		{
			var row = _h.Defs.Values.Single(v => v.FieldKey == "summary" && v.RevisionId == null);
			row.IsProtected = true; row.ProtectedEnvelope = ProtectedDataEnvelope.Prefix + "sealed-summary"; row.LongTextValue = null; row.TextValue = null;
			return row;
		}

		[Test]
		public async Task Pr596_a_withheld_summary_is_never_offered_for_editing_and_a_new_text_over_it_is_refused()
		{
			var link = await OpenLogAsync();
			await _sut.SaveHandoverSummaryAsync(As(Crew2), link.Id, "Ladder 2 tiller light out");
			var sealedRow = SealSummary();

			var detail = await _sut.GetLogAsync(As(Crew2), link.Id);
			detail.SummaryWithheld.Should().BeTrue();
			detail.HandoverSummary.Should().BeNull();
			detail.Can.CanEditSummary.Should().BeFalse("the editor would replace a summary this member cannot read");

			(await Refused(() => _sut.SaveHandoverSummaryAsync(As(Crew2), link.Id, "overwrite"))).Should().Match<ShiftLogException>(e => e.StatusCode == 409 && e.Code == "SummaryWithheld");
			var stored = _h.Defs.Values.Where(v => v.FieldKey == "summary" && v.RevisionId == null).ToList();
			stored.Should().ContainSingle().Which.ProtectedEnvelope.Should().Be(sealedRow.ProtectedEnvelope, "the sealed summary is kept as it was");
			stored.Single().LongTextValue.Should().BeNull();
		}

		// ---------------------------------------------------------------- CR39 / CR40 interrupted transitions

		[Test]
		public async Task Pr596_a_finalize_whose_link_write_failed_completes_on_retry_without_finalizing_again()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			// Records committed the finalize; the link transaction did not.
			var record = Logs.Single();
			await _records.FinalizeAsync(Dept, Admin, record.RmsOperationalRecordId, record.RowVersion, null, null, null);
			Stored(link.Id).FinalizedOn.Should().BeNull();

			var before = await _sut.GetLogAsync(As(Lead), link.Id);
			before.Log.State.Should().Be((int)ShiftLogStates.Finalized);
			before.Can.CanFinalize.Should().BeTrue("the crew lead can complete it");
			before.Can.CanMarkReviewed.Should().BeFalse("the link is not finalized yet");

			var completed = await _sut.FinalizeAsync(As(Lead), link.Id);
			completed.Log.FinalizedOn.Should().NotBeNull();
			completed.Log.FinalizedByUserId.Should().Be(Lead);
			_h.Store.Revisions.Should().ContainSingle("the record is not finalized a second time");
			var audit = _audits.Single(a => a.LogType == (int)AuditLogTypes.ShiftLogFinalized);
			audit.Data.Should().Contain("\"Completed\":true").And.Contain(Logs.Single().CurrentRevisionId);
			(await Refused(() => _sut.FinalizeAsync(As(Lead), link.Id))).Code.Should().Be("LogFinalized");
		}

		[Test]
		public async Task Pr596_a_reopen_whose_link_write_failed_completes_on_retry_without_opening_another_amendment()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			await _sut.FinalizeAsync(As(Lead), link.Id);
			// Records opened the amendment; the link transaction did not clear FinalizedOn.
			var amendment = await _records.OpenAmendmentAsync(Dept, Admin, link.RecordId);
			var amends = amendment.Record.AmendsRevisionId;
			Stored(link.Id).FinalizedOn.Should().NotBeNull();

			var before = await _sut.GetLogAsync(As(Admin), link.Id);
			before.Can.CanReopen.Should().BeTrue("a seated manager can complete it");
			before.Can.CanAddEntry.Should().BeFalse("entries are refused while the link still says finalized");

			var reopened = await _sut.ReopenAsync(As(Admin), link.Id);
			reopened.Log.FinalizedOn.Should().BeNull();
			reopened.Can.CanAddEntry.Should().BeTrue();
			Logs.Single().AmendsRevisionId.Should().Be(amends, "the same amendment, not another one");
			_audits.Single(a => a.LogType == (int)AuditLogTypes.ShiftLogReopened).Data.Should().Contain("\"Completed\":true");
			(await _sut.AddEntryAsync(As(Lead), link.Id, new ShiftLogEntryInput { Text = "Correction" })).Entries.Should().ContainSingle();
		}

		// ---------------------------------------------------------------- CR38 sign-off bound to the Records version

		[Test]
		public async Task Pr596_an_entry_added_while_the_signature_is_taken_leaves_the_log_unsigned()
		{
			var link = await OpenLogAsync();
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Returns(async (SignatureRequest r, SignatureProof p, CancellationToken _) =>
				{
					// A crew member adds an entry during the signature I/O.
					await _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Text = "Late entry" });
					return new SignatureResult { Outcome = SignatureOutcomes.Signed, Record = new SignatureRecord { SignatureRecordId = 950, SignerUserId = p.UserId, SignedOn = _clock.GetUtcNow().UtcDateTime, Level = (int)r.Use.Floor } };
				});

			(await Refused(() => _sut.SignHandoverAsync(As(Lead), link.Id, SignatureProof.SessionOnly(Lead, null, null), null))).Should()
				.Match<ShiftLogException>(e => e.StatusCode == 409 && e.Code == "Conflict");
			Stored(link.Id).HandoverSignedOn.Should().BeNull("the signature covered the entry count before the late entry");
			(await _sut.GetLogAsync(As(Lead), link.Id)).Can.CanSignHandover.Should().BeTrue("the lead signs the current content again");
		}

		// ---------------------------------------------------------------- CR78 anchor saves see every row

		private ShiftLogAnchor SeedAnchor(int index, bool active, int groupId = GroupId) => new ShiftLogAnchor
		{
			Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, CreatedOn = Utc(1, 0).AddMinutes(index), CreatedBy = Admin, Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId,
			GroupId = groupId, TimeZoneId = "Eastern Standard Time", IsActive = active, OpensFromUtc = Utc(1, 0), UpdatedOn = Utc(1, 0), Revision = 1
		};

		[Test]
		public async Task Pr596_anchor_saves_see_every_anchor_row_not_a_first_page_and_creation_is_capped()
		{
			for (var i = 0; i < ShiftLogService.MaxAnchors; i++) _rows.All.Add(SeedAnchor(i, false));
			var active = SeedAnchor(ShiftLogService.MaxAnchors, true);
			_rows.All.Add(active); // row 501: beyond a 500-row page
			var input = new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId, IsActive = true };

			(await Refused(() => _sut.SaveAnchorAsync(As(Admin), null, input))).Code.Should().Be("AnchorExists", "the active duplicate is found wherever it sits");
			(await Refused(() => _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.DailyGroup, GroupId = GroupId, DailyStartMinute = 420, IsActive = false })))
				.Code.Should().Be("TooManyAnchors", "a department keeps at most MaxAnchors rows, so every read covers them all");

			var edited = await _sut.SaveAnchorAsync(As(Admin), active.Id, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId, IsActive = false, Revision = 1 });
			edited.Id.Should().Be(active.Id, "an anchor beyond the first page is still edited, not AnchorNotFound");
			edited.IsActive.Should().BeFalse();
		}

		// ---------------------------------------------------------------- CR79 open amendment

		[Test]
		public async Task Pr596_an_open_amendment_without_a_stored_digest_shows_the_live_digest_not_an_empty_frozen_one()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			await _sut.FinalizeAsync(As(Lead), link.Id);
			await _sut.ReopenAsync(As(Admin), link.Id);
			// The amendment's draft holds no stored digest (a field the frozen revision lacked) and the Records seam answers nothing on reads.
			_h.Defs.Values.RemoveAll(v => v.FieldKey == "digest" && v.RevisionId == null);
			_digests.SeamOff = true;
			_digests.Calls = 6;

			var detail = await _sut.GetLogAsync(As(Lead), link.Id);
			detail.Activity.Frozen.Should().BeFalse("the amendment is editable; its finalize freezes what is computed now");
			detail.Activity.Sections.Single().Count.Should().Be(6);
			_digests.Viewers.Should().Contain(v => v != null && v.UserId == Lead, "labels are resolved as the viewer");
		}

		// ---------------------------------------------------------------- CR43 a log of a moved anchor

		[Test]
		public async Task Pr596_a_log_of_an_anchor_moved_to_another_group_lists_under_its_own_groups_name()
		{
			var link = await OpenLogAsync();
			var anchor = StoredAnchor();
			anchor.GroupId = 22; anchor.Revision++;

			(await _sut.ListAnchorsAsync(As(Crew2))).Should().BeEmpty("the anchor now belongs to another group");
			var logs = await _sut.ListLogsAsync(As(Crew2));
			logs.Should().ContainSingle(l => l.Id == link.Id);
			logs.Single().GroupName.Should().Be("Station 1", "the log keeps the group it opened for (the page lists it outside the anchors' sections)");
		}
	}
}
