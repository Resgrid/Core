using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Records
{
	/// <summary>
	/// Reads every Record of one definition the runner can see, with its values shaped by the record's pinned definition version
	/// (restricted values withheld), through the visibility-filtered projection query saved reports use. Shared by the built-in
	/// lifeguard reports (USLA statistics, beach attendance and activity), which aggregate counts and option keys only.
	/// </summary>
	internal sealed class RecordValueScanner
	{
		public const int ProjectionPageSize = 500;
		public const int MaxRecordsScanned = 50000;

		public static readonly int[] CountedStates =
			{ (int)RmsRecordState.Finalized, (int)RmsRecordState.Amended, (int)RmsRecordState.Submitted, (int)RmsRecordState.Accepted, (int)RmsRecordState.Rejected, (int)RmsRecordState.Corrected };
		public static readonly int[] DraftStates = { (int)RmsRecordState.Draft, (int)RmsRecordState.ReadyForReview, (int)RmsRecordState.Returned, (int)RmsRecordState.Approved };

		private readonly IRecordDefinitionsService _definitions;
		private readonly IRecordsService _records;
		private readonly IRmsOperationalRecordsRepository _recordRows;
		private readonly IRmsRecordValuesRepository _values;
		private readonly IRmsRecordValueGroupsRepository _groups;

		public RecordValueScanner(IRecordDefinitionsService definitions, IRecordsService records, IRmsOperationalRecordsRepository recordRows, IRmsRecordValuesRepository values,
			IRmsRecordValueGroupsRepository groups)
		{
			_definitions = definitions;
			_records = records;
			_recordRows = recordRows;
			_values = values;
			_groups = groups;
		}

		/// <summary>One report's record budget, shared by every definition it scans.</summary>
		public sealed class Budget
		{
			public int Scanned { get; set; }
			public bool Truncated { get; set; }
		}

		/// <summary>The unlocked definitions cloned from <paramref name="templateKey"/>, by name.</summary>
		public async Task<List<RecordDefinitionSummary>> DefinitionsAsync(int departmentId, string templateKey) =>
			((await _definitions.ListAsync(departmentId, true)) ?? new List<RecordDefinitionSummary>())
				.Where(d => !d.Locked && string.Equals(d.TemplateKey, templateKey, StringComparison.OrdinalIgnoreCase))
				.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();

		/// <summary>
		/// Visits every record of <paramref name="definitionKey"/> in <paramref name="states"/> whose start falls in the window. Callers pass a
		/// window wider than their period on purpose: the period is decided by the record's own date field, and a log entered late still counts.
		/// </summary>
		public async Task ScanAsync(int departmentId, string userId, string definitionKey, int[] states, IList<int> visibleGroups, DateTime occurredFromUtc, DateTime occurredBeforeUtc,
			Budget scan, Action<RmsOperationalRecord, RecordValueSet, RecordDefinitionSchema> visit, CancellationToken cancellationToken)
		{
			var aggregate = await _definitions.GetAsync(departmentId, definitionKey);
			if (aggregate == null) return;
			var versions = aggregate.Versions.GroupBy(v => v.Version).ToDictionary(g => g.Key, g => g.First());
			var query = new RmsRecordQuery
			{
				DefinitionKey = definitionKey, States = states.ToList(), ViewerUserId = userId, VisibleGroupIds = visibleGroups, Skip = 0, Take = ProjectionPageSize,
				OccurredFrom = DateTime.SpecifyKind(occurredFromUtc, DateTimeKind.Utc), OccurredBefore = DateTime.SpecifyKind(occurredBeforeUtc, DateTimeKind.Utc)
			};
			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var remaining = MaxRecordsScanned - scan.Scanned;
				if (remaining <= 0)
				{
					// The budget is spent. The report is incomplete only when a record of this definition is actually left unread:
					// a report that ends exactly at the limit is complete.
					query.Take = 1;
					var next = await _records.QueryAsync(departmentId, query);
					if (next != null && next.Count > 0) scan.Truncated = true;
					return;
				}
				// Never read past the budget: the last page of a report is cut to what is left of it.
				query.Take = Math.Min(ProjectionPageSize, remaining);
				var projections = await _records.QueryAsync(departmentId, query);
				if (projections == null || projections.Count == 0) return;
				query.Skip += projections.Count;
				scan.Scanned += projections.Count;

				var rows = (await _recordRows.GetByIdsAsync(departmentId, projections.Select(p => p.SourceId)))?.ToList() ?? new List<RmsOperationalRecord>();
				var revisionIds = rows.Where(r => r.CurrentRevisionId != null && !RmsLifecycle.IsEditable((RmsRecordState)r.State)).Select(r => r.CurrentRevisionId).ToList();
				var draftIds = rows.Where(r => r.CurrentRevisionId == null || RmsLifecycle.IsEditable((RmsRecordState)r.State)).Select(r => r.RmsOperationalRecordId).ToList();
				var valueRows = new List<RmsRecordValue>();
				var groupRows = new List<RmsRecordValueGroup>();
				if (revisionIds.Count > 0)
				{
					valueRows.AddRange(await _values.GetForRevisionsAsync(departmentId, revisionIds) ?? Enumerable.Empty<RmsRecordValue>());
					groupRows.AddRange(await _groups.GetForRevisionsAsync(departmentId, revisionIds) ?? Enumerable.Empty<RmsRecordValueGroup>());
				}
				if (draftIds.Count > 0)
				{
					valueRows.AddRange(await _values.GetForRecordsAsync(departmentId, draftIds, true) ?? Enumerable.Empty<RmsRecordValue>());
					groupRows.AddRange(await _groups.GetForRecordsAsync(departmentId, draftIds, true) ?? Enumerable.Empty<RmsRecordValueGroup>());
				}
				var draftIdSet = new HashSet<string>(draftIds, StringComparer.Ordinal);
				var valuesByRecord = valueRows.ToLookup(v => v.RecordId, StringComparer.Ordinal);
				var groupsByRecord = groupRows.ToLookup(g => g.RecordId, StringComparer.Ordinal);

				foreach (var record in rows)
				{
					if (!versions.TryGetValue(record.DefinitionVersion, out var version) || version.Schema == null) continue;
					var isDraft = draftIdSet.Contains(record.RmsOperationalRecordId);
					var set = RecordTypedValuesService.Shape(version.Schema,
						groupsByRecord[record.RmsOperationalRecordId].Where(g => isDraft ? g.RevisionId == null : g.RevisionId == record.CurrentRevisionId),
						valuesByRecord[record.RmsOperationalRecordId].Where(v => isDraft ? v.RevisionId == null : v.RevisionId == record.CurrentRevisionId), false);
					visit(record, set, version.Schema);
				}
				if (projections.Count < query.Take) return;
			}
		}

		public static decimal? Number(RecordValueCell cell) => cell == null || cell.Withheld ? null : cell.CanonicalNumber ?? cell.Number
			?? (decimal.TryParse(cell.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : (decimal?)null);

		/// <summary>The department-local calendar day of a record: its own date field, else when it started, else when it was created.</summary>
		public static DateTime? CalendarDate(RecordValueCell cell, RmsOperationalRecord record, Department department)
		{
			if (cell != null && !cell.Withheld && !string.IsNullOrWhiteSpace(cell.Value))
			{
				if (cell.Type == RmsFieldType.Date && DateTime.TryParseExact(cell.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
					return day.Date;
				if (cell.Type == RmsFieldType.DateTime && LocalTime(cell, department) is DateTime local)
					return local.Date;
			}
			var started = record.StartedOn ?? record.CreatedOn;
			return DateTime.SpecifyKind(started, DateTimeKind.Utc).TimeConverter(department).Date;
		}

		/// <summary>A date-time cell as department-local time, or null when it is blank, withheld or not a date-time.</summary>
		public static DateTime? LocalTime(RecordValueCell cell, Department department)
		{
			if (cell == null || cell.Withheld || string.IsNullOrWhiteSpace(cell.Value) || cell.Type != RmsFieldType.DateTime)
				return null;
			if (!DateTime.TryParse(cell.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when))
				return null;
			return DateTime.SpecifyKind(when, DateTimeKind.Utc).TimeConverter(department);
		}

		/// <summary>The option label of <paramref name="key"/> on <paramref name="fieldKey"/>, else the key itself.</summary>
		public static string OptionLabel(RecordDefinitionSchema schema, string fieldKey, string key) =>
			schema?.FindField(fieldKey)?.Options?.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase))?.Label ?? key;
	}
}
