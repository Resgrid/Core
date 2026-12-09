using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Repositories;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>Labor budgets (sealed figures), funding sources, funding tags and saved report definitions.</summary>
	public sealed partial class LaborAnalyticsService
	{
		private const decimal MaxBudgetFigure = 1000000000000m;
		private const int MaxDeploymentIdLength = 36;

		/// <summary>A budget's sealed columns. A metadata-only edit (no new amount) never writes them: an ADP sweep may seal or unseal the row after the
		/// edit read it without changing Revision, so writing the figures back would restore what the edit read (plaintext over an envelope).</summary>
		private static readonly IReadOnlyCollection<string> BudgetSealedColumns = new[] { nameof(WorkforceLaborBudget.Content), nameof(WorkforceLaborBudget.IsProtected) };

		/// <summary>The time entry ids read at once when looking for the live entries behind a funding source's tags.</summary>
		private const int TagEntryChunk = 1000;

		// ---------------------------------------------------------------- ADP seal / reveal (budget figures)

		/// <summary>Seals a budget's private Content under the acting member's grant (403 ProtectedDataRequired when it could not be enveloped and
		/// the department enforces protection).</summary>
		private async Task SealBudgetAsync(Gate gate, WorkforceLaborBudget budget)
		{
			var fields = LaborAnalyticsTables.Fields<WorkforceLaborBudget>();
			if (string.IsNullOrEmpty(budget.Content)) return;
			ProtectedWriteResult result;
			try
			{
				result = await _write.Value.PrepareRecordsEntityWriteAsync(gate.DepartmentId, budget, (WorkforceLaborBudget)null, budget.Id, fields, () => budget.IsProtected = true,
					gate.Actor.GrantToken, gate.UserId, false);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				throw Fail(403, "ProtectedDataRequired");
			}
			if (result?.Success != true || result.IsProtected && !ProtectedDataEnvelope.HasEnvelopePrefix(budget.Content ?? string.Empty))
				throw Fail(403, "ProtectedDataRequired");
		}

		/// <summary>Resolves budget figures under the reader's own grant; returns the budgets whose figures stay sealed (their Content is cleared).</summary>
		private async Task<HashSet<WorkforceLaborBudget>> RevealBudgetsAsync(Gate gate, IReadOnlyList<WorkforceLaborBudget> budgets)
		{
			var fields = LaborAnalyticsTables.Fields<WorkforceLaborBudget>();
			var withheld = new HashSet<WorkforceLaborBudget>();
			var sealedRows = budgets.Where(b => !string.IsNullOrEmpty(b.Content)).ToList();
			if (sealedRows.Count == 0) return withheld;
			ProtectedReadResult result = null;
			try { result = await _read.Value.ResolveRecordsEntitiesForReadAsync(gate.DepartmentId, sealedRows.Select(b => (b, b.Id)).ToList(), fields, gate.Actor.GrantToken, gate.UserId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); }
			foreach (var budget in sealedRows)
			{
				if (result == null || budget.Content == ProtectedDataEnvelope.RedactionValue || ProtectedDataEnvelope.HasEnvelopePrefix(budget.Content))
				{
					withheld.Add(budget);
					budget.Content = null;
				}
			}
			return withheld;
		}

		// ---------------------------------------------------------------- budgets

		/// <summary>A group-locked reader sees the department-wide budgets and their own group's.</summary>
		private static bool BudgetVisible(Gate gate, WorkforceLaborBudget budget) => gate.Wide || !budget.GroupId.HasValue || budget.GroupId == gate.GroupId;

		private async Task<List<LaborBudgetView>> BudgetViewsAsync(Gate gate, List<WorkforceLaborBudget> budgets)
		{
			var groups = await GroupsAsync(gate.DepartmentId);
			var withheld = gate.Money ? await RevealBudgetsAsync(gate, budgets) : new HashSet<WorkforceLaborBudget>();
			var views = budgets.Select(b =>
			{
				var content = gate.Money && !withheld.Contains(b) ? Decode<LaborBudgetContent>(b.Content) : null;
				b.Content = null;
				return new LaborBudgetView
				{
					Id = b.Id, Name = b.Name, StartDate = b.StartDate.Date, EndDate = b.EndDate.Date, GroupId = b.GroupId, GroupName = groups.NameOf(b.GroupId),
					IsArchived = b.IsArchived, Revision = b.Revision, UpdatedOn = b.UpdatedOn, UpdatedBy = b.UpdatedBy,
					OvertimeAmount = content?.OvertimeAmount, OvertimeHours = content?.OvertimeHours, Note = content?.Note,
					Withheld = gate.Money && withheld.Contains(b), FiguresHidden = !gate.Money
				};
			}).ToList();
			return views;
		}

		public async Task<List<LaborBudgetView>> GetBudgetsAsync(WorkforcePayActor actor, bool includeArchived = false)
		{
			var gate = await ReadGateAsync(actor);
			var budgets = (await ListAllAsync<WorkforceLaborBudget>(gate.DepartmentId)).Where(b => (includeArchived || !b.IsArchived) && BudgetVisible(gate, b))
				.OrderByDescending(b => b.StartDate).ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			return await BudgetViewsAsync(gate, budgets);
		}

		public async Task<LaborBudgetView> GetBudgetAsync(WorkforcePayActor actor, string budgetId)
		{
			var gate = await ReadGateAsync(actor);
			var budget = string.IsNullOrWhiteSpace(budgetId) ? null : await _rows.GetAsync<WorkforceLaborBudget>(gate.DepartmentId, budgetId);
			if (budget == null || budget.DepartmentId != gate.DepartmentId || !BudgetVisible(gate, budget)) throw Fail(404, "BudgetNotFound");
			return (await BudgetViewsAsync(gate, new List<WorkforceLaborBudget> { budget })).First();
		}

		public async Task<LaborBudgetView> SaveBudgetAsync(WorkforcePayActor actor, LaborBudgetInput input)
		{
			if (input == null) throw Fail(400, "InvalidInput");
			var gate = await ManageGateAsync(actor);
			var name = Text(input.Name, WorkforceLaborBudget.MaxNameLength, true);
			if (!IsValidDate(input.StartDate) || !IsValidDate(input.EndDate) || input.EndDate.Date < input.StartDate.Date
				|| (input.EndDate.Date - input.StartDate.Date).TotalDays > WorkforcePayService.LaborFactsMaxRangeDays)
				throw Fail(400, "InvalidRange");
			if (input.GroupId.HasValue && (await GroupsAsync(gate.DepartmentId)).Groups.All(g => g.DepartmentGroupId != input.GroupId.Value)) throw Fail(400, "GroupNotFound");
			var creating = string.IsNullOrWhiteSpace(input.Id);
			if (creating && !input.OvertimeAmount.HasValue) throw Fail(400, "AmountRequired");
			if (input.OvertimeAmount.HasValue && (input.OvertimeAmount.Value < 0 || input.OvertimeAmount.Value > MaxBudgetFigure)) throw Fail(400, "InvalidAmount");
			if (input.OvertimeHours.HasValue && (input.OvertimeHours.Value < 0 || input.OvertimeHours.Value > MaxBudgetFigure)) throw Fail(400, "InvalidAmount");
			var note = Text(input.Note, LaborBudgetInput.MaxNoteLength);

			WorkforceLaborBudget existing = null;
			if (!creating)
			{
				existing = await _rows.GetAsync<WorkforceLaborBudget>(gate.DepartmentId, input.Id);
				if (existing == null || existing.DepartmentId != gate.DepartmentId) throw Fail(404, "BudgetNotFound");
				// A change names the Revision it read (0 is a create's): without it a stale edit would overwrite someone else's change unseen.
				if (input.Revision <= 0) throw Fail(400, "InvalidInput", new[] { "Revision" });
				if (input.Revision != existing.Revision) throw Fail(409, "Conflict");
			}

			var budget = existing ?? new WorkforceLaborBudget { Id = NewId(), DepartmentId = gate.DepartmentId, CreatedOn = Now, CreatedBy = gate.UserId, Revision = 1 };
			budget.Name = name;
			budget.StartDate = input.StartDate.Date;
			budget.EndDate = input.EndDate.Date;
			budget.GroupId = input.GroupId;
			budget.IsArchived = !creating && input.IsArchived;
			budget.UpdatedOn = Now;
			budget.UpdatedBy = gate.UserId;
			// The figures are sealed before the transaction (a KMS call never runs under the department lock); a null amount on an update keeps them.
			if (input.OvertimeAmount.HasValue)
			{
				budget.Content = Encode(new LaborBudgetContent { OvertimeAmount = input.OvertimeAmount.Value, OvertimeHours = input.OvertimeHours, Note = note });
				budget.IsProtected = false;
				await SealBudgetAsync(gate, budget);
			}

			var expected = existing?.Revision;
			await WriteAsync(gate.DepartmentId, async () =>
			{
				if (creating) await _rows.InsertAsync(budget);
				else
				{
					budget.Revision = expected.Value + 1;
					// Without a new amount the sealed columns stay as stored (whatever an ADP sweep made of them since the read).
					var written = input.OvertimeAmount.HasValue
						? await _rows.UpdateAsync(budget, expected.Value)
						: await _rows.UpdateKeepingColumnsAsync(budget, expected.Value, BudgetSealedColumns);
					if (!written) throw Fail(409, "Conflict");
				}
				await AuditAsync(gate, AuditLogTypes.LaborBudgetChanged, budget.Id, new { budget.Id, Action = creating ? "created" : "updated" });
				return true;
			});
			return (await BudgetViewsAsync(gate, new List<WorkforceLaborBudget> { budget })).First();
		}

		public async Task DeleteBudgetAsync(WorkforcePayActor actor, string budgetId)
		{
			var gate = await ManageGateAsync(actor);
			var budget = string.IsNullOrWhiteSpace(budgetId) ? null : await _rows.GetAsync<WorkforceLaborBudget>(gate.DepartmentId, budgetId);
			if (budget == null || budget.DepartmentId != gate.DepartmentId) throw Fail(404, "BudgetNotFound");
			await WriteAsync(gate.DepartmentId, async () =>
			{
				var deleted = await _rows.DeleteAsync<WorkforceLaborBudget>(gate.DepartmentId, budget.Id);
				await AuditAsync(gate, AuditLogTypes.LaborBudgetChanged, budget.Id, new { budget.Id, Action = "deleted" });
				return deleted;
			});
		}

		// ---------------------------------------------------------------- funding sources

		public async Task<List<WorkforceFundingSource>> GetFundingSourcesAsync(WorkforcePayActor actor, bool includeArchived = false)
		{
			var gate = await ReadGateAsync(actor);
			return (await ListAllAsync<WorkforceFundingSource>(gate.DepartmentId)).Where(s => includeArchived || !s.IsArchived)
				.OrderBy(s => s.IsArchived).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		public async Task<WorkforceFundingSource> SaveFundingSourceAsync(WorkforcePayActor actor, WorkforceFundingSource input)
		{
			if (input == null) throw Fail(400, "InvalidInput");
			var gate = await ManageGateAsync(actor);
			var name = Text(input.Name, WorkforceFundingSource.MaxNameLength, true);
			if (!Enum.IsDefined(typeof(FundingSourceKinds), input.Kind)) throw Fail(400, "InvalidKind");
			var reference = Text(input.Reference, WorkforceFundingSource.MaxReferenceLength);
			var deployment = Text(input.DeploymentId, MaxDeploymentIdLength);
			if (input.StartDate.HasValue && !IsValidDate(input.StartDate.Value) || input.EndDate.HasValue && !IsValidDate(input.EndDate.Value)
				|| input.StartDate.HasValue && input.EndDate.HasValue && input.EndDate.Value.Date < input.StartDate.Value.Date)
				throw Fail(400, "InvalidRange");
			var creating = string.IsNullOrWhiteSpace(input.Id);
			// A change names the Revision it read (0 is a create's): without it a stale edit would overwrite someone else's change unseen.
			if (!creating && input.Revision <= 0) throw Fail(400, "InvalidInput", new[] { "Revision" });
			// What the save persists: a new source is always active, so the active-name check applies to it whatever the request said.
			var archived = !creating && input.IsArchived;

			var saved = await WriteAsync(gate.DepartmentId, async () =>
			{
				var all = await ListAllAsync<WorkforceFundingSource>(gate.DepartmentId);
				var existing = creating ? null : all.FirstOrDefault(s => Same(s.Id, input.Id));
				if (!creating && existing == null) throw Fail(404, "FundingSourceNotFound");
				if (!archived && all.Any(s => !s.IsArchived && !Same(s.Id, input.Id) && string.Equals(s.Name?.Trim(), name, StringComparison.CurrentCultureIgnoreCase)))
					throw Fail(409, "FundingSourceExists");
				if (existing != null && input.Revision != existing.Revision) throw Fail(409, "Conflict");

				var row = existing ?? new WorkforceFundingSource { Id = NewId(), DepartmentId = gate.DepartmentId, CreatedOn = Now, CreatedBy = gate.UserId, Revision = 1 };
				row.Name = name;
				row.Kind = input.Kind;
				row.Reference = reference;
				row.DeploymentId = deployment;
				row.StartDate = input.StartDate?.Date;
				row.EndDate = input.EndDate?.Date;
				row.IsArchived = archived;
				row.UpdatedOn = Now;
				row.UpdatedBy = gate.UserId;
				if (creating) await _rows.InsertAsync(row);
				else
				{
					var expected = existing.Revision;
					row.Revision = expected + 1;
					if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
				}
				await AuditAsync(gate, AuditLogTypes.LaborFundingSourceChanged, row.Id, new { row.Id, Action = creating ? "created" : "updated" });
				return row;
			});
			return saved;
		}

		public async Task DeleteFundingSourceAsync(WorkforcePayActor actor, string fundingSourceId)
		{
			var gate = await ManageGateAsync(actor);
			var source = string.IsNullOrWhiteSpace(fundingSourceId) ? null : await _rows.GetAsync<WorkforceFundingSource>(gate.DepartmentId, fundingSourceId);
			if (source == null || source.DepartmentId != gate.DepartmentId) throw Fail(404, "FundingSourceNotFound");
			await WriteAsync(gate.DepartmentId, async () =>
			{
				// A tag whose time entry is gone (a timecard rebuild removed the line) funds nothing: it goes with the source. A live one keeps it.
				var tags = await ListAllAsync<WorkforceFundingTag>(gate.DepartmentId, new { FundingSourceId = source.Id });
				if (await AnyLiveEntryAsync(gate.DepartmentId, tags.Select(t => t.TimeEntryId))) throw Fail(409, "FundingSourceInUse");
				foreach (var orphan in tags) await _rows.DeleteAsync<WorkforceFundingTag>(gate.DepartmentId, orphan.Id);
				var deleted = await _rows.DeleteAsync<WorkforceFundingSource>(gate.DepartmentId, source.Id);
				await AuditAsync(gate, AuditLogTypes.LaborFundingSourceChanged, source.Id, new { source.Id, Action = "deleted", OrphanTagsRemoved = tags.Count });
				return deleted;
			});
		}

		/// <summary>Whether any of these time entries still exists (read in chunks; stops at the first chunk with one).</summary>
		private async Task<bool> AnyLiveEntryAsync(int departmentId, IEnumerable<string> entryIds)
		{
			foreach (var chunk in entryIds.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(TagEntryChunk))
			{
				var entries = await _rows.GetManyAsync<WorkforceTimeEntry>(departmentId, chunk) ?? new List<WorkforceTimeEntry>();
				if (entries.Any(e => e != null && e.DepartmentId == departmentId)) return true;
			}
			return false;
		}

		/// <summary>
		/// Removes the funding tags of a time entry that is being deleted, in the caller's transaction (a timecard rebuild drops a system line): a
		/// tag must not outlive its entry, or its source reads as in use with nothing the tagging page can list or untag.
		/// </summary>
		public static async Task<int> RemoveFundingTagsForEntryAsync(IWorkforceRowRepository rows, int departmentId, string timeEntryId)
		{
			if (rows == null || string.IsNullOrWhiteSpace(timeEntryId)) return 0;
			var removed = 0;
			foreach (var tag in (await rows.ListAsync<WorkforceFundingTag>(departmentId, new { TimeEntryId = timeEntryId }, 0, 500)) ?? new List<WorkforceFundingTag>())
				removed += await rows.DeleteAsync<WorkforceFundingTag>(departmentId, tag.Id);
			return removed;
		}

		// ---------------------------------------------------------------- funding tags

		public async Task<LaborTaggingPage> GetTaggingPageAsync(WorkforcePayActor actor, DateTime from, DateTime to, string fundingSourceId = null, bool untaggedOnly = false)
		{
			var gate = await ReadGateAsync(actor);
			if (!IsValidDate(from) || !IsValidDate(to)) throw Fail(400, "InvalidRange");
			if (to.Date < from.Date) (from, to) = (to, from);
			var facts = await FactsAsync(gate, from.Date, to.Date, false); // hours only: tagging never needs money
			var names = await NamesAsync(gate.DepartmentId);
			var sources = (await ListAllAsync<WorkforceFundingSource>(gate.DepartmentId)).OrderBy(s => s.IsArchived).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			var byId = sources.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var tag in await ListAllAsync<WorkforceFundingTag>(gate.DepartmentId))
				if (!string.IsNullOrWhiteSpace(tag.TimeEntryId)) tags.TryAdd(tag.TimeEntryId, tag.FundingSourceId);

			var entries = facts.Facts.Where(f => !string.IsNullOrWhiteSpace(f.EntryId)).GroupBy(f => f.EntryId, StringComparer.OrdinalIgnoreCase)
				.Where(g => g.Any(f => OvertimeSpendCalculator.IsOvertime(f.Kind)))
				.Select(g =>
				{
					var first = g.First();
					tags.TryGetValue(g.Key, out var source);
					return new LaborTaggableEntry
					{
						EntryId = g.Key, TimecardId = first.TimecardId, UserId = first.UserId, Name = NameOf(names, first.UserId), WorkDate = g.Min(f => f.Date),
						OvertimeHours = Math.Round(g.Where(f => OvertimeSpendCalculator.IsOvertime(f.Kind)).Sum(f => f.Hours), 2),
						TotalHours = Math.Round(g.Where(CountsHours).Sum(f => f.Hours), 2),
						FundingSourceId = source, FundingSourceName = source != null && byId.TryGetValue(source, out var found) ? found.Name : source
					};
				})
				.Where(e => (!untaggedOnly || e.FundingSourceId == null) && (string.IsNullOrWhiteSpace(fundingSourceId) || Same(e.FundingSourceId, fundingSourceId)))
				.OrderBy(e => e.WorkDate).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

			return new LaborTaggingPage
			{
				From = facts.From, To = facts.To, FundingSourceId = string.IsNullOrWhiteSpace(fundingSourceId) ? null : fundingSourceId, UntaggedOnly = untaggedOnly,
				Entries = entries.Take(LaborTaggingPage.MaxEntries).ToList(), Truncated = entries.Count > LaborTaggingPage.MaxEntries, Sources = sources
			};
		}

		public async Task<LaborTagResult> TagEntriesAsync(WorkforcePayActor actor, LaborTagInput input)
		{
			var ids = (input?.EntryIds ?? new List<string>()).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (ids.Count == 0 || ids.Count > LaborTagInput.MaxEntries) throw Fail(400, "InvalidInput", new[] { "EntryIds" });
			var gate = await ManageGateAsync(actor);
			var sourceId = string.IsNullOrWhiteSpace(input.FundingSourceId) ? null : input.FundingSourceId.Trim();
			var entries = ((await _rows.GetManyAsync<WorkforceTimeEntry>(gate.DepartmentId, ids)) ?? new List<WorkforceTimeEntry>())
				.Where(e => e != null && e.DepartmentId == gate.DepartmentId).GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			foreach (var entry in entries.Values) entry.Content = null; // the entry's sealed note is never read here
			// Tagging or moving needs the entry; removing a tag does not, so a tag left behind by a deleted entry can still be cleared by its id.
			if (sourceId != null && ids.Any(i => !entries.ContainsKey(i))) throw Fail(404, "TimeEntryNotFound");

			WorkforceFundingSource source = null;
			var result = await WriteAsync(gate.DepartmentId, async () =>
			{
				// The source is read and checked under the department lock, so a concurrent delete or archive cannot slip between check and tag.
				if (sourceId != null)
				{
					source = await _rows.GetAsync<WorkforceFundingSource>(gate.DepartmentId, sourceId);
					if (source == null || source.DepartmentId != gate.DepartmentId) throw Fail(404, "FundingSourceNotFound");
					if (source.IsArchived) throw Fail(409, "FundingSourceArchived");
				}
				var outcome = new LaborTagResult();
				// One source per entry, decided under the department lock (the unique index backs it up).
				var existing = (await ListAllAsync<WorkforceFundingTag>(gate.DepartmentId, new { TimeEntryId = ids.ToArray() }))
					.GroupBy(t => t.TimeEntryId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
				foreach (var id in ids)
				{
					entries.TryGetValue(id, out var entry); // null only when removing the tag of an entry that is gone
					existing.TryGetValue(entry?.Id ?? id, out var current);
					current ??= new List<WorkforceFundingTag>();
					var keep = current.FirstOrDefault();
					foreach (var duplicate in current.Skip(1)) await _rows.DeleteAsync<WorkforceFundingTag>(gate.DepartmentId, duplicate.Id);
					if (source == null)
					{
						if (keep == null) { outcome.Unchanged++; continue; }
						await _rows.DeleteAsync<WorkforceFundingTag>(gate.DepartmentId, keep.Id);
						outcome.Untagged++;
					}
					else if (keep == null)
					{
						await _rows.InsertAsync(new WorkforceFundingTag
						{
							Id = NewId(), DepartmentId = gate.DepartmentId, CreatedOn = Now, CreatedBy = gate.UserId, FundingSourceId = source.Id, TimeEntryId = entry.Id,
							TimecardId = entry.TimecardId, UserId = entry.UserId, WorkDate = entry.WorkDate.Date
						});
						outcome.Tagged++;
					}
					else if (Same(keep.FundingSourceId, source.Id)) outcome.Unchanged++;
					else
					{
						keep.FundingSourceId = source.Id;
						keep.TimecardId = entry.TimecardId;
						keep.UserId = entry.UserId;
						keep.WorkDate = entry.WorkDate.Date;
						await _rows.UpdateAsync(keep);
						outcome.Moved++;
					}
				}
				await AuditAsync(gate, AuditLogTypes.LaborFundingTagsChanged, source?.Id, new { FundingSourceId = source?.Id, outcome.Tagged, outcome.Moved, outcome.Untagged });
				return outcome;
			});
			return result;
		}

		// ---------------------------------------------------------------- saved reports

		private static bool CanEditReport(Gate gate, WorkforceLaborSavedReport report) =>
			gate.Licensed && (report.IsShared ? gate.Seated && gate.Manager : Same(report.CreatedBy, gate.UserId));

		private static LaborSavedReportView ReportView(Gate gate, WorkforceLaborSavedReport report) => new LaborSavedReportView
		{
			Id = report.Id, Name = report.Name, ViewKey = report.ViewKey, Filter = Decode<LaborReportFilter>(report.Filter) ?? new LaborReportFilter(), IsShared = report.IsShared,
			IsMine = Same(report.CreatedBy, gate.UserId), CanEdit = CanEditReport(gate, report), CreatedBy = report.CreatedBy, UpdatedOn = report.UpdatedOn, Revision = report.Revision
		};

		private static bool ReportVisible(Gate gate, WorkforceLaborSavedReport report) => report.IsShared || Same(report.CreatedBy, gate.UserId);

		public async Task<List<LaborSavedReportView>> GetSavedReportsAsync(WorkforcePayActor actor)
		{
			var gate = await ReadGateAsync(actor);
			return (await ListAllAsync<WorkforceLaborSavedReport>(gate.DepartmentId)).Where(r => ReportVisible(gate, r))
				.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).Select(r => ReportView(gate, r)).ToList();
		}

		public async Task<LaborSavedReportView> GetSavedReportAsync(WorkforcePayActor actor, string savedReportId)
		{
			var gate = await ReadGateAsync(actor);
			var report = string.IsNullOrWhiteSpace(savedReportId) ? null : await _rows.GetAsync<WorkforceLaborSavedReport>(gate.DepartmentId, savedReportId);
			if (report == null || report.DepartmentId != gate.DepartmentId || !ReportVisible(gate, report)) throw Fail(404, "SavedReportNotFound");
			return ReportView(gate, report);
		}

		/// <summary>The definition, checked: a name, a known view and a valid filter that fits the column (400 SavedReportInvalid with the fields).</summary>
		private static (string Name, string Filter) CheckedReport(LaborSavedReportInput input)
		{
			var errors = new List<string>();
			var name = string.IsNullOrWhiteSpace(input.Name) ? null : input.Name.Trim();
			if (name == null || name.Length > WorkforceLaborSavedReport.MaxNameLength) errors.Add("Name");
			if (!LaborAnalyticsViews.IsKnown(input.ViewKey)) errors.Add("ViewKey");
			var filter = input.Filter ?? new LaborReportFilter();
			errors.AddRange(filter.Validate());
			if (filter.From.HasValue && !IsValidDate(filter.From.Value) || filter.To.HasValue && !IsValidDate(filter.To.Value)) errors.Add("Range");
			var json = Encode(filter);
			if (json != null && json.Length > MaxSavedReportFilterLength) errors.Add("Filter");
			if (errors.Count > 0) throw Fail(400, "SavedReportInvalid", errors.Distinct().ToList());
			return (name, json);
		}

		public async Task<LaborSavedReportView> SaveReportAsync(WorkforcePayActor actor, LaborSavedReportInput input)
		{
			if (input == null) throw Fail(400, "InvalidInput");
			var gate = await LicensedGateAsync(actor);
			var (name, filter) = CheckedReport(input);
			// A shared report is a department setting (seat and 155 or Manage pay setup); a private one is the member's own.
			if (input.IsShared) RequireManager(gate);
			var creating = string.IsNullOrWhiteSpace(input.Id);
			WorkforceLaborSavedReport existing = null;
			if (!creating)
			{
				existing = await _rows.GetAsync<WorkforceLaborSavedReport>(gate.DepartmentId, input.Id);
				if (existing == null || existing.DepartmentId != gate.DepartmentId || !ReportVisible(gate, existing)) throw Fail(404, "SavedReportNotFound");
				if (existing.IsShared) RequireManager(gate);
				else if (!Same(existing.CreatedBy, gate.UserId)) throw Fail(403, "PermissionRequired");
				if (existing.IsShared && !input.IsShared && !Same(existing.CreatedBy, gate.UserId)) throw Fail(403, "PermissionRequired");
				// A change names the Revision it read (0 is a create's): without it a stale edit would overwrite someone else's change unseen.
				if (input.Revision <= 0) throw Fail(400, "InvalidInput", new[] { "Revision" });
				if (input.Revision != existing.Revision) throw Fail(409, "Conflict");
			}

			var report = existing ?? new WorkforceLaborSavedReport { Id = NewId(), DepartmentId = gate.DepartmentId, CreatedOn = Now, CreatedBy = gate.UserId, Revision = 1 };
			report.Name = name;
			report.ViewKey = input.ViewKey;
			report.Filter = filter;
			report.IsShared = input.IsShared;
			report.UpdatedOn = Now;
			report.UpdatedBy = gate.UserId;
			var expected = existing?.Revision;
			await WriteAsync(gate.DepartmentId, async () =>
			{
				if (creating) await _rows.InsertAsync(report);
				else
				{
					report.Revision = expected.Value + 1;
					if (!await _rows.UpdateAsync(report, expected.Value)) throw Fail(409, "Conflict");
				}
				await AuditAsync(gate, AuditLogTypes.LaborSavedReportChanged, report.Id,
					new { report.Id, View = report.ViewKey, Shared = report.IsShared, Action = creating ? "created" : "updated" });
				return true;
			});
			return ReportView(gate, report);
		}

		public async Task DeleteSavedReportAsync(WorkforcePayActor actor, string savedReportId)
		{
			var gate = await LicensedGateAsync(actor);
			if (string.IsNullOrWhiteSpace(savedReportId)) throw Fail(404, "SavedReportNotFound");
			await WriteAsync(gate.DepartmentId, async () =>
			{
				// Read and authorized under the department lock: a save that shares the report first is seen here, so the delete is judged (and
				// audited) against the report as it now stands.
				var report = await _rows.GetAsync<WorkforceLaborSavedReport>(gate.DepartmentId, savedReportId);
				if (report == null || report.DepartmentId != gate.DepartmentId || !ReportVisible(gate, report)) throw Fail(404, "SavedReportNotFound");
				if (report.IsShared) RequireManager(gate);
				else if (!Same(report.CreatedBy, gate.UserId)) throw Fail(403, "PermissionRequired");
				var deleted = await _rows.DeleteAsync<WorkforceLaborSavedReport>(gate.DepartmentId, report.Id);
				await AuditAsync(gate, AuditLogTypes.LaborSavedReportChanged, report.Id, new { report.Id, View = report.ViewKey, Shared = report.IsShared, Action = "deleted" });
				return deleted;
			});
		}
	}
}
