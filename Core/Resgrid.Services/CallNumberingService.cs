using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Resgrid.Model.Repositories.Queries;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class CallNumberingService : ICallNumberingService
	{
		private readonly IDepartmentSettingsService _settings;
		private readonly IDepartmentsService _departments;
		private readonly ICallNumberSequencesRepository _sequences;
		private const int MaximumChanges = 100000;
		private readonly IUnitOfWork _unitOfWork;
		private readonly IDepartmentNumberClaimsRepository _claims;
		private readonly ICallRenumberJobsRepository _jobs;
		private readonly Lazy<IDepartmentDataProtectionService> _protection;

		public CallNumberingService(IDepartmentSettingsService settings, IDepartmentsService departments, ICallNumberSequencesRepository sequences, IDepartmentNumberClaimsRepository claims = null, IUnitOfWork unitOfWork = null, ICallRenumberJobsRepository jobs = null, Lazy<IDepartmentDataProtectionService> protection = null)
		{
			_settings = settings;
			_departments = departments;
			_sequences = sequences;
			_unitOfWork = unitOfWork;
			_jobs = jobs;
			_claims = claims;
			_protection = protection;
		}

		public async Task<string> AllocateCallNumberAsync(int departmentId, DateTime loggedOnUtc, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (_unitOfWork?.Transaction != null)
				await _sequences.LockDepartmentAsync(departmentId, cancellationToken);

			var config = await _settings.GetCallNumberingConfigAsync(departmentId, _unitOfWork?.Transaction != null);
			var timeZone = await TimeZoneAsync(departmentId, bypassCache: _unitOfWork?.Transaction != null);
			var scope = Resolve(config, loggedOnUtc, timeZone);

			// Only the first call of a scope pays for the seed scan; two first calls racing both seed the same value and the
			// atomic upsert still hands them consecutive sequences.
			var seed = await _sequences.GetSequenceAsync(departmentId, scope.Key) == null ? await HighestIssuedAsync(departmentId, scope, timeZone) : 0;
			var first = await _sequences.TakeNextAsync(departmentId, scope.Key, seed, cancellationToken);
			var sequence = await DepartmentNumberAllocation.TakeAsync(_claims, departmentId, "call", first, scope.Format, async minimum =>
			{
				await _sequences.RaiseLastSequenceAsync(departmentId, scope.Key, minimum - 1, cancellationToken);
				return await _sequences.TakeNextAsync(departmentId, scope.Key, seed, cancellationToken);
			}, cancellationToken);
			return scope.Format(sequence);
		}

		public async Task<CallNumberSequenceStatus> GetNextAsync(int departmentId, CallNumberingConfig config, DateTime utcDate)
		{
			config ??= await _settings.GetCallNumberingConfigAsync(departmentId);
			var timeZone = await TimeZoneAsync(departmentId);
			var scope = Resolve(config, utcDate, timeZone);

			var existing = await _sequences.GetSequenceAsync(departmentId, scope.Key);
			var last = existing?.LastSequence ?? await HighestIssuedAsync(departmentId, scope, timeZone);
			var next = Math.Max(checked(last + 1), existing?.FloorSequence ?? 0);
			if (_claims != null)
			{
				var occupied = DepartmentNumberAllocation.CanonicalSet(await _claims.ReadOccupiedNumbersAsync(departmentId, "call", CancellationToken.None));
				next = DepartmentNumberAllocation.FirstUnoccupied(next, scope.Format, occupied, CancellationToken.None);
			}

			return new CallNumberSequenceStatus
			{
				ScopeKey = scope.Key,
				Period = scope.Period,
				NextSequence = next,
				NextNumber = scope.Format(next),
				FloorSequence = existing?.FloorSequence ?? 0
			};
		}

		public async Task<CallNumberingSaveResult> SaveAsync(int departmentId, string userId, CallNumberingUpdate update, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (_unitOfWork == null || _unitOfWork.Transaction != null)
				return await SaveSettingsAsync(departmentId, userId, update, cancellationToken);

			await _unitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				await _sequences.LockDepartmentAsync(departmentId, cancellationToken);
				var saved = await SaveSettingsAsync(departmentId, userId, update, cancellationToken);
				if (!saved.PatternRejected && !saved.YearStartRejected && !saved.Stale && !saved.NextNotApplied && saved.BelowCurrent == null)
					await _unitOfWork.CommitChangesAsync(cancellationToken);
				return saved;
			}
			finally
			{
				if (_unitOfWork.Transaction != null)
					_unitOfWork.DiscardChanges();
			}
		}

		private async Task<CallNumberingSaveResult> SaveSettingsAsync(int departmentId, string userId, CallNumberingUpdate update, CancellationToken cancellationToken)
		{
			var result = new CallNumberingSaveResult();
			var pattern = CallNumberFormat.Normalize(update?.Pattern);
			if (pattern == null)
			{
				result.PatternRejected = true;
				return result;
			}

			var config = await _settings.GetCallNumberingConfigAsync(departmentId, true) ?? new CallNumberingConfig();
			if (!string.IsNullOrEmpty(update.ExpectedRevision) && update.ExpectedRevision != CallNumberFormat.Revision(config))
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

			config.Pattern = pattern;
			config.SequenceWidth = CallNumberFormat.EffectiveWidth(update.SequenceWidth);
			config.YearStartMonth = month;
			config.YearStartDay = day;
			config.YearLabel = (int)new NumberingYearStart(month, day, (NumberingYearLabel)(update.YearLabel ?? (int)saved.Label)).Label;
			if (update.NextSequence.HasValue)
			{
				// Checked against the pattern just saved: a number typed against the old pattern's sequence is not carried to a new one.
				var current = await GetNextAsync(departmentId, config, DateTime.UtcNow);
				if (update.NextSequence.Value > CallNumberFormat.MaxSequence || (!update.ApplyFloorToProposedScope && !string.Equals(current.ScopeKey, update.ScopeKey, StringComparison.OrdinalIgnoreCase)))
					result.NextNotApplied = true;
				else if (update.NextSequence.Value < current.NextSequence)
					result.BelowCurrent = current;
				else
					await _sequences.RaiseFloorAsync(departmentId, current.ScopeKey, Math.Min(update.NextSequence.Value, CallNumberFormat.MaxSequence), userId, DateTime.UtcNow, cancellationToken);
			}

			await _settings.SetCallNumberingConfigAsync(departmentId, config, cancellationToken);
			return result;
		}

		public async Task<CallNumberYearStatus> GetYearStatusAsync(int departmentId, DateTime utcDate)
		{
			var status = new CallNumberYearStatus();
			var config = await _settings.GetCallNumberingConfigAsync(departmentId, true);
			var period = CallNumberFormat.ResetPeriod(CallNumberFormat.EffectivePattern(config));
			if (period == CallNumberResetPeriod.Never)
				return status;

			var timeZone = await TimeZoneAsync(departmentId);
			var yearStart = period == CallNumberResetPeriod.Yearly ? config.YearStart() : NumberingYearStart.Calendar;
			var localStart = yearStart.StartOf(ToLocal(utcDate, timeZone));
			status.CanRenumber = true;
			status.RenumberFrom = localStart;

			// A monthly or daily pattern's year holds many scopes, and its numbers name the calendar date they were logged on.
			if (period != CallNumberResetPeriod.Yearly)
				return status;

			var scope = Resolve(config, utcDate, timeZone);
			var start = ToUtc(localStart, timeZone);
			var end = ToUtc(localStart.AddYears(1), timeZone);

			status.CallsWithEarlierNumbers = await _sequences.CountCallsOutsideFormatAsync(departmentId, scope.SearchPrefix, scope.SearchSuffix, scope.Width, start, end);

			// The year's name written before the year started: the calendar year of the same name, or an earlier year start or
			// naming. HighestIssuedAsync seeds the sequence past these, so the year carries on after them instead of starting at 1.
			if (scope.Year.HasValue && scope.Year.Value > 1 && scope.Year.Value < 9998)
			{
				var from = ToUtc(new DateTime(scope.Year.Value - 1, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), timeZone);
				if (from < start)
				{
					status.CarriedOverNumber = await _sequences.GetHighestIssuedTextAsync(departmentId, scope.SearchPrefix, scope.SearchSuffix, from, start);
				}
			}

			return status;
		}

		// Kept for callers compiled against the earlier service contract. A reviewed mapping is required.
		public Task<CallNumberRenumberResult> RenumberCallsForYearAsync(int departmentId, DateTime inYearUtc, CancellationToken cancellationToken = default)
			=> Task.FromResult(new CallNumberRenumberResult());

		public async Task<CallNumberRenumberPreview> PreviewRenumberAsync(int departmentId, DateTime referenceUtc, CancellationToken cancellationToken = default)
		{
			if (!await CanMaintainAsync(departmentId))
				return null;
			var config = await _settings.GetCallNumberingConfigAsync(departmentId, true);
			var pattern = CallNumberFormat.EffectivePattern(config);
			var period = CallNumberFormat.ResetPeriod(pattern);
			if (period == CallNumberResetPeriod.Never)
				return null;

			var timeZone = await TimeZoneAsync(departmentId, bypassCache: true);
			var year = period == CallNumberResetPeriod.Yearly ? config.YearStart() : NumberingYearStart.Calendar;
			var localStart = year.StartOf(ToLocal(referenceUtc, timeZone));
			var start = ToUtc(localStart, timeZone);
			var end = ToUtc(localStart.AddYears(1), timeZone);
			var calls = await _sequences.ReadCallsForRenumberAsync(departmentId, start, end, cancellationToken);
			var disputed = (await _sequences.ReadDuplicateCallNumbersAsync(departmentId, cancellationToken)).Select(Canonical).ToHashSet(StringComparer.Ordinal);
			var reserved = new HashSet<string>(StringComparer.Ordinal);
			var nextByScope = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var preview = new CallNumberRenumberPreview { From = localStart, Before = localStart.AddYears(1), Pattern = pattern, Calls = calls.Count };
			foreach (var call in calls)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (call.IsNumberProtected)
				{
					preview.IneligibleCalls++;
					continue;
				}
				var scope = Resolve(config, call.LoggedOn, timeZone);
				if (scope.TryReadExactSequence(call.PreviousNumber, out _) && !disputed.Contains(Canonical(call.PreviousNumber)))
					continue;

				if (preview.Changes.Count == 0)
				{
					foreach (var number in await _sequences.ReadReservedCallNumbersAsync(departmentId, cancellationToken))
						reserved.Add(Canonical(number));
				}
				if (preview.Changes.Count >= MaximumChanges)
					throw new InvalidOperationException($"Renumbering more than {MaximumChanges} calls in one operation is unavailable.");

				if (!nextByScope.TryGetValue(scope.Key, out var last))
				{
					var floor = (await _sequences.GetSequenceAsync(departmentId, scope.Key))?.FloorSequence ?? 1;
					last = Math.Max(0, floor - 1);
				}

				do
				{
					call.Number = scope.Format(checked(++last));
				} while (!reserved.Add(Canonical(call.Number)));
				nextByScope[scope.Key] = last;
				preview.Changes.Add(call);
			}

			preview.Fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
			{
				departmentId, timeZone, start, end, config, calls
			})));
			return preview;
		}

		private async Task<bool> CanMaintainAsync(int departmentId)
			=> Config.WorkerConfig.CallRenumberingEnabled && _protection != null
				&& await _protection.Value.GetStateAsync(departmentId, bypassCache: true) == DepartmentDataProtectionState.Disabled;

		private async Task<bool> CanReassignAsync(int departmentId, CancellationToken cancellationToken)
			=> Config.WorkerConfig.CallNumberReassignmentEnabled && await CanMaintainAsync(departmentId)
				&& await _sequences.IsReassignmentAvailableAsync(departmentId, cancellationToken);

		public async Task<CallNumberRenumberPreview> PreviewReassignmentAsync(int departmentId, DateTime referenceUtc, CancellationToken cancellationToken)
		{
			if (!await CanReassignAsync(departmentId, cancellationToken))
				return null;

			var config = await _settings.GetCallNumberingConfigAsync(departmentId, true);
			var pattern = CallNumberFormat.EffectivePattern(config);
			var period = CallNumberFormat.ResetPeriod(pattern);
			if (period == CallNumberResetPeriod.Never)
				return null;

			var timeZone = await TimeZoneAsync(departmentId, bypassCache: true);
			var year = period == CallNumberResetPeriod.Yearly ? config.YearStart() : NumberingYearStart.Calendar;
			var localStart = year.StartOf(ToLocal(referenceUtc, timeZone));
			var localEnd = localStart.AddYears(1);
			var start = ToUtc(localStart, timeZone);
			var end = ToUtc(localEnd, timeZone);
			var candidates = await _sequences.ReadReassignmentChangesAsync(departmentId, start, end, null, cancellationToken);
			var calls = await _sequences.ReadCallsForRenumberAsync(departmentId, start, end, cancellationToken);
			var eligible = new List<(CallNumberChange Call, CallNumberScope Scope, int Sequence)>();
			foreach (var call in candidates)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var scope = Resolve(config, call.LoggedOn, timeZone);
				if (scope.TryReadExactSequence(call.PreviousNumber, out var sequence))
					eligible.Add((call, scope, sequence));
			}

			// Restrict exchanges to identical rendered scopes, including any date or time tokens.
			var preview = new CallNumberRenumberPreview
			{
				From = localStart, Before = localEnd, Pattern = pattern, Calls = calls.Count,
				IsReassignment = true, IneligibleCalls = Math.Max(0, calls.Count - eligible.Count)
			};
			foreach (var group in eligible.GroupBy(item => (item.Scope.Key, item.Scope.Prefix, item.Scope.Suffix)))
			{
				var targets = group.OrderBy(item => item.Call.LoggedOn).ThenBy(item => item.Call.CallId).ToArray();
				var donors = group.OrderBy(item => item.Sequence).ThenBy(item => item.Call.CallId).ToArray();
				for (int i = 0; i < targets.Length; i++)
				{
					var target = targets[i].Call;
					var donor = donors[i].Call;
					if (target.CallId == donor.CallId)
						continue;
					if (preview.Changes.Count >= MaximumChanges)
						throw new InvalidOperationException($"Reassigning more than {MaximumChanges} calls in one operation is unavailable.");
					preview.Changes.Add(new CallNumberChange
					{
						CallId = target.CallId, LoggedOn = target.LoggedOn, PreviousNumber = target.PreviousNumber,
						Number = donor.PreviousNumber, FromCallId = donor.CallId
					});
				}
			}
			preview.Fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
			{
				preview.IsReassignment, departmentId, timeZone, start, end, config, calls, candidates, preview.Changes
			})));
			return preview;
		}

		// Old internal callers receive the same unsuccessful result as the legacy archived-call endpoint.
		// Execution goes through an authorized queued job with durable audit and projection work.
		public Task<CallNumberRenumberResult> ConfirmRenumberAsync(int departmentId, DateTime referenceUtc, string fingerprint,
			string userId, string reason, CancellationToken cancellationToken = default)
			=> Task.FromResult(new CallNumberRenumberResult());

		public async Task<CallNumberRenumberResult> ApplyQueuedRenumberAsync(CallRenumberJob job, CancellationToken cancellationToken)
		{
			if (_unitOfWork?.Transaction == null)
				throw new InvalidOperationException("Queued renumbering requires a transaction.");

			await _sequences.LockDepartmentForRenumberingAsync(job.DepartmentId, cancellationToken);
			var reference = job.ReferenceIsCurrent ? DateTime.UtcNow : job.ReferenceUtc;
			var preview = job.ReverseJobId.HasValue
				? await PreviewRecoveryAsync(job.DepartmentId, job.ReverseJobId.Value, cancellationToken)
				: job.IsReassignment
					? await PreviewReassignmentAsync(job.DepartmentId, reference, cancellationToken)
					: await PreviewRenumberAsync(job.DepartmentId, reference, cancellationToken);
			if (preview == null || job.ExpiresOn <= DateTime.UtcNow || preview.IsReassignment != job.IsReassignment
				|| (job.IsReassignment && !job.ApprovedOn.HasValue) || !string.Equals(preview.Fingerprint, job.Fingerprint, StringComparison.Ordinal))
				return new CallNumberRenumberResult();

			if (job.IsReassignment)
			{
				await _sequences.PrepareReassignmentAsync(job, preview.Changes, cancellationToken);
				await _sequences.ApplyChangesAsync(job.DepartmentId, job.UserId, job.Reason, preview.Changes, cancellationToken, job.JobId);
			}
			else if (job.ReverseJobId.HasValue)
			{
				if (!await _claims.AuthorizeCallRecoveryAsync(job.DepartmentId, preview.Changes, cancellationToken))
					throw new InvalidOperationException("A historical number belongs to another call.");
				await _sequences.ApplyChangesAsync(job.DepartmentId, job.UserId, job.Reason, preview.Changes, cancellationToken, job.JobId);
			}
			else
				await ApplyPreviewAsync(job.DepartmentId, job.UserId, job.Reason, preview, job.JobId, cancellationToken);
			return new CallNumberRenumberResult { Renumbered = true, From = preview.From, Calls = preview.Calls, Changed = preview.Changes.Count };
		}

		public async Task<CallNumberRenumberPreview> PreviewRecoveryAsync(int departmentId, Guid jobId, CancellationToken cancellationToken)
		{
			var job = await _jobs.GetAsync(departmentId, jobId, cancellationToken);
			if (job?.State != CallRenumberJobState.Completed || job.Changed <= 0 || !job.FromDate.HasValue)
				return null;
			if (job.IsReassignment ? !await CanReassignAsync(departmentId, cancellationToken) : !await CanMaintainAsync(departmentId))
				return null;
			var changes = job.IsReassignment
				? await _sequences.ReadReassignmentChangesAsync(departmentId, default, default, jobId, cancellationToken)
				: await _sequences.ReadRecoveryChangesAsync(departmentId, jobId, cancellationToken);
			if (changes.Count != job.Changed || changes.Any(c => c.Number.Length > 64) || changes.Select(c => Canonical(c.Number)).Distinct(StringComparer.Ordinal).Count() != changes.Count)
				return null;

			var timeZone = await TimeZoneAsync(departmentId, bypassCache: true);
			var from = job.FromDate.Value;
			var before = from.AddYears(1);
			if (changes.Any(change => ToLocal(change.LoggedOn, timeZone) < from || ToLocal(change.LoggedOn, timeZone) >= before))
				return null;
			var fingerprint = JsonSerializer.SerializeToUtf8Bytes(new
			{
				departmentId, jobId, changes, job.IsReassignment, from, before, timeZone,
				config = await _settings.GetCallNumberingConfigAsync(departmentId, true)
			});
			return new CallNumberRenumberPreview
			{
				From = from, Before = before, IsRecovery = true, IsReassignment = job.IsReassignment,
				Calls = changes.Count, Changes = changes,
				Fingerprint = Convert.ToHexString(SHA256.HashData(fingerprint))
			};
		}

		private async Task ApplyPreviewAsync(int departmentId, string userId, string reason, CallNumberRenumberPreview preview,
			Guid? operationId, CancellationToken cancellationToken)
		{
			if (preview.Changes.Count != 0 && await _claims.ReserveCallChangesAsync(departmentId, preview.Changes, cancellationToken) != preview.Changes.Count)
				throw new InvalidOperationException("A proposed call number was already issued. Generate a new preview.");

			var config = await _settings.GetCallNumberingConfigAsync(departmentId, true);
			var timeZone = await TimeZoneAsync(departmentId, bypassCache: true);
			var lastByScope = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var change in preview.Changes)
			{
				var scope = Resolve(config, change.LoggedOn, timeZone);
				if (!scope.TryReadExactSequence(change.Number, out var sequence))
					throw new InvalidOperationException("The numbering configuration changed. Generate a new preview.");
				lastByScope[scope.Key] = Math.Max(sequence, lastByScope.GetValueOrDefault(scope.Key));
			}

			foreach (var entry in lastByScope)
				await _sequences.RaiseLastSequenceAsync(departmentId, entry.Key, entry.Value, cancellationToken);
			if (preview.Changes.Count != 0)
				await _sequences.ApplyChangesAsync(departmentId, userId, reason.Trim(), preview.Changes, cancellationToken, operationId);
		}

		public async Task<IReadOnlyList<CallNumberHistoryEntry>> FindCallNumberHistoryAsync(int departmentId, string number, CancellationToken cancellationToken)
			=> string.IsNullOrWhiteSpace(number) || number.Length > 256 || _protection == null
				|| await _protection.Value.GetStateAsync(departmentId, bypassCache: true) != DepartmentDataProtectionState.Disabled
				? Array.Empty<CallNumberHistoryEntry>()
				: await _sequences.FindCallNumberHistoryAsync(departmentId, Canonical(number), cancellationToken);

		private static string Canonical(string number) => DepartmentNumberKey.Normalize(number);

		private static CallNumberScope Resolve(CallNumberingConfig config, DateTime utcDate, string timeZone)
		{
			return CallNumberFormat.Resolve(CallNumberFormat.EffectivePattern(config), config?.SequenceWidth ?? 0, ToLocal(utcDate, timeZone), config?.YearStart());
		}

		private Task<int> HighestIssuedAsync(int departmentId, CallNumberScope scope, string timeZone)
		{
			DateTime? from = scope.PeriodStart, to = scope.PeriodEnd;
			// A yearly scope's text can also have been written outside its own period: the same name under the calendar year, or
			// under a year start or naming the department used before. Every year named Y starts after January 1 of Y-1 and ends
			// before January 1 of Y+2, so searching that window finds them and a new scope never re-issues one of their numbers.
			if (scope.Period == CallNumberResetPeriod.Yearly && scope.Year.HasValue && scope.Year.Value > 1 && scope.Year.Value < 9998)
			{
				from = new DateTime(scope.Year.Value - 1, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
				to = new DateTime(scope.Year.Value + 2, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
			}

			// The search text, not the rendered prefix: a number with a time of day matches whatever time it wrote.
			return _sequences.GetHighestIssuedAsync(departmentId, scope.SearchPrefix, scope.SearchSuffix,
				from.HasValue ? ToUtc(from.Value, timeZone) : (DateTime?)null, to.HasValue ? ToUtc(to.Value, timeZone) : (DateTime?)null);
		}

		private static DateTime ToLocal(DateTime utcDate, string timeZone)
		{
			return string.IsNullOrWhiteSpace(timeZone) ? utcDate : DateTimeHelpers.GetLocalDateTime(utcDate, timeZone);
		}

		private async Task<string> TimeZoneAsync(int departmentId, bool bypassCache = false)
		{
			var zone = (await _departments.GetDepartmentByIdAsync(departmentId, bypassCache))?.TimeZone;
			return DateTimeHelpers.IsKnownTimeZone(zone) ? zone : null;
		}

		/// <summary>Local midnight can fall in a DST gap in some zones, so period bounds resolve leniently.</summary>
		private static DateTime ToUtc(DateTime local, string timeZone)
		{
			return string.IsNullOrWhiteSpace(timeZone)
				? DateTime.SpecifyKind(local, DateTimeKind.Utc)
				: DateTimeHelpers.ConvertToUtc(local, timeZone, lenient: true);
		}
	}
}
