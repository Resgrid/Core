using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services.Records;

namespace Resgrid.Services
{
	public partial class ChecklistsService : IChecklistsService
	{
		private readonly IChecklistRepository _store;
		private ChecklistRow _refreshRow;
		private readonly IChecklistAuthorizationService _authorization;
		private readonly IReadinessAccessService _access;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IDomainEventOutboxService _outbox;
		private readonly Lazy<IProtectedReadService> _read;
		private readonly Lazy<IProtectedWriteService> _write;
		private readonly IRecordAttachmentScanner _scanner;
		private readonly TimeProvider _clock;
		private readonly IChecklistAssignmentService _assignments;
		private readonly IChecklistAssetSource _assets;
		private readonly Lazy<ICallsService> _reportCalls;
		private readonly Lazy<IAuthorizationService> _reportAuthorization;
		private readonly IChecklistHistoricalAssetSource _historicalAssets;
		private readonly Lazy<IWorkOrderMaintenanceService> _failureMaintenance;
		private readonly Lazy<IWorkOrderReportingService> _workOrderReports;
		/// <summary>Workforce Pro SM11: opens a run's supervisor review after the run is committed as Submitted (never part of the checklist transaction).</summary>
		private readonly Lazy<IChecklistReviewService> _reviews;
		/// <summary>Workforce Pro SM10b: opens a task per failed item with CreateTaskOnFail after the run is committed (never part of the checklist transaction).</summary>
		private readonly Lazy<IDepartmentTasksService> _tasks;
		public ChecklistsService(IChecklistRepository store, IChecklistAuthorizationService authorization, IReadinessAccessService access,
			IUnitOfWork uow, IAuditLogsRepository audit, IDomainEventOutboxService outbox, Lazy<IProtectedReadService> read,
			Lazy<IProtectedWriteService> write, IRecordAttachmentScanner scanner, TimeProvider clock = null, IChecklistAssignmentService assignments = null, IChecklistAssetSource assets = null,
			Lazy<ICallsService> reportCalls = null, Lazy<IAuthorizationService> reportAuthorization = null, IChecklistHistoricalAssetSource historicalAssets = null, Lazy<IWorkOrderMaintenanceService> failureMaintenance = null, Lazy<IWorkOrderReportingService> workOrderReports = null,
			Lazy<IChecklistReviewService> reviews = null, Lazy<IDepartmentTasksService> tasks = null)
		{ _tasks = tasks; _store = store; _authorization = authorization; _access = access; _uow = uow; _audit = audit; _outbox = outbox; _read = read; _write = write; _scanner = scanner; _clock = clock ?? TimeProvider.System; _assignments = assignments; _assets = assets; _reportCalls = reportCalls; _reportAuthorization = reportAuthorization; _historicalAssets = historicalAssets; _failureMaintenance = failureMaintenance; _workOrderReports = workOrderReports; _reviews = reviews; }

