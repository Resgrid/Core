using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	public sealed partial class WorkforcePayService
	{
		/// <summary>The sweep rebuilds an open card at most this often (members and supervisors refresh on demand).</summary>
		private static readonly TimeSpan SweepRefreshAfter = TimeSpan.FromHours(1);

		// ---------------------------------------------------------------- payroll export

		private sealed class ExportData
		{
			public List<PayrollExportRow> Rows { get; } = new List<PayrollExportRow>();
			public List<WorkforceTimecard> Cards { get; } = new List<WorkforceTimecard>();
			public List<string> Warnings { get; } = new List<string>();
			public int NotLocked { get; set; }
			public int AlreadyExported { get; set; }
			public bool AmountsResolved { get; set; } = true;
		}

		/// <summary>The preview warning of a layout that still has an amount column (saved before amounts left the export): the column is written
		/// empty, because the payroll system calculates amounts from the hours, units and rates.</summary>
		public const string AmountColumnEmptyWarning = "amount_column_empty";

		/// <summary>The preview warning of lines that carry only an amount (no hours or units): export files carry hours, units and rates, never
		/// an amount, so those lines are not in the file and are entered in the payroll system.</summary>
		public const string AmountOnlyLinesWarning = "amount_only_lines";

		/// <summary>The preview warning of a layout whose rate cell takes lines at different rates (one row per member, or a rate column across
		/// several pay codes): that cell is written blank, so the rates are checked in the payroll system. Other groupings keep each rate apart.</summary>
		public const string RatesMergedWarning = "rates_merged";

		/// <summary>Download and history need Lock and export payroll and the payroll export flag; a licensed department also needs the actor's seat
		/// (after a lapse the batches stay downloadable, read-only).</summary>
		private static void RequireExportRead(Ctx ctx)
		{
			if (!ctx.HoldsExport) throw Fail(403, "PermissionRequired");
			if (!ctx.PayrollExport) throw Fail(404, "PayrollExportUnavailable");
			if (ctx.Licensed && !ctx.Seated) throw Fail(403, "SeatRequired");
		}

		private async Task<(WorkforcePayrollExportProfile Profile, WorkforcePayCalendar Calendar, PayPeriod Period)> ExportTargetAsync(Ctx ctx, string profileId, string payCalendarId, DateTime periodDate)
		{
			var profile = string.IsNullOrWhiteSpace(profileId) ? null : await _rows.GetAsync<WorkforcePayrollExportProfile>(ctx.DepartmentId, profileId);
			if (profile == null || profile.IsArchived) throw Fail(404, "ExportProfileNotFound");
			var setup = await SetupAsync(ctx.DepartmentId);
			var calendar = (string.IsNullOrWhiteSpace(payCalendarId) ? null : setup.Calendars.FirstOrDefault(c => Same(c.Id, payCalendarId))) ?? setup.DefaultCalendar;
			if (calendar == null) throw Fail(404, "CalendarNotFound");
			return (profile, calendar, PayPeriodCalculator.For(calendar, periodDate.Date));
		}

		/// <summary>
		/// The rows of a period's locked (and already exported) cards: the payroll employee id and (with Include rates) the line rates through the
		/// workload lane (purpose payroll-export, §12.5), names and e-mail from the profiles, the payroll code from the layout's map, then the pay
		/// code's own payroll code. Rows carry hours, units and rates, never an amount: the payroll system calculates pay. The cards returned carry
		/// revealed Content: never write them back.
		/// </summary>
		private async Task<ExportData> ExportRowsAsync(Ctx ctx, WorkforcePayrollExportProfile profile, WorkforcePayCalendar calendar, PayPeriod period)
		{
			var data = new ExportData();
			// Every page: a period with more cards than one page would otherwise export (and mark exported) only the first.
			var all = await ListEveryPageAsync<WorkforceTimecard>(ctx.DepartmentId, new { PayCalendarId = calendar.Id, PeriodStart = period.Start });
			data.Cards.AddRange(all.Where(c => c.State == (int)TimecardStates.Locked || c.State == (int)TimecardStates.Exported));
			data.NotLocked = all.Count(c => c.State < (int)TimecardStates.Locked);
			data.AlreadyExported = data.Cards.Count(c => c.State == (int)TimecardStates.Exported);
			if (data.NotLocked > 0) data.Warnings.Add("cards_not_locked");
			if (data.AlreadyExported > 0) data.Warnings.Add("cards_already_exported");
			if (data.Cards.Count == 0) return data;

			var codes = (await SetupAsync(ctx.DepartmentId)).CodesById;
			var map = Decode<Dictionary<string, string>>(profile.PayCodeMapJson) ?? new Dictionary<string, string>();
			var map2 = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
			var userIds = new HashSet<string>(data.Cards.Select(c => c.UserId), StringComparer.OrdinalIgnoreCase);
			var payMembers = (await ListEveryPageAsync<WorkforcePayMember>(ctx.DepartmentId, null)).Where(m => userIds.Contains(m.UserId)).ToList();
			if (!await RevealForWorkloadAsync(ctx.DepartmentId, payMembers, default, WorkforcePayTables.ExportWorkloadPurpose)) data.Warnings.Add("employee_ids_withheld");
			var pays = payMembers.GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			if (profile.IncludeAmounts)
			{
				data.AmountsResolved = await RevealForWorkloadAsync(ctx.DepartmentId, data.Cards.Where(c => !string.IsNullOrEmpty(c.Content)).ToList(), default, WorkforcePayTables.ExportWorkloadPurpose);
				if (!data.AmountsResolved) data.Warnings.Add("amounts_withheld");
			}
			if (PayrollExportFormatter.HasAmountColumn(PayrollExportLayout.From(profile))) data.Warnings.Add(AmountColumnEmptyWarning);
			var profiles = (await _profiles.GetAllProfilesForDepartmentAsync(ctx.DepartmentId)) ?? new Dictionary<string, UserProfile>();
			var groups = await GroupsByUserAsync(ctx.DepartmentId);
			var missingIds = 0;
			var amountOnly = 0;
			foreach (var card in data.Cards)
			{
				pays.TryGetValue(card.UserId, out var pay);
				profiles.TryGetValue(card.UserId, out var person);
				var employeeId = pay == null || WorkforceProtectionSeamHelpers.Unavailable(pay.Content) ? null : Decode<WorkforcePayMemberContent>(pay.Content)?.ExternalEmployeeId;
				if (string.IsNullOrWhiteSpace(employeeId)) missingIds++;
				var money = profile.IncludeAmounts && !WorkforceProtectionSeamHelpers.Unavailable(card.Content) ? Decode<TimecardContent>(card.Content) : null;
				var priced = money?.Lines?.ToDictionary(l => l.Index) ?? new Dictionary<int, TimecardLineMoney>();
				var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
				for (var index = 0; index < lines.Count; index++)
				{
					var line = lines[index];
					priced.TryGetValue(index, out var lineMoney);
					codes.TryGetValue(line.PayCodeId ?? string.Empty, out var code);
					// A line with no hours or units (an amount-only adjustment, the only zero-quantity line the engine writes) has nothing the file
					// carries: payroll enters its amount. Whatever its pay code: a fixed amount is priced before the code's paid flag is read, so an
					// adjustment on an unpaid code carries its amount too, and the operator is told either way.
					if (line.Hours == 0 && (line.Units ?? 0m) == 0)
					{
						amountOnly++;
						continue;
					}
					// The profile's map is keyed by the Resgrid pay code (or its id); then the code's own payroll code; then the code itself.
					var payrollCode = code != null && (map2.TryGetValue(code.Id, out var mapped) || map2.TryGetValue(code.Code ?? string.Empty, out mapped)) && !string.IsNullOrWhiteSpace(mapped) ? mapped
						: !string.IsNullOrWhiteSpace(code?.ExternalCode) ? code.ExternalCode : code?.Code ?? line.PayCodeId;
					data.Rows.Add(new PayrollExportRow
					{
						EmployeeId = employeeId, FirstName = person?.FirstName, LastName = person?.LastName, Email = person?.MembershipEmail, CostCenter = pay?.CostCenter,
						Group = groups.TryGetValue(card.UserId, out var group) ? group.Name : null, TimecardId = card.Id, PeriodStart = card.PeriodStart, PeriodEnd = card.PeriodEnd,
						WorkDate = line.Date, PayCode = payrollCode, PayCodeName = code?.Name, Hours = line.Hours, Units = line.Units,
						Rate = profile.IncludeAmounts ? lineMoney?.Rate : null
					});
				}
			}
			if (missingIds > 0) data.Warnings.Add("employee_ids_missing");
			if (amountOnly > 0) data.Warnings.Add(AmountOnlyLinesWarning);
			// A layout whose hours columns each pick pay codes (regular, overtime ...) drops the hours of any other code: say so before the batch.
			var layout = PayrollExportLayout.From(profile);
			if (PayrollExportFormatter.UncoveredPayCodes(layout, data.Rows).Count > 0) data.Warnings.Add("pay_codes_not_in_layout");
			// A rate cell that takes lines at different rates is written blank (per member rows): say so before the batch.
			if (PayrollExportFormatter.MergesRates(layout, data.Rows)) data.Warnings.Add(RatesMergedWarning);
			return data;
		}

		public async Task<List<WorkforcePayrollExportBatch>> GetExportBatchesAsync(WorkforcePayActor actor, string payCalendarId = null)
		{
			var ctx = await ReadGateAsync(actor);
			RequireExportRead(ctx);
			var batches = await _rows.ListAsync<WorkforcePayrollExportBatch>(ctx.DepartmentId, string.IsNullOrWhiteSpace(payCalendarId) ? null : new { PayCalendarId = payCalendarId }, 0, 200, true);
			foreach (var batch in batches) batch.Content = null;
			return batches;
		}

		public async Task<WorkforcePayrollExportPreview> PreviewExportAsync(WorkforcePayActor actor, string profileId, string payCalendarId, DateTime periodDate)
		{
			var ctx = await ReadGateAsync(actor);
			RequireExportRead(ctx);
			var (profile, calendar, period) = await ExportTargetAsync(ctx, profileId, payCalendarId, periodDate);
			var data = await ExportRowsAsync(ctx, profile, calendar, period);
			var layout = PayrollExportLayout.From(profile);
			var grouped = PayrollExportFormatter.Group(data.Rows, layout);
			// A workbook previews as the same columns in CSV (the sample is text).
			var sampleLayout = layout.Format == PayrollExportFormats.Xlsx ? PayrollExportLayout.From(profile, PayrollExportFormats.Csv) : layout;
			var text = data.Rows.Count == 0 ? string.Empty : PayrollExportFormatter.Render(sampleLayout, data.Rows);
			var sample = string.Join("\r\n", text.Split(new[] { "\r\n" }, StringSplitOptions.None).Take(layout.Format == PayrollExportFormats.Json ? 60 : 21));
			foreach (var card in data.Cards) card.Content = null;
			return new WorkforcePayrollExportPreview
			{
				Profile = profile, PeriodStart = period.Start, PeriodEnd = period.End, TimecardCount = data.Cards.Count,
				MemberCount = data.Cards.Select(c => c.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count(), LineCount = grouped.Count, TotalHours = grouped.Sum(r => r.Hours),
				NotLockedCount = data.NotLocked, AlreadyExportedCount = data.AlreadyExported, Warnings = data.Warnings, FileName = FileNameFor(profile, period), SampleText = sample
			};
		}

		private string FileNameFor(WorkforcePayrollExportProfile profile, PayPeriod period) =>
			$"payroll-{period.Start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{period.End.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}-{Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}.{PayrollExportFormatter.Extension((PayrollExportFormats)profile.Format)}";

		public async Task<WorkforcePayrollExportBatch> CreateExportBatchAsync(WorkforcePayActor actor, string profileId, string payCalendarId, DateTime periodDate)
		{
			var ctx = await WriteGateAsync(actor);
			RequireExport(ctx);
			var (profile, calendar, period) = await ExportTargetAsync(ctx, profileId, payCalendarId, periodDate);
			var batch = await WriteAsync(ctx.DepartmentId, async after =>
			{
				var data = await ExportRowsAsync(ctx, profile, calendar, period);
				if (data.Cards.Count == 0) throw Fail(409, "NothingToExport");
				if (profile.IncludeAmounts && !data.AmountsResolved) throw Fail(403, "ProtectedDataRequired");
				var layout = PayrollExportLayout.From(profile);
				var grouped = PayrollExportFormatter.Group(data.Rows, layout);
				var file = PayrollExportFormatter.RenderFile(layout, data.Rows);
				var previous = (await _rows.ListAsync<WorkforcePayrollExportBatch>(ctx.DepartmentId, new { PayCalendarId = calendar.Id, PeriodStart = period.Start }, 0, 50, true)).FirstOrDefault();
				var row = new WorkforcePayrollExportBatch
				{
					Id = NewId(), DepartmentId = ctx.DepartmentId, CreatedOn = Now, CreatedBy = ctx.UserId, ProfileId = profile.Id, ProfileVersion = profile.Version, ProfileName = profile.Name,
					PayCalendarId = calendar.Id, PeriodStart = period.Start, PeriodEnd = period.End, TimecardCount = data.Cards.Count,
					MemberCount = data.Cards.Select(c => c.UserId).Distinct(StringComparer.OrdinalIgnoreCase).Count(), LineCount = grouped.Count, TotalHours = grouped.Sum(r => r.Hours),
					Checksum = PayrollExportFormatter.Checksum(file), FileName = FileNameFor(profile, period), ContentType = PayrollExportFormatter.ContentType(layout.Format),
					SupersedesBatchId = previous?.Id, Content = PayrollExportFormatter.StoredContent(layout.Format, file)
				};
				await SealAsync(ctx.Actor, row, true);
				await _rows.InsertAsync(row);

				// The cards from the export read carry revealed money: mark fresh copies.
				foreach (var id in data.Cards.Select(c => c.Id).ToList())
				{
					var card = await _rows.GetAsync<WorkforceTimecard>(ctx.DepartmentId, id);
					if (card == null || card.State < (int)TimecardStates.Locked) continue;
					var from = card.State;
					var revision = card.Revision;
					card.State = (int)TimecardStates.Exported; card.ExportBatchId = row.Id; card.ExportedOn = Now;
					Stamp(card, ctx.UserId, revision);
					if (!await _rows.UpdateAsync(card, revision)) throw Fail(409, "Conflict");
					await EventAsync(ctx.Actor, card, TimecardEventKinds.Exported, ctx.UserId, from, (int)TimecardStates.Exported);
				}
				var exported = new TimecardWorkflowEvent
				{
					DepartmentId = ctx.DepartmentId, Change = TimecardWorkflowChanges.PayrollExported, ActorUserId = ctx.UserId, PayCalendarId = calendar.Id, PeriodStart = period.Start,
					PeriodEnd = period.End, TotalHours = row.TotalHours, ExportBatchId = row.Id, TimecardCount = row.TimecardCount, State = TimecardStates.Exported.ToString(), OccurredOn = Now
				};
				after.Add(() => { Publish(ctx.Access, exported); return Task.CompletedTask; });
				return row;
			});
			await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforcePayrollExported, batch.Id,
				new { batch.Id, batch.ProfileId, batch.ProfileVersion, batch.PayCalendarId, batch.PeriodStart, batch.PeriodEnd, batch.TimecardCount, batch.LineCount, batch.Checksum, batch.SupersedesBatchId });
			batch.Content = null;
			return batch;
		}

		public async Task<WorkforcePayrollExportFile> DownloadExportBatchAsync(WorkforcePayActor actor, string batchId)
		{
			var ctx = await ReadGateAsync(actor);
			RequireExportRead(ctx);
			var batch = string.IsNullOrWhiteSpace(batchId) ? null : await _rows.GetAsync<WorkforcePayrollExportBatch>(ctx.DepartmentId, batchId);
			if (batch == null || batch.DepartmentId != ctx.DepartmentId) throw Fail(404, "ExportBatchNotFound");
			if (!await RevealForWorkloadAsync(ctx.DepartmentId, new[] { batch }, default, WorkforcePayTables.ExportWorkloadPurpose) || batch.Content == null) throw Fail(403, "ProtectedDataRequired");
			// The checksum was taken when the batch was written: a file that no longer matches is refused, never handed to payroll.
			var bytes = BatchFileBytes(batch);
			// e-Sign S4: where the department runs an approval chain for payroll runs, the file goes to payroll only once that batch is approved.
			if (_approvalGate != null)
			{
				var gate = await _approvalGate.Value.CheckAsync(ctx.DepartmentId, SignatureSubjectKinds.PayrollRunApproval, batch.Id);
				if (!gate.Allows) throw Fail(409, gate.ChangedSinceApproval ? "PayrollApprovalChanged" : "PayrollApprovalRequired");
			}
			await AuditAsync(ctx.Actor, ctx.DepartmentId, AuditLogTypes.WorkforcePayrollExportDownloaded, batch.Id, new { batch.Id, batch.Checksum });
			return new WorkforcePayrollExportFile { BatchId = batch.Id, FileName = batch.FileName, ContentType = batch.ContentType, Content = bytes, Checksum = batch.Checksum };
		}

		/// <summary>A revealed batch's file bytes, checked against the checksum taken when it was written (409 ChecksumMismatch).</summary>
		private static byte[] BatchFileBytes(WorkforcePayrollExportBatch batch)
		{
			byte[] bytes;
			try { bytes = PayrollExportFormatter.FileBytes(batch.ContentType, batch.Content); }
			catch (FormatException) { throw Fail(409, "ChecksumMismatch"); }
			if (!string.Equals(PayrollExportFormatter.Checksum(bytes), batch.Checksum, StringComparison.OrdinalIgnoreCase)) throw Fail(409, "ChecksumMismatch");
			return bytes;
		}

		// ---------------------------------------------------------------- labor cost and overtime report

		private static readonly HashSet<string> GroupBys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "member", "group", "paycode", "costcenter" };

		public async Task<WorkforceLaborCostReport> GetLaborCostReportAsync(WorkforcePayActor actor, DateTime from, DateTime to, string groupBy)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.HoldsManagePay && !ctx.HoldsExport && !ctx.HoldsApprove) throw Fail(403, "PermissionRequired");
			from = from.Date; to = to.Date;
			if (to < from || (to - from).TotalDays > 400) throw Fail(400, "InvalidRange");
			groupBy = GroupBys.Contains(groupBy ?? string.Empty) ? groupBy.ToLowerInvariant() : "member";
			var report = new WorkforceLaborCostReport { From = from, To = to, GroupBy = groupBy };
			var wide = ctx.HoldsManagePay || ctx.HoldsExport || !ctx.ApproveLockedToGroup;
			var groups = await GroupsByUserAsync(ctx.DepartmentId);
			// Every card of the department is read (page by page) before the range and scope filters, so older history is never cut off by a page.
			var cards = (await ListEveryPageAsync<WorkforceTimecard>(ctx.DepartmentId, null, true))
				.Where(c => c.PeriodStart.Date <= to && c.PeriodEnd.Date >= from)
				.Where(c => wide || ctx.GroupId.HasValue && groups.TryGetValue(c.UserId, out var g) && g.Id == ctx.GroupId.Value).ToList();
			report.TimecardCount = cards.Count;
			// Estimated labor costs (hours × rate, never pay) read the cards' protected rates: they resolve under the reader's own grant (never the
			// costing workload lane), and a card that stays withheld leaves every estimate out (a total missing some members would read as the whole)
			// with CostsWithheld set.
			if (ctx.HoldsManagePay)
			{
				var withheld = await RevealAsync(ctx.Actor, cards.Where(c => !string.IsNullOrEmpty(c.Content)).ToList());
				report.CostsWithheld = withheld.Count > 0;
				report.CostsIncluded = !report.CostsWithheld;
			}
			var codes = (await SetupAsync(ctx.DepartmentId)).CodesById;
			var names = await NamesAsync(ctx.DepartmentId);
			var pays = (await ListEveryPageAsync<WorkforcePayMember>(ctx.DepartmentId, null)).GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
			var rows = new Dictionary<string, (WorkforceLaborCostRow Row, HashSet<string> Members)>(StringComparer.OrdinalIgnoreCase);
			var allMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			string currency = null;
			// Each card keeps the currency of the profile it was priced with: amounts in different currencies are never added into one figure.
			var moneyByCard = new Dictionary<string, TimecardContent>(StringComparer.OrdinalIgnoreCase);
			if (report.CostsIncluded)
			{
				foreach (var card in cards)
				{
					var content = Decode<TimecardContent>(card.Content);
					if (content != null) moneyByCard[card.Id] = content;
				}
				var currencies = moneyByCard.Values.Select(m => m.Money?.Currency).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
				if (currencies.Count > 1)
				{
					report.CostsIncluded = false;
					report.MixedCurrencies = true;
					moneyByCard.Clear();
				}
				else currency = currencies.FirstOrDefault();
			}

			foreach (var card in cards)
			{
				var money = moneyByCard.TryGetValue(card.Id, out var found) ? found : null;
				card.Content = null;
				var priced = money?.Lines?.ToDictionary(l => l.Index) ?? new Dictionary<int, TimecardLineMoney>();
				var lines = Decode<List<PayLine>>(card.PayLinesJson) ?? new List<PayLine>();
				for (var index = 0; index < lines.Count; index++)
				{
					var line = lines[index];
					if (line.Date.Date < from || line.Date.Date > to) continue;
					codes.TryGetValue(line.PayCodeId ?? string.Empty, out var code);
					var (key, label) = groupBy switch
					{
						"group" => groups.TryGetValue(card.UserId, out var g) ? (g.Id.ToString(CultureInfo.InvariantCulture), g.Name) : ("0", null),
						"paycode" => (line.PayCodeId ?? "none", code == null ? line.PayCodeId : $"{code.Code} {code.Name}"),
						"costcenter" => (pays.TryGetValue(card.UserId, out var p) && !string.IsNullOrWhiteSpace(p.CostCenter) ? p.CostCenter : "none", pays.TryGetValue(card.UserId, out var p2) ? p2.CostCenter : null),
						_ => (card.UserId, NameOf(names, card.UserId))
					};
					if (!rows.TryGetValue(key, out var bucket)) rows[key] = bucket = (new WorkforceLaborCostRow { Key = key, Label = label }, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
					bucket.Members.Add(card.UserId);
					allMembers.Add(card.UserId);
					AddLine(bucket.Row, line, priced.TryGetValue(index, out var lm) ? lm : null, report.CostsIncluded);
					AddLine(report.Totals, line, lm, report.CostsIncluded);
				}
			}
			foreach (var bucket in rows.Values) bucket.Row.Members = bucket.Members.Count;
			report.Totals.Members = allMembers.Count;
			report.Currency = currency ?? "USD";
			report.Rows = rows.Values.Select(b => b.Row).OrderByDescending(r => r.TotalHours).ThenBy(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList();
			return report;
		}

		/// <summary>Adds a line's hours by kind and, with costs, its estimated cost (hours × rate as the card priced it; never loaded with pay
		/// components or employer costs: those are not Workforce Pro's to calculate).</summary>
		private static void AddLine(WorkforceLaborCostRow row, PayLine line, TimecardLineMoney money, bool costs)
		{
			var kind = (PayLineKinds)line.Kind;
			switch (kind)
			{
				case PayLineKinds.Overtime: row.OvertimeHours += line.Hours; break;
				case PayLineKinds.DoubleTime: row.DoubleTimeHours += line.Hours; break;
				case PayLineKinds.Comp: row.CompEarnedHours += line.Hours; row.OvertimeHours += 0m; break;
				case PayLineKinds.Leave: row.LeaveHours += line.Hours; break;
				case PayLineKinds.Premium:
				case PayLineKinds.Flat: break;
				default:
					var category = (PayCodeCategories)line.Category;
					if (category == PayCodeCategories.Leave || category == PayCodeCategories.Holiday) row.LeaveHours += line.Hours;
					else if (category == PayCodeCategories.Regular) row.RegularHours += line.Hours;
					else row.OtherHours += line.Hours;
					break;
			}
			if (kind != PayLineKinds.Premium && kind != PayLineKinds.Flat) row.TotalHours += line.Hours;
			if (!costs) return;
			var amount = money?.Amount ?? 0m;
			row.EstimatedLaborCost = (row.EstimatedLaborCost ?? 0m) + amount;
			if (kind == PayLineKinds.Overtime || kind == PayLineKinds.DoubleTime || kind == PayLineKinds.Premium) row.EstimatedPremiumCost = (row.EstimatedPremiumCost ?? 0m) + amount;
			else row.EstimatedPremiumCost ??= 0m;
		}

		// ---------------------------------------------------------------- sweep (worker 103 phase)

		public async Task<WorkforcePaySweepResult> SweepAsync(int departmentId, DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var result = new WorkforcePaySweepResult();
			var access = await WorkforceProAsync(departmentId);
			if (!access.Licensed || !await FlagAsync(FeatureFlagKeys.WorkforceTimecards, departmentId)) return result;
			var setup = await SetupAsync(departmentId);
			if (!IsConfigured(setup)) return result;
			var book = await BookAsync(departmentId, access, null, setup);
			var today = utcNow.TimeConverter(book.Department).Date;
			var members = (await ActiveMembersAsync(departmentId)).Where(m => access.HoldsSeat(m.UserId)).Select(m => m.UserId).ToList();
			// Approval chain decisions the cards could not take yet, and submissions that did not reach the chain (§12.4 rule 5).
			try { result.ChainDecisionsApplied = await ReconcileChainsAsync(departmentId, cancellationToken); }
			catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested)) { Framework.Logging.LogException(ex); }

			foreach (var userId in members)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					var (calendar, period, _) = PeriodFor(book, userId, today);
					foreach (var (target, create) in new[] { (PayPeriodCalculator.Previous(calendar, period), false), (period, true) })
					{
						var card = await WriteAsync(departmentId, async after =>
						{
							var built = await EnsureCardAsync(book, userId, calendar, target, null, false, SweepRefreshAfter, create);
							if (built.Flagged) PublishFlagged(access, built.Card, SystemUserId, after);
							return built.Card;
						}, cancellationToken);
						if (card == null) continue;
						result.TimecardsRefreshed++;
						if ((Decode<List<PayFinding>>(card.FindingsJson) ?? new List<PayFinding>()).Any(f => f.Code == MissingPunch && !f.Overridden)) result.OpenPunchFindings++;
					}
				}
				catch (WorkforcePayException ex) when (ex.StatusCode == 503 || ex.StatusCode == 409)
				{
					Framework.Logging.LogError($"Workforce Pro pay sweep skipped a member of department {departmentId}: {ex.Code}");
				}

				if (!book.Accruals) continue;
				var (grants, expiries) = await WriteAsync(departmentId, async after =>
				{
					var posted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
					var counts = await GrantsAsync(book, userId, today, posted);
					PublishAccrualPosted(access, departmentId, userId, null, null, posted, after);
					return counts;
				}, cancellationToken);
				result.AccrualGrants += grants;
				result.YearEndEntries += expiries;
			}
			return result;
		}

		/// <summary>Monthly and annual grants and fiscal-year expiry for one member (idempotent by SourceRef; the unique ledger index backs it).</summary>
		private async Task<(int Grants, int Expiries)> GrantsAsync(Book book, string userId, DateTime today, Dictionary<string, int> posted = null)
		{
			var ledger = await LedgerAsync(book.DepartmentId, userId);
			var pay = book.PayOf(userId);
			var roles = book.RolesOf(userId);
			var grants = 0;
			var expiries = 0;
			foreach (var bank in book.Setup.Banks.Where(b => !b.IsArchived))
			{
				decimal Balance(DateTime? before = null) => AccrualCalculator.Balance(ledger.Where(e => Same(e.BankId, bank.Id) && (!before.HasValue || e.EffectiveOn.Date < before.Value)));
				async Task<bool> Post(AccrualEntryKinds kind, AccrualSourceKinds source, decimal hours, DateTime effectiveOn, string sourceRef)
				{
					if (ledger.Any(e => Same(e.BankId, bank.Id) && string.Equals(e.SourceRef, sourceRef, StringComparison.Ordinal))) return false;
					hours = AccrualCalculator.Round(hours);
					if (hours == 0m) return false;
					var entry = new WorkforceAccrualEntry
					{
						Id = NewId(), DepartmentId = book.DepartmentId, CreatedOn = Now, CreatedBy = SystemUserId, BankId = bank.Id, UserId = userId, Kind = (int)kind, Hours = hours,
						EffectiveOn = effectiveOn.Date, SourceKind = (int)source, SourceRef = sourceRef
					};
					await _rows.InsertAsync(entry);
					ledger.Add(entry);
					if (posted != null) posted[bank.Id] = posted.TryGetValue(bank.Id, out var count) ? count + 1 : 1;
					return true;
				}

				// Year end first, so a grant on the first day of the year is not expired with the old balance.
				if (bank.CarryoverMaxHours.HasValue)
				{
					var yearStart = AccrualCalculator.FiscalYearStart(bank, today);
					if (bank.CreatedOn.Date < yearStart)
					{
						var expiry = AccrualCalculator.YearEndExpiry(bank, Balance(yearStart));
						if (expiry > 0 && await Post(AccrualEntryKinds.Expiry, AccrualSourceKinds.YearEnd, -expiry, yearStart, $"ye:{bank.Id}:{yearStart.ToString("yyyy-MM", CultureInfo.InvariantCulture)}")) expiries++;
					}
				}

				foreach (var rule in AccrualCalculator.Effective(book.Setup.AccrualRules, bank.Id, roles, pay?.ServiceStartDate, today))
				{
					var key = AccrualCalculator.GrantKey(rule, bank, today);
					if (key == null) continue;
					var effectiveOn = rule.Method == (int)AccrualMethods.Annual ? AccrualCalculator.FiscalYearStart(bank, today) : new DateTime(today.Year, today.Month, 1);
					// The grant is dated on the period's start, so the cap reads the highest balance from that date through today (usage since then
					// does not make room the backdated grant would overflow on an earlier day). A future-dated credit (an opening balance, an
					// adjustment) is not yet in the bank and takes no part.
					// An already-posted grant (most hourly runs) and an uncapped bank (Capped ignores the balance) skip the ledger scan.
					var sourceRef = $"grant:{rule.Id}:{key}";
					if (ledger.Any(e => Same(e.BankId, bank.Id) && string.Equals(e.SourceRef, sourceRef, StringComparison.Ordinal))) continue;
					var peak = bank.MaxBalanceHours.HasValue ? AccrualCalculator.HighestBalanceBetween(ledger.Where(e => Same(e.BankId, bank.Id)), effectiveOn, today) : 0m;
					var earned = AccrualCalculator.Capped(bank, peak, rule.RateHours);
					if (await Post(AccrualEntryKinds.Accrual, AccrualSourceKinds.Grant, earned, effectiveOn, sourceRef)) grants++;
				}
			}
			return (grants, expiries);
		}
	}

	/// <summary>Sealed / redacted value test shared by the pay partials.</summary>
	internal static class WorkforceProtectionSeamHelpers
	{
		public static bool Unavailable(string value) => Resgrid.Services.Workforce.WorkforceProtectionSeam.IsUnavailable(value);
	}
}
