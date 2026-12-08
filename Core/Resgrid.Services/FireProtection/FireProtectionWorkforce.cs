using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// What Workforce Pro reads from fire protection (2026-12-07): the SM12 shift-log digest's fire watch and impairment lines (references and
	/// times only) and the SM11 review inbox's fire-watch close-out lane. Both read; neither changes a watch or an impairment.
	/// </summary>
	public sealed partial class FireProtectionService
	{
		public async Task<FireProtectionActivity> ActivityAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var activity = new FireProtectionActivity();
			if (departmentId <= 0 || toUtc <= fromUtc) return activity;

			// Every watch that ran at any time in the window: active ones (still running, so past any window start), and ended ones whose end falls after the window's start. The whole
			// history is read before the filter (as CountsAsync does), so an older watch in the window is never cut off by a page of newer ones.
			var watches = (await ListAllAsync<FireWatch>(departmentId, null, true))
				.Where(w => w.DepartmentId == departmentId && w.StartedOn < toUtc && (w.State == (int)FireWatchState.Active ? DateTime.MaxValue : w.ClosedOn ?? w.UpdatedOn) > fromUtc)
				.ToList();
			var watchers = (await ListForAsync<FireWatchWatcher>(departmentId, watches.Select(w => w.Id), ids => new { FireWatchId = ids }))
				.Where(w => w.AcceptedOn.HasValue && w.AcceptedOn.Value < toUtc && (w.EndedOn ?? DateTime.MaxValue) > fromUtc && !string.IsNullOrWhiteSpace(w.UserId))
				.ToLookup(w => w.FireWatchId, StringComparer.OrdinalIgnoreCase);
			activity.Watches = watches.Select(w => new FireWatchActivity
			{
				Id = w.Id, StartedOn = w.StartedOn, EndedOn = w.State == (int)FireWatchState.Active ? null : w.ClosedOn ?? w.UpdatedOn, LeadGroupId = w.LeadGroupId,
				WatcherUserIds = watchers[w.Id].Select(x => x.UserId).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
			}).OrderBy(w => w.StartedOn).ToList();

			// Every impairment in effect at any time in the window: started, and not restored or cancelled before the window began. A planned
			// impairment that never started never took a system out of service.
			activity.Impairments = (await ListAllAsync<FireImpairment>(departmentId, null, true))
				.Where(i => i.DepartmentId == departmentId && i.StartedOn.HasValue && i.StartedOn.Value < toUtc && (i.RestoredOn ?? i.CancelledOn ?? DateTime.MaxValue) > fromUtc)
				.Select(i => new FireImpairmentActivity { Id = i.Id, StartedOn = i.StartedOn.Value, EndedOn = i.RestoredOn ?? i.CancelledOn })
				.OrderBy(i => i.StartedOn).ToList();
			return activity;
		}

		public async Task<Dictionary<string, string>> ReferenceLabelsAsync(FireProtectionActor actor, IReadOnlyCollection<string> watchIds, IReadOnlyCollection<string> impairmentIds)
		{
			var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			try { await RequireReadAsync(actor); }
			catch (FireProtectionException) { return labels; }
			foreach (var id in (watchIds ?? Array.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i) && i.Length <= 64).Distinct(StringComparer.OrdinalIgnoreCase).Take(100))
			{
				var watch = await _rows.GetAsync<FireWatch>(actor.DepartmentId, id);
				if (watch != null && watch.DepartmentId == actor.DepartmentId && !string.IsNullOrWhiteSpace(watch.Title)) labels[watch.Id] = watch.Title.Trim();
			}
			foreach (var id in (impairmentIds ?? Array.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i) && i.Length <= 64).Distinct(StringComparer.OrdinalIgnoreCase).Take(100))
			{
				var impairment = await _rows.GetAsync<FireImpairment>(actor.DepartmentId, id);
				if (impairment == null || impairment.DepartmentId != actor.DepartmentId) continue;
				var label = string.Join(" ", new[] { impairment.TagNumber, impairment.Title }.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()));
				if (label.Length > 0) labels[impairment.Id] = label;
			}
			return labels;
		}

		public async Task<FireWatchCloseOutQueue> CloseOutQueueAsync(FireProtectionActor actor, int take)
		{
			var queue = new FireWatchCloseOutQueue();
			try { await RequireReadAsync(actor); }
			catch (FireProtectionException) { return queue; }
			var now = Now;
			// Ready to close: monitoring over (an open-ended watch, such as an impairment watch, is closed when the system is back, not from here).
			var ready = (await ListAllAsync<FireWatch>(actor.DepartmentId, new { State = (int)FireWatchState.Active }))
				.Where(w => w.DepartmentId == actor.DepartmentId && w.MonitoringEndOn.HasValue && FireWatchClock.CanClose(w, now)).ToList();
			if (ready.Count == 0) return queue;
			if (!await CanManageAsync(actor))
			{
				// CloseWatchAsync's rule: a member without Manage fire protection closes only a watch they accepted and still hold.
				var held = new HashSet<string>((await ListForAsync<FireWatchWatcher>(actor.DepartmentId, ready.Select(w => w.Id), ids => new { FireWatchId = ids, EndedOn = (DateTime?)null }))
					.Where(w => w.AcceptedOn.HasValue && string.Equals(w.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase)).Select(w => w.FireWatchId), StringComparer.OrdinalIgnoreCase);
				ready = ready.Where(w => held.Contains(w.Id)).ToList();
			}
			queue.Total = ready.Count;
			queue.Items = ready.OrderBy(w => w.MonitoringEndOn).ThenBy(w => w.Id, StringComparer.Ordinal).Take(Math.Max(0, take)).Select(w => new FireWatchCloseOut
			{
				Id = w.Id, Title = w.Title, StartedOn = w.StartedOn, MonitoringEndOn = w.MonitoringEndOn.Value, LeadGroupId = w.LeadGroupId, Revision = w.Revision
			}).ToList();
			return queue;
		}
	}
}