		private async Task ValidateMaintenanceOptionsAsync(ChecklistActor actor, ChecklistForm form)
        {
            ValidateTaskOptions(form);
            if (!form.Sections.SelectMany(s => s.Items).Any(i => i.CreateWorkOrderOnFail || i.SetUnitStateOnFail || i.HoldAssetOnFail)) return;
            if (_failureMaintenance == null) throw new ChecklistException(503, "MaintenanceUnavailable");
            try { await _failureMaintenance.Value.ValidateFailureOptionsAsync(actor, form); }
            catch (Resgrid.Model.WorkOrders.WorkOrderException ex) { throw new ChecklistException(ex.StatusCode, ex.Code); }
        }
        /// <summary>Workforce Pro SM10b item options: a known audience, a role id (digits) for a Role audience, an id-sized category. The category and
        /// role are resolved when a task is opened (one that no longer resolves falls back to none and to the submitter), so a draft never fails on them.</summary>
        private static void ValidateTaskOptions(ChecklistForm form)
        {
            foreach (var item in form.Sections.SelectMany(s => s.Items).Where(i => i.CreateTaskOnFail))
            {
                if (!Enum.IsDefined(item.TaskAudience) || item.TaskCategoryId?.Length > 64) throw new ChecklistException(400, "InvalidInput");
                // The same id set the task's role lookup accepts (ASCII digits that parse as a positive int): a Unicode digit or an id past int would
                // save here and then never resolve, silently handing the task to the submitter.
                if (item.TaskAudience == ChecklistTaskAudience.Role && !IsTaskRoleId(item.TaskAudienceRoleId))
                    throw new ChecklistException(400, "TaskAudienceRoleRequired");
            }
        }
        /// <summary>A Role audience's id as the task service resolves it: ASCII digits only, a positive int.</summary>
        public static bool IsTaskRoleId(string roleId)
        {
            var trimmed = roleId?.Trim();
            return !string.IsNullOrEmpty(trimmed) && trimmed.Length <= 12 && trimmed.All(char.IsAsciiDigit)
                && int.TryParse(trimmed, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0;
        }
        public Task<bool> CanManageAsync(ChecklistActor actor) => _authorization.CanManageAsync(actor);
		private async Task RequireWriteAsync(ChecklistActor actor, bool manage = false)
		{
			await _authorization.RequireMemberAsync(actor);
			if (!await _access.CanUseChecklistsAsync(actor.DepartmentId)) throw new ChecklistException(404, "Checklists are disabled for this department.");
			if (manage && !await _authorization.CanManageAsync(actor)) throw new ChecklistException(403, "Checklist management permission is required.");
		}
		private static void Id(string id) { if (!Guid.TryParseExact(id, "D", out _)) throw new ChecklistException(404, "Checklist item is unavailable."); }
		private static void Revision(ChecklistRow row, int revision) { if (row.Revision != revision) throw new ChecklistException(409, "This item changed. Reload before saving."); }
		private static void Valid(IEnumerable<string> errors) { if (errors.Any()) throw new ChecklistException(400, string.Join(" ", errors)); }
		private static T Decode<T>(string content) => JsonConvert.DeserializeObject<T>(content ?? "{}");
		private static T New<T>(ChecklistActor actor, string parentId = null) where T : ChecklistRow, new() => new T
		{ DepartmentId = actor.DepartmentId, ParentId = parentId, CreatedBy = actor.UserId, CreatedOn = DateTime.UtcNow, UpdatedOn = DateTime.UtcNow };
		/// <summary>
		/// Reveals a row for use. <paramref name="display"/> is for list, history, calendar and report pages: a mixed row then
		/// shows its metadata without a grant and its private members as redacted (a read-only copy) instead of failing.
		/// Never pass it for a row that is edited or written.
		/// </summary>
		private async Task<T> RevealAsync<T>(ChecklistActor actor, T row, bool display = false) where T : ChecklistRow
		{
			if (row == null) throw new ChecklistException(404, "Checklist item is unavailable.");
			var hadPlaintext = HasPlaintextFields(row);
			var result = await _read.Value.ResolveRecordsEntitiesForReadAsync(actor.DepartmentId, new[] { (row, row.Id) }, ChecklistTables.Fields<T>(), actor.GrantToken, actor.UserId);
			if (display && row is ISplitContentRow split && (result == null || result.RedactedFields.Count > 0 || result.IsProtected && hadPlaintext || SplitContent.IsSealed(split.ProtectedContent)))
			{
				SplitContent.RedactForDisplay(split);
				return row;
			}
			if (result == null || result.RedactedFields.Count > 0 || result.IsProtected && hadPlaintext) throw new ChecklistException(403, "Unlock protected data to use this checklist.");
			// A mixed table's private members come back from ProtectedContent into the one Content document.
			SplitContent.MergeStored(row as ISplitContentRow);
			return row;
		}
		private static bool HasPlaintextFields<T>(T row) where T : ChecklistRow => row is ISplitContentRow split ? SplitContent.CarriesUnsealedPrivate(split) : ChecklistTables.Fields<T>().Values
			.Select(f => f.Get(row)).Any(v => !string.IsNullOrEmpty(v) && !ProtectedDataEnvelope.HasEnvelopePrefix(v) && v != ProtectedDataEnvelope.RedactionValue);
		/// <summary>Seals the row for its write; the split (if any) is finished with Done or Undo once the row is written.</summary>
		private async Task<SplitContentWrite?> SealAsync<T>(ChecklistActor actor, T row) where T : ChecklistRow
		{
			// A mixed table stores its private members apart (ProtectedContent, the ADP slot) and its metadata in Content.
			var split = row is ISplitContentRow parts ? SplitContent.PrepareWrite(parts) : (SplitContentWrite?)null;
			if (split?.Allowed == false) throw new ChecklistException(403, "Unlock protected data to use this checklist.");
			try
			{
				var result = await _write.Value.PrepareRecordsEntityWriteAsync(actor.DepartmentId, row, (T)null, row.Id, ChecklistTables.Fields<T>(), () => row.IsProtected = true, actor.GrantToken, actor.UserId, false);
				if (result?.Success != true || result.IsProtected && HasPlaintextFields(row)) throw new ChecklistException(403, "Protected data could not be saved. Unlock it and retry.");
			}
			catch when (split != null)
			{
				split.Value.Undo(row as ISplitContentRow);
				throw;
			}
			return split;
		}
		private async Task PersistAsync<T>(ChecklistActor actor, T row, bool insert) where T : ChecklistRow
		{
			row.UpdatedOn = DateTime.UtcNow;
			var split = await SealAsync(actor, row);
			try { await _store.WriteAsync(row, insert); }
			catch when (split != null) { split.Value.Undo(row as ISplitContentRow); throw; }
			split?.Done(row as ISplitContentRow);
			_refreshRow = row;
		}
		private async Task AuditAsync(ChecklistActor actor, ChecklistRow row, AuditLogTypes type, object detail = null)
		{
			var data = JsonConvert.SerializeObject(new { row.Id, row.Revision, Detail = detail });
			// Allocate the identity inside this command's existing transaction without staging content in SQL.
			var audit = await _audit.InsertAsync(new AuditLog { DepartmentId = actor.DepartmentId, ObjectDepartmentId = actor.DepartmentId, UserId = actor.UserId,
				ObjectId = row.Id, LogType = (int)type, LoggedOn = DateTime.UtcNow, Successful = true, Message = type.ToString(),
				ServerName = Environment.MachineName }, CancellationToken.None);
			audit.Data = data;
			var protectedWrite = await _write.Value.PrepareRecordsEntityWriteAsync(actor.DepartmentId, audit, null,
				audit.AuditLogId.ToString(System.Globalization.CultureInfo.InvariantCulture), ReadinessHistoryFields.Audits, null, actor.GrantToken, actor.UserId, false);
			if (protectedWrite?.Success != true || protectedWrite.IsProtected && !ProtectedDataEnvelope.HasEnvelopePrefix(audit.Data))
				throw new ChecklistException(403, "Protected data could not be saved. Unlock it and retry.");
			await _audit.UpdateAsync(audit, CancellationToken.None);
		}
		private async Task<T> TransactionAsync<T>(ChecklistActor actor, Func<List<long>, Task<T>> action, bool accessFence = false)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Checklist commands own their transaction.");
			var events = new List<long>(); T result; _refreshRow = null;
			try
			{
				await _uow.CreateOrGetConnectionAsync(CancellationToken.None);
				if (accessFence) await _store.LockAccessFenceAsync();
				await _store.LockDepartmentAsync(actor.DepartmentId);
				await RequireWriteAsync(actor);
				result = await action(events);
				await RefreshEventAsync(events);
				_uow.CommitChanges();
			}
			catch { _uow.DiscardChanges(); throw; }
			await _outbox.DispatchAfterCommitAsync(events);
			return result;
		}
		private async Task RefreshEventAsync(List<long> events)
		{
			if (_refreshRow == null || events.Count > 0) return;
			var entry = await _outbox.EnqueueAsync(_refreshRow.DepartmentId, "Checklists", new DomainEventEnvelope
			{
				EventName = "ChecklistRefreshRequested", AggregateType = _refreshRow.GetType().Name, AggregateId = _refreshRow.Id,
				AggregateVersion = _refreshRow.Revision, Payload = new { Revision = _refreshRow.Revision }, OccurredOn = _clock.GetUtcNow().UtcDateTime
			});
			events.Add(entry.DomainEventOutboxId);
		}

