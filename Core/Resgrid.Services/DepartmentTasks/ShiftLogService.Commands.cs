using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Services.Records;

namespace Resgrid.Services
{
	public sealed partial class ShiftLogService
	{
		public const string DefaultHandoverStatement = "I hand over this shift: the log's entries and activity are complete to the best of my knowledge.";

		// ---------------------------------------------------------------- anchors (licensed, a seated department administrator)

		public async Task<ShiftLogAnchorView> SaveAnchorAsync(DepartmentTaskActor actor, string anchorId, ShiftLogAnchorInput input)
		{
			if (input == null) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireSeat(ctx);
			if (!ctx.IsAdmin) throw Fail(403, "PermissionRequired");

			var kind = input.Kind;
			if (kind != (int)ShiftLogAnchorKinds.ShiftGroup && kind != (int)ShiftLogAnchorKinds.DailyGroup && kind != (int)ShiftLogAnchorKinds.Crew) throw Fail(400, "InvalidInput");
			var group = input.GroupId > 0 ? await _groups.GetGroupByIdAsync(input.GroupId, false) : null;
			if (group == null || group.DepartmentId != ctx.DepartmentId) throw Fail(400, "GroupNotFound");
			int? shiftId = null, startMinute = null;
			string crew = null;
			if (kind == (int)ShiftLogAnchorKinds.Crew)
			{
				// SM3 crew (D37): a crew label bound to at least one shift, in a group on one of those shifts. Windows follow the label's shifts.
				crew = await CrewAnchorLabelAsync(ctx.DepartmentId, input.Crew, group.DepartmentGroupId);
			}
			else if (kind == (int)ShiftLogAnchorKinds.ShiftGroup)
			{
				var shift = input.ShiftId.HasValue && input.ShiftId.Value > 0 ? await _shifts.GetShiftByIdAsync(input.ShiftId.Value) : null;
				if (shift == null || shift.DepartmentId != ctx.DepartmentId) throw Fail(400, "ShiftNotFound");
				// The group must be one of the shift's groups: its roster is the crew.
				if (shift.Groups != null && shift.Groups.Count > 0 && !shift.Groups.Any(g => g != null && g.DepartmentGroupId == group.DepartmentGroupId)) throw Fail(400, "GroupNotOnShift");
				shiftId = shift.ShiftId;
			}
			else
			{
				if (!input.DailyStartMinute.HasValue || input.DailyStartMinute.Value < 0 || input.DailyStartMinute.Value > 1439) throw Fail(400, "InvalidStartTime");
				startMinute = input.DailyStartMinute.Value;
			}

			// The add-on's definition is installed (and published) on first use, by the administrator saving the anchor.
			await EnsureDefinitionAsync(ctx.DepartmentId, ctx.UserId);

			var now = Now;
			var saved = await WriteAsync(ctx.DepartmentId, async after =>
			{
				// Under the department lock: the duplicate test reads every active anchor of the same kind, group and shift (a filtered read, not a
				// page of the department's anchors), and the edited anchor is read by its id. A Crew anchor is unique per group and label.
				if (input.IsActive)
				{
					var same = (await _rows.ListAsync<ShiftLogAnchor>(ctx.DepartmentId, new { IsActive = true, Kind = kind, GroupId = group.DepartmentGroupId, ShiftId = shiftId }, 0, MaxAnchors))
						?? new List<ShiftLogAnchor>();
					if (same.Any(a => a.DepartmentId == ctx.DepartmentId && a.IsActive && a.Kind == kind && a.GroupId == group.DepartmentGroupId && a.ShiftId == shiftId
						&& string.Equals(a.Crew ?? string.Empty, crew ?? string.Empty, StringComparison.OrdinalIgnoreCase)
						&& !string.Equals(a.Id, anchorId, StringComparison.OrdinalIgnoreCase)))
						throw Fail(409, "AnchorExists");
				}

				ShiftLogAnchor anchor;
				object before = null;
				if (string.IsNullOrWhiteSpace(anchorId))
				{
					if (await _rows.CountAsync<ShiftLogAnchor>(ctx.DepartmentId) >= MaxAnchors) throw Fail(409, "TooManyAnchors");
					anchor = new ShiftLogAnchor
					{
						Id = Guid.NewGuid().ToString("D"), DepartmentId = ctx.DepartmentId, CreatedOn = now, CreatedBy = ctx.UserId, Kind = kind, ShiftId = shiftId,
						GroupId = group.DepartmentGroupId, DailyStartMinute = startMinute, Crew = crew, TimeZoneId = ctx.Department?.TimeZone, IsActive = input.IsActive,
						OpensFromUtc = now, UpdatedOn = now, Revision = 1
					};
					await _rows.InsertAsync(anchor);
				}
				else
				{
					anchor = await AnchorRowAsync(ctx.DepartmentId, anchorId) ?? throw Fail(404, "AnchorNotFound");
					if (input.Revision != anchor.Revision) throw Fail(409, "Conflict");
					before = new { anchor.Kind, anchor.ShiftId, anchor.GroupId, anchor.DailyStartMinute, anchor.Crew, anchor.IsActive, anchor.TimeZoneId };
					var reshaped = anchor.Kind != kind || anchor.ShiftId != shiftId || anchor.GroupId != group.DepartmentGroupId || anchor.DailyStartMinute != startMinute
						|| !string.Equals(anchor.Crew ?? string.Empty, crew ?? string.Empty, StringComparison.Ordinal);
					// Switched back on, or reshaped: nothing from before now opens (no backfill).
					if (input.IsActive && (!anchor.IsActive || reshaped)) anchor.OpensFromUtc = now;
					anchor.Kind = kind; anchor.ShiftId = shiftId; anchor.GroupId = group.DepartmentGroupId; anchor.DailyStartMinute = startMinute; anchor.Crew = crew; anchor.IsActive = input.IsActive;
					anchor.TimeZoneId = ctx.Department?.TimeZone ?? anchor.TimeZoneId;
					var expected = anchor.Revision;
					anchor.Revision = expected + 1;
					anchor.UpdatedOn = now;
					if (!await _rows.UpdateAsync(anchor, expected)) throw Fail(409, "Conflict");
				}
				await AuditAsync(ctx.Actor, AuditAnchorChanged, anchor.Id, new
				{
					Before = before, After = new { anchor.Kind, anchor.ShiftId, anchor.GroupId, anchor.DailyStartMinute, anchor.Crew, anchor.IsActive, anchor.TimeZoneId }
				});
				return anchor;
			});
			return AnchorView(saved, await LabelsAsync(ctx.DepartmentId, new[] { saved }));
		}

