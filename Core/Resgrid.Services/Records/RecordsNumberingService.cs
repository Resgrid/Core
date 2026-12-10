using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Records
{
	public class RecordsNumberingService : IRecordsNumberingService
	{
		/// <summary>The years a numbering-year window is built for; the window of a year next to DateTime's ends would overflow it.</summary>
		private const int FirstWindowYear = 1000;
		private const int LastWindowYear = 9000;

		private readonly IDepartmentSettingsService _settings;
		private readonly IRmsOperationalRecordsRepository _records;
		private readonly IDepartmentGroupsService _groups;
		private readonly IDocumentNumberSequencesRepository _counters;
		private readonly INumberingSettingsTransaction _transaction;
		private readonly IRmsRecordDefinitionsRepository _definitions;
		private readonly IRmsRecordDefinitionVersionsRepository _versions;

		public RecordsNumberingService(IDepartmentSettingsService settings, IRmsOperationalRecordsRepository records, IDepartmentGroupsService groups, IDocumentNumberSequencesRepository counters = null, INumberingSettingsTransaction transaction = null,
			IRmsRecordDefinitionsRepository definitions = null, IRmsRecordDefinitionVersionsRepository versions = null)
		{
			_settings = settings;
			_records = records;
			_groups = groups;
			_counters = counters;
			_transaction = transaction;
			_definitions = definitions;
			_versions = versions;
		}

		/// <summary>
		/// Every record type the department pattern numbers, with the prefix {PREFIX} renders for it under <paramref name="config"/>
		/// (the shipped defaults when null). Department definitions number themselves.
		/// </summary>
		public static IEnumerable<KeyValuePair<string, string>> NumberedTypes(RecordsNumberingConfig config = null)
		{
			config ??= new RecordsNumberingConfig();
			foreach (var key in RmsDefinitionKeys.LockedTypes.Keys)
				yield return new KeyValuePair<string, string>(key, config.PrefixFor(key));
			yield return new KeyValuePair<string, string>(RmsDefinitionKeys.NerisIncidentReport, config.PrefixFor(RmsDefinitionKeys.NerisIncidentReport));
		}

		public static bool IsNumberedType(string definitionKey)
		{
			return definitionKey != null && NumberedTypes().Any(t => string.Equals(t.Key, definitionKey, StringComparison.Ordinal));
		}

		/// <summary>
		/// The numbering year a record that happened at <paramref name="utcDate"/> is numbered in: the department-local date, read
		/// against the department's year start (the calendar year unless it set a fiscal year). No time zone reads the date as UTC.
		/// </summary>
		public static int NumberingYear(RecordsNumberingConfig config, DateTime utcDate, string timeZone)
		{
			var local = string.IsNullOrWhiteSpace(timeZone) ? utcDate : DateTimeHelpers.GetLocalDateTime(utcDate, timeZone);
			return (config ?? new RecordsNumberingConfig()).YearStart().YearOf(local);
		}

		/// <summary>
		/// The UTC window of the numbering year named <paramref name="year"/>: department-local midnight of its first day up to the
		/// next year's. A year filter over it keeps exactly the records <see cref="NumberingYear"/> numbers into that year, so
		/// "2027" lists RUN-2027-* even when the department's fiscal 2027 started in November 2026.
		/// </summary>
		public static NumberingYearWindow YearWindow(RecordsNumberingConfig config, int year, string timeZone)
		{
			// A year no record can be numbered in (0 or 9999 typed into a list filter) is an empty window, so the filter finds
			// nothing instead of overflowing DateTime.
			if (year < FirstWindowYear || year > LastWindowYear)
			{
				var none = new DateTime(FirstWindowYear, 1, 1, 0, 0, 0, DateTimeKind.Utc);
				return new NumberingYearWindow(year, none, none);
			}

			var start = (config ?? new RecordsNumberingConfig()).YearStart();
			timeZone = KnownZone(timeZone);
			return new NumberingYearWindow(year, LocalToUtc(start.StartOfYear(year), timeZone), LocalToUtc(start.StartOfYear(year + 1), timeZone));
		}

		/// <summary>
		/// The numbering years that can hold a date of the given UTC calendar years (a department-local or fiscal year straddles
		/// two calendar years), newest first. The caller keeps the ones a query finds dates in.
		/// </summary>
		public static List<NumberingYearWindow> CandidateYearWindows(RecordsNumberingConfig config, IEnumerable<int> calendarYears, string timeZone)
		{
			timeZone = KnownZone(timeZone);
			var years = new SortedSet<int>();
			// Dates outside these years are bad data; their neighbouring years would overflow DateTime.
			foreach (var year in (calendarYears ?? Enumerable.Empty<int>()).Where(y => y >= FirstWindowYear && y <= LastWindowYear))
			{
				years.Add(NumberingYear(config, new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc), timeZone));
				years.Add(NumberingYear(config, new DateTime(year, 12, 31, 23, 59, 59, DateTimeKind.Utc), timeZone));
			}

			return years.Reverse().Select(y => YearWindow(config, y, timeZone)).ToList();
		}

		/// <summary>No zone, or one that does not resolve, reads the dates as UTC, as <see cref="NumberingYear"/> does for no zone.</summary>
		private static string KnownZone(string timeZone) => DateTimeHelpers.IsKnownTimeZone(timeZone) ? timeZone : null;

		private static DateTime LocalToUtc(DateTime local, string timeZone)
		{
			return string.IsNullOrWhiteSpace(timeZone) ? DateTime.SpecifyKind(local, DateTimeKind.Utc) : DateTimeHelpers.ConvertToUtc(local, timeZone, true);
		}

		internal static RecordNumberScope ResolveDefinitionScope(RecordsNumberingConfig config, RecordDefinitionNumbering numbering,
			string definitionKey, int year, int? groupId, int? callId = null)
		{
			var prefixBase = config.PrefixFor(definitionKey);
			var prefix = (string.IsNullOrWhiteSpace(numbering.Prefix) ? prefixBase : numbering.Prefix) + "-";
			var incidentScoped = numbering.PerIncidentSequence && callId.HasValue;
			if (incidentScoped)
				prefix += "C" + callId.Value + "-";
			if (numbering.PerGroupSequence && groupId.HasValue)
				prefix += "G" + groupId.Value + "-";
			if (numbering.ResetYearly && !incidentScoped)
				prefix += year + "-";
			return new RecordNumberScope(prefix, string.Empty, RecordNumberFormat.EffectiveWidth(numbering.SequenceWidth));
		}

		private async Task<List<RmsRecordDefinitionVersion>> CurrentDefinitionsAsync(int departmentId)
		{
			if (_definitions == null || _versions == null)
				return [];
			var definitions = (await _definitions.GetForDepartmentAsync(departmentId, false))
				.Where(d => d.DepartmentId == departmentId && d.CurrentPublishedVersion.HasValue && RecordDefinitionKeys.IsValidDefinitionKey(d.DefinitionKey))
				.ToDictionary(d => d.DefinitionKey, d => d.CurrentPublishedVersion.Value, StringComparer.Ordinal);
			if (definitions.Count == 0)
				return [];
			return (await _versions.GetPublishedForDepartmentAsync(departmentId))
				.Where(v => v.DepartmentId == departmentId && definitions.TryGetValue(v.DefinitionKey, out var current) && current == v.Version).ToList();
		}

		public async Task<List<RecordNumberSequenceStatus>> GetSequencesAsync(int departmentId, RecordsNumberingConfig config, int year)
		{
			config ??= new RecordsNumberingConfig();
			var pattern = RecordNumberFormat.EffectivePattern(config);
			var customTypes = (await CurrentDefinitionsAsync(departmentId)).Select(definition => (definition.DefinitionKey, definition.Version, definition.Numbering)).ToList();
			var hasGroups = RecordNumberFormat.UsesToken(pattern, RecordNumberFormat.GroupToken);
			var groups = new List<int?> { null };
			if (hasGroups || customTypes.Any(definition => definition.Numbering.PerGroupSequence))
				groups.AddRange((await _groups.GetAllGroupsForDepartmentAsync(departmentId) ?? new List<DepartmentGroup>())
					.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).Select(g => (int?)g.DepartmentGroupId));

			var sequences = new Dictionary<(string ScopeKey, int? GroupId), RecordNumberSequenceStatus>();
			var counters = _counters == null ? null : (await _counters.ListByKindAsync(departmentId, "rms-record"))
				.GroupBy(row => row.ScopeKey, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(group => group.Key, group => group.Max(row => row.LastSequence), StringComparer.OrdinalIgnoreCase);
			var scopes = new Dictionary<string, RecordNumberScope>(StringComparer.OrdinalIgnoreCase);
			foreach (var group in groups)
			{
				if (!group.HasValue || hasGroups)
					foreach (var type in NumberedTypes(config))
						AddScope(type.Key, group, RecordNumberFormat.Resolve(pattern, config.SequenceWidth, type.Value, year, group));

				foreach (var (definitionKey, version, numbering) in customTypes)
					if (!group.HasValue || numbering.PerGroupSequence)
						AddScope(definitionKey, group, ResolveDefinitionScope(config, numbering, definitionKey, year, group), version);
			}

			void AddScope(string definitionKey, int? group, RecordNumberScope scope, int? version = null)
			{
				scopes.TryAdd(scope.Key, scope);
				var key = (scope.Key.ToUpperInvariant(), group);
				if (!sequences.TryGetValue(key, out var status))
				{
					status = new RecordNumberSequenceStatus { ScopeKey = scope.Key, GroupId = group };
					sequences.Add(key, status);
				}
				status.DefinitionKeys.Add(definitionKey);
				if (version.HasValue)
					status.DefinitionVersions[definitionKey] = version.Value;
			}

			var seeded = counters == null ? null : await _records.GetMaxRecordNumberSequencesAsync(departmentId,
				scopes.Values.Where(scope => !counters.ContainsKey(scope.Key)).ToList());
			foreach (var status in sequences.Values)
			{
				var key = status.ScopeKey;
				var scope = scopes[key];
				var highest = counters == null
					? await _records.GetMaxRecordNumberSequenceAsync(departmentId, scope.Prefix, scope.Suffix)
					: counters.TryGetValue(key, out var last) ? last : seeded?.GetValueOrDefault(key) ?? 0;
				status.HighestIssued = highest;
				status.NextSequence = config.NextSequence(key, highest);
				status.NextNumber = scope.Format(status.NextSequence);
			}

			return sequences.Values.ToList();
		}

		public Task<RecordsNumberingSaveResult> SaveAsync(int departmentId, string userId, RecordsNumberingUpdate update, CancellationToken cancellationToken = default)
			=> _transaction == null ? SaveCoreAsync(departmentId, userId, update, cancellationToken)
				: _transaction.SaveAsync(departmentId, () => SaveCoreAsync(departmentId, userId, update, cancellationToken), result => result.Accepted, cancellationToken);

		private async Task<RecordsNumberingSaveResult> SaveCoreAsync(int departmentId, string userId, RecordsNumberingUpdate update, CancellationToken cancellationToken)
		{
			var result = new RecordsNumberingSaveResult();
			var pattern = RecordNumberFormat.Normalize(update?.Pattern);
			if (pattern == null)
			{
				result.PatternRejected = true;
				return result;
			}

			var config = await _settings.GetRecordsNumberingConfigAsync(departmentId, true) ?? new RecordsNumberingConfig();
			if (!string.IsNullOrEmpty(update.ExpectedRevision) && update.ExpectedRevision != NumberingSettingsRevision.For(config))
			{
				result.Stale = true;
				return result;
			}
			var savedYearStart = config.YearStart();
			var month = update.YearStartMonth ?? savedYearStart.Month;
			var day = update.YearStartDay ?? savedYearStart.Day;
			if (!NumberingYearStart.IsValid(month, day))
			{
				result.YearStartRejected = true;
				return result;
			}

			config.YearStartMonth = month;
			config.YearStartDay = day;
			config.YearLabel = (int)new NumberingYearStart(month, day, (NumberingYearLabel)(update.YearLabel ?? (int)savedYearStart.Label)).Label;
			var yearStart = config.YearStart();
			// The next numbers on the screen were the sequences of the year the old start named; a new start can name another.
			var yearStartChanged = yearStart.Month != savedYearStart.Month || yearStart.Day != savedYearStart.Day
				|| (!yearStart.IsCalendarYear && yearStart.Label != savedYearStart.Label);

			config.Pattern = pattern;
			config.SequenceWidth = RecordNumberFormat.EffectiveWidth(update.SequenceWidth);
			config.NumberAssignment = (int)RmsNumberAssignment.OnFinalize;
			// Kept in step with the pattern for anything that still reads the flags.
			config.IncludeYear = RecordNumberFormat.ResetsYearly(pattern);
			config.ResetYearly = config.IncludeYear;
			config.PerGroupSequence = RecordNumberFormat.UsesToken(pattern, RecordNumberFormat.GroupToken);

			// Applied before the next numbers below: a new prefix is a new sequence, so a number typed against the old one does not carry over.
			foreach (var request in (update.Prefixes ?? new List<RecordNumberPrefixRequest>()).Where(r => r != null && IsNumberedType(r.DefinitionKey)))
			{
				var prefix = string.IsNullOrWhiteSpace(request.Prefix) ? null : request.Prefix.Trim().ToUpperInvariant();
				if (prefix != null && !RecordNumberFormat.IsValidPrefix(prefix))
				{
					result.PrefixesRejected.Add(request.DefinitionKey);
					continue;
				}

				config.SetPrefix(request.DefinitionKey, prefix);
			}

			var requests = (update.NextNumbers ?? new List<RecordNextNumberRequest>()).Where(r => r != null && !string.IsNullOrEmpty(r.ScopeKey)).ToList();
			if (requests.Count > 0 && yearStartChanged)
			{
				result.NotApplied += requests.Count;
			}
			else if (requests.Count > 0)
			{
				// Checked against the pattern being saved: a number typed against the old pattern's sequence is not carried to a new one.
				var sequences = await GetSequencesAsync(departmentId, config, update.Year);
				var now = DateTime.UtcNow;
				foreach (var request in requests)
				{
					var sequence = sequences.FirstOrDefault(s => s.ScopeKey == request.ScopeKey);
					if (sequence == null || request.NextSequence > RecordNumberFormat.MaxSequence)
					{
						result.NotApplied++;
						continue;
					}

					if (request.NextSequence < sequence.NextSequence)
					{
						result.BelowCurrent.Add(sequence);
						continue;
					}

					config.RaiseFloor(sequence.ScopeKey, Math.Min(request.NextSequence, RecordNumberFormat.MaxSequence), userId, now);
				}
			}

			await _settings.SetRecordsNumberingConfigAsync(departmentId, config, cancellationToken);
			return result;
		}
	}
}
