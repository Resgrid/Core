using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	public sealed partial class WorkforcePayService
	{
		// ---------------------------------------------------------------- leave banks

		public async Task<List<AccrualBalance>> GetBalancesAsync(int departmentId, string userId, DateTime asOf)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId)) return new List<AccrualBalance>();
			var banks = (await _rows.ListAsync<WorkforceAccrualBank>(departmentId, null, 0, 200)).Where(b => !b.IsArchived).OrderBy(b => b.SortOrder).ThenBy(b => b.Name).ToList();
			if (banks.Count == 0) return new List<AccrualBalance>();
			var ledger = (await LedgerAsync(departmentId, userId)).Where(e => e.EffectiveOn.Date <= asOf.Date).ToList();
			return banks.Select(b => new AccrualBalance
			{
				BankId = b.Id, BankName = b.Name, BankCode = b.Code, Kind = b.Kind, Hours = AccrualCalculator.Balance(ledger.Where(e => Same(e.BankId, b.Id))),
				MaxBalanceHours = b.MaxBalanceHours, AllowNegative = b.AllowNegative
			}).ToList();
		}

		public async Task<WorkforceAccrualLedgerView> GetLedgerAsync(WorkforcePayActor actor, string userId, string bankId)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.Accruals) throw Fail(404, "AccrualsUnavailable");
			var subject = string.IsNullOrWhiteSpace(userId) ? ctx.UserId : userId;
			if (!await CanViewMemberAsync(ctx, subject)) throw Fail(403, "PermissionRequired");
			var banks = await _rows.ListAsync<WorkforceAccrualBank>(ctx.DepartmentId, null, 0, 200);
			var bank = string.IsNullOrWhiteSpace(bankId) ? null : banks.FirstOrDefault(b => Same(b.Id, bankId));
			if (!string.IsNullOrWhiteSpace(bankId) && bank == null) throw Fail(404, "BankNotFound");
			var entries = (await LedgerAsync(ctx.DepartmentId, subject)).Where(e => bank == null || Same(e.BankId, bank.Id))
				.OrderBy(e => e.EffectiveOn).ThenBy(e => e.CreatedOn).ToList();
			var withheld = await RevealAsync(ctx.Actor, entries);
			var view = new WorkforceAccrualLedgerView
			{
				UserId = subject, MemberName = NameOf(await NamesAsync(ctx.DepartmentId), subject), Bank = bank, Withheld = withheld.Count > 0,
				Balances = await GetBalancesAsync(ctx.DepartmentId, subject, TodayLocal(ctx.Department))
			};
			var running = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
			foreach (var entry in entries)
			{
				running[entry.BankId] = AccrualCalculator.Round((running.TryGetValue(entry.BankId, out var sum) ? sum : 0m) + entry.Hours);
				var content = Decode<AccrualEntryContent>(entry.Content);
				entry.Content = null;
				view.Entries.Add(new WorkforceAccrualEntryView
				{
					Entry = entry, Reason = content?.Reason, PayoutAmount = CanViewMoney(ctx, subject) ? content?.PayoutAmount : null, RunningBalance = running[entry.BankId]
				});
			}
			return view;
		}

		public async Task<WorkforceAccrualLedgerView> AdjustAccrualAsync(WorkforcePayActor actor, WorkforceAccrualAdjustInput input)
		{
			if (input == null || string.IsNullOrWhiteSpace(input.UserId) || string.IsNullOrWhiteSpace(input.BankId)) throw Fail(400, "InvalidInput");
			var kind = (AccrualEntryKinds)input.Kind;
			if (kind != AccrualEntryKinds.Opening && kind != AccrualEntryKinds.Adjustment && kind != AccrualEntryKinds.Payout) throw Fail(400, "InvalidInput");
			if (input.Hours == 0 || Math.Abs(input.Hours) > 10000 || input.PayoutAmount < 0) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			if (!ctx.Accruals) throw Fail(404, "AccrualsUnavailable");
			var member = await _departments.GetDepartmentMemberAsync(input.UserId, ctx.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, ctx.DepartmentId)) throw Fail(404, "MemberNotFound");
			var found = await _rows.GetAsync<WorkforceAccrualBank>(ctx.DepartmentId, input.BankId);
			if (found == null || found.IsArchived) throw Fail(404, "BankNotFound");
			var reason = Text(input.Reason, MaxText, kind != AccrualEntryKinds.Opening);
			var effectiveOn = (input.EffectiveOn ?? TodayLocal(ctx.Department)).Date;
			var hours = AccrualCalculator.Round(kind == AccrualEntryKinds.Payout ? -Math.Abs(input.Hours) : input.Hours);
			await WriteAsync(ctx.DepartmentId, async after =>
			{
				// The bank is read again under the lock: its payout code, negative allowance or archive may have changed since the check above,
				// and a payout must follow the bank as it is when the debit is written.
				var bank = await _rows.GetAsync<WorkforceAccrualBank>(ctx.DepartmentId, found.Id);
				if (bank == null || bank.IsArchived) throw Fail(404, "BankNotFound");
				var book = kind == AccrualEntryKinds.Payout && !string.IsNullOrWhiteSpace(bank.PayoutPayCodeId) ? await BookAsync(ctx.DepartmentId, ctx.Access, ctx.Department) : null;

				// The balance on the debit's effective date and every later ledger date: a credit dated later never covers it, and a debit
				// already dated later still counts against it.
				var ledger = (await LedgerAsync(ctx.DepartmentId, member.UserId)).Where(e => Same(e.BankId, bank.Id)).ToList();
				if (hours < 0 && !bank.AllowNegative && AccrualCalculator.LowestBalanceFrom(ledger, effectiveOn, hours) < 0) throw Fail(409, "InsufficientBalance");

				// A payout (buyback) is paid on the member's open card for that date, as the bank's payout code: without an open card the
				// debit is refused rather than recorded with nothing paid.
				WorkforceTimecard card = null;
				if (book != null)
				{
					var (calendar, period, _) = PeriodFor(book, member.UserId, effectiveOn);
					card = await FindCardAsync(ctx.DepartmentId, member.UserId, calendar.Id, period.Start);
					if (card == null || card.State != (int)TimecardStates.Open) throw Fail(409, "TimecardNotOpen");
				}

				var entry = new WorkforceAccrualEntry
				{
					Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = Now, CreatedBy = ctx.UserId, BankId = bank.Id, UserId = member.UserId, Kind = (int)kind, Hours = hours,
					EffectiveOn = effectiveOn, SourceKind = (int)AccrualSourceKinds.Manual,
					Content = reason == null && !input.PayoutAmount.HasValue ? null : Encode(new AccrualEntryContent { Reason = reason, PayoutAmount = kind == AccrualEntryKinds.Payout ? input.PayoutAmount : null })
				};
				await SealAsync(ctx.Actor, entry);
				await _rows.InsertAsync(entry);

				if (card != null)
				{
					book.Setup.CodesById.TryGetValue(bank.PayoutPayCodeId, out var payoutCode);
					var line = new WorkforceTimeEntry
					{
						Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = Now, CreatedBy = ctx.UserId, TimecardId = card.Id, UserId = member.UserId, WorkDate = effectiveOn,
						Hours = Math.Abs(hours), Units = PayoutUnits(payoutCode, hours), PayCodeId = bank.PayoutPayCodeId, Source = (int)TimeEntrySources.Payout, SourceRef = $"payout:{entry.Id}",
						Content = Encode(new TimeEntryContent { Note = reason, Amount = input.PayoutAmount })
					};
					await SealAsync(ctx.Actor, line);
					Stamp(line, ctx.UserId, null);
					await _rows.InsertAsync(line);
					await EventAsync(ctx.Actor, card, TimecardEventKinds.EntryAdded, ctx.UserId, entryId: line.Id, note: reason);
					await SaveRepricedAsync(ctx, card, after, book);
				}

				// The audit record commits with the entry: an audit failure rolls the adjustment back instead of reporting a committed
				// change as failed (and a retry appending a second entry).
				await AuditAsync(ctx.Actor, ctx.DepartmentId, kind == AccrualEntryKinds.Payout ? AuditLogTypes.WorkforceAccrualPayoutPosted : AuditLogTypes.WorkforceAccrualAdjusted, entry.Id,
					new { member.UserId, BankId = bank.Id, Kind = kind.ToString(), Hours = hours, EffectiveOn = effectiveOn });
				return entry.Id;
			});
			return await GetLedgerAsync(actor, member.UserId, found.Id);
		}

		/// <summary>Import keys per ledger read: an IN list parameter each, well under SQL Server's 2,100 parameters per command.</summary>
		private const int ImportRefChunk = 1000;

		/// <summary>
		/// The units of a payout line: a flat-per-unit payout code pays per unit, so the hours bought back are its units (the pay engine reads a
		/// flat line without units as one unit, paying a 40 hour buyback as one). Hourly codes take no units.
		/// </summary>
		public static decimal? PayoutUnits(WorkforcePayCode payoutCode, decimal hours) =>
			payoutCode != null && payoutCode.Basis == (int)PayCodeBases.FlatPerUnit ? Math.Abs(AccrualCalculator.Round(hours)) : (decimal?)null;

		/// <summary>Splits one CSV line (quotes and doubled quotes, comma or tab).</summary>
		private static List<string> CsvCells(string line)
		{
			var cells = new List<string>();
			var cell = new System.Text.StringBuilder();
			var quoted = false;
			var separator = line.Contains('\t') && !line.Contains(',') ? '\t' : ',';
			for (var i = 0; i < line.Length; i++)
			{
				var c = line[i];
				if (quoted)
				{
					if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
					else if (c == '"') quoted = false;
					else cell.Append(c);
				}
				else if (c == '"') quoted = true;
				else if (c == separator) { cells.Add(cell.ToString().Trim()); cell.Clear(); }
				else cell.Append(c);
			}
			cells.Add(cell.ToString().Trim());
			return cells;
		}

		public async Task<WorkforceImportResult> ImportBalancesAsync(WorkforcePayActor actor, string csv, bool dryRun)
		{
			var ctx = await WriteGateAsync(actor);
			RequireManagePay(ctx);
			if (!ctx.Accruals) throw Fail(404, "AccrualsUnavailable");
			if (string.IsNullOrWhiteSpace(csv) || csv.Length > 2_000_000) throw Fail(400, "InvalidInput");
			var result = new WorkforceImportResult { DryRun = dryRun };
			var banks = (await _rows.ListAsync<WorkforceAccrualBank>(ctx.DepartmentId, null, 0, 200)).Where(b => !b.IsArchived).ToList();

			// Members by payroll employee id (workload decrypt of the pay members) and by e-mail. Every match is kept: a key that names more
			// than one member is refused per row, never credited to whichever member came last.
			var byKey = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
			void AddKey(string key, string userId)
			{
				if (!byKey.TryGetValue(key, out var users)) byKey[key] = users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				users.Add(userId);
			}
			var active = new HashSet<string>((await ActiveMembersAsync(ctx.DepartmentId)).Select(m => m.UserId), StringComparer.OrdinalIgnoreCase);
			foreach (var pair in (await _profiles.GetAllProfilesForDepartmentAsync(ctx.DepartmentId)) ?? new Dictionary<string, UserProfile>())
				if (active.Contains(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value?.MembershipEmail)) AddKey(pair.Value.MembershipEmail.Trim(), pair.Key);
			var payMembers = (await _rows.ListAsync<WorkforcePayMember>(ctx.DepartmentId, null, 0, 5000)).Where(m => active.Contains(m.UserId) && !string.IsNullOrEmpty(m.Content)).ToList();
			await RevealForWorkloadAsync(ctx.DepartmentId, payMembers);
			foreach (var pay in payMembers)
			{
				var external = Decode<WorkforcePayMemberContent>(pay.Content)?.ExternalEmployeeId;
				if (!string.IsNullOrWhiteSpace(external)) AddKey(external.Trim(), pay.UserId);
			}

			var rows = new List<WorkforceAccrualEntry>();
			var lines = csv.Replace("\r\n", "\n").Split('\n');
			var today = TodayLocal(ctx.Department);
			for (var n = 0; n < lines.Length; n++)
			{
				if (string.IsNullOrWhiteSpace(lines[n])) continue;
				var cells = CsvCells(lines[n]);
				if (cells.Count < 3) { result.Errors.Add($"row {n + 1}: columns_missing"); continue; }
				if (!decimal.TryParse(cells[2], NumberStyles.Number, CultureInfo.InvariantCulture, out var hours))
				{
					if (n == 0 && IsBalanceImportHeader(cells, byKey, banks)) continue;
					result.Errors.Add($"row {n + 1}: hours_invalid"); continue;
				}
				if (!byKey.TryGetValue(cells[0], out var matches)) { result.Errors.Add($"row {n + 1}: member_not_found"); continue; }
				if (matches.Count > 1) { result.Errors.Add($"row {n + 1}: member_ambiguous"); continue; }
				var userId = matches.First();
				var bank = banks.FirstOrDefault(b => string.Equals(b.Code, cells[1], StringComparison.OrdinalIgnoreCase));
				if (bank == null) { result.Errors.Add($"row {n + 1}: bank_not_found"); continue; }
				var asOf = today;
				if (cells.Count > 3 && !string.IsNullOrWhiteSpace(cells[3]) && !DateTime.TryParseExact(cells[3], new[] { "yyyy-MM-dd", "yyyyMMdd", "M/d/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out asOf))
				{
					result.Errors.Add($"row {n + 1}: date_invalid"); continue;
				}
				if (Math.Abs(hours) > 10000) { result.Errors.Add($"row {n + 1}: hours_invalid"); continue; }
				rows.Add(new WorkforceAccrualEntry
				{
					Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = Now, CreatedBy = ctx.UserId, BankId = bank.Id, UserId = userId, Kind = (int)AccrualEntryKinds.Opening,
					Hours = AccrualCalculator.Round(hours), EffectiveOn = asOf.Date, SourceKind = (int)AccrualSourceKinds.Import,
					SourceRef = $"import:{bank.Id}:{asOf.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}"
				});
			}
			rows = rows.GroupBy(r => (r.UserId.ToLowerInvariant(), r.BankId, r.SourceRef)).Select(g => g.Last()).ToList();

			try
			{
				await ImportRowsAsync();
			}
			catch (DryRunComplete) { /* counted, rolled back */ }
			if (!dryRun && result.Imported > 0)
				await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforceOpeningBalancesImported, "import", new { result.Imported, result.Skipped, Errors = result.Errors.Count });
			return result;

			Task<bool> ImportRowsAsync() => WriteAsync(ctx.DepartmentId, async after =>
			{
				// What an earlier import already posted: read by the rows' import keys, not one ledger read per member. The keys go in chunks
				// (each one is a parameter of the IN list, and SQL Server takes at most 2,100 per command), each chunk paged.
				var posted = new HashSet<(string UserId, string BankId, string SourceRef)>();
				var refs = rows.Select(r => r.SourceRef).Distinct(StringComparer.Ordinal).ToArray();
				const int page = 5000;
				foreach (var chunk in refs.Chunk(ImportRefChunk))
				{
					for (var skip = 0; ; skip += page)
					{
						var entries = await _rows.ListAsync<WorkforceAccrualEntry>(ctx.DepartmentId, new { SourceRef = chunk }, skip, page);
						foreach (var e in entries) posted.Add((e.UserId?.ToLowerInvariant(), e.BankId?.ToLowerInvariant(), e.SourceRef));
						if (entries.Count < page) break;
					}
				}
				foreach (var row in rows)
				{
					if (posted.Contains((row.UserId.ToLowerInvariant(), row.BankId.ToLowerInvariant(), row.SourceRef))) { result.Skipped++; continue; }
					if (!dryRun) await _rows.InsertAsync(row);
					result.Imported++;
				}
				if (dryRun) throw new DryRunComplete();
				return true;
			});
		}

		/// <summary>
		/// A first line is a header only when nothing in it reads as data: no known member key, no bank code and no digit in the hours column.
		/// Any other first line with bad hours is reported like every other row (a file without a header never loses its first member silently).
		/// </summary>
		public static bool IsBalanceImportHeader(IReadOnlyList<string> cells, IReadOnlyDictionary<string, HashSet<string>> memberKeys, IEnumerable<WorkforceAccrualBank> banks) =>
			cells != null && cells.Count >= 3 && !(memberKeys?.ContainsKey(cells[0] ?? string.Empty) ?? false)
			&& !(banks ?? Enumerable.Empty<WorkforceAccrualBank>()).Any(b => string.Equals(b.Code, cells[1], StringComparison.OrdinalIgnoreCase))
			&& !(cells[2] ?? string.Empty).Any(char.IsDigit);

		/// <summary>
		/// Comp hours the member's other submitted or approved cards will bank when they lock: the room they take is gone, whichever locks
		/// first. (An open card is priced again before it is submitted or approved.)
		/// </summary>
		private async Task<decimal> PendingCompAsync(WorkforceTimecard card, WorkforceAccrualBank bank, decimal? multiplier) =>
			(await _rows.ListAsync<WorkforceTimecard>(card.DepartmentId, new { UserId = card.UserId }, 0, 200, true))
				.Where(c => !Same(c.Id, card.Id) && (c.State == (int)TimecardStates.Submitted || c.State == (int)TimecardStates.Approved))
				.SelectMany(c => Decode<List<PayLine>>(c.PayLinesJson) ?? new List<PayLine>())
				.Where(l => l.Kind == (int)PayLineKinds.Comp && l.Hours > 0 && Same(l.CompBankId ?? bank.Id, bank.Id))
				.Sum(l => l.Hours * (l.CompMultiplier ?? multiplier ?? 1.5m));

		/// <summary>Rolls a dry-run import's transaction back after counting.</summary>
		private sealed class DryRunComplete : Exception { }

		/// <summary>
		/// Posts a locked card to the leave ledger (in the lock transaction): comp time earned (×the rule's multiplier, as priced), leave used from
		/// the bank of the leave code or the time-off type, and per-hour / per-period accruals (when leave banks are on). Keyed by the lock so
		/// a reopen and re-lock posts again after the reversal.
		/// </summary>
		/// <summary>Posts a locked card's comp time, leave use and accruals. Returns the entries posted per bank (for AccrualPosted).</summary>
		private async Task<Dictionary<string, int>> PostTimecardLedgerAsync(Book book, WorkforceTimecard card, string lockKey, string actorUserId)
		{
			var posted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var departmentId = book.DepartmentId;
			var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
			var ledger = await LedgerAsync(departmentId, card.UserId);
			var banks = book.Setup.Banks.Where(b => !b.IsArchived).ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
			// The cap applies to the balance on the date the entries take effect (the period's end): an entry dated later (a payout, an
			// adjustment, a later period locked first) is not part of it yet.
			decimal BalanceOf(string bankId) => AccrualCalculator.Balance(ledger.Where(e => Same(e.BankId, bankId) && e.EffectiveOn.Date <= card.PeriodEnd.Date));
			async Task Post(WorkforceAccrualBank bank, AccrualEntryKinds kind, decimal hours, string sourceRef)
			{
				hours = AccrualCalculator.Round(hours);
				if (bank == null || hours == 0m || ledger.Any(e => Same(e.BankId, bank.Id) && string.Equals(e.SourceRef, sourceRef, StringComparison.Ordinal))) return;
				var entry = new WorkforceAccrualEntry
				{
					Id = NewId(), DepartmentId = departmentId, CreatedOn = Now, CreatedBy = actorUserId ?? SystemUserId, BankId = bank.Id, UserId = card.UserId, Kind = (int)kind,
					Hours = hours, EffectiveOn = card.PeriodEnd.Date, SourceKind = (int)AccrualSourceKinds.Timecard, SourceRef = sourceRef
				};
				await _rows.InsertAsync(entry);
				ledger.Add(entry);
				posted[bank.Id] = posted.TryGetValue(bank.Id, out var count) ? count + 1 : 1;
			}

			// Comp time earned as approved: the bank and multiplier the card was priced with ride on its comp lines, so a rule change between
			// approval and lock never re-rates it. Lines priced before they carried them fall back to the card's rule set as it is now.
			var compLines = lines.Where(l => l.Kind == (int)PayLineKinds.Comp && l.Hours > 0).ToList();
			if (compLines.Count > 0)
			{
				var ruleSet = book.Setup.RuleSets.FirstOrDefault(r => Same(r.Id, card.RuleSetId));
				var compRule = PayRuleJson.Parse(ruleSet?.RulesJson).FirstOrDefault(r => r.Enabled && r.Kind == (int)PayRuleKinds.CompTime);
				foreach (var group in compLines.GroupBy(l => l.CompBankId ?? compRule?.BankId ?? string.Empty, StringComparer.OrdinalIgnoreCase))
				{
					if (!banks.TryGetValue(group.Key, out var compBank)) continue;
					var credit = group.Sum(l => l.Hours * (l.CompMultiplier ?? compRule?.Multiplier ?? 1.5m));
					// The cap was applied when the card was priced (what did not fit stayed overtime). Cutting the credit again here would lose
					// hours that already left the overtime: they would be neither paid nor banked.
					await Post(compBank, AccrualEntryKinds.CompEarned, credit, $"comp:{card.Id}:{lockKey}");
				}
			}

			var leave = lines.Where(l => l.Kind == (int)PayLineKinds.Leave && l.Hours > 0).ToList();
			if (leave.Count > 0)
			{
				var codes = book.Setup.CodesById;
				var entries = (await _rows.ListAsync<WorkforceTimeEntry>(departmentId, new { TimecardId = card.Id }, 0, 5000)).ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
				Dictionary<int, int> typeOfRequest = null;
				foreach (var group in leave.GroupBy(l => (l.EntryId ?? string.Empty, l.PayCodeId ?? string.Empty)))
				{
					codes.TryGetValue(group.Key.Item2, out var code);
					var bankId = code?.AccrualBankId;
					if (string.IsNullOrWhiteSpace(bankId) && entries.TryGetValue(group.Key.Item1, out var entry) && entry.Source == (int)TimeEntrySources.TimeOff && entry.SourceRef != null)
					{
						var parts = entry.SourceRef.Split(':');
						if (parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var requestId))
						{
							typeOfRequest ??= (await TimeOffAsync(book, new PayPeriod(card.PeriodStart, card.PeriodEnd))).GroupBy(r => r.TimeOffRequestId).ToDictionary(g => g.Key, g => g.First().TimeOffTypeId);
							if (typeOfRequest.TryGetValue(requestId, out var typeId) && book.TimeOffTypes.TryGetValue(typeId, out var type)) bankId = type.AccrualBankId;
						}
					}
					if (!string.IsNullOrWhiteSpace(bankId) && banks.TryGetValue(bankId, out var bank))
						await Post(bank, AccrualEntryKinds.Usage, -group.Sum(l => l.Hours), $"use:{card.Id}:{lockKey}:{group.Key.Item1}");
				}
			}

			if (!book.Accruals) return posted;
			var worked = lines.Where(l => l.Counted).Sum(l => l.Hours);
			var pay = book.PayOf(card.UserId);
			var roles = book.RolesOf(card.UserId);
			foreach (var bank in banks.Values.OrderBy(b => b.SortOrder))
				foreach (var rule in AccrualCalculator.Effective(book.Setup.AccrualRules, bank.Id, roles, pay?.ServiceStartDate, card.PeriodEnd))
				{
					var earned = AccrualCalculator.ForTimecard(rule, worked);
					if (earned > 0) await Post(bank, AccrualEntryKinds.Accrual, AccrualCalculator.Capped(bank, BalanceOf(bank.Id), earned), $"acc:{card.Id}:{lockKey}:{rule.Id}");
				}
			return posted;
		}

		/// <summary>
		/// AccrualPosted (trigger 357, §12.2 F10): one workflow event per bank that received entries, after the transaction commits. Ids and a
		/// count only: the hours and the balance stay out of the payload. Unlicensed departments raise nothing (<see cref="Publish"/>).
		/// </summary>
		private void PublishAccrualPosted(WorkforceProAccess access, int departmentId, string userId, string timecardId, string actorUserId,
			IReadOnlyDictionary<string, int> posted, List<Func<Task>> after)
		{
			if (posted == null || posted.Count == 0 || after == null) return;
			foreach (var (bankId, count) in posted.Where(p => p.Value > 0).OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => (p.Key, p.Value)).ToList())
				after.Add(async () => Publish(access, new TimecardWorkflowEvent
				{
					DepartmentId = departmentId, Change = TimecardWorkflowChanges.AccrualPosted, TimecardId = timecardId, UserId = userId, ActorUserId = actorUserId,
					AccrualBankId = bankId, PostedEntries = count, GroupId = await GroupIdOfAsync(departmentId, userId), OccurredOn = Now
				}));
		}

		/// <summary>Reverses what a card posted to the ledger (reopen): one reversal per posted entry not already reversed.</summary>
		private async Task ReverseTimecardLedgerAsync(WorkforceTimecard card, string actorUserId)
		{
			var ledger = await LedgerAsync(card.DepartmentId, card.UserId);
			var prefixes = new[] { $"acc:{card.Id}:", $"comp:{card.Id}:", $"use:{card.Id}:" };
			var reversed = new HashSet<string>(ledger.Where(e => !string.IsNullOrWhiteSpace(e.ReversesEntryId)).Select(e => e.ReversesEntryId), StringComparer.OrdinalIgnoreCase);
			foreach (var posted in ledger.Where(e => e.SourceRef != null && prefixes.Any(p => e.SourceRef.StartsWith(p, StringComparison.Ordinal)) && !reversed.Contains(e.Id)).ToList())
				await _rows.InsertAsync(new WorkforceAccrualEntry
				{
					Id = NewId(), DepartmentId = card.DepartmentId, CreatedOn = Now, CreatedBy = actorUserId, BankId = posted.BankId, UserId = posted.UserId, Kind = (int)AccrualEntryKinds.Reversal,
					Hours = -posted.Hours, EffectiveOn = posted.EffectiveOn, SourceKind = (int)AccrualSourceKinds.Timecard, SourceRef = $"rev:{posted.Id}", ReversesEntryId = posted.Id
				});
		}

		// ---------------------------------------------------------------- time clock

		public async Task<WorkforcePunchStatus> GetPunchStatusAsync(WorkforcePayActor actor) => await PunchStatusAsync(await ReadGateAsync(actor), null);

		/// <summary>The clock status of <paramref name="userId"/> (null: the acting member); the caller has already authorized the read.</summary>
		private async Task<WorkforcePunchStatus> PunchStatusAsync(Ctx ctx, string userId, int? checkedMode = null)
		{
			var subject = string.IsNullOrWhiteSpace(userId) ? ctx.UserId : userId;
			var status = new WorkforcePunchStatus { Enabled = ctx.TimeClock && ctx.Licensed && (Same(subject, ctx.UserId) ? ctx.Seated : ctx.Access.HoldsSeat(subject)) };
			if (!ctx.TimeClock) return status;
			var today = TodayLocal(ctx.Department);
			var punches = await _rows.EffectivePunchesAsync(ctx.DepartmentId, subject, today.DepartmentLocalToUtc(ctx.Department),
				today.AddDays(1).DepartmentLocalToUtc(ctx.Department));
			foreach (var punch in punches) punch.Content = null;
			var last = (await _rows.EffectivePunchesAsync(ctx.DepartmentId, subject, null, null, single: true, newestFirst: true)).FirstOrDefault();
			if (last != null) last.Content = null;
			status.LastPunch = last;
			status.LastPunchLocal = last?.PunchedOn.TimeConverter(ctx.Department);
			status.ClockedIn = last?.Kind == (int)TimePunchKinds.In;
			status.Today = punches.Where(p => p.PunchedOn.TimeConverter(ctx.Department).Date == today).ToList();
			status.GeofenceMode = checkedMode ?? (await ClockRuleSetAsync(ctx, subject))?.GeofenceMode ?? (int)TimeClockGeofenceModes.Off;
			status.LastPunchOutsideGeofence = last?.GeofenceResult == (int)PunchGeofenceResults.Outside;
			return status;
		}

		public async Task<WorkforcePunchStatus> PunchAsync(WorkforcePayActor actor, WorkforcePunchInput input)
		{
			if (input == null || !Enum.IsDefined(typeof(TimePunchKinds), input.Kind)) throw Fail(400, "InvalidInput");
			if (input.Latitude < -90 || input.Latitude > 90 || input.Longitude < -180 || input.Longitude > 180 || input.AccuracyMeters < 0) throw Fail(400, "InvalidInput");
			if (input.Void && string.IsNullOrWhiteSpace(input.ReplacesPunchId)) throw Fail(400, "InvalidInput");
			var ctx = await WriteGateAsync(actor);
			RequireSeat(ctx);
			if (!ctx.TimeClock) throw Fail(404, "TimeClockUnavailable");
			var subject = string.IsNullOrWhiteSpace(input.UserId) ? ctx.UserId : input.UserId;
			var correction = !Same(subject, ctx.UserId) || input.PunchedOnLocal.HasValue || !string.IsNullOrWhiteSpace(input.ReplacesPunchId) || input.Void;
			string reason = null;
			if (correction)
			{
				// Corrections are a supervisor's: approvers in scope and pay setup managers, never on their own punches unless a department admin.
				if (Same(subject, ctx.UserId) && !ctx.IsAdmin) throw Fail(403, "PermissionRequired");
				if (!ctx.HoldsManagePay && !await CanApproveForAsync(ctx, subject)) throw Fail(403, "PermissionRequired");
				reason = Text(input.Reason, MaxText, true);
			}
			if (!ctx.Access.HoldsSeat(subject)) throw Fail(409, "SeatRequired");
			var punchedOn = input.PunchedOnLocal?.DepartmentLocalToUtc(ctx.Department) ?? Now;
			if (punchedOn > Now.AddMinutes(5)) throw Fail(400, "PunchInFuture");
			var source = correction ? (int)TimePunchSources.Supervisor
				: Enum.IsDefined(typeof(TimePunchSources), input.Source) && input.Source != (int)TimePunchSources.Supervisor && input.Source != (int)TimePunchSources.Kiosk
					? input.Source : (int)TimePunchSources.Web;
			// The member's own punch: a kiosk code places it at that station; otherwise the rule set's location check decides (Require refuses a
			// punch outside every station or without a position). A supervisor's correction is neither.
			// Resolve policy once, before writing. A failed lookup must never look like Off or report a committed punch as failed.
			var ruleSet = await ClockRuleSetAsync(ctx, subject);
			(PunchGeofenceResults? Result, decimal? Distance, string KioskId)? place = null;
			if (!correction)
			{
				place = await PlaceOfPunchAsync(ctx, ruleSet, input);
				if (place.Value.KioskId != null) source = (int)TimePunchSources.Kiosk;
			}
			var punchId = await WriteAsync(ctx.DepartmentId, async after =>
			{
				WorkforceTimePunch target = null;
				if (!string.IsNullOrWhiteSpace(input.ReplacesPunchId))
				{
					target = await _rows.GetAsync<WorkforceTimePunch>(ctx.DepartmentId, input.ReplacesPunchId);
					if (target == null || !Same(target.UserId, subject)) throw Fail(404, "PunchNotFound");
					if (target.IsVoid || await _rows.CountAsync<WorkforceTimePunch>(ctx.DepartmentId, new { ReplacesPunchId = target.Id }) > 0) throw Fail(409, "PunchAlreadyCorrected");
				}
				else if (!correction)
				{
					var last = (await _rows.EffectivePunchesAsync(ctx.DepartmentId, subject, null, null, single: true, newestFirst: true)).FirstOrDefault();
					if (input.Kind == (int)TimePunchKinds.In && last?.Kind == (int)TimePunchKinds.In) throw Fail(409, "AlreadyClockedIn");
					if (input.Kind == (int)TimePunchKinds.Out && last?.Kind != (int)TimePunchKinds.In) throw Fail(409, "NotClockedIn");
				}
				var row = new WorkforceTimePunch
				{
					Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = Now, CreatedBy = ctx.UserId, UserId = subject,
					Kind = input.Void ? target.Kind : input.Kind, PunchedOn = input.Void ? target.PunchedOn : punchedOn, Source = source,
					Latitude = input.Latitude, Longitude = input.Longitude, AccuracyMeters = input.AccuracyMeters, ReplacesPunchId = target?.Id, IsVoid = input.Void,
					GeofenceResult = place?.Result is PunchGeofenceResults result ? (int)result : null, DistanceMeters = place?.Distance, KioskId = place?.KioskId,
					Content = reason == null ? null : Encode(new NoteContent { Note = reason })
				};
				await SealAsync(ctx.Actor, row);
				await _rows.InsertAsync(row);
				return row.Id;
			});
			if (correction)
				await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforceTimePunchCorrected, punchId,
					new { UserId = subject, Kind = ((TimePunchKinds)input.Kind).ToString(), input.ReplacesPunchId, input.Void, PunchedOn = punchedOn });
			// The punched member's status (a supervisor's correction answers with the corrected member's clock, not the supervisor's).
			return await PunchStatusAsync(ctx, subject, ruleSet?.GeofenceMode ?? (int)TimeClockGeofenceModes.Off);
		}

		public async Task<List<WorkforceTimePunch>> GetPunchesAsync(WorkforcePayActor actor, string userId, DateTime fromLocal, DateTime toLocal)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.TimeClock) throw Fail(404, "TimeClockUnavailable");
			var subject = string.IsNullOrWhiteSpace(userId) ? ctx.UserId : userId;
			if (!Same(subject, ctx.UserId) && !ctx.HoldsManagePay && !await CanApproveForAsync(ctx, subject)) throw Fail(403, "PermissionRequired");
			if (toLocal < fromLocal || (toLocal - fromLocal).TotalDays > 62) throw Fail(400, "InvalidRange");
			// Bound the SQL read by UTC days covering every possible local offset. The exact inclusive
			// wall-clock filter below retains both occurrences of an ambiguous fall-back hour.
			var from = fromLocal.Date == DateTime.MinValue ? DateTime.MinValue : fromLocal.Date.AddDays(-1);
			var until = toLocal.Date >= DateTime.MaxValue.Date.AddDays(-1) ? DateTime.MaxValue : toLocal.Date.AddDays(2);
			const int pageSize = 1000;
			var history = new List<WorkforceTimePunch>();
			for (var skip = 0; ; skip += pageSize)
			{
				var page = await _rows.ListInRangeAsync<WorkforceTimePunch>(ctx.DepartmentId, new { UserId = subject },
					nameof(WorkforceTimePunch.PunchedOn), from, until, skip, pageSize);
				history.AddRange(page);
				if (page.Count < pageSize) break;
			}
			var rows = history
				.Where(p => { var local = p.PunchedOn.TimeConverter(ctx.Department); return local >= fromLocal && local <= toLocal; })
				.OrderBy(p => p.PunchedOn).ThenBy(p => p.CreatedOn).ToList();
			await RevealAsync(ctx.Actor, rows);
			return rows;
		}
	}
}
