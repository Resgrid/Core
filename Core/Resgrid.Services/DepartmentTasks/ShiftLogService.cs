using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM12 Shift log and handover (shifts-scheduling-modernization-plan.md §11.3, §11.6; D31, D33, D34, D37). A log is a Records
	/// record on the add-on's "Shift log" definition, tied to one anchor window by a ShiftLogLink. The gate contract is on
	/// <see cref="IShiftLogService"/>. Records writes (entries, summary, finalize, amendment) go through IRecordsService acting as the department's
	/// managing user, because crew members are neither the record's author nor its owner; this service decides who may act and records the
	/// member in the entry's Author field, on the link and in its audit rows. Link and anchor writes run in one transaction under the
	/// department's Workforce Pro lock; Records calls never run inside it (they own their transaction). Workflow events (family F14) go out
	/// after the change is stored, only while licensed.
	/// </summary>
	public sealed partial class ShiftLogService : IShiftLogService
	{
		public const string SystemUserId = "system";
		public const int MaxPerAnchor = 50;
		/// <summary>
		/// The most anchor rows (active or not) a department keeps: a create beyond it is refused (409 TooManyAnchors; an inactive anchor is
		/// edited back into use instead), so every anchor read (lists, the sweep) covers all of them in one page.
		/// </summary>
		public const int MaxAnchors = 500;
		/// <summary>Records reason code an amendment of a reopened log is finalized with.</summary>
		public const string ReopenReasonCode = "shift_log_correction";
		/// <summary>
		/// The revision a link is inserted at. The log's Opened claim is the link's first write (RepairRecordAsync), so a link still at this
		/// revision has never had its Opened event claimed: the sweep and the log page claim it once its record exists.
		/// </summary>
		public const int UnclaimedRevision = 1;

		// Audit types (AuditLogTypes, appended by the lead; resolved by name so this compiles before they exist).
		public const string AuditAnchorChanged = "ShiftLogAnchorChanged";
		public const string AuditFinalized = "ShiftLogFinalized";
		public const string AuditReopened = "ShiftLogReopened";
		public const string AuditReviewed = "ShiftLogReviewed";

		// Field keys of the Shift log definition (RecordTemplateCatalog.Workforce.cs).
		internal const string EntriesSection = "entries";
		internal const string HeaderSection = "header";
		internal const string HandoverSection = "handover";
		internal const string FieldTime = "time", FieldCategory = "category", FieldText = "text", FieldAuthor = "author", FieldSummary = "summary";
		internal const string FieldWindowStart = "window_start", FieldWindowEnd = "window_end", FieldGroup = "group", FieldShift = "shift";
		internal const string FieldDigest = "digest", FieldOpenTasks = "open_tasks";

		private readonly IWorkforceRowRepository _rows;
		private readonly IShiftLogRepository _store;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IFeatureToggleService _flags;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IShiftsService _shifts;
		private readonly IRecordsService _records;
		private readonly IRecordDefinitionsService _definitions;
		private readonly IShiftLogDigestService _digests;
		private readonly ISignatureService _signatures;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IEventAggregator _events;
		/// <summary>
		/// The log's Records row as stored (state, row version, current revision), read and fenced inside the link transaction: every Records write
		/// takes the same department lock (RmsRepositoryBase.LockRecordsDepartmentAsync) and moves the row version, so what this reads under the
		/// lock is what Records holds until the link commits.
		/// </summary>
		private readonly IRmsOperationalRecordsRepository _recordRows;
		/// <summary>The durable delivery of the log's Opened event (written with its claim, dispatched after commit, retried by worker command 40).</summary>
		private readonly IDomainEventOutboxService _outbox;
		private readonly TimeProvider _clock;
		/// <summary>SM3 crews for Crew anchors (§11.10, D37: crew anchors replace both kinds once SM3 lands). Lazy and optional: absent, a Crew
		/// anchor has no windows and cannot be saved.</summary>
		private readonly Lazy<IShiftRotationService> _rotations;

		public ShiftLogService(IWorkforceRowRepository rows, IShiftLogRepository store, IWorkforceProAccessService workforcePro, IFeatureToggleService flags, IDepartmentsService departments,
			IDepartmentGroupsService groups, IShiftsService shifts, IRecordsService records, IRecordDefinitionsService definitions, IShiftLogDigestService digests,
			ISignatureService signatures, IUnitOfWork uow, IAuditLogsRepository audit, IEventAggregator events, IRmsOperationalRecordsRepository recordRows, IDomainEventOutboxService outbox,
			TimeProvider clock = null, Lazy<IShiftRotationService> rotations = null)
		{
			_rows = rows; _store = store; _workforcePro = workforcePro; _flags = flags; _departments = departments; _groups = groups; _shifts = shifts; _records = records;
			_definitions = definitions; _digests = digests; _signatures = signatures; _uow = uow; _audit = audit; _events = events; _recordRows = recordRows; _outbox = outbox;
			_clock = clock ?? TimeProvider.System;
			_rotations = rotations;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		private static ShiftLogException Fail(int status, string code) => new ShiftLogException(status, code);

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

		// ---------------------------------------------------------------- gate

		/// <summary>One gate evaluation for the acting member (§11.3): the Workforce Pro access, admin standing and the member's group.</summary>
		private sealed class Ctx
		{
			public DepartmentTaskActor Actor { get; init; }
			public WorkforceProAccess Access { get; init; }
			public Department Department { get; init; }
			public bool IsAdmin { get; init; }
			public int? GroupId { get; init; }
			public bool IsGroupAdmin { get; init; }
			public int DepartmentId => Actor.DepartmentId;
			public string UserId => Actor.UserId;
			public bool Licensed => Access.Licensed;
			public bool Seated => Access.HoldsSeat(Actor.UserId);
			public bool IsManagerOf(int groupId) => IsAdmin || IsGroupAdmin && GroupId == groupId;
			public bool IsSeatedManagerOf(int groupId) => Licensed && Seated && IsManagerOf(groupId);
		}

		private async Task<WorkforceProAccess> WorkforceProAsync(int departmentId)
		{
			try { return await _workforcePro.GetAccessAsync(departmentId) ?? WorkforceProAccess.NotOffered(departmentId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); return WorkforceProAccess.NotOffered(departmentId); }
		}

		/// <summary>Workforce.ShiftLog evaluated fresh (no flag cache); any failure reads as off.</summary>
		private async Task<bool> FlagAsync(int departmentId)
		{
			try { return (await _flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforceShiftLog, departmentId))?.IsEnabled == true; }
			catch (Exception ex) { Framework.Logging.LogException(ex); return false; }
		}

		/// <summary>Reads: Workforce.Pro offered, Workforce.ShiftLog on, an active member (404 ShiftLogUnavailable / 403 MembershipRequired).</summary>
		private async Task<Ctx> ReadGateAsync(DepartmentTaskActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) throw Fail(403, "MembershipRequired");
			var access = await WorkforceProAsync(actor.DepartmentId);
			if (!access.Offered || !await FlagAsync(actor.DepartmentId)) throw Fail(404, "ShiftLogUnavailable");
			var member = await _departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, actor.DepartmentId)) throw Fail(403, "MembershipRequired");
			var department = await _departments.GetDepartmentByIdAsync(actor.DepartmentId, false);
			var group = await _groups.GetGroupForUserAsync(actor.UserId, actor.DepartmentId);
			if (group != null && group.DepartmentId != actor.DepartmentId) group = null;
			return new Ctx
			{
				Actor = actor, Access = access, Department = department, IsAdmin = member.IsAdmin == true || Same(department?.ManagingUserId, actor.UserId),
				GroupId = group?.DepartmentGroupId, IsGroupAdmin = group?.IsUserGroupAdmin(actor.UserId) == true
			};
		}

		/// <summary>Writes: the add-on licensed (402 WorkforceProRequired; read-only after a lapse, D34; the dunning grace is licensed).</summary>
		private async Task<Ctx> WriteGateAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.Licensed) throw Fail(402, "WorkforceProRequired");
			return ctx;
		}

		/// <summary>The acting member's seat (D33): 402 when not licensed, 403 SeatRequired without a seat.</summary>
		private static void RequireSeat(Ctx ctx)
		{
			try { ctx.Access.EnsureSeatedActor(ctx.UserId); }
			catch (WorkforceProAccessException ex)
			{
				if (ex.Code == WorkforceProCodes.Unavailable) throw Fail(404, "ShiftLogUnavailable");
				if (ex.Code == WorkforceProCodes.Required) throw Fail(402, "WorkforceProRequired");
				throw Fail(403, "SeatRequired");
			}
		}

		public async Task<ShiftLogModuleAccess> GetAccessAsync(DepartmentTaskActor actor)
		{
			var none = new ShiftLogModuleAccess();
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) return none;
			try
			{
				var ctx = await ReadGateAsync(actor);
				return new ShiftLogModuleAccess
				{
					Offered = true, Writable = ctx.Licensed, ReadOnly = !ctx.Licensed, InDunningGrace = ctx.Access.InDunningGrace, HoldsSeat = ctx.Seated,
					IsDepartmentAdmin = ctx.IsAdmin, IsManager = ctx.IsAdmin || ctx.IsGroupAdmin
				};
			}
			catch (ShiftLogException) { return none; }
		}

		// ---------------------------------------------------------------- writes

		/// <summary>One transaction under the department's Workforce Pro lock; the after-commit steps (workflow) run once it commits.</summary>
		private async Task<T> WriteAsync<T>(int departmentId, Func<List<Func<Task>>, Task<T>> command)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Shift log commands own their transaction.");
			var after = new List<Func<Task>>();
			T result;
			try
			{
				await _uow.CreateOrGetConnectionAsync(CancellationToken.None);
				await _rows.LockDepartmentAsync(departmentId);
				result = await command(after);
				_uow.CommitChanges();
			}
			catch
			{
				_uow.DiscardChanges();
				throw;
			}
			foreach (var step in after)
			{
				try { await step(); }
				catch (Exception ex) { Framework.Logging.LogException(ex); /* workflows are not the record (§12.2 rule 7) */ }
			}
			return result;
		}

		/// <summary>Bumps Revision and UpdatedOn and writes the link only when the stored revision is still the one read (409 Conflict otherwise).</summary>
		private async Task SaveLinkAsync(ShiftLogLink link)
		{
			var expected = link.Revision;
			link.Revision = expected + 1;
			link.UpdatedOn = Now;
			if (!await _rows.UpdateAsync(link, expected)) throw Fail(409, "Conflict");
		}

		/// <summary>An audit row (§12.3): ids and states only, never entry text or the summary. Skipped (logged) while the type is not defined.</summary>
		private async Task AuditAsync(DepartmentTaskActor actor, string typeName, string objectId, object data)
		{
			if (!Enum.TryParse<AuditLogTypes>(typeName, false, out var type) || !Enum.IsDefined(typeof(AuditLogTypes), type) || int.TryParse(typeName, out _))
			{
				Framework.Logging.LogError($"Shift log audit type {typeName} is not defined; the audit row for {objectId} was not written.");
				return;
			}
			await _audit.InsertAsync(new AuditLog
			{
				DepartmentId = actor.DepartmentId, ObjectDepartmentId = actor.DepartmentId, UserId = actor.UserId ?? SystemUserId, ObjectId = objectId, LogType = (int)type,
				LoggedOn = Now, Successful = true, Message = typeName, Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName,
				IpAddress = actor.IpAddress, UserAgent = actor.UserAgent
			}, CancellationToken.None);
		}

		/// <summary>The F14 payload (§12.2): ids, states, counts and instants only.</summary>
		private ShiftLogWorkflowEvent Workflow(ShiftLogLink link, ShiftLogAnchor anchor, ShiftLogWorkflowChanges change, int entryCount, int openTasks) => new ShiftLogWorkflowEvent
		{
			DepartmentId = link.DepartmentId, Change = change, RecordId = link.RecordId, AnchorId = link.AnchorId,
			AnchorKind = anchor == null ? null : ((ShiftLogAnchorKinds)anchor.Kind).ToString(), ShiftId = link.ShiftId, ShiftDayId = link.ShiftDayId, GroupId = link.GroupId,
			WindowStart = link.WindowStartUtc, WindowEnd = link.WindowEndUtc, EntryCount = entryCount, OpenTasksCarried = openTasks,
			SignedByUserId = link.HandoverSignedByUserId, AcknowledgedByUserId = link.AcknowledgedByUserId, OccurredOn = Now
		};

		/// <summary>Raised after commit, only while the add-on is licensed (§12.2 rule 5); never fatal.</summary>
		private void Publish(WorkforceProAccess access, ShiftLogWorkflowEvent workflowEvent)
		{
			if (access?.Licensed != true) return;
			ContentWorkflowContext.Publish(_events, workflowEvent);
		}

		// ---------------------------------------------------------------- rows

		private async Task<ShiftLogLink> LinkRowAsync(int departmentId, string logId)
		{
			if (string.IsNullOrWhiteSpace(logId) || logId.Length > 64) throw Fail(404, "LogNotFound");
			var link = await _rows.GetAsync<ShiftLogLink>(departmentId, logId);
			if (link == null || link.DepartmentId != departmentId) throw Fail(404, "LogNotFound");
			return link;
		}

		private async Task<ShiftLogAnchor> AnchorRowAsync(int departmentId, string anchorId)
		{
			if (string.IsNullOrWhiteSpace(anchorId) || anchorId.Length > 64) return null;
			var anchor = await _rows.GetAsync<ShiftLogAnchor>(departmentId, anchorId);
			return anchor?.DepartmentId == departmentId ? anchor : null;
		}

		/// <summary>Who sees a log: its crew, members of its group, managers of the group, and the next window's crew (they acknowledge).</summary>
		private async Task<bool> CanSeeAsync(Ctx ctx, ShiftLogLink link, Lazy<Task<List<string>>> nextCrew)
		{
			if (ctx.IsManagerOf(link.GroupId) || ctx.GroupId == link.GroupId || link.RosterUserIds.Contains(ctx.UserId, StringComparer.OrdinalIgnoreCase)) return true;
			return (await nextCrew.Value).Contains(ctx.UserId, StringComparer.OrdinalIgnoreCase);
		}

		/// <summary>The crew lead (§11.6): a crew member who is an admin of the log's group, or any crew member when none of them is.</summary>
		private async Task<bool> IsCrewLeadAsync(Ctx ctx, ShiftLogLink link)
		{
			var crew = link.RosterUserIds;
			if (!crew.Contains(ctx.UserId, StringComparer.OrdinalIgnoreCase)) return false;
			var admins = ((await _groups.GetAllMembersForGroupAsync(link.GroupId)) ?? new List<DepartmentGroupMember>())
				.Where(m => m != null && m.IsAdmin == true).Select(m => m.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);
			var leads = crew.Where(admins.Contains).ToList();
			return leads.Count == 0 || leads.Contains(ctx.UserId, StringComparer.OrdinalIgnoreCase);
		}

		// ---------------------------------------------------------------- Records

		/// <summary>The member Records writes run as: the department's managing user (a department admin, so Records' author rules allow it).</summary>
		private static string WriterOf(Department department)
		{
			var writer = department?.ManagingUserId;
			if (string.IsNullOrWhiteSpace(writer)) throw Fail(409, "RecordsWriterUnavailable");
			return writer;
		}

		private async Task<RecordAggregate> RecordOrNullAsync(int departmentId, string recordId)
		{
			try { return await _records.GetAsync(departmentId, recordId, false); }
			catch (KeyNotFoundException) { return null; }
		}

		private static bool IsFinalized(RecordAggregate aggregate) => IsFinalized(aggregate?.Record);

		private static bool IsFinalized(RmsOperationalRecord record) =>
			record != null && RmsLifecycle.IsFinalizedFamily((RmsRecordState)record.State) && record.AmendsRevisionId == null;

		private static bool IsEditable(RecordAggregate aggregate) =>
			aggregate?.Record != null && (aggregate.Record.AmendsRevisionId != null || RmsLifecycle.IsEditable((RmsRecordState)aggregate.Record.State))
			&& !RmsLifecycle.IsTerminal((RmsRecordState)aggregate.Record.State);

		/// <summary>
		/// Saves the record's values with a change applied to the current inputs (computed cells never round-trip; withheld sealed cells are
		/// carried by Records). Retries once on a concurrent save (two members adding entries at the same moment).
		/// <para>
		/// <paramref name="allowed"/> is the link as it stands, read after the record each attempt: the handover sign-off moves the record's row
		/// version in the transaction that signs the link (under the department lock Records' writes take), so a link read after a record version
		/// is at least as new as it. A save against that version either commits before the sign-off (which then refuses, 409 Conflict) or fails
		/// Records' version guard and comes round again to find the signed link; it never commits over a signed handover.
		/// </para>
		/// </summary>
		private async Task<RecordAggregate> SaveValuesAsync(Department department, ShiftLogLink link, Action<ShiftLogLink> allowed, Action<List<RecordValueInput>, RecordAggregate> change)
		{
			var writer = WriterOf(department);
			for (var attempt = 0; ; attempt++)
			{
				var aggregate = await RecordOrNullAsync(link.DepartmentId, link.RecordId) ?? throw Fail(404, "LogNotFound");
				if (!IsEditable(aggregate)) throw Fail(409, "LogFinalized");
				allowed(await LinkRowAsync(link.DepartmentId, link.Id));
				var inputs = aggregate.Values?.ToInputs() ?? new List<RecordValueInput>();
				change(inputs, aggregate);
				var record = aggregate.Record;
				try
				{
					return await _records.SaveDraftAsync(link.DepartmentId, writer, link.RecordId, record.RowVersion, new RecordDraftInput
					{
						DefinitionKey = record.DefinitionKey, Values = inputs, CallId = record.CallId, StationGroupId = record.StationGroupId, ExternalId = record.ExternalId,
						StartedOn = record.StartedOn, EndedOn = record.EndedOn, OriginClient = RmsOriginClient.System
					});
				}
				catch (RecordConcurrencyException) when (attempt < 1) { }
				catch (RecordConcurrencyException) { throw Fail(409, "Conflict"); }
				catch (UnauthorizedAccessException) { throw Fail(409, "RecordsWriterUnavailable"); }
				catch (RecordTransitionException) { throw Fail(409, "LogFinalized"); }
				catch (ArgumentException) { throw Fail(400, "InvalidInput"); }
			}
		}

		private static List<RecordValueRow> EntryRows(RecordAggregate aggregate) => aggregate?.Values?.Section(EntriesSection)?.Rows ?? new List<RecordValueRow>();

		/// <summary>
		/// The stored digest of a computed field, or (no stored value and the log still open) one computed now. An open amendment keeps the value
		/// the first finalize froze (Records carries computed rows through it; see ReopenAsync), so a stored value still reads frozen; with no
		/// stored value the amendment shows the digest computed now, which is what its finalize freezes, never an empty "frozen" one.
		/// Task labels are resolved as <paramref name="viewer"/> (the Tasks read policy).
		/// </summary>
		private async Task<ShiftLogDigestView> DigestViewAsync(ShiftLogLink link, RecordAggregate aggregate, string fieldKey, string kind, DepartmentTaskActor viewer)
		{
			var cell = aggregate?.Values?.Scalar(fieldKey);
			// A Protected digest field this reader may not reveal (Records withholds the cell, draft or frozen): withheld here too, never the
			// digest computed again from module data, which would show what Records withholds.
			if (cell?.Withheld == true)
				return new ShiftLogDigestView { RecordId = link.RecordId, Kind = kind, Withheld = true, Frozen = aggregate?.Record?.CurrentRevisionId != null, WindowStartUtc = link.WindowStartUtc, WindowEndUtc = link.WindowEndUtc };
			var digest = ShiftLogDigest.Parse(cell?.Value);
			var frozen = aggregate?.Record?.CurrentRevisionId != null && digest != null;
			if (digest == null)
			{
				if (aggregate?.Record?.CurrentRevisionId != null && aggregate.Record.AmendsRevisionId == null)
					return new ShiftLogDigestView { RecordId = link.RecordId, Kind = kind, Frozen = true, WindowStartUtc = link.WindowStartUtc, WindowEndUtc = link.WindowEndUtc };
				// A Protected field's value comes only through Records (which applies the read rule); nothing from it is nothing to show.
				if (aggregate?.DefinitionVersionRow?.Schema?.FindField(fieldKey)?.Classification == RmsFieldClassification.Protected)
					return new ShiftLogDigestView { RecordId = link.RecordId, Kind = kind, WindowStartUtc = link.WindowStartUtc, WindowEndUtc = link.WindowEndUtc };
				digest = await _digests.ComputeAsync(link, kind);
				frozen = false;
			}
			return await _digests.ViewAsync(link.DepartmentId, link.RecordId, digest, frozen, viewer);
		}

		// ---------------------------------------------------------------- summaries and detail

		private Task<Dictionary<string, string>> LabelsAsync(int departmentId, IEnumerable<ShiftLogAnchor> anchors)
		{
			var list = anchors?.Where(a => a != null).ToList() ?? new List<ShiftLogAnchor>();
			return LabelsAsync(departmentId, list.Select(a => a.GroupId), list.Where(a => a.ShiftId.HasValue).Select(a => a.ShiftId.Value));
		}

		/// <summary>Group ("g{id}") and shift ("s{id}") names, each read once; a name outside the department reads as none.</summary>
		private async Task<Dictionary<string, string>> LabelsAsync(int departmentId, IEnumerable<int> groupIds, IEnumerable<int> shiftIds)
		{
			var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var groupId in groupIds.Distinct())
			{
				try { var group = await _groups.GetGroupByIdAsync(groupId, false); labels["g" + Text(groupId)] = group?.DepartmentId == departmentId ? group.Name : null; }
				catch (Exception ex) { Framework.Logging.LogException(ex); }
			}
			foreach (var shiftId in shiftIds.Distinct())
			{
				try { var shift = await _shifts.GetShiftByIdAsync(shiftId); labels["s" + Text(shiftId)] = shift?.DepartmentId == departmentId ? shift.Name : null; }
				catch (Exception ex) { Framework.Logging.LogException(ex); }
			}
			return labels;
		}

		private ShiftLogSummary Summary(ShiftLogLink link, ShiftLogAnchor anchor, Dictionary<string, string> labels, RecordAggregate aggregate = null)
		{
			labels.TryGetValue("g" + Text(link.GroupId), out var groupName);
			string shiftName = null;
			if (link.ShiftId.HasValue) labels.TryGetValue("s" + Text(link.ShiftId.Value), out shiftName);
			return new ShiftLogSummary
			{
				Id = link.Id, RecordId = link.RecordId, RecordNumber = aggregate?.Record?.RecordNumber, AnchorId = link.AnchorId, AnchorKind = anchor?.Kind ?? 0, ShiftId = link.ShiftId,
				ShiftDayId = link.ShiftDayId, ShiftName = shiftName, GroupId = link.GroupId, GroupName = groupName, WindowStartUtc = link.WindowStartUtc, WindowEndUtc = link.WindowEndUtc,
				State = (int)ShiftLogRules.StateOf(link, IsFinalized(aggregate)), IsCurrent = link.WindowStartUtc <= Now && Now < link.WindowEndUtc,
				HandoverSignedByUserId = link.HandoverSignedByUserId, HandoverSignedOn = link.HandoverSignedOn, AcknowledgedByUserId = link.AcknowledgedByUserId,
				// A finalizer without FinalizedOn is a finalize in progress (FinalizeAsync stores who started it): not a finalizer to show yet.
				AcknowledgedOn = link.AcknowledgedOn, FinalizedOn = link.FinalizedOn, FinalizedByUserId = link.FinalizedOn == null ? null : link.FinalizedByUserId, ReviewedByUserId = link.ReviewedByUserId,
				ReviewedOn = link.ReviewedOn, CrewCount = link.RosterUserIds.Count, Revision = link.Revision
			};
		}

		private async Task<ShiftLogDetail> DetailAsync(Ctx ctx, ShiftLogLink link, ShiftLogAnchor anchor, List<string> nextCrew = null)
		{
			var aggregate = await RecordOrNullAsync(link.DepartmentId, link.RecordId);
			if (aggregate == null || link.Revision == UnclaimedRevision)
			{
				// The sweep stores the link first; a record that is not there yet (a failed create) is made now, and the log's Opened event,
				// never raised for it (the link is still at its first revision: the claim never committed), goes out once.
				if (anchor != null && ctx.Licensed)
				{
					var (repaired, claimed) = await RepairRecordAsync(ctx.Access, ctx.Department, link, anchor, null, false);
					aggregate = repaired ?? aggregate;
					link = claimed;
				}
				if (aggregate == null) throw Fail(404, "LogNotFound");
			}
			var labels = await LabelsAsync(link.DepartmentId, new[] { anchor });
			var finalized = IsFinalized(aggregate);
			var editable = IsEditable(aggregate);
			var detail = new ShiftLogDetail { Log = Summary(link, anchor, labels, aggregate), CrewUserIds = link.RosterUserIds, RecordRowVersion = aggregate.Record.RowVersion };

			var schema = aggregate.DefinitionVersionRow?.Schema;
			var categoryField = schema?.FindField(FieldCategory);
			foreach (var option in categoryField?.Options ?? new List<RecordOptionSchema>())
				detail.Categories.Add(new KeyValuePair<string, string>(option.Key, option.Label ?? option.Key));

			foreach (var row in EntryRows(aggregate).OrderBy(r => r.Ordinal))
			{
				var time = row.Cell(FieldTime); var category = row.Cell(FieldCategory); var text = row.Cell(FieldText); var author = row.Cell(FieldAuthor);
				detail.Entries.Add(new ShiftLogEntryView
				{
					RowKey = row.RowKey, TimeUtc = DateTime.TryParse(time?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null,
					Category = category?.Value, CategoryLabel = category?.Display, Text = text?.Withheld == true ? null : text?.Value, TextWithheld = text?.Withheld == true,
					AuthorUserId = author?.ReferenceId
				});
			}
			var summary = aggregate.Values?.Scalar(FieldSummary);
			detail.SummaryWithheld = summary?.Withheld == true;
			detail.HandoverSummary = detail.SummaryWithheld ? null : summary?.Value;
			detail.Activity = await DigestViewAsync(link, aggregate, FieldDigest, ShiftLogDigestKinds.Activity, ctx.Actor);
			detail.OpenTasks = await DigestViewAsync(link, aggregate, FieldOpenTasks, ShiftLogDigestKinds.OpenTasks, ctx.Actor);

			var names = (await _departments.GetAllPersonnelNamesForDepartmentAsync(link.DepartmentId)) ?? new List<PersonName>();
			foreach (var person in names.Where(p => p != null && !string.IsNullOrWhiteSpace(p.UserId)))
				detail.Names[person.UserId] = person.Name;
			foreach (var entry in detail.Entries.Where(e => e.AuthorUserId != null))
				entry.AuthorName = detail.Names.TryGetValue(entry.AuthorUserId, out var name) ? name : null;

			var licensed = ctx.Licensed;
			var crew = link.RosterUserIds.Contains(ctx.UserId, StringComparer.OrdinalIgnoreCase);
			var seatedManager = ctx.IsSeatedManagerOf(link.GroupId);
			var lead = crew && await IsCrewLeadAsync(ctx, link);
			nextCrew ??= await NextCrewAsync(ctx.Department, link, anchor);
			// The link and the record agree except after an interrupted finalize (record finalized, link not) or reopen (amendment open, link still
			// finalized): the writes the commands refuse in that state are not offered, and Finalize / Reopen are, to complete the transition.
			var linkOpen = link.FinalizedOn == null;
			var finalizeInterrupted = finalized && linkOpen;
			var reopenInterrupted = !linkOpen && aggregate.Record.AmendsRevisionId != null && editable;
			detail.Can = new ShiftLogPermissions
			{
				CanAddEntry = licensed && editable && linkOpen && (crew || seatedManager),
				// A withheld (sealed, not revealed) summary is never offered for editing: a new text would replace content the editor could not read.
				CanEditSummary = licensed && editable && linkOpen && link.HandoverSignedOn == null && (crew || seatedManager) && !detail.SummaryWithheld,
				CanSignHandover = licensed && editable && linkOpen && link.HandoverSignedOn == null && (lead || seatedManager),
				CanAcknowledge = licensed && link.HandoverSignedOn != null && link.AcknowledgedOn == null && !Same(link.HandoverSignedByUserId, ctx.UserId)
					&& (nextCrew.Contains(ctx.UserId, StringComparer.OrdinalIgnoreCase) || seatedManager),
				CanFinalize = licensed && (editable && !finalized && linkOpen || finalizeInterrupted) && ctx.Seated && (lead || ctx.IsManagerOf(link.GroupId)),
				CanReopen = licensed && (finalized || reopenInterrupted) && seatedManager,
				CanMarkReviewed = licensed && finalized && link.FinalizedOn != null && link.ReviewedOn == null && seatedManager && !IsSignerOrFinalizer(link, ctx.UserId)
			};
			return detail;
		}

		/// <summary>Separation of duties (§11.5): the member who signed the handover off or finalized the log never reviews it.</summary>
		private static bool IsSignerOrFinalizer(ShiftLogLink link, string userId) => Same(link.HandoverSignedByUserId, userId) || Same(link.FinalizedByUserId, userId);

		// ---------------------------------------------------------------- reads

		public async Task<List<ShiftLogAnchorView>> ListAnchorsAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			var anchors = (await _rows.ListAsync<ShiftLogAnchor>(ctx.DepartmentId, null, 0, MaxAnchors)) ?? new List<ShiftLogAnchor>();
			var labels = await LabelsAsync(ctx.DepartmentId, anchors);
			return anchors.Where(a => ctx.IsManagerOf(a.GroupId) || ctx.GroupId == a.GroupId).Select(a => AnchorView(a, labels)).ToList();
		}

		private static ShiftLogAnchorView AnchorView(ShiftLogAnchor anchor, Dictionary<string, string> labels)
		{
			labels.TryGetValue("g" + Text(anchor.GroupId), out var groupName);
			string shiftName = null;
			if (anchor.ShiftId.HasValue) labels.TryGetValue("s" + Text(anchor.ShiftId.Value), out shiftName);
			return new ShiftLogAnchorView
			{
				Id = anchor.Id, Kind = anchor.Kind, ShiftId = anchor.ShiftId, ShiftName = shiftName, GroupId = anchor.GroupId, GroupName = groupName,
				DailyStartMinute = anchor.DailyStartMinute, Crew = anchor.Crew, TimeZoneId = anchor.TimeZoneId, IsActive = anchor.IsActive, OpensFromUtc = anchor.OpensFromUtc,
				Revision = anchor.Revision
			};
		}

		public async Task<List<ShiftLogSummary>> ListLogsAsync(DepartmentTaskActor actor, string anchorId = null, int perAnchor = 5)
		{
			var ctx = await ReadGateAsync(actor);
			var take = Math.Clamp(perAnchor, 1, MaxPerAnchor);
			var anchors = string.IsNullOrWhiteSpace(anchorId)
				? (await _rows.ListAsync<ShiftLogAnchor>(ctx.DepartmentId, null, 0, MaxAnchors)) ?? new List<ShiftLogAnchor>()
				: new[] { await AnchorRowAsync(ctx.DepartmentId, anchorId) ?? throw Fail(404, "AnchorNotFound") }.ToList();
			var visible = new List<(ShiftLogLink Link, ShiftLogAnchor Anchor)>();
			foreach (var anchor in anchors)
			{
				var links = (await _rows.ListAsync<ShiftLogLink>(ctx.DepartmentId, new { AnchorId = anchor.Id }, 0, take, true)) ?? new List<ShiftLogLink>();
				foreach (var link in links.OrderByDescending(l => l.WindowStartUtc))
				{
					var next = new Lazy<Task<List<string>>>(() => NextCrewAsync(ctx.Department, link, anchor));
					if (await CanSeeAsync(ctx, link, next)) visible.Add((link, anchor));
				}
			}
			// A log keeps the group and shift it opened with (an anchor moved to another group since): its own names, not the anchor's.
			var labels = await LabelsAsync(ctx.DepartmentId, anchors.Select(a => a.GroupId).Concat(visible.Select(v => v.Link.GroupId)),
				anchors.Where(a => a.ShiftId.HasValue).Select(a => a.ShiftId.Value).Concat(visible.Where(v => v.Link.ShiftId.HasValue).Select(v => v.Link.ShiftId.Value)));
			return visible.Select(v => Summary(v.Link, v.Anchor, labels)).OrderByDescending(s => s.IsCurrent).ThenByDescending(s => s.WindowStartUtc).ToList();
		}

		private async Task<(Ctx Ctx, ShiftLogLink Link, ShiftLogAnchor Anchor, List<string> NextCrew)> VisibleAsync(DepartmentTaskActor actor, string logId, bool write)
		{
			var ctx = write ? await WriteGateAsync(actor) : await ReadGateAsync(actor);
			var link = await LinkRowAsync(ctx.DepartmentId, logId);
			var anchor = await AnchorRowAsync(ctx.DepartmentId, link.AnchorId);
			var next = new Lazy<Task<List<string>>>(() => NextCrewAsync(ctx.Department, link, anchor));
			if (!await CanSeeAsync(ctx, link, next)) throw Fail(404, "LogNotFound");
			// A command's own link write would move an unclaimed link past its first revision: its Opened event is claimed first (once).
			if (write && link.Revision == UnclaimedRevision && anchor != null && ctx.Licensed)
				(_, link) = await RepairRecordAsync(ctx.Access, ctx.Department, link, anchor, null, false);
			return (ctx, link, anchor, next.IsValueCreated ? await next.Value : null);
		}

		public async Task<ShiftLogDetail> GetLogAsync(DepartmentTaskActor actor, string logId)
		{
			var (ctx, link, anchor, next) = await VisibleAsync(actor, logId, false);
			return await DetailAsync(ctx, link, anchor, next);
		}

		public async Task<ShiftLogDetail> GetLogByRecordAsync(DepartmentTaskActor actor, string recordId)
		{
			var ctx = await ReadGateAsync(actor);
			if (string.IsNullOrWhiteSpace(recordId) || recordId.Length > 64) throw Fail(404, "LogNotFound");
			var link = (await _rows.ListAsync<ShiftLogLink>(ctx.DepartmentId, new { RecordId = recordId }, 0, 1))?.FirstOrDefault() ?? throw Fail(404, "LogNotFound");
			return await GetLogAsync(actor, link.Id);
		}

		public async Task<ShiftLogDigestView> GetDigestAsync(DepartmentTaskActor actor, string recordId)
		{
			var ctx = await ReadGateAsync(actor);
			if (string.IsNullOrWhiteSpace(recordId) || recordId.Length > 64) return null;
			var link = (await _rows.ListAsync<ShiftLogLink>(ctx.DepartmentId, new { RecordId = recordId }, 0, 1))?.FirstOrDefault();
			if (link == null) return null;
			var anchor = await AnchorRowAsync(ctx.DepartmentId, link.AnchorId);
			if (!await CanSeeAsync(ctx, link, new Lazy<Task<List<string>>>(() => NextCrewAsync(ctx.Department, link, anchor)))) throw Fail(404, "LogNotFound");
			var aggregate = await RecordOrNullAsync(ctx.DepartmentId, recordId);
			return await DigestViewAsync(link, aggregate, FieldDigest, ShiftLogDigestKinds.Activity, ctx.Actor);
		}

		public async Task<ShiftLogReviewQueue> ListAwaitingReviewAsync(DepartmentTaskActor actor, int take = 50)
		{
			var ctx = await ReadGateAsync(actor);
			// A reviewer is a seated manager on a licensed department: every group for a department admin, the own group for a group admin.
			if (!ctx.Licensed || !ctx.Seated) return null;
			if (!ctx.IsAdmin && !(ctx.IsGroupAdmin && ctx.GroupId.HasValue)) return null;
			var groups = ctx.IsAdmin ? null : new[] { ctx.GroupId.Value };
			var (links, total) = await _store.AwaitingReviewAsync(ctx.DepartmentId, Now - ShiftLogRules.ReviewWindow, groups, ctx.UserId, Math.Clamp(take, 1, ShiftLogRules.MaxReviewQueue));
			links = (links ?? new List<ShiftLogLink>()).Where(l => l != null && l.DepartmentId == ctx.DepartmentId && ctx.IsManagerOf(l.GroupId) && !IsSignerOrFinalizer(l, ctx.UserId)).ToList();
			var anchorIds = links.Select(l => l.AnchorId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			var anchors = anchorIds.Count == 0 ? new List<ShiftLogAnchor>() : (await _rows.GetManyAsync<ShiftLogAnchor>(ctx.DepartmentId, anchorIds)) ?? new List<ShiftLogAnchor>();
			var byId = anchors.Where(a => a?.DepartmentId == ctx.DepartmentId).ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
			var labels = await LabelsAsync(ctx.DepartmentId, links.Select(l => l.GroupId), links.Where(l => l.ShiftId.HasValue).Select(l => l.ShiftId.Value));
			return new ShiftLogReviewQueue
			{
				Count = Math.Max(total, links.Count), TimeZoneId = ctx.Department?.TimeZone,
				Logs = links.Select(l => Summary(l, byId.TryGetValue(l.AnchorId ?? string.Empty, out var anchor) ? anchor : null, labels)).ToList()
			};
		}
	}
}
