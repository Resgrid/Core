using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class DocumentNumberingService : IDocumentNumberingService
	{
		/// <summary>The sequence the screens' sample numbers show.</summary>
		private const int SampleSequence = 153;

		private readonly IDepartmentSettingsService _settings;
		private readonly IDepartmentsService _departments;
		private readonly IDocumentNumberSequencesRepository _sequences;
		private readonly IDepartmentNumberClaimsRepository _claims;
		private readonly INumberingSettingsTransaction _transaction;

		public DocumentNumberingService(IDepartmentSettingsService settings, IDepartmentsService departments, IDocumentNumberSequencesRepository sequences, IDepartmentNumberClaimsRepository claims = null, INumberingSettingsTransaction transaction = null)
		{
			_settings = settings;
			_departments = departments;
			_sequences = sequences;
			_claims = claims;
			_transaction = transaction;
		}

		public async Task<int> GetNumberingYearAsync(int departmentId, string kind, DateTime utcDate)
		{
			var yearStart = await YearStartAsync(departmentId, kind, true);
			return yearStart.YearOf(ToLocal(utcDate, await TimeZoneAsync(departmentId)));
		}

		public async Task<DocumentNumberPattern> GetPatternAsync(int departmentId, string kind, bool bypassCache = false)
		{
			var info = DocumentNumberKinds.Find(kind);
			if (info == null)
				return null;

			var patterns = info.IsRecords
				? (await _settings.GetRecordsNumberingConfigAsync(departmentId, bypassCache))?.DocumentPatterns
				: (await _settings.GetDocumentNumberingConfigAsync(departmentId, bypassCache))?.Patterns;
			return DocumentNumbering.EffectivePattern(patterns, kind);
		}

		public async Task<string> TakeCustomNumberAsync(int departmentId, string kind, DateTime utcDate, CancellationToken cancellationToken = default)
		{
			var (pattern, yearStart) = await GetConfigurationAsync(departmentId, kind);
			if (pattern == null)
				return null;

			var scope = CallNumberFormat.Resolve(pattern.Pattern, pattern.SequenceWidth, ToLocal(utcDate, await TimeZoneAsync(departmentId)), yearStart);
			return await TakeAsync(departmentId, kind, scope.Key, scope.Format,
				() => _sequences.GetHighestIssuedAsync(departmentId, kind, scope.Prefix, scope.Suffix), 0, cancellationToken);
		}

		public async Task<int> GetBuiltInFloorAsync(int departmentId, string kind, DateTime utcDate)
		{
			var info = DocumentNumberKinds.Find(kind);
			if (info == null || kind == DocumentNumberKinds.Protocol)
				return 0;
			var yearStart = await YearStartAsync(departmentId, kind, true);
			var scope = CallNumberFormat.Resolve(info.LegacyPattern, info.LegacyWidth, ToLocal(utcDate, await TimeZoneAsync(departmentId)), yearStart);
			return (await _sequences.GetSequenceAsync(departmentId, kind, BuiltInKey(scope)))?.FloorSequence ?? 0;
		}

		public async Task<int> GetBuiltInStartingSequenceAsync(int departmentId, string kind, DateTime utcDate)
			=> Math.Max(await GetBuiltInFloorAsync(departmentId, kind, utcDate), await _sequences.GetBuiltInNextSequenceAsync(departmentId, kind));

		public Task<IReadOnlyList<string>> ReadOccupiedNumbersAsync(int departmentId, string kind, CancellationToken cancellationToken)
			=> _claims?.ReadOccupiedNumbersAsync(departmentId, kind, cancellationToken)
				?? Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

		private static bool HasIntegerCounter(string kind)
			=> kind is DocumentNumberKinds.Invoice or DocumentNumberKinds.Bid or DocumentNumberKinds.TimeReport;

		private static string BuiltInKey(CallNumberScope scope) => "builtin:" + scope.Key;

		public Task<bool> TryAuthorizeProtocolNumberCasingAsync(int departmentId, int protocolId, string number, CancellationToken cancellationToken)
			=> _claims?.TryAuthorizeProtocolNumberCasingAsync(departmentId, protocolId, number, cancellationToken) ?? Task.FromResult(true);

		public Task<bool> TryReserveAsync(int departmentId, string kind, string number, CancellationToken cancellationToken = default)
			=> _claims?.TryReserveAsync(departmentId, kind, number, cancellationToken) ?? Task.FromResult(true);

		public Task<string> TakeRecordNumberAsync(int departmentId, RecordNumberScope scope, int floor, Func<Task<int>> seed, CancellationToken cancellationToken)
			=> TakeAsync(departmentId, "rms-record", scope.Key, scope.Format, seed, floor, cancellationToken);

		private async Task<string> TakeAsync(int departmentId, string kind, string scopeKey, Func<int, string> format,
			Func<Task<int>> readSeed, int floor, CancellationToken cancellationToken)
		{
			var existing = await _sequences.GetSequenceAsync(departmentId, kind, scopeKey);
			var seed = existing == null ? await readSeed() : 0;
			if (floor > Math.Max(existing?.LastSequence ?? seed, existing?.FloorSequence ?? 0) + 1L)
			{
				await _sequences.RaiseFloorAsync(departmentId, kind, scopeKey, floor, null, DateTime.UtcNow, cancellationToken);
			}

			var kindLimit = DocumentNumberKinds.Find(kind)?.MaxLength ?? 50;
			string Format(int sequence)
			{
				var number = format(sequence);
				if (sequence < 1 || number.Length > kindLimit)
					throw new InvalidOperationException("The document numbering scope is exhausted.");
				return number;
			}

			var first = await _sequences.TakeNextAsync(departmentId, kind, scopeKey, seed, cancellationToken);
			var sequence = await DepartmentNumberAllocation.TakeAsync(_claims, departmentId, kind, first, Format,
				minimum => _sequences.TakeNextAtLeastAsync(departmentId, kind, scopeKey, minimum, cancellationToken), cancellationToken);
			return Format(sequence);
		}

		private async Task<(DocumentNumberPattern Pattern, NumberingYearStart YearStart)> GetConfigurationAsync(int departmentId, string kind)
		{
			var info = DocumentNumberKinds.Find(kind);
			if (info == null)
				return (null, NumberingYearStart.Calendar);
			if (info.IsRecords)
			{
				var records = await _settings.GetRecordsNumberingConfigAsync(departmentId, true) ?? new RecordsNumberingConfig();
				return (DocumentNumbering.EffectivePattern(records.DocumentPatterns, kind), records.YearStart());
			}
			var documents = await _settings.GetDocumentNumberingConfigAsync(departmentId, true) ?? new DocumentNumberingConfig();
			return (DocumentNumbering.EffectivePattern(documents.Patterns, kind), documents.YearStart());
		}

		public async Task<List<DocumentNumberStatus>> GetStatusesAsync(int departmentId, bool records, DateTime utcDate)
		{
			var statuses = new List<DocumentNumberStatus>();
			var timeZone = await TimeZoneAsync(departmentId);
			List<DocumentNumberPattern> patterns;
			NumberingYearStart start;
			if (records)
			{
				var config = await _settings.GetRecordsNumberingConfigAsync(departmentId, true) ?? new RecordsNumberingConfig();
				patterns = config.DocumentPatterns;
				start = config.YearStart();
			}
			else
			{
				var config = await _settings.GetDocumentNumberingConfigAsync(departmentId, true) ?? new DocumentNumberingConfig();
				patterns = config.Patterns;
				start = config.YearStart();
			}

			foreach (var kind in DocumentNumberKinds.All.Where(k => k.IsRecords == records))
				statuses.Add(await StatusAsync(departmentId, kind, DocumentNumbering.EffectivePattern(patterns, kind.Key), start, utcDate, timeZone));

			return statuses;
		}

		public Task<DocumentNumberingSaveResult> SaveAsync(int departmentId, string userId, DocumentNumberingUpdate update, CancellationToken cancellationToken = default)
			=> _transaction == null ? SaveAsyncCore(departmentId, userId, update, cancellationToken)
				: _transaction.SaveAsync(departmentId, () => SaveAsyncCore(departmentId, userId, update, cancellationToken), result => result.Accepted, cancellationToken);

		private async Task<DocumentNumberingSaveResult> SaveAsyncCore(int departmentId, string userId, DocumentNumberingUpdate update, CancellationToken cancellationToken)
		{
			var result = new DocumentNumberingSaveResult();
			update ??= new DocumentNumberingUpdate();

			var config = await _settings.GetDocumentNumberingConfigAsync(departmentId, true) ?? new DocumentNumberingConfig();
			if (!string.IsNullOrEmpty(update.ExpectedRevision) && update.ExpectedRevision != NumberingSettingsRevision.For(config))
			{
				result.Stale = true;
				return result;
			}
			var saved = config.YearStart();
			var month = update.YearStartMonth ?? saved.Month;
			var day = update.YearStartDay ?? saved.Day;
			if (!NumberingYearStart.IsValid(month, day))
			{
				result.YearStartRejected = true;
				return result;
			}

			config.YearStartMonth = month;
			config.YearStartDay = day;
			config.YearLabel = (int)new NumberingYearStart(month, day, (NumberingYearLabel)(update.YearLabel ?? (int)saved.Label)).Label;
			config.Patterns ??= new List<DocumentNumberPattern>();
			ApplyPatterns(config.Patterns, update.Patterns, false, result);
			await _settings.SetDocumentNumberingConfigAsync(departmentId, config, cancellationToken);

			await RaiseAsync(departmentId, userId, update.Patterns, config.Patterns, config.YearStart(), false, result, cancellationToken);
			return result;
		}

		public Task<DocumentNumberingSaveResult> SaveRecordsPatternsAsync(int departmentId, string userId, List<DocumentNumberPatternUpdate> patterns, CancellationToken cancellationToken = default)
			=> _transaction == null ? SaveRecordsPatternsAsyncCore(departmentId, userId, patterns, cancellationToken)
				: _transaction.SaveAsync(departmentId, () => SaveRecordsPatternsAsyncCore(departmentId, userId, patterns, cancellationToken), result => result.Accepted, cancellationToken);

		private async Task<DocumentNumberingSaveResult> SaveRecordsPatternsAsyncCore(int departmentId, string userId, List<DocumentNumberPatternUpdate> patterns, CancellationToken cancellationToken)
		{
			var result = new DocumentNumberingSaveResult();
			var config = await _settings.GetRecordsNumberingConfigAsync(departmentId, true) ?? new RecordsNumberingConfig();
			config.DocumentPatterns ??= new List<DocumentNumberPattern>();
			ApplyPatterns(config.DocumentPatterns, patterns, true, result);
			await _settings.SetRecordsNumberingConfigAsync(departmentId, config, cancellationToken);

			await RaiseAsync(departmentId, userId, patterns, config.DocumentPatterns, config.YearStart(), true, result, cancellationToken);
			return result;
		}

		/// <summary>Writes each posted kind's pattern; a blank one returns the kind to its built-in numbers, a refused one keeps what it had.</summary>
		private static void ApplyPatterns(List<DocumentNumberPattern> target, IEnumerable<DocumentNumberPatternUpdate> updates, bool records, DocumentNumberingSaveResult result)
		{
			foreach (var update in (updates ?? Enumerable.Empty<DocumentNumberPatternUpdate>()).Where(u => u != null))
			{
				var kind = DocumentNumberKinds.Find(update.Kind);
				if (kind == null || kind.IsRecords != records)
					continue;

				if (string.IsNullOrWhiteSpace(update.Pattern))
				{
					DocumentNumbering.SetPattern(target, kind.Key, null, 0);
					continue;
				}

				if (!DocumentNumbering.IsValid(kind, update.Pattern))
				{
					result.PatternsRejected.Add(kind.Key);
					continue;
				}

				DocumentNumbering.SetPattern(target, kind.Key, update.Pattern.Trim(), update.SequenceWidth);
			}
		}

		/// <summary>
		/// Raises each requested next number, checked against what was just saved: a raise typed against a sequence the department
		/// no longer issues from (its pattern or year start changed in the same save, or the kind went back to built-in numbers)
		/// is not applied, and one below what the sequence already issues next is refused.
		/// </summary>
		private async Task RaiseAsync(int departmentId, string userId, IEnumerable<DocumentNumberPatternUpdate> updates, List<DocumentNumberPattern> proposed, NumberingYearStart yearStart, bool records, DocumentNumberingSaveResult result, CancellationToken cancellationToken)
		{
			var now = DateTime.UtcNow;
			var timeZone = await TimeZoneAsync(departmentId);
			foreach (var update in (updates ?? Enumerable.Empty<DocumentNumberPatternUpdate>()).Where(u => u?.NextSequence != null))
			{
				var kind = DocumentNumberKinds.Find(update.Kind);
				if (kind == null || kind.IsRecords != records || result.PatternsRejected.Contains(kind.Key))
					continue;

				var current = await StatusAsync(departmentId, kind, DocumentNumbering.EffectivePattern(proposed, kind.Key), yearStart, now, timeZone);
				if (current.ScopeKey == null || update.NextSequence.Value > CallNumberFormat.MaxSequence || !string.Equals(current.ScopeKey, update.ScopeKey, StringComparison.OrdinalIgnoreCase))
					result.NotApplied++;
				else if (update.NextSequence.Value < current.NextSequence)
					result.BelowCurrent.Add(current);
				else
					await _sequences.RaiseFloorAsync(departmentId, kind.Key, current.ScopeKey, Math.Min(update.NextSequence.Value, CallNumberFormat.MaxSequence), userId, now, cancellationToken);
			}
		}

		private async Task<DocumentNumberStatus> StatusAsync(int departmentId, DocumentNumberKind kind, DocumentNumberPattern pattern, NumberingYearStart yearStart, DateTime utcDate, string timeZone)
		{
			var local = ToLocal(utcDate, timeZone);
			if (pattern == null)
			{
				var legacy = CallNumberFormat.Resolve(kind.LegacyPattern, kind.LegacyWidth, local, yearStart);
				var key = kind.Key == DocumentNumberKinds.Protocol ? null : BuiltInKey(legacy);
				var floor = key == null ? 0 : (await _sequences.GetSequenceAsync(departmentId, kind.Key, key))?.FloorSequence ?? 0;
				var nextNumber = 1;
				if (HasIntegerCounter(kind.Key))
				{
					nextNumber = Math.Max(await _sequences.GetBuiltInNextSequenceAsync(departmentId, kind.Key), Math.Max(1, floor));
					var occupied = DepartmentNumberAllocation.CanonicalSet(await ReadOccupiedNumbersAsync(departmentId, kind.Key, CancellationToken.None));
					nextNumber = DepartmentNumberAllocation.FirstUnoccupied(nextNumber, legacy.Format, occupied, CancellationToken.None);
				}
				else if (key != null)
				{
					var lastIssued = await _sequences.GetHighestIssuedAsync(departmentId, kind.Key, legacy.Prefix, legacy.Suffix);
					nextNumber = Math.Max(checked(lastIssued + 1), floor);
				}
				return new DocumentNumberStatus
				{
					Kind = kind.Key,
					Custom = false,
					ScopeKey = key,
					NextSequence = nextNumber,
					NextNumber = key == null ? null : legacy.Format(nextNumber),
					FloorSequence = floor,
					Pattern = kind.LegacyPattern,
					SequenceWidth = kind.LegacyWidth,
					Period = legacy.Period,
					Example = legacy.Format(SampleSequence)
				};
			}

			var scope = CallNumberFormat.Resolve(pattern.Pattern, pattern.SequenceWidth, local, yearStart);
			var existing = await _sequences.GetSequenceAsync(departmentId, kind.Key, scope.Key);
			var last = existing?.LastSequence ?? await _sequences.GetHighestIssuedAsync(departmentId, kind.Key, scope.Prefix, scope.Suffix);
			var next = Math.Max(checked(last + 1), existing?.FloorSequence ?? 0);

			return new DocumentNumberStatus
			{
				Kind = kind.Key,
				Custom = true,
				Pattern = pattern.Pattern,
				SequenceWidth = pattern.SequenceWidth,
				ScopeKey = scope.Key,
				Period = scope.Period,
				NextSequence = next,
				NextNumber = scope.Format(next),
				Example = scope.Format(SampleSequence),
				FloorSequence = existing?.FloorSequence ?? 0
			};
		}

		private async Task<NumberingYearStart> YearStartAsync(int departmentId, string kind, bool bypassCache)
		{
			if (DocumentNumberKinds.Find(kind)?.IsRecords == true)
				return (await _settings.GetRecordsNumberingConfigAsync(departmentId, bypassCache) ?? new RecordsNumberingConfig()).YearStart();

			return (await _settings.GetDocumentNumberingConfigAsync(departmentId, bypassCache) ?? new DocumentNumberingConfig()).YearStart();
		}

		private async Task<string> TimeZoneAsync(int departmentId)
		{
			var zone = (await _departments.GetDepartmentByIdAsync(departmentId, false))?.TimeZone;
			return DateTimeHelpers.IsKnownTimeZone(zone) ? zone : null;
		}

		private static DateTime ToLocal(DateTime utcDate, string timeZone)
		{
			return string.IsNullOrWhiteSpace(timeZone) ? utcDate : DateTimeHelpers.GetLocalDateTime(utcDate, timeZone);
		}
	}
}