		/// <summary>The department's Shift log definition, installed from the add-on template and published when missing (409 when Records refuses).</summary>
		private async Task<RmsRecordDefinitionVersion> EnsureDefinitionAsync(int departmentId, string userId)
		{
			try
			{
				var current = await _definitions.GetCurrentPublishedAsync(departmentId, ShiftLogRules.DefinitionKey);
				if (current != null) return current;
				// Installed in the language of the administrator who sets the log up; the department can reword it afterwards.
				var culture = System.Globalization.CultureInfo.CurrentUICulture.Name;
				var text = RecordTemplateCatalog.TextFor(culture);
				var aggregate = await _definitions.GetAsync(departmentId, ShiftLogRules.DefinitionKey)
					?? await _definitions.CreateFromAddOnTemplateAsync(departmentId, userId, new RecordDefinitionCreateInput
					{
						DefinitionKey = ShiftLogRules.DefinitionKey, Name = text("Shift log"), Category = text("Workforce"), TemplateKey = ShiftLogRules.TemplateKey, JurisdictionProfileKey = "generic",
						Locale = SeedContentLocalization.Ships(SeedContentLocalization.RecordTemplates, culture) ? culture : null
					});
				if (aggregate?.Definition == null || aggregate.Definition.IsRetired) throw Fail(409, "RecordsDefinitionUnavailable");
				var draft = aggregate.Draft;
				if (draft == null) throw Fail(409, "RecordsDefinitionUnavailable");
				return await _definitions.PublishAsync(departmentId, userId, ShiftLogRules.DefinitionKey, draft.Version, draft.RowVersion);
			}
			catch (ShiftLogException) { throw; }
			catch (Exception ex) when (ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
			{
				Framework.Logging.LogException(ex, $"The shift log definition could not be installed for department {departmentId}.");
				throw Fail(409, "RecordsDefinitionUnavailable");
			}
		}

		// ---------------------------------------------------------------- entries and summary (licensed, crew or a seated manager)

		private static void RequireCrewOrSeatedManager(Ctx ctx, ShiftLogLink link)
		{
			if (link.RosterUserIds.Contains(ctx.UserId, StringComparer.OrdinalIgnoreCase) || ctx.IsSeatedManagerOf(link.GroupId)) return;
			if (ctx.IsManagerOf(link.GroupId)) throw Fail(403, "SeatRequired");
			throw Fail(403, "CrewRequired");
		}

		public async Task<ShiftLogDetail> AddEntryAsync(DepartmentTaskActor actor, string logId, ShiftLogEntryInput input)
		{
			if (input == null) throw Fail(400, "InvalidInput");
			var (ctx, link, anchor, next) = await VisibleAsync(actor, logId, true);
			RequireCrewOrSeatedManager(ctx, link);
			if (link.FinalizedOn != null) throw Fail(409, "LogFinalized");
			var text = string.IsNullOrWhiteSpace(input.Text) ? null : input.Text.Trim();
			if (text == null) throw Fail(400, "InvalidInput");
			if (text.Length > ShiftLogRules.EntryTextMaxLength) throw Fail(400, "TextTooLong");
			var now = Now;
			var at = input.TimeUtc.HasValue ? (input.TimeUtc.Value.Kind == DateTimeKind.Local ? input.TimeUtc.Value.ToUniversalTime() : DateTime.SpecifyKind(input.TimeUtc.Value, DateTimeKind.Utc)) : now;
			var latest = link.WindowEndUtc + ShiftLogRules.EntrySlack < now.AddMinutes(5) ? link.WindowEndUtc + ShiftLogRules.EntrySlack : now.AddMinutes(5);
			if (at < link.WindowStartUtc - ShiftLogRules.EntrySlack || at > latest) throw Fail(400, "InvalidTime");
			var category = string.IsNullOrWhiteSpace(input.Category) ? "general" : input.Category.Trim().ToLowerInvariant();

			// Entries stay addable after the sign-off (by design, CR38); never after the link is finalized.
			await SaveValuesAsync(ctx.Department, link, row => { if (row.FinalizedOn != null) throw Fail(409, "LogFinalized"); }, (inputs, aggregate) =>
			{
				var rows = EntryRows(aggregate);
				if (rows.Count >= ShiftLogRules.MaxEntries) throw Fail(409, "TooManyEntries");
				var rowKey = "e" + Guid.NewGuid().ToString("N").Substring(0, 12);
				var ordinal = rows.Count == 0 ? 0 : rows.Max(r => r.Ordinal) + 1;
				inputs.Add(new RecordValueInput { SectionKey = EntriesSection, FieldKey = FieldTime, RowKey = rowKey, Ordinal = ordinal, Value = at.ToString("O", CultureInfo.InvariantCulture), OffsetMinutes = 0 });
				inputs.Add(new RecordValueInput { SectionKey = EntriesSection, FieldKey = FieldCategory, RowKey = rowKey, Ordinal = ordinal, Value = category });
				inputs.Add(new RecordValueInput { SectionKey = EntriesSection, FieldKey = FieldText, RowKey = rowKey, Ordinal = ordinal, Value = text });
				inputs.Add(new RecordValueInput { SectionKey = EntriesSection, FieldKey = FieldAuthor, RowKey = rowKey, Ordinal = ordinal, ReferenceId = ctx.UserId });
			});
			return await DetailAsync(ctx, await LinkRowAsync(ctx.DepartmentId, link.Id), anchor, next);
		}

		public async Task<ShiftLogDetail> SaveHandoverSummaryAsync(DepartmentTaskActor actor, string logId, string summary)
		{
			var (ctx, link, anchor, next) = await VisibleAsync(actor, logId, true);
			RequireCrewOrSeatedManager(ctx, link);
			if (link.FinalizedOn != null) throw Fail(409, "LogFinalized");
			if (link.HandoverSignedOn != null) throw Fail(409, "AlreadySigned");
			var text = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim();
			if (text != null && text.Length > ShiftLogRules.SummaryMaxLength) throw Fail(400, "TextTooLong");
			// The checks above again, on the link as it stands after each Records read (SaveValuesAsync): a sign-off that commits while this save
			// runs moves the record's version, so the save either lands first (the sign-off is then refused) or is refused here (AlreadySigned).
			await SaveValuesAsync(ctx.Department, link, row =>
			{
				if (row.FinalizedOn != null) throw Fail(409, "LogFinalized");
				if (row.HandoverSignedOn != null) throw Fail(409, "AlreadySigned");
			}, (inputs, aggregate) =>
			{
				// The records layer's sentinel policy: an editor who cannot reveal a sealed row posts nothing for it. A new text over a withheld
				// summary would replace content this member never saw, so it is refused (409 SummaryWithheld); posting nothing keeps it as it is.
				if (aggregate.Values?.Scalar(FieldSummary)?.Withheld == true)
				{
					if (text != null) throw Fail(409, "SummaryWithheld");
					return;
				}
				inputs.RemoveAll(i => string.Equals(i.FieldKey, FieldSummary, StringComparison.OrdinalIgnoreCase));
				// An empty summary clears a readable one.
				inputs.Add(new RecordValueInput { SectionKey = HandoverSection, FieldKey = FieldSummary, Value = text ?? string.Empty });
			});
			return await DetailAsync(ctx, await LinkRowAsync(ctx.DepartmentId, link.Id), anchor, next);
		}

		// ---------------------------------------------------------------- handover (L1 sign-off, incoming acknowledgement)

		public async Task<ShiftLogDetail> SignHandoverAsync(DepartmentTaskActor actor, string logId, SignatureProof proof, string statement)
		{
			var (ctx, link, anchor, next) = await VisibleAsync(actor, logId, true);
			if (proof == null || !Same(proof.UserId, ctx.UserId)) throw Fail(400, "InvalidInput");
			if (link.FinalizedOn != null) throw Fail(409, "LogFinalized");
			if (link.HandoverSignedOn != null) throw Fail(409, "AlreadySigned");
			var lead = await IsCrewLeadAsync(ctx, link);
			if (!lead && !ctx.IsSeatedManagerOf(link.GroupId)) throw Fail(403, ctx.IsManagerOf(link.GroupId) ? "SeatRequired" : "CrewLeadRequired");

			var aggregate = await RecordOrNullAsync(ctx.DepartmentId, link.RecordId) ?? throw Fail(404, "LogNotFound");
			if (!IsEditable(aggregate)) throw Fail(409, "LogFinalized");
			var reviewedVersion = aggregate.Record.RowVersion;
			var entries = EntryRows(aggregate).Count;
			var activity = await DigestViewAsync(link, aggregate, FieldDigest, ShiftLogDigestKinds.Activity, ctx.Actor);
			var openTasks = await DigestViewAsync(link, aggregate, FieldOpenTasks, ShiftLogDigestKinds.OpenTasks, ctx.Actor);
			var artifact = ShiftLogRules.HandoverArtifact(link, entries, activity?.Fingerprint, ctx.UserId);
			var text = string.IsNullOrWhiteSpace(statement) ? DefaultHandoverStatement : statement.Trim();
			if (text.Length > 1000) text = text.Substring(0, 1000);

			var result = await _signatures.SignAsync(new SignatureRequest
			{
				DepartmentId = ctx.DepartmentId, Use = SignatureUse.ShiftLogHandover, SubjectId = link.Id, ArtifactSha256 = SignaturePolicy.HashArtifact(artifact), StatementText = text
			}, proof);
			if (result?.Succeeded != true) throw Fail(403, "Signature" + (result?.Outcome ?? SignatureOutcomes.InvalidRequest));

			var signed = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await LinkRowAsync(ctx.DepartmentId, link.Id);
				if (row.HandoverSignedOn != null) throw Fail(409, "AlreadySigned");
				if (row.FinalizedOn != null) throw Fail(409, "LogFinalized");
				// The signature binds the Records version read above (its entry count and digest fingerprint). Under this department lock, which every
				// Records write also takes, the record's row version moves from that version to the next with the sign-off, in one transaction. A
				// draft write that committed since the review (an entry or summary saved while the signature was taken) leaves the log unsigned: the
				// lead signs the current content again (409 Conflict; the signature record stays as evidence of the refused attempt). A write still to
				// come against the reviewed version (a summary save that checked the link before this commit) fails Records' version guard and
				// finds the signed link on its retry (SaveValuesAsync), so the signed handover is the content the lead reviewed.
				if (!await _recordRows.TryBumpRowVersionAsync(ctx.DepartmentId, link.RecordId, reviewedVersion)) throw Fail(409, "Conflict");
				row.HandoverSignedByUserId = ctx.UserId; row.HandoverSignedOn = result.Record.SignedOn == default ? Now : result.Record.SignedOn; row.HandoverSignatureId = result.Record.SignatureRecordId;
				await SaveLinkAsync(row);
				after.Add(() => { Publish(ctx.Access, Workflow(row, anchor, ShiftLogWorkflowChanges.HandoverSigned, entries, openTasks?.Sections.Sum(s => s.Count) ?? 0)); return Task.CompletedTask; });
				return row;
			});
			return await DetailAsync(ctx, signed, anchor, next);
		}