		public async Task<List<ChecklistDefinitionView>> ListAsync(ChecklistActor actor, int page = 0, bool includeNext = false)
		{
			await _authorization.RequireMemberAsync(actor);
			if (page < 0 || page > 10000) throw new ChecklistException(400, "Invalid page.");
			var manage = await CanManageAsync(actor); var result = new List<ChecklistDefinitionView>();
			foreach (var row in await ReadPageAsync<ChecklistDefinition>(actor.DepartmentId, null, page, includeNext,
				row => Task.FromResult(!row.DeletedOn.HasValue && (manage || row.CurrentVersionId != null))))
				result.Add(await DefinitionViewAsync(actor, row, manage));
			return result;
		}
		private async Task<ChecklistDefinitionView> DefinitionViewAsync(ChecklistActor actor, ChecklistDefinition row, bool manage)
		{
			if (row == null || row.DeletedOn.HasValue) throw new ChecklistException(404, "Checklist definition is unavailable.");
			var published = row.CurrentVersionId == null ? null : await RevealAsync(actor,
				await _store.GetAsync<ChecklistDefinitionVersion>(actor.DepartmentId, row.CurrentVersionId));
			string content;
			if (manage) content = (await RevealAsync(actor, row)).Content;
			else
			{
				if (row.CurrentVersionId == null) throw new ChecklistException(404, "Checklist is not published.");
				content = published.Content;
				row.Content = null;
			}
			return new ChecklistDefinitionView { Definition = row, Form = Decode<ChecklistForm>(content), PublishedForm = published == null ? null : Decode<ChecklistForm>(published.Content) };
		}
		public async Task<ChecklistDefinitionView> GetDefinitionAsync(ChecklistActor actor, string id)
		{
			Id(id); await _authorization.RequireMemberAsync(actor);
			return await DefinitionViewAsync(actor, await _store.GetAsync<ChecklistDefinition>(actor.DepartmentId, id), await CanManageAsync(actor));
		}
		public async Task<string> SaveDefinitionAsync(ChecklistActor actor, string id, int revision, ChecklistForm form)
		{
			await RequireWriteAsync(actor, true); Valid(ChecklistValidation.Validate(form)); await ValidateMaintenanceOptionsAsync(actor, form); if (id != null) Id(id);
			if (form.TargetType == ChecklistTargetType.InventoryAsset && !await AssetTargetsAvailableAsync(actor)) throw new ChecklistException(400, "AssetUnavailable");
			foreach (var section in form.Sections)
			{
				section.Id = Guid.Parse(section.Id).ToString("D");
				foreach (var item in section.Items)
				{
					item.Id = Guid.Parse(item.Id).ToString("D");
					if (item.VisibleWhen != null) item.VisibleWhen.ItemId = Guid.Parse(item.VisibleWhen.ItemId).ToString("D");
					if (item.RequiredWhen != null) item.RequiredWhen.ItemId = Guid.Parse(item.RequiredWhen.ItemId).ToString("D");
				}
			}
			return await TransactionAsync(actor, async events =>
			{
				var insert = id == null;
				var row = insert ? New<ChecklistDefinition>(actor) : await RevealAsync(actor, await _store.GetAsync<ChecklistDefinition>(actor.DepartmentId, id));
				if (!insert) { Revision(row, revision); if (row.DeletedOn.HasValue) throw new ChecklistException(409, "Deleted definitions cannot be edited."); row.Revision++; }
				row.Content = JsonConvert.SerializeObject(form);
				await PersistAsync(actor, row, insert);
				await AuditAsync(actor, row, insert ? AuditLogTypes.ChecklistDefinitionAdded : AuditLogTypes.ChecklistDefinitionUpdated);
				return row.Id;
			});
		}
		public async Task PublishAsync(ChecklistActor actor, string id, int revision)
		{
			Id(id); await RequireWriteAsync(actor, true);
			await TransactionAsync(actor, async events =>
			{
				var row = await RevealAsync(actor, await _store.GetAsync<ChecklistDefinition>(actor.DepartmentId, id)); Revision(row, revision);
				if (row.DeletedOn.HasValue) throw new ChecklistException(409, "Deleted definitions cannot be published.");
				Valid(ChecklistValidation.Validate(Decode<ChecklistForm>(row.Content))); await ValidateMaintenanceOptionsAsync(actor, Decode<ChecklistForm>(row.Content));
				var version = New<ChecklistDefinitionVersion>(actor, row.Id); version.Version = row.PublishedVersion + 1; version.Content = row.Content;
				await PersistAsync(actor, version, true);
				row.CurrentVersionId = version.Id; row.PublishedVersion = version.Version; row.Retired = false; row.Revision++;
				await PersistAsync(actor, row, false); await AuditAsync(actor, row, AuditLogTypes.ChecklistDefinitionPublished, new { version.Version, VersionId = version.Id });
				return true;
			});
		}
		public async Task RetireAsync(ChecklistActor actor, string id, int revision, bool delete = false)
		{
			Id(id); await RequireWriteAsync(actor, true);
			await TransactionAsync(actor, async events =>
			{
				var row = await RevealAsync(actor, await _store.GetAsync<ChecklistDefinition>(actor.DepartmentId, id)); Revision(row, revision);
				// Published definitions retain their history. Delete only removes never-published drafts.
				if (delete && row.PublishedVersion > 0) throw new ChecklistException(409, "Retire a published checklist to preserve its history.");
				row.Retired = true; row.Revision++; if (delete) row.DeletedOn = DateTime.UtcNow;
				await PersistAsync(actor, row, false); await AuditAsync(actor, row, delete ? AuditLogTypes.ChecklistDefinitionRemoved : AuditLogTypes.ChecklistDefinitionRetired); return true;
			});
		}
		public async Task<List<ChecklistTarget>> TargetsAsync(ChecklistActor actor, ChecklistTargetType type)
		{ await RequireWriteAsync(actor); return await _authorization.TargetsAsync(actor, type); }
		public Task<string> StartAsync(ChecklistActor actor, string definitionId, string targetId, string completionId)
			=> StartPinnedAsync(actor, definitionId, null, targetId, completionId);
		public async Task<string> StartPinnedAsync(ChecklistActor actor, string definitionId, string versionId, string targetId, string completionId)
		{
			Id(definitionId); Id(completionId); await RequireWriteAsync(actor);
			definitionId = Guid.Parse(definitionId).ToString(); completionId = Guid.Parse(completionId).ToString();
			if (versionId != null) { Id(versionId); versionId = Guid.Parse(versionId).ToString(); }
			return await TransactionAsync(actor, async events =>
			{
				var existing = await _store.GetAsync<ChecklistCompletion>(actor.DepartmentId, completionId);
				if (existing != null)
				{
					if (existing.CreatedBy != actor.UserId || existing.ParentId != definitionId || existing.TargetId != targetId || versionId != null && existing.VersionId != versionId || (await _store.GetAsync<ChecklistOccurrence>(actor.DepartmentId, existing.OccurrenceId))?.ScheduleId != null) throw new ChecklistException(409, "Run identifier is already in use.");
					await _authorization.TargetAsync(actor, (ChecklistTargetType)existing.TargetType, existing.TargetId);
					await RevealAsync(actor, existing);
					return existing.Id;
				}
				var definition = await _store.GetAsync<ChecklistDefinition>(actor.DepartmentId, definitionId);
				if (definition == null || definition.Retired || definition.DeletedOn.HasValue || definition.CurrentVersionId == null) throw new ChecklistException(409, "Publish an active checklist before starting a run.");
				var version = await RevealAsync(actor, await _store.GetAsync<ChecklistDefinitionVersion>(actor.DepartmentId, versionId ?? definition.CurrentVersionId));
				if (version.ParentId != definition.Id) throw new ChecklistException(409, "Checklist version is unavailable.");
				var form = Decode<ChecklistForm>(version.Content);
				var target = await _authorization.TargetAsync(actor, form.TargetType, targetId);
				var occurrence = New<ChecklistOccurrence>(actor, definition.Id);
				occurrence.VersionId = version.Id; occurrence.CompletionId = completionId; occurrence.TargetType = (int)target.Type; occurrence.TargetId = target.Id;
				occurrence.Content = JsonConvert.SerializeObject(target); await PersistAsync(actor, occurrence, true);
				var completion = New<ChecklistCompletion>(actor, definition.Id); completion.Id = completionId;
				completion.TargetGroupId = target.GroupId; completion.VersionId = version.Id; completion.OccurrenceId = occurrence.Id; completion.TargetId = target.Id; completion.TargetType = (int)target.Type;
				completion.Content = "{}"; completion.Passed = false; await PersistAsync(actor, completion, true); await AuditAsync(actor, completion, AuditLogTypes.ChecklistCompletionStarted); return completion.Id;
			});
		}
		private async Task RequireRunReadAsync(ChecklistActor actor, ChecklistCompletion row)
		{
			if (row == null) throw new ChecklistException(404, "Checklist run is unavailable.");
			if (await _authorization.CanReadAsync(actor, row)) return;
			throw new ChecklistException(404, "Checklist run is unavailable.");
		}
		private async Task<ChecklistRunView> RunViewAsync(ChecklistActor actor, ChecklistCompletion row)
		{
			await RequireRunReadAsync(actor, row); await RevealAsync(actor, row);
			var version = await RevealAsync(actor, await _store.GetAsync<ChecklistDefinitionVersion>(actor.DepartmentId, row.VersionId));
			var occurrence = await RevealAsync(actor, await _store.GetAsync<ChecklistOccurrence>(actor.DepartmentId, row.OccurrenceId));
			var input = Decode<ChecklistRunInput>(row.Content); input.Revision = row.Revision; input.Answers = new List<ChecklistAnswer>();
			foreach (var item in await _store.ListAsync<ChecklistCompletionItem>(actor.DepartmentId, row.Id, take: 250)) input.Answers.Add(Decode<ChecklistAnswer>((await RevealAsync(actor, item)).Content));
			var files = await _store.ListAsync<ChecklistCompletionFile>(actor.DepartmentId, row.Id, take: 500);
			foreach (var file in files) await RevealAsync(actor, file);
			return new ChecklistRunView { WitnessAttestation = WitnessAttestation(row.Content), VersionNumber = version.Version, Completion = row, Form = Decode<ChecklistForm>(version.Content), Target = Decode<ChecklistTarget>(occurrence.Content), Input = input, Files = files };
		}
		private static string WitnessAttestation(string content)
		{
			try
			{
				var value = JObject.Parse(content ?? "{}")["WitnessAttestation"];
				return value?.Type == JTokenType.String ? value.Value<string>() : null;
			}
			catch (JsonException) { return null; }
		}
		public async Task<ChecklistRunView> GetRunAsync(ChecklistActor actor, string id)
		{ Id(id); await _authorization.RequireMemberAsync(actor); return await RunViewAsync(actor, await _store.GetAsync<ChecklistCompletion>(actor.DepartmentId, id)); }
		public async Task<List<ChecklistHistoryEntry>> HistoryAsync(ChecklistActor actor, string definitionId, int page = 0, bool includeNext = false)
		{
			Id(definitionId); await _authorization.RequireMemberAsync(actor);
			if (page < 0 || page > 100) throw new ChecklistException(400, "Invalid page.");
			var visible = await _authorization.ReadFilterAsync(actor);
			var result = new List<ChecklistHistoryEntry>();
			foreach (var row in await ReadPageAsync<ChecklistCompletion>(actor.DepartmentId, definitionId, page, includeNext,
				visible))
			{
				await RevealAsync(actor, row, display: true);
				var occurrence = await RevealAsync(actor, await _store.GetAsync<ChecklistOccurrence>(actor.DepartmentId, row.OccurrenceId), display: true);
				row.Content = null; result.Add(new ChecklistHistoryEntry { Completion = row, TargetName = Decode<ChecklistTarget>(occurrence.Content)?.Name ?? row.TargetId });
			}
			return result;
		}
		// Page authorized rows, so deleted drafts or another member's runs cannot hide the next page.
		private async Task<List<T>> ReadPageAsync<T>(int departmentId, string parentId, int page, bool includeNext,
			Func<T, Task<bool>> visible) where T : ChecklistRow
		{
			var result = new List<T>();
			var remaining = page * 50;
			var take = includeNext ? 51 : 50;
			for (var skip = 0; ; skip += 100)
			{
				var batch = await _store.ListAsync<T>(departmentId, parentId, skip, 100);
				foreach (var row in batch)
				{
					if (!await visible(row)) continue;
					if (remaining > 0) { remaining--; continue; }
					result.Add(row);
					if (result.Count == take) return result;
				}
				if (batch.Count < 100) return result;
			}
		}
		private static string SubmissionHash(ChecklistRunInput input, IEnumerable<ChecklistCompletionFile> files) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
		{
			input.Note, input.LocationDescription, input.Latitude, input.Longitude, input.ClientCompletedOn,
			Answers = input.Answers.OrderBy(a => a.ItemId, StringComparer.Ordinal).ToList(), Files = files.OrderBy(f => f.Id, StringComparer.Ordinal).Select(f => new { f.Id, f.Sha256 }).ToList()
		}))));
		/// <summary>
		/// RF-6 / ERT-D13: evidence counts when the scanner passed it (Clean) or when the operator runs without scanning (Skipped,
		/// shown as "Not scanned"). The bytes are PNG/JPEG already decoded and re-encoded by the media hygiene. Pending (scanning on,
		/// engine unavailable) and Rejected never count.
		/// </summary>
		public static bool IsUsableEvidence(int scanState) => scanState == (int)RmsAttachmentScanState.Clean || scanState == (int)RmsAttachmentScanState.Skipped;
		private static HashSet<string> Evidence(IEnumerable<ChecklistCompletionFile> files) => files.Where(f => IsUsableEvidence(f.ScanState)).Select(f => f.ItemId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		public async Task<int> SaveRunAsync(ChecklistActor actor, string id, ChecklistRunInput input, bool submit)
		{
			Id(id); await RequireWriteAsync(actor);
			if (input == null) throw new ChecklistException(400, "The form content is invalid.");
			var submitted = false;
			Resgrid.Model.DepartmentTasks.DepartmentTaskChecklistFailure taskFailures = null;
			string taskOccurrenceId = null;
			var revision = await TransactionAsync(actor, async events =>
			{
				var row = await _store.GetAsync<ChecklistCompletion>(actor.DepartmentId, id);
				if (row == null || row.CreatedBy != actor.UserId) throw new ChecklistException(404, "Only the author can edit this run.");
				await RequireRunAssignmentAsync(actor, row);
				var view = await RunViewAsync(actor, row);
				var evaluation = ChecklistValidation.Evaluate(view.Form, input, Evidence(view.Files), submit); Valid(evaluation.Errors);
				foreach (var answer in input.Answers) answer.ItemId = Guid.Parse(answer.ItemId).ToString("D");
				var hash = SubmissionHash(input, view.Files);
				// A lost progress response can be retried without a new audit/revision. A different
				// payload still needs the caller's original revision; never silently rebase answers.
				if (!submit && row.State == (int)ChecklistRunState.InProgress && input.Revision < row.Revision && hash == SubmissionHash(view.Input, view.Files)) return row.Revision;
				if (row.State != (int)ChecklistRunState.InProgress)
				{
					if (submit && row.SubmissionHash == hash)
					{
						// A replayed submit (same answers, notes and evidence) hands its failed items to the Tasks service again: it is idempotent per
						// (completion, item), so a hand-off lost after the first commit is retried here and nothing is created twice. This replay is the
						// only retry: the hand-off is best effort (see CreateFailedItemTasksAsync).
						taskFailures = FailedItemTasks(actor, row, view.Form, input, evaluation); taskOccurrenceId = row.OccurrenceId;
						return row.Revision;
					}
					throw new ChecklistException(409, "Submitted answers and evidence are immutable.");
				}
				// RF-1: Omni previews a run (revision 0) and queues StartChecklistRun ahead of the first save, so offline that save still
				// carries the preview's revision. A started run nobody has saved or added evidence to is revision 1; accept it there only.
				if (input.Revision == 0 && row.Revision == 1) input.Revision = row.Revision;
				Revision(row, input.Revision);
				var items = new List<ChecklistCompletionItem>();
				// The item type travels with the answer so a typed value (pass/fail, reading, choice...) stays plaintext metadata.
				var types = view.Form.Sections.SelectMany(s => s.Items).Where(i => Guid.TryParse(i.Id, out _)).GroupBy(i => Guid.Parse(i.Id).ToString("D"))
					.ToDictionary(g => g.Key, g => g.First().Type, StringComparer.OrdinalIgnoreCase);
				foreach (var answer in input.Answers)
				{
					var item = New<ChecklistCompletionItem>(actor, row.Id); item.ItemId = answer.ItemId;
					item.Content = ChecklistTables.StoredAnswer(answer, types.TryGetValue(answer.ItemId, out var type) ? type : (ChecklistItemType?)null);
					item.IsFailure = evaluation.FailedItemIds.Contains(answer.ItemId); await SealAsync(actor, item); items.Add(item);
				}
				await _store.ReplaceAnswersAsync(actor.DepartmentId, row.Id, items);
				row.Content = JsonConvert.SerializeObject(new { input.Note, input.LocationDescription, input.Latitude, input.Longitude, input.ClientCompletedOn }); row.Revision++;
				if (submit)
				{
					row.SubmittedOn = DateTime.UtcNow; row.Score = evaluation.Score; row.Passed = evaluation.Passed; row.SubmissionHash = hash;
					row.State = (int)(view.Form.RequiresIndependentWitness ? ChecklistRunState.AwaitingWitness : ChecklistRunState.Submitted);
					await AdvanceOccurrenceAsync(actor, row);
					foreach (var failed in evaluation.FailedItemIds)
                    {
                        await EventAsync(actor, row, WorkflowTriggerEventType.ChecklistFailed, failed, events);
                        var option = view.Form.Sections.SelectMany(s => s.Items).Single(i => i.Id == failed);
                        if (option.CreateWorkOrderOnFail)
                        {
                            if (_failureMaintenance == null) throw new ChecklistException(503, "MaintenanceUnavailable");
                            await _failureMaintenance.Value.RecordFailureIntentAsync(actor, row, await _store.GetAsync<ChecklistDefinitionVersion>(actor.DepartmentId, row.VersionId), option);
                        }
                    }
					if (row.State == (int)ChecklistRunState.Submitted) await EventAsync(actor, row, WorkflowTriggerEventType.ChecklistCompleted, null, events);
					submitted = row.State == (int)ChecklistRunState.Submitted;
					taskFailures = FailedItemTasks(actor, row, view.Form, input, evaluation); taskOccurrenceId = row.OccurrenceId;
				}
				await PersistAsync(actor, row, false); await AuditAsync(actor, row, submit ? AuditLogTypes.ChecklistCompletionSubmitted : AuditLogTypes.ChecklistProgressSaved,
					new { row.State }); return row.Revision;
			});
			if (submitted) await ReviewSubmittedRunAsync(actor, id);
			if (taskFailures != null) await CreateFailedItemTasksAsync(actor, taskFailures, taskOccurrenceId);
			return revision;
		}
		/// <summary>
		/// Workforce Pro SM10b: the run's failed items whose option asks for a task, captured at submit while the answers are in memory (the item note
		/// travels to the task's private description; it is never re-read). Null when no failed item asks for one or Tasks is not wired. Reads
		/// nothing: the assignee (the schedule's assignment) is resolved after the commit, so a failed lookup never rolls the submission back.
		/// </summary>
		private Resgrid.Model.DepartmentTasks.DepartmentTaskChecklistFailure FailedItemTasks(ChecklistActor actor, ChecklistCompletion row, ChecklistForm form,
			ChecklistRunInput input, ChecklistEvaluation evaluation)
		{
			if (_tasks == null) return null;
			var failed = new HashSet<string>(evaluation.FailedItemIds.Select(i => Guid.TryParse(i, out var g) ? g.ToString("D") : i), StringComparer.OrdinalIgnoreCase);
			var options = form.Sections.SelectMany(s => s.Items).Where(i => i.CreateTaskOnFail && Guid.TryParse(i.Id, out var g) && failed.Contains(g.ToString("D"))).ToList();
			if (options.Count == 0) return null;
			var answers = input.Answers.Where(a => Guid.TryParse(a.ItemId, out _)).GroupBy(a => Guid.Parse(a.ItemId).ToString("D"), StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			var failure = new Resgrid.Model.DepartmentTasks.DepartmentTaskChecklistFailure
			{
				DepartmentId = actor.DepartmentId, CompletionId = row.Id, SubmitterUserId = actor.UserId, GrantToken = actor.GrantToken, ChecklistName = form.Name
			};
			foreach (var option in options)
			{
				var itemId = Guid.Parse(option.Id).ToString("D");
				failure.Items.Add(new Resgrid.Model.DepartmentTasks.DepartmentTaskChecklistFailedItem
				{
					ItemId = itemId, ItemName = option.Name, CategoryId = option.TaskCategoryId, Audience = (int)option.TaskAudience, RoleId = option.TaskAudienceRoleId,
					Note = answers.TryGetValue(itemId, out var answer) ? answer.Note : null
				});
			}
			return failure;
		}
		/// <summary>After the commit, beside the review hook: the checklist's assignee (the schedule's assignment, plaintext columns) is read here,
		/// then the tasks service applies its own gate (licensed, Workforce.Tasks on) and idempotency; any failure, the assignee lookup included, is
		/// logged and never reaches the submitter, whose submission already stands.
		/// <para>Best effort (PR #596 R2-14): the tasks service opens every item's task in one transaction, so a failure leaves none of them, and the
		/// only retry is the client replaying the same submit (Omni's offline queue, a double submit), which rebuilds the hand-off from its own input.
		/// No server path re-runs it: the failed item's note travels only in that input (the stored answer is ADP-sealed for protected departments,
		/// and so may be the form version naming the item), and the outbox worker holds no member grant to reveal it or to seal the task's
		/// description as the submitter. A durable retry needs a per-item intent that carries the sealed note (a product decision).</para></summary>
		private async Task CreateFailedItemTasksAsync(ChecklistActor actor, Resgrid.Model.DepartmentTasks.DepartmentTaskChecklistFailure failure, string occurrenceId)
		{
			try
			{
				var occurrence = string.IsNullOrWhiteSpace(occurrenceId) ? null : await _store.GetAsync<ChecklistOccurrence>(actor.DepartmentId, occurrenceId);
				var schedule = occurrence?.ScheduleId == null ? null : await _store.GetAsync<ChecklistSchedule>(actor.DepartmentId, occurrence.ScheduleId);
				if (schedule != null && schedule.DepartmentId == actor.DepartmentId && schedule.AssignmentType != (int)ChecklistAssignmentType.Automatic)
				{
					failure.AssigneeType = schedule.AssignmentType; failure.AssigneeId = schedule.AssignmentId;
				}
				await _tasks.Value.CreateFromChecklistFailureAsync(failure);
			}
			catch (Exception ex) { Resgrid.Framework.Logging.LogException(ex, "Failed checklist item tasks could not be opened after a committed submission."); }
		}
		/// <summary>
		/// Workforce Pro SM11: after the run's transaction committed it as Submitted (directly, or once its witness attested), the review service
		/// decides whether the run needs supervisor review. Its own failures are logged there; this guard keeps any failure (resolution included)
		/// from reaching the submitter, whose submission already stands.
		/// </summary>
		private async Task ReviewSubmittedRunAsync(ChecklistActor actor, string completionId)
		{
			if (_reviews == null) return;
			try { await _reviews.Value.OnRunSubmittedAsync(actor.DepartmentId, completionId, actor.UserId); }
			catch (Exception ex) { Resgrid.Framework.Logging.LogException(ex, "Checklist review hook failed after a committed submission."); }
		}
		private async Task AdvanceOccurrenceAsync(ChecklistActor actor, ChecklistCompletion completion)
		{
			var occurrence = await RevealAsync(actor, await _store.GetAsync<ChecklistOccurrence>(actor.DepartmentId, completion.OccurrenceId));
			occurrence.State = completion.State == (int)ChecklistRunState.Submitted || !occurrence.MissedOn.HasValue ? completion.State : (int)ChecklistOccurrenceState.Missed;
			occurrence.Revision++; await PersistAsync(actor, occurrence, false);
		}
		private async Task EventAsync(ChecklistActor actor, ChecklistCompletion row, WorkflowTriggerEventType trigger, string itemId, List<long> events)
		{
			var entry = await _outbox.EnqueueAsync(actor.DepartmentId, "Checklists", new DomainEventEnvelope
			{
				EventName = trigger == WorkflowTriggerEventType.ChecklistCompleted ? "ChecklistCompleted" : "ChecklistItemFailed", AggregateType = "ChecklistCompletion",
				AggregateId = row.Id, AggregateVersion = row.Revision, Trigger = trigger, OccurredOn = DateTime.UtcNow,
				Payload = new { CompletionId = row.Id, DefinitionId = row.ParentId, row.VersionId, row.TargetType, row.TargetId, row.Score, row.Passed, ItemId = itemId }, CorrelationId = row.Id
			});
			events.Add(entry.DomainEventOutboxId);
		}
		public Task WitnessAsync(ChecklistActor actor, string id, string submissionHash, string attestation) => WitnessCoreAsync(actor, id, submissionHash, attestation, null);
		private async Task WitnessCoreAsync(ChecklistActor actor, string id, string submissionHash, string attestation, Func<ChecklistRunView, string, Task<bool>> sign)
		{
			Id(id); await RequireWriteAsync(actor);
			if (string.IsNullOrWhiteSpace(attestation) || attestation.Length > 2000) throw new ChecklistException(400, "An independent witness attestation is required (at most 2000 characters).");
			var witnessed = false;
			await TransactionAsync(actor, async events =>
			{
				var row = await _store.GetAsync<ChecklistCompletion>(actor.DepartmentId, id);
				if (row == null || row.CreatedBy == actor.UserId) throw new ChecklistException(403, "The witness must be a different authenticated department member.");
				// A witness needs the results permission and its group scope, in addition to membership.
				var view = await RunViewAsync(actor, row);
				if (row.SubmissionHash != submissionHash) throw new ChecklistException(409, "The submitted evidence changed. Reload before attesting.");
				if (row.State == (int)ChecklistRunState.Submitted && row.WitnessUserId == actor.UserId && (string)JObject.Parse(row.Content)["WitnessAttestation"] == attestation) return true;
				if (row.State != (int)ChecklistRunState.AwaitingWitness || !view.Form.RequiresIndependentWitness) throw new ChecklistException(409, "This run is not awaiting a witness.");
				// S3: a form that requires a witness signature cannot be witnessed with text alone (web, API or an older client).
				if (view.Form.RequireWitnessSignature && sign == null) throw new ChecklistException(409, "WitnessSignatureRequired");
				if (sign != null && !await sign(view, await WitnessArtifactHashCoreAsync(actor, view))) throw new ChecklistException(403, "WitnessSignatureRefused");
				var content = JObject.Parse(row.Content); content["WitnessAttestation"] = attestation; row.Content = content.ToString(Formatting.None);
				row.WitnessUserId = actor.UserId; row.WitnessedOn = DateTime.UtcNow; row.State = (int)ChecklistRunState.Submitted; row.Revision++;
				await AdvanceOccurrenceAsync(actor, row);
				await EventAsync(actor, row, WorkflowTriggerEventType.ChecklistCompleted, null, events);
				await PersistAsync(actor, row, false);
				await AuditAsync(actor, row, AuditLogTypes.ChecklistWitnessAttested, new { row.SubmissionHash });
				witnessed = true;
				return true;
			});
			// The run became Submitted with this attestation: it is reviewed now (the submitter's run, not the witness's).
			if (witnessed) await ReviewSubmittedRunAsync(actor, id);
		}
		public Task AddFileAsync(ChecklistActor actor, string id, string itemId, string fileName, string contentType, byte[] data)
			=> AddFileCoreAsync(actor, id, itemId, null, fileName, contentType, data);
		public Task AddFileAtRevisionAsync(ChecklistActor actor, string id, string itemId, int revision, string fileName, string contentType, byte[] data)
			=> AddFileCoreAsync(actor, id, itemId, revision, fileName, contentType, data);
		private async Task AddFileCoreAsync(ChecklistActor actor, string id, string itemId, int? revision, string fileName, string contentType, byte[] data)
		{
			Id(id); Id(itemId); await RequireWriteAsync(actor);
			// Bound and authorize before decoding or calling a scanner. The locked check repeats after scanning.
			var run = await _store.GetAsync<ChecklistCompletion>(actor.DepartmentId, id);
			if (run?.CreatedBy != actor.UserId || run.State != (int)ChecklistRunState.InProgress) throw new ChecklistException(404, "This run cannot accept evidence.");
			await RequireRunAssignmentAsync(actor, run);
			await RequireRunReadAsync(actor, run); await RevealAsync(actor, run);
			if (data == null || data.Length == 0 || data.Length > 10 * 1024 * 1024 || string.IsNullOrWhiteSpace(fileName) || fileName.Length > 200 || contentType != "image/png" && contentType != "image/jpeg") throw new ChecklistException(400, "Evidence must be a PNG or JPEG up to 10 MB.");
			AttachmentHygieneResult clean;
			try
			{
				var info = SixLabors.ImageSharp.Image.Identify(data);
				if (info == null || (long)info.Width * info.Height > RecordAttachmentHygiene.MaxPixels) throw new ChecklistException(400, "Evidence image dimensions exceed the limit.");
				clean = RecordAttachmentHygiene.Sanitize(fileName, contentType, data);
			}
			catch (Exception ex) when (ex is ArgumentException || ex is SixLabors.ImageSharp.UnknownImageFormatException || ex is SixLabors.ImageSharp.InvalidImageContentException || ex is NotSupportedException)
			{ throw new ChecklistException(400, "Evidence could not be decoded as a supported image."); }
			if (!clean.IsImage || clean.ContentType != "image/png" && clean.ContentType != "image/jpeg" || clean.Data.Length > 10 * 1024 * 1024) throw new ChecklistException(400, "Evidence must decode as a PNG or JPEG up to 10 MB.");
			var scan = await _scanner.ScanAsync(clean.FileName, clean.ContentType, clean.Data);
			// Scanning off (Skipped) stores the re-encoded image marked "Not scanned"; scanning on but unavailable (Pending) or a hit (Rejected) refuses it.
			if (scan == null || !IsUsableEvidence((int)scan.State)) throw new ChecklistException(409, "Evidence was not accepted by the scanner. Retry when scanning is available.");
			await TransactionAsync(actor, async events =>
			{
				var row = await _store.GetAsync<ChecklistCompletion>(actor.DepartmentId, id);
				if (row?.CreatedBy != actor.UserId || row.State != (int)ChecklistRunState.InProgress) throw new ChecklistException(409, "Submitted evidence is immutable.");
				await RequireRunAssignmentAsync(actor, row);
				var view = await RunViewAsync(actor, row);
				if (!view.Form.Sections.SelectMany(s => s.Items).Any(i => i.Id == itemId)) throw new ChecklistException(404, "The evidence item does not belong to this version.");
				var checksum = Convert.ToHexString(SHA256.HashData(clean.Data));
				if (view.Files.Any(f => f.ItemId == itemId && f.Sha256 == checksum))
				{
					// The one-step lost upload receipt is safe to replay. A later answer/evidence
					// edit must not be hidden by returning its revision to an older offline client.
					if (revision.HasValue && row.Revision != revision.Value + 1) Revision(row, revision.Value);
					return true;
				}
				if (revision.HasValue) Revision(row, revision.Value);
				if (view.Files.Count >= 500 || view.Files.Count(f => f.ItemId == itemId) >= 3) throw new ChecklistException(400, "Use at most three evidence images per item.");
				var file = New<ChecklistCompletionFile>(actor, row.Id); file.ItemId = itemId; file.ContentType = clean.ContentType; file.Size = clean.Data.Length;
				file.Sha256 = checksum; file.Data = clean.Data; file.ScanState = (int)scan.State; file.Content = clean.FileName;
				var protection = await _write.Value.PrepareRecordsBinaryWriteAsync(actor.DepartmentId, "checklistcompletionfiles.data", file.Id, file.Data, bytes => file.Data = bytes, () => file.IsProtected = true, actor.GrantToken, actor.UserId, false);
				if (protection?.Success != true || protection.IsProtected && !ProtectedReadService.IsBinaryEnveloped(file.Data)) throw new ChecklistException(403, "Protected evidence could not be saved.");
				await PersistAsync(actor, file, true); row.Revision++; await PersistAsync(actor, row, false);
				await AuditAsync(actor, file, AuditLogTypes.ChecklistFileAdded, new { CompletionId = row.Id, itemId, file.Size, file.ScanState }); return true;
			});
		}
		public async Task<ChecklistCompletionFile> GetFileAsync(ChecklistActor actor, string id)
		{
			Id(id); await _authorization.RequireMemberAsync(actor);
			var file = await _store.GetFileMetadataAsync(actor.DepartmentId, id);
			if (file == null) throw new ChecklistException(404, "Evidence is unavailable.");
			await RequireRunReadAsync(actor, await _store.GetAsync<ChecklistCompletion>(actor.DepartmentId, file.ParentId));
			file = await RevealAsync(actor, await _store.GetAsync<ChecklistCompletionFile>(actor.DepartmentId, id));
			if (!IsUsableEvidence(file.ScanState)) throw new ChecklistException(404, "Evidence is unavailable.");
			var result = await _read.Value.ResolveRecordsBinaryForReadAsync(actor.DepartmentId, "checklistcompletionfiles.data", file.Id, file.Data, data => file.Data = data, actor.GrantToken, actor.UserId);
			if (result == null || result.RedactedFields.Count > 0 || file.Data == null) throw new ChecklistException(403, "Unlock protected data to download this evidence.");
			if (Convert.ToHexString(SHA256.HashData(file.Data)) != file.Sha256) throw new ChecklistException(409, "Evidence failed its integrity check.");
			return file;
		}
		public Task DeleteFileAsync(ChecklistActor actor, string id) => DeleteFileCoreAsync(actor, id, null);
		public Task DeleteFileAtRevisionAsync(ChecklistActor actor, string id, int revision) => DeleteFileCoreAsync(actor, id, revision);
		private async Task DeleteFileCoreAsync(ChecklistActor actor, string id, int? revision)
		{
			Id(id); await RequireWriteAsync(actor);
			await TransactionAsync(actor, async events =>
			{
				var file = await _store.GetFileMetadataAsync(actor.DepartmentId, id);
				if (file == null) throw new ChecklistException(404, "Evidence is unavailable.");
				var row = await RevealAsync(actor, await _store.GetAsync<ChecklistCompletion>(actor.DepartmentId, file.ParentId));
				if (row.CreatedBy != actor.UserId || row.State != (int)ChecklistRunState.InProgress) throw new ChecklistException(409, "Submitted evidence is immutable.");
				if (revision.HasValue) Revision(row, revision.Value);
				await RequireRunAssignmentAsync(actor, row);
				await _store.DeleteFileAsync(actor.DepartmentId, id); row.Revision++; await PersistAsync(actor, row, false);
				await AuditAsync(actor, file, AuditLogTypes.ChecklistFileRemoved, new { CompletionId = row.Id }); return true;
			});
		}
	}
}
