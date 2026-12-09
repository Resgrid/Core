using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM8 bids and seniority in a member's GDPR export ("bids_and_seniority.json"): their seniority entry (date and list number),
	/// each round they were placed in (the round's name, kind and status, their lane, place, state, picks made and the seniority snapshot the
	/// order used), their own rows of the pick ledger (picks, passes, skips with the reason, voids) and the seats they hold from position rounds.
	/// Rows are read from the Workforce Pro store with no add-on gate (the export covers what the department holds), and only rows of this
	/// department that are the member's: other bidders' places and picks are never read. Nothing here is private (dates, codes and the round's
	/// name only), so no protected read is needed. A read that fails is named in NotRead instead of failing the export. Empty when the member has
	/// no bid data.
	/// </summary>
	public class ShiftBidsGdprExportSection : IGdprExportSection
	{
		private const int Page = 5000;

		/// <summary>The most pages one section follows before it is named in NotRead instead of looping on a store that never runs out.</summary>
		private const int MaxPages = 1000;

		private readonly IWorkforceRowRepository _rows;

		public ShiftBidsGdprExportSection(IWorkforceRowRepository rows)
		{
			_rows = rows;
		}

		public string EntryName => "bids_and_seniority.json";

		public async Task<object> BuildAsync(string userId, int departmentId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return new List<object>();

			var notRead = new List<string>();
			// Every matching row, page after page (the store refuses a page over 5,000): a page that fails names the section in NotRead and keeps
			// the rows read before it, so a long ledger is never cut short without saying so.
			async Task<List<T>> ReadAsync<T>(string name, object filter) where T : WorkforceRow
			{
				var rows = new List<T>();
				try
				{
					for (var page = 0; page < MaxPages; page++)
					{
						var read = await _rows.ListAsync<T>(departmentId, filter, page * Page, Page) ?? new List<T>();
						rows.AddRange(read.Where(r => r != null && r.DepartmentId == departmentId));
						if (read.Count < Page)
							return rows;
					}
					throw new InvalidOperationException("The export read passed its page bound.");
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"GDPR export: bids and seniority {name} could not be read for department {departmentId}.");
					notRead.Add(name);
					return rows;
				}
			}

			bool Mine(string id) => string.Equals(id, userId, StringComparison.OrdinalIgnoreCase);
			var seniority = (await ReadAsync<WorkforceMemberSeniority>("Seniority", new { UserId = userId })).Where(s => Mine(s.UserId)).ToList();
			var bidders = (await ReadAsync<WorkforceBidder>("Rounds", new { UserId = userId })).Where(b => Mine(b.UserId)).ToList();
			var picks = (await ReadAsync<WorkforceBidPick>("Picks", new { UserId = userId })).Where(p => Mine(p.UserId)).ToList();
			var seats = (await ReadAsync<WorkforcePositionHolder>("Seats", new { UserId = userId })).Where(h => Mine(h.UserId)).ToList();
			if (seniority.Count == 0 && bidders.Count == 0 && picks.Count == 0 && seats.Count == 0 && notRead.Count == 0)
				return new List<object>();

			var roundIds = bidders.Select(b => b.RoundId).Concat(picks.Select(p => p.RoundId)).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
			// The rounds by id through the store's chunked lookup (department-scoped), never one IN list past SQL Server's parameter limit.
			var rounds = new Dictionary<string, WorkforceBidRound>(StringComparer.Ordinal);
			if (roundIds.Count > 0)
			{
				try
				{
					foreach (var round in await _rows.GetManyAsync<WorkforceBidRound>(departmentId, roundIds) ?? new List<WorkforceBidRound>())
						if (round != null && round.DepartmentId == departmentId && !string.IsNullOrWhiteSpace(round.Id))
							rounds[round.Id] = round;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"GDPR export: bids and seniority RoundDetails could not be read for department {departmentId}.");
					notRead.Add("RoundDetails");
				}
			}

			var entry = seniority.OrderByDescending(s => s.UpdatedOn).FirstOrDefault();
			return new
			{
				Seniority = entry == null ? null : new { entry.SeniorityDate, entry.ListNumber, entry.UpdatedOn },
				Rounds = bidders.OrderBy(b => b.CreatedOn).Select(b =>
				{
					rounds.TryGetValue(b.RoundId ?? string.Empty, out var round);
					return new
					{
						b.RoundId, Round = round?.Name, Kind = round == null ? null : ((ShiftBidRoundKinds)round.Kind).ToString(),
						Status = round == null ? null : ((ShiftBidRoundStatuses)round.Status).ToString(), b.Lane, b.Position, State = ((ShiftBidderStates)b.State).ToString(),
						b.PicksMade, b.TurnsTaken, b.TurnStartedOn, b.TurnDueOn, b.FinishedOn, LastReason = ((ShiftBidReasons)b.LastReason).ToString(), b.SeniorityDate,
						SeniorityDateSource = ((SeniorityDateSources)b.SeniorityDateSource).ToString(), b.RankOrder, b.ListNumber, b.EmploymentStart
					};
				}).ToList(),
				Picks = picks.OrderBy(p => p.RoundId, StringComparer.Ordinal).ThenBy(p => p.Sequence).Select(p => new
				{
					p.RoundId, p.Sequence, Kind = ((ShiftBidPickKinds)p.Kind).ToString(), Reason = ((ShiftBidReasons)p.Reason).ToString(), p.StartDate, p.EndDate,
					p.ShiftId, p.ShiftPositionId, p.ReliefRuleId, p.ReliefGroup, p.VoidsPickId, p.OnBehalf, Applied = ((ShiftBidApplyKinds)p.AppliedKind).ToString(),
					p.AppliedRef, p.CreatedOn
				}).ToList(),
				Seats = seats.OrderBy(h => h.EffectiveFrom).Select(h => new { h.ShiftId, h.ShiftPositionId, h.EffectiveFrom, h.EffectiveTo, h.SourcePickId }).ToList(),
				NotRead = notRead
			};
		}
	}
}