		public async Task<ShiftLogDetail> AcknowledgeHandoverAsync(DepartmentTaskActor actor, string logId)
		{
			var (ctx, link, anchor, next) = await VisibleAsync(actor, logId, true);
			if (link.HandoverSignedOn == null) throw Fail(409, "HandoverNotSigned");
			if (link.AcknowledgedOn != null) throw Fail(409, "AlreadyAcknowledged");
			if (Same(link.HandoverSignedByUserId, ctx.UserId)) throw Fail(403, "NextCrewRequired");
			next ??= await NextCrewAsync(ctx.Department, link, anchor);
			if (!next.Contains(ctx.UserId, StringComparer.OrdinalIgnoreCase) && !ctx.IsSeatedManagerOf(link.GroupId))
				throw Fail(403, ctx.IsManagerOf(link.GroupId) ? "SeatRequired" : "NextCrewRequired");
			var aggregate = await RecordOrNullAsync(ctx.DepartmentId, link.RecordId);
			var entries = EntryRows(aggregate).Count;

			var acknowledged = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await LinkRowAsync(ctx.DepartmentId, link.Id);
				if (row.AcknowledgedOn != null) throw Fail(409, "AlreadyAcknowledged");
				row.AcknowledgedByUserId = ctx.UserId; row.AcknowledgedOn = Now;
				await SaveLinkAsync(row);
				after.Add(() => { Publish(ctx.Access, Workflow(row, anchor, ShiftLogWorkflowChanges.HandoverAcknowledged, entries, 0)); return Task.CompletedTask; });
				return row;
			});
			return await DetailAsync(ctx, acknowledged, anchor, next);
		}

		// ---------------------------------------------------------------- finalize and reopen (a seat held by the acting member, D33)

		public async Task<ShiftLogDetail> FinalizeAsync(DepartmentTaskActor actor, string logId)
		{
			var (ctx, link, anchor, next) = await VisibleAsync(actor, logId, true);
			RequireSeat(ctx);
			if (!ctx.IsManagerOf(link.GroupId) && !await IsCrewLeadAsync(ctx, link)) throw Fail(403, "CrewLeadRequired");
			var aggregate = await RecordOrNullAsync(ctx.DepartmentId, link.RecordId) ?? throw Fail(404, "LogNotFound");
			// Records finalized but the link not (the link transaction failed after Records committed, or the record was finalized from Records):
			// the retry completes the link for the revision Records stored, without finalizing again. The finalizer recorded is the member who
			// started that finalize when it came through here (stored on the link before Records was called); the member completing it is the
			// audit row's actor (CompletedByUserId), never the finalizer, so separation of duties still keeps the original finalizer from review.
			var completing = IsFinalized(aggregate) && link.FinalizedOn == null;
			if (!completing && (IsFinalized(aggregate) || !IsEditable(aggregate) || link.FinalizedOn != null)) throw Fail(409, "LogFinalized");
			var amendment = completing ? aggregate.Record.RevisionCount > 1 : aggregate.Record.AmendsRevisionId != null;
			if (!completing)
			{
				var writer = WriterOf(ctx.Department);
				var revisionsBefore = aggregate.Record.RevisionCount;
				await MarkFinalizingAsync(ctx, link.Id);
				try
				{
					// The record's computed fields (activity digest, open tasks, crew, handover) are frozen into the revision by Records here.
					aggregate = await _records.FinalizeAsync(ctx.DepartmentId, writer, link.RecordId, aggregate.Record.RowVersion, null, amendment ? ReopenReasonCode : null, null) ?? aggregate;
				}
				catch (Exception ex) when (ex is RecordConcurrencyException || ex is RecordTransitionException || ex is UnauthorizedAccessException || ex is ArgumentException)
				{
					// Records refused (nothing of the finalize committed): this member did not finalize the log.
					await ClearFinalizingAsync(ctx, link.Id);
					if (ex is RecordConcurrencyException) throw Fail(409, "Conflict");
					if (ex is RecordTransitionException) throw Fail(409, "LogFinalized");
					if (ex is UnauthorizedAccessException) throw Fail(409, "RecordsWriterUnavailable");
					throw Fail(400, "FinalizeInvalid");
				}
				// Records hands back the record as read after its commit: a revision other than the one this call wrote (reopened and finalized
				// again meanwhile) is not this call's to complete; the finalize that wrote it completes its own link.
				if (aggregate.Record.RevisionCount != revisionsBefore + 1) throw Fail(409, "Conflict");
			}
			var revisionId = aggregate.Record.CurrentRevisionId;

			var finalized = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await LinkRowAsync(ctx.DepartmentId, link.Id);
				// A concurrent finalize (or its completion) got here first: the link is already done.
				if (row.FinalizedOn != null) throw Fail(409, "LogFinalized");
				// The record as stored, under the department lock every Records transition also takes: it must still be finalized at the revision this
				// call finalized (or found finalized). A reopen that landed after Records finalized (an amendment open, or finalized again as another
				// revision) leaves this stale completion refused (409 Conflict) rather than a finalized link over an editable amendment; a retry while
				// Records is still finalized at that revision completes.
				var stored = await _recordRows.GetByIdForDepartmentAsync(ctx.DepartmentId, row.RecordId);
				if (stored == null || stored.DeletedOn != null || stored.PurgedOn != null || !IsFinalized(stored) || !string.Equals(stored.CurrentRevisionId, revisionId, StringComparison.Ordinal))
					throw Fail(409, "Conflict");
				var finalizer = completing && !string.IsNullOrWhiteSpace(row.FinalizedByUserId) ? row.FinalizedByUserId : ctx.UserId;
				row.FinalizedOn = Now; row.FinalizedByUserId = finalizer;
				await SaveLinkAsync(row);
				await AuditAsync(ctx.Actor, AuditFinalized, row.Id, new
				{
					LogId = row.Id, row.RecordId, row.AnchorId, row.WindowStartUtc, row.WindowEndUtc, Amendment = amendment, RevisionId = revisionId, Completed = completing,
					FinalizedByUserId = finalizer, CompletedByUserId = completing ? ctx.UserId : null
				});
				return row;
			});
			return await DetailAsync(ctx, finalized, anchor, next);
		}

		/// <summary>
		/// Stores the member starting a finalize on the link before Records is called (FinalizedByUserId while FinalizedOn is still empty): when the
		/// link write after Records fails, the retry that completes it keeps this member as the finalizer (separation of duties) instead of
		/// recording whoever completes it. A finalize that is still open on another member's start takes over the mark (the last starter).
		/// </summary>
		private async Task MarkFinalizingAsync(Ctx ctx, string logId)
		{
			await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await LinkRowAsync(ctx.DepartmentId, logId);
				if (row.FinalizedOn != null) throw Fail(409, "LogFinalized");
				if (Same(row.FinalizedByUserId, ctx.UserId)) return row;
				row.FinalizedByUserId = ctx.UserId;
				await SaveLinkAsync(row);
				return row;
			});
		}

		/// <summary>Takes this member's in-progress mark off the link again after Records refused the finalize (best effort: a mark left behind only
		/// names a member who tried, and the next finalize through here replaces it).</summary>
		private async Task ClearFinalizingAsync(Ctx ctx, string logId)
		{
			try
			{
				await WriteAsync(ctx.DepartmentId, async after =>
				{
					var row = await LinkRowAsync(ctx.DepartmentId, logId);
					if (row.FinalizedOn != null || !Same(row.FinalizedByUserId, ctx.UserId)) return row;
					row.FinalizedByUserId = null;
					await SaveLinkAsync(row);
					return row;
				});
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Framework.Logging.LogException(ex, $"The finalize mark of shift log {logId} could not be cleared.");
			}
		}

		public async Task<ShiftLogDetail> ReopenAsync(DepartmentTaskActor actor, string logId)
		{
			var (ctx, link, anchor, next) = await VisibleAsync(actor, logId, true);
			RequireSeat(ctx);
			if (!ctx.IsManagerOf(link.GroupId)) throw Fail(403, "PermissionRequired");
			var aggregate = await RecordOrNullAsync(ctx.DepartmentId, link.RecordId) ?? throw Fail(404, "LogNotFound");
			// Records opened the amendment but the link still says finalized (the link transaction failed after Records committed): the retry
			// completes the link for that amendment without opening another one.
			var completing = !IsFinalized(aggregate) && aggregate.Record.AmendsRevisionId != null && IsEditable(aggregate) && link.FinalizedOn != null;
			if (!completing && !IsFinalized(aggregate)) throw Fail(409, "LogNotFinalized");
			var amends = aggregate.Record.AmendsRevisionId;
			if (!completing)
			{
				try
				{
					amends = (await _records.OpenAmendmentAsync(ctx.DepartmentId, WriterOf(ctx.Department), link.RecordId))?.Record?.AmendsRevisionId;
				}
				catch (RecordTransitionException) { throw Fail(409, "LogNotFinalized"); }
				catch (UnauthorizedAccessException) { throw Fail(409, "RecordsWriterUnavailable"); }
			}

			var reopened = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await LinkRowAsync(ctx.DepartmentId, link.Id);
				// A completion that a concurrent one already made: nothing left to clear.
				if (completing && row.FinalizedOn == null) throw Fail(409, "LogNotFinalized");
				// The review was of the finalized content the amendment now changes: the re-finalized log waits for a new review (the audit keeps the old one).
				var wasReviewed = row.ReviewedOn != null;
				row.FinalizedOn = null; row.FinalizedByUserId = null; row.ReviewedOn = null; row.ReviewedByUserId = null;
				await SaveLinkAsync(row);
				await AuditAsync(ctx.Actor, AuditReopened, row.Id, new { LogId = row.Id, row.RecordId, row.AnchorId, WasReviewed = wasReviewed, AmendsRevisionId = amends, Completed = completing });
				return row;
			});
			return await DetailAsync(ctx, reopened, anchor, next);
		}

		// ---------------------------------------------------------------- supervisor review (§11.5 "My reviews", §11.6)

		public async Task<ShiftLogDetail> MarkReviewedAsync(DepartmentTaskActor actor, string logId, int revision)
		{
			var (ctx, link, anchor, next) = await VisibleAsync(actor, logId, true);
			RequireSeat(ctx);
			if (!ctx.IsManagerOf(link.GroupId)) throw Fail(403, "PermissionRequired");
			if (link.FinalizedOn == null) throw Fail(409, "LogNotFinalized");
			if (link.ReviewedOn != null) throw Fail(409, "AlreadyReviewed");
			if (IsSignerOrFinalizer(link, ctx.UserId)) throw Fail(403, "SeparationOfDuties");
			// The link says finalized; the record must agree (not an amendment left open by an interrupted reopen).
			var aggregate = await RecordOrNullAsync(ctx.DepartmentId, link.RecordId) ?? throw Fail(404, "LogNotFound");
			if (!IsFinalized(aggregate)) throw Fail(409, "LogNotFinalized");
			if (revision != link.Revision) throw Fail(409, "Conflict");

			var reviewed = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var row = await LinkRowAsync(ctx.DepartmentId, link.Id);
				if (row.FinalizedOn == null) throw Fail(409, "LogNotFinalized");
				if (row.ReviewedOn != null) throw Fail(409, "AlreadyReviewed");
				if (IsSignerOrFinalizer(row, ctx.UserId)) throw Fail(403, "SeparationOfDuties");
				if (row.Revision != revision) throw Fail(409, "Conflict");
				row.ReviewedByUserId = ctx.UserId; row.ReviewedOn = Now;
				await SaveLinkAsync(row);
				// Ids, window and instants only: never entry text or the handover summary (Records fields).
				await AuditAsync(ctx.Actor, AuditReviewed, row.Id, new { LogId = row.Id, row.RecordId, row.AnchorId, row.GroupId, row.WindowStartUtc, row.WindowEndUtc, row.FinalizedOn, row.ReviewedOn });
				return row;
			});
			return await DetailAsync(ctx, reviewed, anchor, next);
		}
	}
}
