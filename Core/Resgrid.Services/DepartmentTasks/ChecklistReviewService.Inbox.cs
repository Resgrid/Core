using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkOrders;

namespace Resgrid.Services
{
	/// <summary>
	/// The "My reviews" inbox (§11.5): a read model over each module's own queue. Every lane keeps that module's permission and add-on gate and links
	/// to the module's page, where the item is handled under the module's own rules; the inbox never writes anything. The inbox itself is a
	/// Workforce Pro surface (Workforce.Pro offered and Workforce.Reviews on, else 404). The Workforce Pro lanes (checklist runs, task verification,
	/// shift logs) need the add-on licensed and the acting member's seat; without a seat only the other modules' lanes are built. A lane whose source fails is
	/// left out of that page (logged), never the whole inbox.
	/// </summary>
	public sealed partial class ChecklistReviewService
	{
		public const int MaxPerLane = 200;

		public static string ChecklistRunPath(string completionId) => "/User/Checklists/CompletionDetail/" + completionId;

		public async Task<ReviewInbox> GetInboxAsync(DepartmentTaskActor actor, int perLane = 10)
		{
			var ctx = await ReadGateAsync(actor);
			perLane = Math.Clamp(perLane, 1, MaxPerLane);
			var inbox = new ReviewInbox();
			var seated = ctx.Licensed && ctx.Seated;
			var builders = new List<(ReviewInboxLanes Lane, Func<Task<ReviewInboxLaneView>> Build)>();
			if (seated)
			{
				builders.Add((ReviewInboxLanes.ChecklistRuns, () => ChecklistRunsLaneAsync(ctx, perLane)));
				builders.Add((ReviewInboxLanes.TaskVerification, () => TaskVerificationLaneAsync(ctx, perLane)));
			}
			builders.Add((ReviewInboxLanes.RecordsReviews, () => RecordsLaneAsync(ctx, perLane)));
			builders.Add((ReviewInboxLanes.WorkOrdersAwaitingClose, () => WorkOrdersLaneAsync(ctx, perLane)));
			builders.Add((ReviewInboxLanes.TrainingSubmissions, () => TrainingLaneAsync(ctx, perLane)));
			if (seated)
				builders.Add((ReviewInboxLanes.ShiftLogs, () => ShiftLogsLaneAsync(ctx, perLane)));
			builders.Add((ReviewInboxLanes.TradeApprovals, () => TradesLaneAsync(ctx, perLane)));
			builders.Add((ReviewInboxLanes.ApprovalRequests, () => ApprovalsLaneAsync(ctx, perLane)));
			// Module lanes after the built-in ones, in lane order: each registered lane source whose lane is not built in is a lane of its own
			// (its own gate inside the source; a null contribution hides it). A new module lane is an enum value, a source and its registration.
			foreach (var group in ModuleLaneSources(ctx).GroupBy(s => s.Lane).OrderBy(g => (int)g.Key))
			{
				var lane = group.Key;
				var sources = group.ToList();
				builders.Add((lane, () => ModuleLaneAsync(ctx, sources, perLane)));
			}

			Dictionary<string, string> names = null;
			foreach (var (lane, build) in builders)
			{
				ReviewInboxLaneView view;
				try { view = await build(); }
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex, $"The {lane} review lane could not be read for department {ctx.DepartmentId}.");
					continue;
				}
				if (view == null) continue;
				view.Lane = lane;
				foreach (var item in view.Items) item.Lane = lane;
				inbox.Lanes.Add(view);
			}

