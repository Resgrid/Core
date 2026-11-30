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
using Resgrid.Model.Events;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #596 review round 2 (fork C), on the ShiftLogServiceTests harness: the handover sign-off and the Records draft writes share the
	/// record's row version as a fence (no summary commits over a signed handover, no draft change slips in before the sign-off commits); the
	/// member who finalized stays the finalizer when another completes the link; a finalize completion after Records reopened is refused; a log
	/// whose Opened claim failed is claimed later, and a claimed Opened event survives a failed publish (domain event outbox); a Protected digest
	/// that Records withholds is withheld on the log page too.
	/// </summary>
	public partial class ShiftLogServiceTests
	{
		private static SignatureProof LeadProof() => SignatureProof.SessionOnly(Lead, null, null);

		private IEnumerable<DomainEventOutboxEntry> ShiftLogOutboxRows => _h.Store.Outbox.Where(e => e.ProducerSubsystem == "ShiftLogs");

		// ---------------------------------------------------------------- IN4735336957 summary save vs. sign-off

		[Test]
		public async Task Pr596R2_a_summary_save_that_checked_the_link_before_the_sign_off_never_commits_after_it()
		{
			var link = await OpenLogAsync();
			// The summary save passed its sign-off check; the lead signs while the save is on its way to Records (inside Records' save, before its
			// version guard).
			var signed = false;
			_h.Authorization.Setup(a => a.CanUserViewRecordAsync(It.IsAny<string>(), It.IsAny<string>(), Dept)).Returns(async (string _, string _, int _) =>
			{
				if (!signed) { signed = true; await _sut.SignHandoverAsync(As(Lead), link.Id, LeadProof(), null); }
				return true;
			});

			(await Refused(() => _sut.SaveHandoverSummaryAsync(As(Crew2), link.Id, "Written after the lead signed"))).Should()
				.Match<ShiftLogException>(e => e.StatusCode == 409 && e.Code == "AlreadySigned");
			signed.Should().BeTrue();
			Stored(link.Id).HandoverSignedOn.Should().NotBeNull();
			_h.Defs.Values.Where(v => v.FieldKey == "summary" && v.RevisionId == null && v.LongTextValue == "Written after the lead signed").Should()
				.BeEmpty("the signed handover keeps the summary the lead reviewed");
		}

		[Test]
		public async Task Pr596R2_a_summary_saved_before_the_sign_off_commits_refuses_the_sign_off_and_a_later_one_is_refused()
		{
			var link = await OpenLogAsync();
			await _sut.SaveHandoverSummaryAsync(As(Crew2), link.Id, "Before the signature");
			var signed = await _sut.SignHandoverAsync(As(Lead), link.Id, LeadProof(), null);
			signed.Log.HandoverSignedOn.Should().NotBeNull();
			(await Refused(() => _sut.SaveHandoverSummaryAsync(As(Crew2), link.Id, "After the signature"))).Code.Should().Be("AlreadySigned");
			(await _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Text = "Entries stay addable after the sign-off" })).Entries.Should().ContainSingle();
		}

		// ---------------------------------------------------------------- IN4735336967 draft change between the re-check and the link commit

		[Test]
		public async Task Pr596R2_an_entry_saved_just_before_the_sign_off_commits_leaves_the_log_unsigned()
		{
			var link = await OpenLogAsync();
			// The entry lands after the signature I/O, once the sign-off holds the department lock and before its link write.
			var landed = false;
			_rows.OnLock = async () =>
			{
				if (landed) return;
				landed = true;
				await _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Text = "Landed before the link commit" });
			};

			(await Refused(() => _sut.SignHandoverAsync(As(Lead), link.Id, LeadProof(), null))).Should()
				.Match<ShiftLogException>(e => e.StatusCode == 409 && e.Code == "Conflict");
			_rows.OnLock = null;
			landed.Should().BeTrue();
			Stored(link.Id).HandoverSignedOn.Should().BeNull("the signature covered the entry count before the entry");
			var detail = await _sut.GetLogAsync(As(Lead), link.Id);
			detail.Entries.Should().ContainSingle();
			detail.Can.CanSignHandover.Should().BeTrue("the lead signs the current content again");
			(await _sut.SignHandoverAsync(As(Lead), link.Id, LeadProof(), null)).Log.HandoverSignedOn.Should().NotBeNull();
		}

		// ---------------------------------------------------------------- IN4735336970 the finalizer of a completed finalize

		[Test]
		public async Task Pr596R2_a_finalize_another_manager_completes_keeps_the_member_who_finalized_as_the_finalizer()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			// Records commits the lead's finalize; the link transaction after it fails.
			var failed = false;
			_rows.OnLock = () =>
			{
				if (!failed && Logs.Single().State == (int)RmsRecordState.Finalized) { failed = true; throw new InvalidOperationException("The link write failed."); }
				return Task.CompletedTask;
			};
			await FluentActions.Awaiting(() => _sut.FinalizeAsync(As(Lead), link.Id)).Should().ThrowAsync<InvalidOperationException>();
			_rows.OnLock = null;
			Stored(link.Id).FinalizedOn.Should().BeNull();
			(await _sut.GetLogAsync(As(Admin), link.Id)).Log.FinalizedByUserId.Should().BeNull("a finalize in progress shows no finalizer");

			var completed = await _sut.FinalizeAsync(As(Admin), link.Id);
			completed.Log.FinalizedByUserId.Should().Be(Lead, "the lead finalized the log; the administrator only completed the link");
			_h.Store.Revisions.Should().ContainSingle("the record is not finalized a second time");
			var audit = _audits.Single(a => a.LogType == (int)AuditLogTypes.ShiftLogFinalized);
			audit.UserId.Should().Be(Admin);
			audit.Data.Should().Contain("\"Completed\":true").And.Contain("\"FinalizedByUserId\":\"" + Lead + "\"").And.Contain("\"CompletedByUserId\":\"" + Admin + "\"");

			(await Refused(() => _sut.MarkReviewedAsync(As(Lead), link.Id, Stored(link.Id).Revision))).Should()
				.Match<ShiftLogException>(e => e.StatusCode == 403 && e.Code == "SeparationOfDuties");
			(await _sut.MarkReviewedAsync(As(Admin), link.Id, Stored(link.Id).Revision)).Log.ReviewedByUserId.Should().Be(Admin, "completing the link is not finalizing it");
		}

		[Test]
		public async Task Pr596R2_a_finalize_records_refuses_leaves_no_finalizer_behind()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			// Records refuses: another write moved the record's version between the lead's read and the finalize (a stored copy at the next version).
			var moved = false;
			_rows.OnLock = () =>
			{
				if (moved) return Task.CompletedTask;
				moved = true;
				var current = Logs.Single();
				var next = Newtonsoft.Json.JsonConvert.DeserializeObject<RmsOperationalRecord>(Newtonsoft.Json.JsonConvert.SerializeObject(current));
				next.RowVersion = current.RowVersion + 1;
				_h.Store.Records.Remove(current); _h.Store.Records.Add(next);
				return Task.CompletedTask;
			};
			(await Refused(() => _sut.FinalizeAsync(As(Lead), link.Id))).Code.Should().Be("Conflict");
			moved.Should().BeTrue();
			Logs.Single().State.Should().NotBe((int)RmsRecordState.Finalized);
			_rows.OnLock = null;
			Stored(link.Id).FinalizedByUserId.Should().BeNull("the lead did not finalize the log");
			(await _sut.FinalizeAsync(As(Admin), link.Id)).Log.FinalizedByUserId.Should().Be(Admin);
		}

		// ---------------------------------------------------------------- IN4735336978 finalize completion after Records reopened

		[Test]
		public async Task Pr596R2_a_finalize_whose_record_was_reopened_before_its_link_write_is_refused_not_completed_over_the_amendment()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			// After Records finalized the lead's log and before the lead's link write, the administrator reopens it (Records and the link).
			var reopened = false;
			_rows.OnLock = async () =>
			{
				var record = Logs.Single();
				if (reopened || record.State != (int)RmsRecordState.Finalized || record.AmendsRevisionId != null) return;
				reopened = true;
				await _sut.ReopenAsync(As(Admin), link.Id);
			};

			(await Refused(() => _sut.FinalizeAsync(As(Lead), link.Id))).Should().Match<ShiftLogException>(e => e.StatusCode == 409 && e.Code == "Conflict");
			_rows.OnLock = null;
			reopened.Should().BeTrue();
			Logs.Single().AmendsRevisionId.Should().NotBeNull("Records holds an editable amendment");
			Stored(link.Id).FinalizedOn.Should().BeNull("the stale completion never marks the link finalized over the amendment");
			var detail = await _sut.GetLogAsync(As(Lead), link.Id);
			detail.Can.CanAddEntry.Should().BeTrue();
			detail.Can.CanReopen.Should().BeFalse("nothing is left half-done");

			// The amendment is finalized again: that finalize completes its own link.
			(await _sut.FinalizeAsync(As(Lead), link.Id)).Log.FinalizedOn.Should().NotBeNull();
		}

		[Test]
		public async Task Pr596R2_a_finalize_completion_still_runs_while_records_is_finalized_at_the_revision_it_read()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			var record = Logs.Single();
			await _records.FinalizeAsync(Dept, Admin, record.RmsOperationalRecordId, record.RowVersion, null, null, null);

			var completed = await _sut.FinalizeAsync(As(Lead), link.Id);
			completed.Log.FinalizedOn.Should().NotBeNull();
			completed.Log.FinalizedByUserId.Should().Be(Lead, "no member started it here: the one completing it is recorded");
		}

		// ---------------------------------------------------------------- IN4735336984 Opened stays retryable

		[Test]
		public async Task Pr596R2_a_log_whose_opened_claim_failed_is_claimed_and_announced_by_the_next_sweep()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			// The draft is made; the claim's write fails (the record exists when its transaction takes the lock).
			var failed = false;
			_rows.OnLock = () =>
			{
				if (!failed && Logs.Any()) { failed = true; throw new InvalidOperationException("The claim write failed."); }
				return Task.CompletedTask;
			};
			(await _sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(1);
			_rows.OnLock = null;
			failed.Should().BeTrue();
			Logs.Should().ContainSingle();
			_published.Should().BeEmpty();
			var link = _rows.Of<ShiftLogLink>().Single();
			link.Revision.Should().Be(1, "nothing of the claim committed");

			(await _sut.SweepDepartmentAsync(Dept)).AlreadyOpen.Should().Be(1);
			_published.Should().ContainSingle(e => e.Change == ShiftLogWorkflowChanges.Opened && e.RecordId == link.RecordId, "the next sweep claims the usable log");

			(await _sut.SweepDepartmentAsync(Dept)).AlreadyOpen.Should().Be(1);
			await _sut.GetLogAsync(As(Lead), link.Id);
			_published.Should().HaveCount(1, "raised once");
		}

		[Test]
		public async Task Pr596R2_the_log_page_claims_a_log_whose_opened_claim_failed()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			var failed = false;
			_rows.OnLock = () =>
			{
				if (!failed && Logs.Any()) { failed = true; throw new InvalidOperationException("The claim write failed."); }
				return Task.CompletedTask;
			};
			await _sut.SweepDepartmentAsync(Dept);
			_rows.OnLock = null;
			_published.Should().BeEmpty();

			var link = _rows.Of<ShiftLogLink>().Single();
			(await _sut.GetLogAsync(As(Lead), link.Id)).Log.Revision.Should().Be(2);
			_published.Should().ContainSingle(e => e.Change == ShiftLogWorkflowChanges.Opened);
			await _sut.GetLogAsync(As(Crew2), link.Id);
			_published.Should().HaveCount(1);
		}

		[Test]
		public async Task Pr596R2_a_command_on_a_log_whose_opened_claim_failed_claims_it_before_its_own_link_write()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			var failed = false;
			_rows.OnLock = () =>
			{
				if (!failed && Logs.Any()) { failed = true; throw new InvalidOperationException("The claim write failed."); }
				return Task.CompletedTask;
			};
			await _sut.SweepDepartmentAsync(Dept);
			_rows.OnLock = null;
			var link = _rows.Of<ShiftLogLink>().Single();

			// The lead signs straight away (an API client, no page view first): the sign-off's own link write would hide the unclaimed state.
			await _sut.SignHandoverAsync(As(Lead), link.Id, LeadProof(), null);
			_published.Select(e => e.Change).Should().Equal(ShiftLogWorkflowChanges.Opened, ShiftLogWorkflowChanges.HandoverSigned);
		}

		[Test]
		public async Task Pr596R2_a_claimed_opened_event_whose_publish_failed_is_raised_from_the_outbox_by_the_worker()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			// The post-commit dispatch does not get through (a consumer failure; a process that stops after the commit leaves the row the same way).
			var deliveries = 0;
			_events.Setup(e => e.SendMessageAsync(It.IsAny<DomainEventDispatchedEvent>())).Returns<DomainEventDispatchedEvent>(d =>
			{
				if (deliveries++ == 0) throw new InvalidOperationException("The dispatch failed.");
				return _outboxListener.OnDispatchedAsync(d);
			});

			(await _sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(1);
			_published.Should().BeEmpty("the publish did not get through");
			var row = ShiftLogOutboxRows.Should().ContainSingle("the claim wrote the event's outbox row").Which;
			row.State.Should().Be((int)DomainEventOutboxState.Pending);
			row.AggregateId.Should().Be(_rows.Of<ShiftLogLink>().Single().Id);
			row.TriggerEventType.Should().BeNull("the outbox's own workflow path leaves it to the shift log listener");

			// Worker command 40's sweep, once the backoff is over.
			row.NextAttemptOn = null;
			(await _outbox.DispatchPendingAsync("worker-40", 10)).Should().Be(1);
			_published.Should().ContainSingle(e => e.Change == ShiftLogWorkflowChanges.Opened && e.DepartmentId == Dept && e.GroupId == GroupId);
			row.State.Should().Be((int)DomainEventOutboxState.Dispatched);

			(await _sut.SweepDepartmentAsync(Dept)).AlreadyOpen.Should().Be(1);
			ShiftLogOutboxRows.Should().ContainSingle("the claim is made once");
		}

		[Test]
		public async Task Pr596R2_a_new_logs_opened_event_is_an_outbox_row_dispatched_right_after_the_claim_commits()
		{
			var link = await OpenLogAsync();
			var row = ShiftLogOutboxRows.Should().ContainSingle().Which;
			row.EventName.Should().Be("ShiftLogOpened");
			row.State.Should().Be((int)DomainEventOutboxState.Dispatched, "dispatched right after the commit");
			_published.Should().ContainSingle(e => e.Change == ShiftLogWorkflowChanges.Opened && e.RecordId == link.RecordId && e.AnchorId == link.AnchorId);
			link.Revision.Should().Be(2);
		}

		// ---------------------------------------------------------------- IN4735336988 a withheld Protected digest on the log page

		[Test]
		public async Task Pr596R2_a_digest_records_withholds_is_withheld_on_the_log_page_and_never_computed_again()
		{
			var link = await OpenLogAsync();
			// A Protected digest field this reader cannot reveal: Records shapes the sealed value as the withheld cell.
			_h.Defs.Values.Add(new RmsRecordValue
			{
				RmsRecordValueId = Guid.NewGuid().ToString(), DepartmentId = Dept, ProtectionId = Guid.NewGuid().ToString(), RecordId = link.RecordId, RecordKind = (int)RmsRecordKind.Operational,
				RmsRecordDefinitionVersionId = _h.Defs.Values.First(v => v.RecordId == link.RecordId).RmsRecordDefinitionVersionId, FieldKey = "digest", Ordinal = 0, ValueType = (int)RmsFieldType.ActivityDigest,
				IsProtected = true, ProtectedEnvelope = ProtectedDataEnvelope.Prefix + "sealed-digest", ProtectionRequired = true, CreatedOn = Utc(28, 12), ModifiedOn = Utc(28, 12), RowVersion = 1
			});

			var detail = await _sut.GetLogAsync(As(Crew2), link.Id);
			detail.Activity.Withheld.Should().BeTrue();
			detail.Activity.Sections.Should().BeEmpty("the digest's references and counts are withheld, not computed again from module data");
			detail.Activity.Fingerprint.Should().BeNull();
			(await _sut.GetDigestAsync(As(Crew2), link.RecordId)).Sections.Should().BeEmpty();
			detail.OpenTasks.Withheld.Should().BeFalse("a Standard digest is unaffected");
			detail.OpenTasks.Sections.Should().NotBeEmpty();
		}
	}
}
