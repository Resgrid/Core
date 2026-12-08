using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>
	/// The timecard lane of "My reviews" (Workforce Pro SM11 lane 10): submitted cards the actor can approve directly. The same rules as
	/// <see cref="ApproveTimecardAsync"/> decide who sees a card: the add-on licensed, the actor seated and holding Approve timecards (144) for
	/// the member (group lock included), never their own card and never a card whose lines they added, changed or removed (a department
	/// administrator is excepted from both, as there). While the department routes timecards through an approval chain the chain decides them
	/// and they wait in the Approval requests lane instead, so this lane is empty.
	/// </summary>
	public sealed partial class WorkforcePayService
	{
		/// <summary>The most submitted cards (and the actor's line events) one lane read pages through before its count becomes a floor.</summary>
		public const int ApprovalQueueScanCap = 5000;

		private const int ApprovalQueuePage = 500;

		public async Task<WorkforceTimecardApprovalQueue> GetTimecardApprovalQueueAsync(WorkforcePayActor actor, int take)
		{
			Ctx ctx;
			try { ctx = await ReadGateAsync(actor); }
			catch (WorkforcePayException) { return null; }
			if (!ctx.Licensed || !ctx.Seated || !ctx.HoldsApprove) return null;
			if (await UsesChainAsync(ctx.DepartmentId)) return null;

			var submitted = new List<WorkforceTimecard>();
			var truncated = false;
			for (var skip = 0; ; skip += ApprovalQueuePage)
			{
				if (skip >= ApprovalQueueScanCap) { truncated = true; break; }
				var page = await _rows.ListAsync<WorkforceTimecard>(ctx.DepartmentId, new { State = (int)TimecardStates.Submitted }, skip, ApprovalQueuePage)
					?? new List<WorkforceTimecard>();
				submitted.AddRange(page.Where(c => c != null && c.DepartmentId == ctx.DepartmentId));
				if (page.Count < ApprovalQueuePage) break;
			}

			// Separation of duties: one read of the actor's own line events, not one per card.
			var edited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (!ctx.IsAdmin)
			{
				var kinds = new[] { (int)TimecardEventKinds.EntryAdded, (int)TimecardEventKinds.EntryChanged, (int)TimecardEventKinds.EntryRemoved };
				var events = await _rows.ListAsync<WorkforceTimecardEvent>(ctx.DepartmentId, new { UserId = ctx.UserId, Kind = kinds }, 0, ApprovalQueueScanCap)
					?? new List<WorkforceTimecardEvent>();
				foreach (var e in events.Where(e => e != null && !string.IsNullOrWhiteSpace(e.TimecardId))) edited.Add(e.TimecardId);
			}

			// The group lock is read once per member, not once per card.
			var scope = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
			var waiting = new List<WorkforceTimecard>();
			foreach (var card in submitted)
			{
				if (HeldByChain(card) || edited.Contains(card.Id) || string.IsNullOrWhiteSpace(card.UserId)) continue;
				if (Same(card.UserId, ctx.UserId) && !ctx.IsAdmin) continue;
				if (!scope.TryGetValue(card.UserId, out var inScope)) scope[card.UserId] = inScope = await CanApproveForAsync(ctx, card.UserId);
				if (inScope) waiting.Add(card);
			}

			var ordered = waiting.OrderBy(c => c.SubmittedOn ?? DateTime.MaxValue).ThenBy(c => c.PeriodStart).ToList();
			return new WorkforceTimecardApprovalQueue
			{
				// A capped scan reports one more than it saw, so the lane shows "more" rather than a false total.
				Total = ordered.Count + (truncated ? 1 : 0),
				Items = ordered.Take(Math.Max(0, take)).Select(c => new WorkforceTimecardApprovalQueueItem
				{
					TimecardId = c.Id, UserId = c.UserId, PeriodStart = c.PeriodStart, PeriodEnd = c.PeriodEnd, SubmittedOn = c.SubmittedOn
				}).ToList()
			};
		}
	}
}