			// Submitter names in one read (operational: the member's name as the department shows it). Best effort: the lanes stand without names.
			var people = inbox.Lanes.SelectMany(l => l.Items).Select(i => i.SubmittedByUserId).Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
			if (people.Count > 0)
			{
				try
				{
					names = await NamesAsync(ctx.DepartmentId, people);
					foreach (var item in inbox.Lanes.SelectMany(l => l.Items))
						if (item.SubmittedByUserId != null && names.TryGetValue(item.SubmittedByUserId, out var name)) item.SubmittedByName = name;
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Framework.Logging.LogException(ex, $"Submitter names could not be read for the review inbox of department {ctx.DepartmentId}.");
				}
			}
			return inbox;
		}

		/// <summary>The most rows one inbox query pages through (<see cref="MemoryCap"/> a page) before its lane's count becomes a floor.</summary>
		public const int InboxScanCap = 5000;

		private static ReviewInboxLaneView Lane(IReadOnlyCollection<ReviewInboxItem> all, int count, int perLane, string morePath) => new ReviewInboxLaneView
		{
			Count = count,
			Items = all.Take(perLane).ToList(),
			MorePath = count > Math.Min(perLane, all.Count) ? morePath : null
		};

		/// <summary>Pages through every row the filter matches (up to <see cref="InboxScanCap"/>), so a lane orders and counts all of them rather than
		/// the first page in creation order. True when the scan stopped at the cap with rows left: a full last page is followed by a one-row probe,
		/// so exactly <see cref="InboxScanCap"/> matches are not reported as more.</summary>
		private async Task<bool> ScanAsync<T>(int departmentId, object filter, Action<T> visit) where T : WorkforceRow
		{
			for (var skip = 0; skip < InboxScanCap; skip += MemoryCap)
			{
				var page = await _rows.ListAsync<T>(departmentId, filter, skip, MemoryCap) ?? new List<T>();
				foreach (var row in page) visit(row);
				if (page.Count < MemoryCap) return false;
			}
			return ((await _rows.ListAsync<T>(departmentId, filter, InboxScanCap, 1)) ?? new List<T>()).Count > 0;
		}

		private static int CompareDue(DateTime? a, DateTime? b, DateTime? aSubmitted, DateTime? bSubmitted)
		{
			if (a.HasValue != b.HasValue) return a.HasValue ? -1 : 1;
			if (a.HasValue && a.Value != b.Value) return a.Value.CompareTo(b.Value);
			return Nullable.Compare(aSubmitted, bSubmitted);
		}

		// ---------------------------------------------------------------- Workforce Pro lanes

		/// <summary>Pending checklist reviews the actor may review: every pending review for a department admin, else the ones whose reviewer rule
		/// names them (their roles, every group they admin, themselves), never their own runs unless the policy allows it. Every pending row is read
		/// (paged, up to <see cref="InboxScanCap"/> per query) before ordering by due time, so the most urgent review is never outside the first page.</summary>
		private async Task<ReviewInboxLaneView> ChecklistRunsLaneAsync(Ctx ctx, int perLane)
		{
			var pending = (int)ChecklistReviewStates.Pending;
			var candidates = new Dictionary<string, ChecklistReview>(StringComparer.Ordinal);
			void Add(ChecklistReview row)
			{
				if (row?.DepartmentId == ctx.DepartmentId) candidates[row.Id] = row;
			}
			var truncated = false;
			if (ctx.IsAdmin)
				truncated |= await ScanAsync<ChecklistReview>(ctx.DepartmentId, new { State = pending }, Add);
			else
			{
				truncated |= await ScanAsync<ChecklistReview>(ctx.DepartmentId, new { State = pending, ReviewerKind = (int)ChecklistReviewerKinds.Person, ReviewerId = ctx.UserId }, Add);
				if (ctx.RoleIds.Count > 0)
					truncated |= await ScanAsync<ChecklistReview>(ctx.DepartmentId, new { State = pending, ReviewerKind = (int)ChecklistReviewerKinds.Role, ReviewerId = ctx.RoleIds.ToArray() }, Add);
				var adminGroups = await AdminGroupIdsAsync(ctx);
				if (adminGroups.Count > 0)
					truncated |= await ScanAsync<ChecklistReview>(ctx.DepartmentId, new
					{
						State = pending, ReviewerKind = (int)ChecklistReviewerKinds.GroupAdmins, ReviewerId = adminGroups.ToArray()
					}, Add);
				// CrewLead: the reviews of each on-duty crew the actor leads now, and of "whichever crew is on duty" when they lead any.
				var crewLeads = await CrewLeadReviewerIdsAsync(ctx);
				if (crewLeads.Count > 0)
					truncated |= await ScanAsync<ChecklistReview>(ctx.DepartmentId, new
					{
						State = pending, ReviewerKind = (int)ChecklistReviewerKinds.CrewLead, ReviewerId = crewLeads.ToArray()
					}, Add);
			}
			var mine = candidates.Values.Where(r => ChecklistReviewRules.IsOpen(r) && SeparationAllows(ctx, r)).ToList();
			mine.Sort((a, b) => CompareDue(a.DueOn, b.DueOn, a.SubmittedOn, b.SubmittedOn));

			var now = Now;
			var items = new List<ReviewInboxItem>();
			var labels = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var review in mine.Take(perLane))
			{
				var key = review.VersionId ?? review.DefinitionId ?? string.Empty;
				if (!labels.TryGetValue(key, out var checklist)) labels[key] = checklist = await ChecklistNameAsync(ctx.DepartmentId, review.VersionId, review.DefinitionId);
				var target = await TargetNameAsync(ctx.DepartmentId, review.OccurrenceId);
				items.Add(new ReviewInboxItem
				{
					Id = review.Id, Label = string.Join(" · ", new[] { checklist, target }.Where(s => !string.IsNullOrWhiteSpace(s))), SubmittedByUserId = review.SubmitterUserId,
					SubmittedOn = review.SubmittedOn, DueOn = review.DueOn, Overdue = review.DueOn.HasValue && review.DueOn.Value <= now, FailedItemCount = review.FailedItemCount,
					Path = ChecklistRunPath(review.CompletionId)
				});
			}
			var morePath = "/User/Reviews/Index?lane=" + (int)ReviewInboxLanes.ChecklistRuns;
			var view = Lane(items, mine.Count, perLane, morePath);
			if (truncated) view.MorePath = morePath; // more pending rows than one scan reads: the count is a floor
			return view;
		}

		/// <summary>The groups whose admins the actor is (the same IsUserGroupAdmin standing <see cref="IsReviewerAsync"/> accepts), not only the
		/// group <see cref="IDepartmentGroupsService.GetGroupForUserAsync"/> names.</summary>
		private async Task<HashSet<string>> AdminGroupIdsAsync(Ctx ctx)
		{
			var ids = new HashSet<string>(StringComparer.Ordinal);
			if (ctx.IsGroupAdmin && ctx.Group != null) ids.Add(ctx.Group.DepartmentGroupId.ToString(CultureInfo.InvariantCulture));
			foreach (var group in (await _groups.GetAllGroupsForDepartmentUnlimitedThinAsync(ctx.DepartmentId)) ?? new List<DepartmentGroup>())
				if (group != null && group.DepartmentId == ctx.DepartmentId && group.IsUserGroupAdmin(ctx.UserId))
					ids.Add(group.DepartmentGroupId.ToString(CultureInfo.InvariantCulture));
			return ids;
		}

		/// <summary>The run's target name from its occurrence's snapshot (plaintext metadata of the split row); null when it cannot be read.</summary>
		private async Task<string> TargetNameAsync(int departmentId, string occurrenceId)
		{
			try
			{
				if (!Guid.TryParseExact(occurrenceId ?? string.Empty, "D", out _)) return null;
				var occurrence = await _checklists.GetAsync<ChecklistOccurrence>(departmentId, occurrenceId);
				if (occurrence?.DepartmentId != departmentId || string.IsNullOrEmpty(occurrence.Content) || ProtectedDataEnvelope.HasEnvelopePrefix(occurrence.Content)) return null;
				return Decode<ChecklistTarget>(occurrence.Content)?.Name;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return null;
			}
		}

		/// <summary>Done tasks in categories that require verification, for a member holding Manage tasks (and the seat), within a locked-to-group
		/// manager's scope; tasks the actor completed are left out where the category says the verifier must differ. Read straight from the task
		/// rows (the Tasks service owns every write). Off while Workforce.Tasks is off.</summary>
		private async Task<ReviewInboxLaneView> TaskVerificationLaneAsync(Ctx ctx, int perLane)
		{
			if (!await FlagAsync(FeatureFlagKeys.WorkforceTasks, ctx.DepartmentId)) return null;
			var rule = await _permissions.GetPermissionByDepartmentTypeAsync(ctx.DepartmentId, PermissionTypes.ManageTasks);
			// Manage tasks' no-row default is department and group admins (§12.4), the way the Tasks service reads it.
			var holds = RecordPermissionEvaluation.IsSatisfied(rule?.Action ?? (int)PermissionActions.DepartmentAndGroupAdmins, rule?.Data, ctx.IsAdmin, ctx.IsGroupAdmin, ctx.Roles);
			if (!holds) return null;

			List<(int Kind, string Id)> scope = null;
			if (rule?.LockToGroup == true && !ctx.IsAdmin)
			{
				scope = new List<(int Kind, string Id)>();
				if (ctx.Group == null) return Lane(Array.Empty<ReviewInboxItem>(), 0, perLane, null);
				var groupId = ctx.Group.DepartmentGroupId;
				scope.Add(((int)DepartmentTaskAudienceKinds.Group, groupId.ToString(CultureInfo.InvariantCulture)));
				foreach (var member in (await _groups.GetAllMembersForGroupAsync(groupId)) ?? new List<DepartmentGroupMember>())
					if (member != null && member.DepartmentId == ctx.DepartmentId && !string.IsNullOrWhiteSpace(member.UserId))
						scope.Add(((int)DepartmentTaskAudienceKinds.Person, member.UserId));
			}

			var categories = (await _rows.ListAsync<DepartmentTaskCategory>(ctx.DepartmentId, null, 0, 500) ?? new List<DepartmentTaskCategory>())
				.Where(c => c.RequiresVerification).ToList();
			var tasks = new List<DepartmentTask>();
			var count = 0;
			var truncated = false;
			foreach (var category in categories)
			{
				// A category whose verifier must differ is read to the end (paged, up to InboxScanCap), so the actor's own completions are taken off
				// the count however many there are, not only those on the first page; a self-verifiable category needs its first page and total.
				var own = 0;
				var total = 0;
				var read = 0;
				var capped = false;
				for (var skip = 0; ; skip += MemoryCap)
				{
					var (rows, all) = await _rows.QueryTasksAsync(ctx.DepartmentId, new[] { (int)DepartmentTaskStates.Done }, scope, null, null, false, category.Id, null, skip, MemoryCap);
					var page = rows ?? new List<DepartmentTask>();
					total = all;
					read += page.Count;
					foreach (var task in page)
					{
						if (category.VerifierMustDiffer && Same(task.CompletedByUserId, ctx.UserId)) own++;
						else tasks.Add(task);
					}
					if (!category.VerifierMustDiffer || page.Count < MemoryCap || skip + MemoryCap >= total) break;
					if (skip + MemoryCap >= InboxScanCap) { capped = true; break; }
				}
				// Past the cap the unread rows may all be the actor's own: count only the verifiable tasks the scan found, and keep the continuation.
				if (capped) { count += Math.Max(0, read - own); truncated = true; }
				else count += Math.Max(0, total - own);
			}
			var now = Now;
			var items = tasks.OrderBy(t => t.CompletedOn ?? t.UpdatedOn).Select(t => new ReviewInboxItem
			{
				Id = t.Id, Label = string.Join(" ", new[] { t.DisplayNumber, t.Title }.Where(s => !string.IsNullOrWhiteSpace(s))), SubmittedByUserId = t.CompletedByUserId,
				SubmittedOn = t.CompletedOn, DueOn = t.DueOn, Overdue = t.DueOn.HasValue && t.DueOn.Value <= now, Path = "/User/Tasks/View/" + t.Id
			}).ToList();
			var morePath = "/User/Tasks/Board?State=" + (int)DepartmentTaskStates.Done;
			var view = Lane(items, count, perLane, morePath);
			if (truncated) view.MorePath = morePath; // a capped category's count is a floor
			return view;
		}

		/// <summary>Finalized shift logs waiting on the actor's review (SM12, §11.6 "Finalize puts the log in the SM11 inbox"), read through the shift
		/// log service so its gate holds: Workforce.ShiftLog on, licensed, the acting member's seat, a manager of the log's group (every group for a
		/// department admin), finalized within the review window and never a log the actor signed off or finalized. Left out while Workforce.ShiftLog
		/// is off and for a member who reviews no logs. Each item opens the log's page, where it is marked reviewed.</summary>
		private async Task<ReviewInboxLaneView> ShiftLogsLaneAsync(Ctx ctx, int perLane)
		{
			ShiftLogReviewQueue queue;
			try { queue = await _sources.ShiftLogs.Value.ListAwaitingReviewAsync(ctx.Actor, perLane); }
			catch (ShiftLogException) { return null; } // the module's own gate (Workforce.ShiftLog off), not a lane failure
			if (queue == null) return null;
			var zone = ShiftLogRules.Zone(queue.TimeZoneId);
			var items = (queue.Logs ?? new List<ShiftLogSummary>()).Where(l => l != null).Select(l => new ReviewInboxItem
			{
				Id = l.Id,
				Label = string.Join(" — ", new[] { l.GroupName, ShiftLogRules.ToLocal(l.WindowStartUtc, zone).ToString("g", CultureInfo.CurrentCulture) }.Where(s => !string.IsNullOrWhiteSpace(s))),
				SubmittedByUserId = l.FinalizedByUserId, SubmittedOn = l.FinalizedOn, Path = ShiftLogRules.LogPath(l.Id)
			}).ToList();
			return Lane(items, Math.Max(queue.Count, items.Count), perLane, ShiftLogRules.AwaitingReviewPath);
		}

		// ---------------------------------------------------------------- other modules' lanes (their own gates)

		/// <summary>Records waiting on the actor as reviewer (ReadyForReview with ReviewerUserId = the actor), inside the actor's record visibility.
		/// Free, and only while Records is usable. The records index has no reviewer filter: the visible ReadyForReview records are read (bounded)
		/// and narrowed here.</summary>
		private async Task<ReviewInboxLaneView> RecordsLaneAsync(Ctx ctx, int perLane)
		{
			var module = await _sources.RecordsCutover.Value.GetModuleStateAsync(ctx.DepartmentId);
			if (module?.RecordsUsable != true) return null;
			var visible = await _sources.RecordsAuthorization.Value.GetVisibleGroupIdsAsync(ctx.UserId, ctx.DepartmentId);
			var rows = await _sources.Records.Value.QueryAsync(ctx.DepartmentId, new RmsRecordQuery
			{
				States = new List<int> { (int)RmsRecordState.ReadyForReview }, VisibleGroupIds = visible, ViewerUserId = ctx.UserId, Take = MemoryCap
			}) ?? new List<RmsRecordSearchProjection>();
			var mine = rows.Where(r => r != null && r.DepartmentId == ctx.DepartmentId && !r.DeletedOn.HasValue && Same(r.ReviewerUserId, ctx.UserId))
				.OrderBy(r => r.ModifiedOn).ToList();
			var items = mine.Select(r => new ReviewInboxItem
			{
				Id = r.RmsRecordSearchProjectionId, Label = r.RecordNumber ?? r.DraftReference, SubmittedByUserId = r.AuthorUserId, SubmittedOn = r.ModifiedOn,
				Path = (r.RecordKind == (int)RmsRecordKind.IncidentReport ? "/User/IncidentReports/Details/" : "/User/Records/Details/") + r.RmsRecordSearchProjectionId
			}).ToList();
			return Lane(items, items.Count, perLane, "/User/Records/Index?state=" + (int)RmsRecordState.ReadyForReview);
		}

		/// <summary>Completed work orders the actor may close (Manage work orders within the order's group), only while maintenance (Readiness Pro)
		/// is usable. Left out for a member who closes nothing.</summary>
		private async Task<ReviewInboxLaneView> WorkOrdersLaneAsync(Ctx ctx, int perLane)
		{
			if (!await _sources.Readiness.Value.CanUseMaintenanceAsync(ctx.DepartmentId)) return null;
			var actor = ctx.Checklist;
			var closer = new Dictionary<int, bool>();
			async Task<bool> MayClose(int? groupId)
			{
				var key = groupId ?? 0;
				if (!closer.TryGetValue(key, out var allowed)) closer[key] = allowed = await _sources.WorkOrderAuthorization.Value.CanManageAsync(actor, groupId);
				return allowed;
			}
			var orders = new List<WorkOrderSummary>();
			// The work-order list has no close-scope filter, so the scan is capped; when it stops with pages left the lane keeps its link to the
			// module's full list (and its count is a floor), even when none of the pages read held an order this closer can close.
			var truncated = false;
			for (var page = 0; page < WorkOrderScanPages; page++)
			{
				var result = await _sources.WorkOrders.Value.ListAsync(actor, new WorkOrderFilter { Status = WorkOrderStatus.Completed, Page = page });
				foreach (var order in result?.Items ?? new List<WorkOrderSummary>())
					if (order != null && order.Status == WorkOrderStatus.Completed && await MayClose(order.GroupId)) orders.Add(order);
				if (result?.HasMore != true) break;
				truncated = page == WorkOrderScanPages - 1;
			}
			if (orders.Count == 0 && !await MayClose(null) && !(ctx.Group != null && await MayClose(ctx.Group.DepartmentGroupId))) return null;
			var now = Now;
			var items = orders.OrderBy(o => o.DueOn ?? DateTime.MaxValue).ThenBy(o => o.UpdatedOn).Select(o => new ReviewInboxItem
			{
				Id = o.Id, Label = string.Join(" ", new[] { o.Number, o.Title }.Where(s => !string.IsNullOrWhiteSpace(s))), SubmittedOn = o.UpdatedOn, DueOn = o.DueOn,
				Overdue = o.DueOn.HasValue && o.DueOn.Value <= now, Path = "/User/WorkOrders/Detail/" + o.Id
			}).ToList();
			var morePath = "/User/WorkOrders/Index?Status=" + (int)WorkOrderStatus.Completed;
			var view = Lane(items, items.Count, perLane, morePath);
			if (truncated) view.MorePath = morePath;
			return view;
		}

		/// <summary>How many pages of completed work orders the lane reads before it links to the module's list instead.</summary>
		public const int WorkOrderScanPages = 4;

		/// <summary>Training to review: members' training hours submissions waiting on the actor as reviewer (Record training completions / training
		/// management scope, while Training is on) and LMS assessment attempts to grade (Grade assessments, while the LMS flag is on). Left out for
		/// a member who reviews and grades nothing.</summary>
		private async Task<ReviewInboxLaneView> TrainingLaneAsync(Ctx ctx, int perLane)
		{
			var modules = await _settings.GetDepartmentModuleSettingsAsync(ctx.DepartmentId);
			// Each queue the lane merges, with its own count and list page; a queue that fails is logged and left out, the others stay.
			var queues = new List<(string Queue, string Path, int Count, List<ReviewInboxItem> Items)>();
			if (modules?.TrainingDisabled != true)
			{
				try
				{
					var inbox = await _sources.TrainingSubmissions.Value.GetInboxAsync(new TrainingReviewInboxQuery { DepartmentId = ctx.DepartmentId, ReviewerUserId = ctx.UserId, Take = MaxPerLane });
					if (inbox?.IsReviewer == true)
					{
						var hours = (inbox.Items ?? new List<LearningRecord>()).Where(r => r != null && r.DepartmentId == ctx.DepartmentId).Select(r => new ReviewInboxItem
						{
							Id = r.LearningRecordId.ToString(CultureInfo.InvariantCulture), Label = r.Title, SubmittedByUserId = r.UserId, SubmittedOn = r.SubmittedOn,
							Path = "/User/TrainingReviews/Review/" + r.LearningRecordId.ToString(CultureInfo.InvariantCulture)
						}).ToList();
						queues.Add((TrainingHoursQueue, "/User/TrainingReviews/Index", Math.Max(inbox.AwaitingCount, hours.Count), hours));
					}
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Framework.Logging.LogException(ex, $"The training hours review queue could not be read for department {ctx.DepartmentId}.");
				}
			}
			// The LMS grading queue comes from the LMS layer's lane source (its gate: the LMS flag on and Grade assessments), never from LMS types here.
			// Resolving the sources is isolated like each source: a failure there drops the grading queues, never the training hours already read.
			List<IReviewInboxLaneSource> sources;
			try
			{
				sources = (_sources.LaneSources?.Value ?? Enumerable.Empty<IReviewInboxLaneSource>()).Where(s => s?.Lane == ReviewInboxLanes.TrainingSubmissions).ToList();
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Framework.Logging.LogException(ex, $"The training grading queues could not be resolved for department {ctx.DepartmentId}.");
				sources = new List<IReviewInboxLaneSource>();
			}
			foreach (var source in sources)
			{
				try
				{
					var part = await source.GetAsync(ctx.DepartmentId, ctx.UserId, MaxPerLane);
					if (part == null) continue;
					var graded = (part.Items ?? new List<ReviewInboxItem>()).Where(i => i != null).ToList();
					queues.Add((GradingQueue, part.Path ?? "/User/Courses/Grading", Math.Max(part.Count, graded.Count), graded));
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Framework.Logging.LogException(ex, $"A training grading queue could not be read for department {ctx.DepartmentId}.");
				}
			}
			if (queues.Count == 0) return null;
			var items = queues.SelectMany(q => q.Items).OrderBy(i => i.SubmittedOn ?? DateTime.MaxValue).ToList();
			var view = Lane(items, Math.Max(queues.Sum(q => q.Count), items.Count), perLane, null);
			// A continuation for each queue with items past the ones shown: one link when one queue has more, one per queue when several do.
			var shown = new HashSet<ReviewInboxItem>(view.Items);
			var more = queues.Where(q => q.Count > q.Items.Count(shown.Contains)).ToList();
			if (more.Count == 1) view.MorePath = more[0].Path;
			else if (more.Count > 1) view.MoreLinks = more.Select(q => new ReviewInboxMoreLink { Queue = q.Queue, Path = q.Path }).ToList();
			return view;
		}

		/// <summary>The lanes this service builds itself; any other lane a registered <see cref="IReviewInboxLaneSource"/> names is a module lane.</summary>
		public static readonly IReadOnlyCollection<ReviewInboxLanes> BuiltInLanes = new[]
		{
			ReviewInboxLanes.ChecklistRuns, ReviewInboxLanes.TaskVerification, ReviewInboxLanes.RecordsReviews, ReviewInboxLanes.WorkOrdersAwaitingClose,
			ReviewInboxLanes.TrainingSubmissions, ReviewInboxLanes.ShiftLogs, ReviewInboxLanes.TradeApprovals, ReviewInboxLanes.ApprovalRequests
		};

		/// <summary>The registered lane sources for module lanes; a failure resolving them leaves the module lanes out (logged), never the inbox.</summary>
		private List<IReviewInboxLaneSource> ModuleLaneSources(Ctx ctx)
		{
			try
			{
				return (_sources.LaneSources?.Value ?? Enumerable.Empty<IReviewInboxLaneSource>()).Where(s => s != null && !BuiltInLanes.Contains(s.Lane)).ToList();
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Framework.Logging.LogException(ex, $"The module review lanes could not be resolved for department {ctx.DepartmentId}.");
				return new List<IReviewInboxLaneSource>();
			}
		}

		/// <summary>A module lane: its sources' items merged (due first, then oldest submitted), the count their sum, the continuation the one
		/// source with items past those shown. Null when no source contributes (each source's own gate decides).</summary>
		private async Task<ReviewInboxLaneView> ModuleLaneAsync(Ctx ctx, List<IReviewInboxLaneSource> sources, int perLane)
		{
			var parts = new List<(int Count, string Path, List<ReviewInboxItem> Items)>();
			foreach (var source in sources)
			{
				try
				{
					var part = await source.GetAsync(ctx.DepartmentId, ctx.UserId, MaxPerLane);
					if (part == null) continue;
					var items = (part.Items ?? new List<ReviewInboxItem>()).Where(i => i != null).ToList();
					parts.Add((Math.Max(part.Count, items.Count), part.Path, items));
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Framework.Logging.LogException(ex, $"A {source.Lane} review lane source could not be read for department {ctx.DepartmentId}.");
				}
			}
			if (parts.Count == 0) return null;
			var all = parts.SelectMany(p => p.Items).ToList();
			all.Sort((a, b) => CompareDue(a.DueOn, b.DueOn, a.SubmittedOn, b.SubmittedOn));
			var view = Lane(all, Math.Max(parts.Sum(p => p.Count), all.Count), perLane, null);
			var shown = new HashSet<ReviewInboxItem>(view.Items);
			var more = parts.Where(p => p.Count > p.Items.Count(shown.Contains) && !string.IsNullOrWhiteSpace(p.Path)).ToList();
			if (more.Count == 1) view.MorePath = more[0].Path;
			return view;
		}

		/// <summary>The training lane's queues, named in a continuation link ("ShowAll" + queue in the Reviews strings).</summary>
		public const string TrainingHoursQueue = "TrainingHours";
		public const string GradingQueue = "Grading";

		/// <summary>Pending shift trades the actor approves under setting 121 (supervisor scope or an approver role), while Shifts is on. Free; the
		/// trade is approved on the Shifts approvals page. Left out for a member with no approvals.</summary>
		private async Task<ReviewInboxLaneView> TradesLaneAsync(Ctx ctx, int perLane)
		{
			var modules = await _settings.GetDepartmentModuleSettingsAsync(ctx.DepartmentId);
			if (modules?.ShiftsDisabled == true) return null;
			var authority = new ShiftTradeAuthority
			{
				UserId = ctx.UserId,
				Scope = await _sources.Authorization.Value.GetShiftManagementScopeAsync(ctx.UserId, ctx.DepartmentId) ?? ShiftManagementScope.None(),
				Settings = await _settings.GetShiftTradeApproverSettingsAsync(ctx.DepartmentId) ?? ShiftTradeApproverSettings.Default(),
				RoleIds = ctx.Roles.Select(r => r.PersonnelRoleId).Distinct().ToList()
			};
			if (!authority.HasApprovals) return null;
			var shifts = ((await _sources.Shifts.Value.GetAllShiftsByDepartmentAsync(ctx.DepartmentId)) ?? new List<Shift>())
				.Where(s => s != null && s.DepartmentId == ctx.DepartmentId).GroupBy(s => s.ShiftId).ToDictionary(g => g.Key, g => g.First());
			var items = new List<ReviewInboxItem>();
			foreach (var trade in (await _sources.Shifts.Value.GetPendingTradesAsync(ctx.DepartmentId)) ?? new List<ShiftSignupTrade>())
			{
				var source = trade?.SourceShiftSignup;
				// Static shift day trades never wait for approval; they have no source signup.
				if (source == null || !shifts.TryGetValue(source.ShiftId, out var shift) || !authority.IsApprover(shift, source.DepartmentGroupId)) continue;
				items.Add(new ReviewInboxItem
				{
					Id = trade.ShiftSignupTradeId.ToString(CultureInfo.InvariantCulture),
					Label = shift.Name + " · " + source.ShiftDay.ToString("d", CultureInfo.CurrentCulture),
					SubmittedByUserId = source.UserId, SubmittedOn = trade.RequestedOn, DueOn = source.ShiftDay, Path = "/User/ShiftSchedule/Approvals"
				});
			}
			items = items.OrderBy(i => i.DueOn ?? DateTime.MaxValue).ToList();
			return Lane(items, items.Count, perLane, "/User/ShiftSchedule/Approvals");
		}

		/// <summary>Approval chain steps waiting on the actor (the generic approvals engine; never the actor's own submissions). Shown only when
		/// something waits: the engine serves several modules and has no single gate of its own.</summary>
		private async Task<ReviewInboxLaneView> ApprovalsLaneAsync(Ctx ctx, int perLane)
		{
			var waiting = (await _sources.Approvals.Value.GetInboxAsync(ctx.DepartmentId, ctx.UserId)) ?? new List<Model.Approvals.ApprovalInboxItem>();
			if (waiting.Count == 0) return null;
			var now = Now;
			var items = waiting.Where(a => a != null).OrderBy(a => a.ExpiresOn).Select(a => new ReviewInboxItem
			{
				Id = a.ApprovalRequestId.ToString(CultureInfo.InvariantCulture),
				Label = string.Join(" · ", new[] { a.Title, a.StepLabel }.Where(s => !string.IsNullOrWhiteSpace(s))), SubmittedOn = a.SubmittedOn, DueOn = a.ExpiresOn,
				Overdue = a.Escalated || a.ExpiresOn <= now, Path = "/User/Approvals/Detail/" + a.ApprovalRequestId.ToString(CultureInfo.InvariantCulture)
			}).ToList();
			return Lane(items, items.Count, perLane, "/User/Approvals/Index");
		}
	}
}
