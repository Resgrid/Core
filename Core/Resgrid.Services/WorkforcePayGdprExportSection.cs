using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM7 time and pay in a member's GDPR export ("time_and_pay.json"): their pay settings (rule set, time clock mode, cost center,
	/// service start, payroll employee id), their timecards with the pay lines, findings, input lines and history, their time clock punches, their
	/// leave ledger with a balance per bank, and the payroll export batches their cards went out in (id, date and period only: a batch file covers
	/// many members and is never included). Rows are read from the Workforce Pro store with no add-on gate (the export covers what the department
	/// holds, as time off's does), and only rows of this department that are the member's: another member's cards, lines and punches are never read.
	/// People are named as the timecard page names them (the approver, the actor of a history row). Private values (notes, reasons, amounts, rates,
	/// the payroll employee id) resolve through the protected read service as time off's reason does: under the member's own grant, which the
	/// unattended export never has, so a protected department's values stay REDACTED and withheld.json lists them. A read that fails is named in
	/// NotRead instead of failing the whole export. Empty when the member has no time and pay data.
	/// </summary>
	public class WorkforcePayGdprExportSection : IGdprExportSection
	{
		/// <summary>The store's largest page.</summary>
		private const int Page = 5000;

		/// <summary>Timecard ids per IN-list read.</summary>
		private const int IdChunk = 100;

		/// <summary>Rows per protected read.</summary>
		private const int RevealChunk = 200;

		/// <summary>The actor of system-made rows (the pay service's SystemUserId): no person to name.</summary>
		private const string SystemUserId = "system";

		private readonly IWorkforceRowRepository _rows;
		private readonly IDepartmentsService _departments;
		private readonly Lazy<IProtectedReadService> _read;
		private readonly IProtectedGrantContext _grant;

		public WorkforcePayGdprExportSection(IWorkforceRowRepository rows, IDepartmentsService departments, Lazy<IProtectedReadService> read, IProtectedGrantContext grant)
		{
			_rows = rows;
			_departments = departments;
			_read = read;
			_grant = grant;
		}

		public string EntryName => "time_and_pay.json";

		public async Task<object> BuildAsync(string userId, int departmentId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return new List<object>();

			var notRead = new List<string>();
			async Task<List<T>> ReadAsync<T>(string name, Func<Task<List<T>>> read)
			{
				try
				{
					return await read() ?? new List<T>();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"GDPR export: Workforce pay {name} could not be read for department {departmentId}.");
					notRead.Add(name);
					return new List<T>();
				}
			}

			var payMembers = Mine(await ReadAsync("PayProfile", () => EveryAsync<WorkforcePayMember>(departmentId, new { UserId = userId })), departmentId, m => m.UserId, userId);
			var cards = Mine(await ReadAsync("Timecards", () => EveryAsync<WorkforceTimecard>(departmentId, new { UserId = userId })), departmentId, c => c.UserId, userId)
				.OrderBy(c => c.PeriodStart).ThenBy(c => c.CreatedOn).ToList();
			var punches = Mine(await ReadAsync("Punches", () => EveryAsync<WorkforceTimePunch>(departmentId, new { UserId = userId })), departmentId, p => p.UserId, userId)
				.OrderBy(p => p.PunchedOn).ThenBy(p => p.CreatedOn).ToList();
			var accruals = Mine(await ReadAsync("LeaveLedger", () => EveryAsync<WorkforceAccrualEntry>(departmentId, new { UserId = userId })), departmentId, e => e.UserId, userId)
				.OrderBy(e => e.EffectiveOn).ThenBy(e => e.CreatedOn).ToList();
			if (payMembers.Count == 0 && cards.Count == 0 && punches.Count == 0 && accruals.Count == 0 && notRead.Count == 0)
				return new List<object>();

			// The lines and history of the member's own cards. A history row's UserId is its actor, so it is read by card, never by user.
			var cardIds = cards.Select(c => c.Id).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			var ownCards = new HashSet<string>(cardIds, StringComparer.OrdinalIgnoreCase);
			var entries = (await ReadAsync("TimeEntries", () => ByTimecardAsync<WorkforceTimeEntry>(departmentId, cardIds)))
				.Where(e => e != null && e.DepartmentId == departmentId && e.TimecardId != null && ownCards.Contains(e.TimecardId)).ToList();
			var events = (await ReadAsync("TimecardHistory", () => ByTimecardAsync<WorkforceTimecardEvent>(departmentId, cardIds)))
				.Where(e => e != null && e.DepartmentId == departmentId && e.TimecardId != null && ownCards.Contains(e.TimecardId)).ToList();

			// Department configuration (never protected) names the pay codes, rule sets and leave banks.
			var codes = ById(await ReadAsync("PayCodes", () => EveryAsync<WorkforcePayCode>(departmentId, null)), departmentId);
			var ruleSets = ById(await ReadAsync("RuleSets", () => EveryAsync<WorkforcePayRuleSet>(departmentId, null)), departmentId);
			var banks = ById(await ReadAsync("LeaveBanks", () => EveryAsync<WorkforceAccrualBank>(departmentId, null)), departmentId);
			var names = await NamesAsync(departmentId);

			await RevealAsync(departmentId, userId, payMembers);
			await RevealAsync(departmentId, userId, cards);
			await RevealAsync(departmentId, userId, entries);
			await RevealAsync(departmentId, userId, events);
			await RevealAsync(departmentId, userId, punches);
			await RevealAsync(departmentId, userId, accruals);

			var payMember = payMembers.OrderByDescending(m => m.UpdatedOn).ThenByDescending(m => m.CreatedOn).FirstOrDefault();
			var memberRuleSet = payMember == null ? null : Find(ruleSets, payMember.RuleSetId);
			var asOf = DateTime.UtcNow.Date;

			return new
			{
				PayProfile = payMember == null ? null : new
				{
					// The member's own rule set when one is set; null means the department's rule set for their roles applies.
					RuleSet = memberRuleSet?.Name,
					payMember.RuleSetId,
					TimeClockMode = memberRuleSet == null ? null : ((TimeClockModes)memberRuleSet.TimeClockMode).ToString(),
					payMember.CostCenter,
					payMember.ServiceStartDate,
					ExternalEmployeeId = Private<WorkforcePayMemberContent>(payMember.Content, c => c.ExternalEmployeeId),
					payMember.CreatedOn,
					payMember.UpdatedOn
				},
				Timecards = cards.Select(card => Timecard(card, entries, events, codes, ruleSets, names)).ToList(),
				Punches = punches.Select(p => new
				{
					PunchId = p.Id,
					Kind = ((TimePunchKinds)p.Kind).ToString(),
					p.PunchedOn,
					Source = ((TimePunchSources)p.Source).ToString(),
					p.Latitude,
					p.Longitude,
					p.AccuracyMeters,
					// The location check made when the punch was taken (null: no check) and the kiosk scanned (kiosk punches only).
					GeofenceResult = p.GeofenceResult.HasValue ? ((PunchGeofenceResults)p.GeofenceResult.Value).ToString() : null,
					p.DistanceMeters,
					p.KioskId,
					p.ReplacesPunchId,
					p.IsVoid,
					RecordedBy = NameOf(names, p.CreatedBy),
					Note = Private<NoteContent>(p.Content, c => c.Note),
					p.CreatedOn
				}).ToList(),
				LeaveBalances = accruals.GroupBy(e => e.BankId ?? string.Empty, StringComparer.OrdinalIgnoreCase).Select(g =>
				{
					var bank = Find(banks, g.Key);
					return new
					{
						Bank = bank?.Name,
						BankCode = bank?.Code,
						Kind = bank == null ? null : ((AccrualBankKinds)bank.Kind).ToString(),
						AsOf = asOf,
						Hours = AccrualCalculator.Balance(g.Where(e => e.EffectiveOn.Date <= asOf))
					};
				}).OrderBy(b => b.Bank, StringComparer.OrdinalIgnoreCase).ToList(),
				LeaveLedger = accruals.Select(e => new
				{
					AccrualEntryId = e.Id,
					Bank = Find(banks, e.BankId)?.Name,
					Kind = ((AccrualEntryKinds)e.Kind).ToString(),
					e.Hours,
					e.EffectiveOn,
					Source = ((AccrualSourceKinds)e.SourceKind).ToString(),
					e.ReversesEntryId,
					Reason = Private<AccrualEntryContent>(e.Content, c => c.Reason),
					PayoutAmount = Private<AccrualEntryContent>(e.Content, c => c.PayoutAmount),
					e.CreatedOn
				}).ToList(),
				// Known from the member's cards: the batch id, when it went out and the period. Never the file, which covers other members.
				PayrollExportBatches = cards.Where(c => !string.IsNullOrWhiteSpace(c.ExportBatchId)).GroupBy(c => c.ExportBatchId, StringComparer.OrdinalIgnoreCase).Select(g => new
				{
					BatchId = g.Key,
					ExportedOn = g.Max(c => c.ExportedOn),
					PeriodStart = g.Min(c => c.PeriodStart),
					PeriodEnd = g.Max(c => c.PeriodEnd)
				}).OrderBy(b => b.ExportedOn).ToList(),
				NotRead = notRead
			};
		}

		private static object Timecard(WorkforceTimecard card, List<WorkforceTimeEntry> entries, List<WorkforceTimecardEvent> events, Dictionary<string, WorkforcePayCode> codes,
			Dictionary<string, WorkforcePayRuleSet> ruleSets, Dictionary<string, string> names)
		{
			var withheld = Withheld(card.Content);
			var money = Decode<TimecardContent>(card.Content);
			var lineMoney = (money?.Lines ?? new List<TimecardLineMoney>()).Where(l => l != null).GroupBy(l => l.Index).ToDictionary(g => g.Key, g => g.First());
			var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
			var findings = Decode<List<PayFinding>>(card.FindingsJson) ?? new List<PayFinding>();
			return new
			{
				TimecardId = card.Id,
				card.PeriodStart,
				card.PeriodEnd,
				State = ((TimecardStates)card.State).ToString(),
				RuleSet = Find(ruleSets, card.RuleSetId)?.Name,
				card.RuleSetVersion,
				card.TotalHours,
				card.RegularHours,
				card.OvertimeHours,
				card.DoubleTimeHours,
				card.LeaveHours,
				card.OtherHours,
				card.CompEarnedHours,
				card.CompElectionHours,
				card.FindingCount,
				card.BlockingCount,
				card.CalculatedOn,
				card.SubmittedOn,
				SubmittedBy = NameOf(names, card.SubmittedByUserId),
				card.ApprovedOn,
				ApprovedBy = NameOf(names, card.ApprovedByUserId),
				card.LockedOn,
				LockedBy = NameOf(names, card.LockedByUserId),
				card.ExportBatchId,
				card.ExportedOn,
				// The estimated labor cost (hours × rate, never pay) and the base rate, as the member's own timecard shows them. Content stored before
				// 2026-12-08 also held component, employer and loaded totals: they are never read into the export.
				Money = withheld ? (object)ProtectedDataEnvelope.RedactionValue : money?.Money == null ? null : new
				{
					money.Money.Currency,
					money.Money.BaseRate,
					money.Money.EstimatedLaborCost
				},
				Lines = lines.Select((line, index) =>
				{
					var code = Find(codes, line?.PayCodeId);
					lineMoney.TryGetValue(index, out var priced);
					return new
					{
						line?.Date,
						PayCode = code?.Code,
						PayCodeName = code?.Name,
						Category = line == null ? null : ((PayCodeCategories)line.Category).ToString(),
						Kind = line == null ? null : ((PayLineKinds)line.Kind).ToString(),
						line?.Hours,
						line?.Units,
						line?.EntryId,
						Rate = withheld ? (object)ProtectedDataEnvelope.RedactionValue : priced?.Rate,
						EstimatedCost = withheld ? (object)ProtectedDataEnvelope.RedactionValue : priced?.Amount
					};
				}).ToList(),
				Findings = findings.Where(f => f != null).Select(f => new
				{
					Rule = f.RuleKind > 0 ? ((PayRuleKinds)f.RuleKind).ToString() : f.Code,
					f.Label,
					f.Citation,
					Severity = ((PayRuleSeverities)f.Severity).ToString(),
					f.Date,
					f.Value,
					f.Limit,
					f.Overridden,
					OverriddenBy = NameOf(names, f.OverriddenByUserId),
					f.OverriddenOn
				}).ToList(),
				Entries = entries.Where(e => Same(e.TimecardId, card.Id)).OrderBy(e => e.WorkDate).ThenBy(e => e.StartsOnUtc ?? DateTime.MaxValue).ThenBy(e => e.CreatedOn).Select(e =>
				{
					var code = Find(codes, e.PayCodeId);
					return new
					{
						TimeEntryId = e.Id,
						e.WorkDate,
						e.StartsOnUtc,
						e.EndsOnUtc,
						e.Hours,
						e.Units,
						// No pay code: worked time the rules split into regular, overtime and double time.
						PayCode = code?.Code,
						PayCodeName = code?.Name,
						Source = ((TimeEntrySources)e.Source).ToString(),
						e.IsSystem,
						Excluded = e.IsExcluded,
						e.SleepInterrupted,
						e.AdjustsTimecardId,
						e.ShiftId,
						e.ShiftDayId,
						e.CallId,
						Note = Private<TimeEntryContent>(e.Content, c => c.Note),
						Amount = Private<TimeEntryContent>(e.Content, c => c.Amount),
						e.CreatedOn,
						e.UpdatedOn
					};
				}).ToList(),
				History = events.Where(e => Same(e.TimecardId, card.Id)).OrderBy(e => e.CreatedOn).Select(e => new
				{
					Kind = ((TimecardEventKinds)e.Kind).ToString(),
					FromState = e.FromState.HasValue ? ((TimecardStates)e.FromState.Value).ToString() : null,
					ToState = e.ToState.HasValue ? ((TimecardStates)e.ToState.Value).ToString() : null,
					e.EntryId,
					By = NameOf(names, e.UserId),
					Note = Private<NoteContent>(e.Content, c => c.Note),
					OccurredOn = e.CreatedOn
				}).ToList()
			};
		}

		/// <summary>
		/// Resolves the rows' private Content for read as time off's reason is resolved: under the grant of the call, and only when that grant is
		/// the member's own. The unattended export has none, so a protected department's values come back REDACTED. Never throws: whatever stayed
		/// sealed (a failed read, protection not enforced) is withheld as REDACTED, never written as ciphertext.
		/// </summary>
		private async Task RevealAsync<T>(int departmentId, string userId, List<T> rows) where T : WorkforceRow
		{
			var fields = WorkforcePayTables.Fields<T>();
			if (fields.Count == 0 || rows.Count == 0)
				return;
			var sealedRows = rows.Where(r => fields.Values.Any(f => ProtectedDataEnvelope.HasEnvelopePrefix(f.Get(r)))).ToList();
			if (sealedRows.Count == 0)
				return;

			var own = _grant != null && !string.IsNullOrWhiteSpace(_grant.GrantToken) && Same(_grant.UserId, userId);
			for (var skip = 0; skip < sealedRows.Count; skip += RevealChunk)
			{
				var chunk = sealedRows.Skip(skip).Take(RevealChunk).Select(r => (r, r.Id)).ToList();
				try
				{
					await _read.Value.ResolveRecordsEntitiesForReadAsync(departmentId, chunk, fields, own ? _grant.GrantToken : null, own ? _grant.UserId : null);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "GDPR export: protected Workforce pay fields could not be resolved for read.");
				}
			}

			foreach (var row in sealedRows)
				foreach (var field in fields.Values)
					if (ProtectedDataEnvelope.HasEnvelopePrefix(field.Get(row)))
						field.Set(row, ProtectedDataEnvelope.RedactionValue);
		}

		private async Task<List<T>> EveryAsync<T>(int departmentId, object filter) where T : WorkforceRow
		{
			var rows = new List<T>();
			for (var skip = 0; ; skip += Page)
			{
				var batch = await _rows.ListAsync<T>(departmentId, filter, skip, Page) ?? new List<T>();
				rows.AddRange(batch);
				if (batch.Count < Page)
					return rows;
			}
		}

		private async Task<List<T>> ByTimecardAsync<T>(int departmentId, IReadOnlyList<string> timecardIds) where T : WorkforceRow
		{
			var rows = new List<T>();
			for (var skip = 0; skip < timecardIds.Count; skip += IdChunk)
				rows.AddRange(await EveryAsync<T>(departmentId, new { TimecardId = timecardIds.Skip(skip).Take(IdChunk).ToArray() }));
			return rows;
		}

		private async Task<Dictionary<string, string>> NamesAsync(int departmentId)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			try
			{
				foreach (var person in await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				{
					var name = person?.Name?.Trim();
					if (!string.IsNullOrWhiteSpace(name))
						names[person.UserId] = name;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"GDPR export: member names could not be read for department {departmentId}.");
			}
			return names;
		}

		private static List<T> Mine<T>(List<T> rows, int departmentId, Func<T, string> user, string userId) where T : WorkforceRow =>
			rows.Where(r => r != null && r.DepartmentId == departmentId && Same(user(r), userId)).ToList();

		private static Dictionary<string, T> ById<T>(List<T> rows, int departmentId) where T : WorkforceRow =>
			rows.Where(r => r != null && r.DepartmentId == departmentId && !string.IsNullOrWhiteSpace(r.Id))
				.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

		private static T Find<T>(Dictionary<string, T> rows, string id) where T : class =>
			!string.IsNullOrWhiteSpace(id) && rows.TryGetValue(id, out var row) ? row : null;

		private static string NameOf(Dictionary<string, string> names, string userId) =>
			string.IsNullOrWhiteSpace(userId) || Same(userId, SystemUserId) ? null : names.TryGetValue(userId, out var name) ? name : null;

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static bool Withheld(string content) =>
			string.Equals(content, ProtectedDataEnvelope.RedactionValue, StringComparison.Ordinal) || ProtectedDataEnvelope.HasEnvelopePrefix(content);

		private static T Decode<T>(string json) where T : class
		{
			if (string.IsNullOrWhiteSpace(json) || Withheld(json))
				return null;
			try
			{
				return JsonConvert.DeserializeObject<T>(json);
			}
			catch (JsonException)
			{
				return null;
			}
		}

		/// <summary>A private value as the member's own page shows it, or the REDACTED placeholder when the row's Content was withheld.</summary>
		private static object Private<T>(string content, Func<T, object> value) where T : class =>
			Withheld(content) ? ProtectedDataEnvelope.RedactionValue : Decode<T>(content) is T decoded ? value(decoded) : null;

		/// <summary>The shape of a timecard's private Content (the pay service's TimecardContent): the money as calculated, per pay line by index.</summary>
		private sealed class TimecardContent
		{
			public WorkforceTimecardMoney Money { get; set; }
			public List<TimecardLineMoney> Lines { get; set; } = new List<TimecardLineMoney>();
		}

		private sealed class TimecardLineMoney
		{
			public int Index { get; set; }
			public decimal? Rate { get; set; }
			/// <summary>The line's estimated cost (hours or units × rate, or the entry's amount override).</summary>
			public decimal Amount { get; set; }
		}

		/// <summary>The private Content of a history row or a punch: {"Note": …}.</summary>
		private sealed class NoteContent
		{
			public string Note { get; set; }
		}
	}
}
