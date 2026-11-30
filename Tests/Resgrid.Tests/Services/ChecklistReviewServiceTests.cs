using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Approvals;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM11 Supervisor review (shifts plan §11.3, §11.5, §12): the gate matrix (offered, flag, licence, the reviewer rule, the acting
	/// member's seat, separation of duties), when a policy opens a review (and never for unlicensed runs, no backfill), the reviewer decisions with
	/// revisions, audit rows without the comment and F13 events without it, batch acknowledge skipping failed runs, the correction run linked both
	/// ways, the once-only overdue sweep, the inbox lanes each behind its own gate, and that no review path ever writes a checklist table.
	/// </summary>
	[TestFixture]
	public partial class ChecklistReviewServiceTests
	{
		/// <summary>In-memory IWorkforceRowRepository with the contract's semantics (filters AND, arrays IN, append-only, conditional revision).</summary>
		private sealed class Rows : IWorkforceRowRepository
		{
			public readonly List<WorkforceRow> All = new List<WorkforceRow>();

			private static T Copy<T>(T row) where T : WorkforceRow => (T)JsonConvert.DeserializeObject(JsonConvert.SerializeObject(row), row.GetType());

			private static bool Matches(WorkforceRow row, object filter)
			{
				if (filter == null) return true;
				foreach (var property in filter.GetType().GetProperties())
				{
					var column = row.GetType().GetProperty(property.Name) ?? throw new ArgumentException("Unknown column " + property.Name);
					var expected = property.GetValue(filter); var actual = column.GetValue(row);
					if (expected == null) { if (actual != null) return false; continue; }
					if (expected is IEnumerable sequence && !(expected is string))
					{
						if (!sequence.Cast<object>().Any(i => i is string s ? string.Equals(s, actual as string, StringComparison.OrdinalIgnoreCase) : Equals(i, actual))) return false;
						continue;
					}
					if (expected is string text ? !string.Equals(text, actual as string, StringComparison.OrdinalIgnoreCase) : !Equals(expected, actual)) return false;
				}
				return true;
			}

			public IEnumerable<T> Of<T>() where T : WorkforceRow => All.OfType<T>();
			public Task<T> GetAsync<T>(int departmentId, string id) where T : WorkforceRow => Task.FromResult(Of<T>().Where(r => r.DepartmentId == departmentId && r.Id == id).Select(Copy).FirstOrDefault());
			public Task<List<T>> GetManyAsync<T>(int departmentId, IReadOnlyCollection<string> ids) where T : WorkforceRow => Task.FromResult(Of<T>().Where(r => r.DepartmentId == departmentId && ids.Contains(r.Id)).Select(Copy).ToList());
			public Task<List<T>> ListAsync<T>(int departmentId, object filter = null, int skip = 0, int take = 500, bool newestFirst = false) where T : WorkforceRow
			{
				var rows = Of<T>().Where(r => r.DepartmentId == departmentId && Matches(r, filter));
				rows = newestFirst ? rows.OrderByDescending(r => r.CreatedOn) : rows.OrderBy(r => r.CreatedOn);
				return Task.FromResult(rows.Skip(skip).Take(take).Select(Copy).ToList());
			}
			public Task<int> CountAsync<T>(int departmentId, object filter = null) where T : WorkforceRow => Task.FromResult(Of<T>().Count(r => r.DepartmentId == departmentId && Matches(r, filter)));
			public Task InsertAsync<T>(T row) where T : WorkforceRow
			{
				if (All.Any(r => r.GetType() == row.GetType() && r.Id == row.Id)) throw new InvalidOperationException("duplicate key");
				if (row is ChecklistReview review && Of<ChecklistReview>().Any(r => r.DepartmentId == review.DepartmentId && r.CompletionId == review.CompletionId))
					throw new InvalidOperationException("duplicate completion");
				All.Add(Copy(row)); return Task.CompletedTask;
			}
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow
			{
				if (WorkforceTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException("append-only");
				var index = All.FindIndex(r => r.GetType() == typeof(T) && r.Id == row.Id && r.DepartmentId == row.DepartmentId);
				if (index < 0) return Task.FromResult(false);
				if (expectedRevision.HasValue && (int)typeof(T).GetProperty("Revision").GetValue(All[index]) != expectedRevision.Value) return Task.FromResult(false);
				All[index] = Copy(row); return Task.FromResult(true);
			}
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow
			{
				if (WorkforceTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException("append-only");
				return Task.FromResult(All.RemoveAll(r => r is T && r.DepartmentId == departmentId && r.Id == id));
			}
			public Task LockDepartmentAsync(int departmentId) => Task.CompletedTask;
			public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states, IReadOnlyCollection<(int Kind, string Id)> audiences,
				string claimedBy, string createdBy, bool unclaimedOnly, string categoryId, DateTime? dueBefore, int skip, int take)
			{
				var rows = Of<DepartmentTask>().Where(t => t.DepartmentId == departmentId && (states == null || states.Contains(t.State))
					&& (audiences == null || audiences.Any(a => a.Kind == t.AudienceKind && string.Equals(a.Id, t.AudienceId, StringComparison.OrdinalIgnoreCase)))
					&& (categoryId == null || t.CategoryId == categoryId)).ToList();
				return Task.FromResult((rows.Skip(skip).Take(take).Select(Copy).ToList(), rows.Count));
			}
			public Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000) => Task.FromResult(new List<DepartmentTask>());
			public Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Task.FromResult(new List<int>());
			public Task<int> NextTaskNumberAsync(int departmentId, int year) => Task.FromResult(1);
			public Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000) => Task.FromResult(new List<DepartmentTaskEvent>());
			public Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds) => Task.FromResult(new List<(string, int, int)>());
			public Task<List<ChecklistReview>> DueReviewsAsync(int departmentId, DateTime horizon, int take = 1000) => Task.FromResult(Of<ChecklistReview>()
				.Where(r => r.DepartmentId == departmentId && r.State == (int)ChecklistReviewStates.Pending && r.DueOn != null && r.DueOn <= horizon && r.OverdueRaisedOn == null)
				.OrderBy(r => r.DueOn).Take(take).Select(Copy).ToList());
			public Task<List<int>> DepartmentsWithDueReviewsAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Task.FromResult(Of<ChecklistReview>()
				.Where(r => r.State == (int)ChecklistReviewStates.Pending && r.DueOn != null && r.DueOn <= horizon && r.OverdueRaisedOn == null && r.DepartmentId > afterDepartmentId)
				.Select(r => r.DepartmentId).Distinct().OrderBy(d => d).Take(take).ToList());
		}

		private sealed class Clock : TimeProvider
		{
			public DateTimeOffset Now;
			public override DateTimeOffset GetUtcNow() => Now;
		}

		private const int Dept = 51;
		private const string Admin = "admin-user";             // department admin, seated
		private const string Reviewer = "reviewer-user";       // role 7, seated
		private const string Unseated = "unseated-user";       // role 7, no seat
		private const string GroupAdmin = "groupadmin-user";   // admin of group 5, seated
		private const string Submitter = "submitter-user";     // role 7, seated: a reviewer of others' runs, never of their own
		private const string Member = "member-user";           // no role, no group, no seat
		private const int RoleId = 7;
		private const int GroupId = 5;
		private const string DefinitionId = "11111111-1111-4111-8111-111111111111";
		private const string VersionId = "22222222-2222-4222-8222-222222222222";
		private const string OccurrenceId = "33333333-3333-4333-8333-333333333333";
		private const string Comment = "Pump panel gauge cracked: redo the pressure test";

		private Rows _rows;
		private Clock _clock;
		private WorkforceProAccess _access;
		private bool _reviewsFlag, _tasksFlag, _canManageChecklists;
		private Dictionary<string, ChecklistCompletion> _completions;
		private Dictionary<string, List<ChecklistCompletionItem>> _items;
		private Mock<IWorkforceProAccessService> _workforcePro;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IPermissionsService> _permissions;
		private Mock<IChecklistRepository> _checklists;
		private Mock<IChecklistAuthorizationService> _checklistAuthorization;
		private Mock<IChecklistsService> _runs;
		private Mock<IUserProfileService> _profiles;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<ICommunicationService> _communication;
		private Mock<IUnitOfWork> _uow;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IEventAggregator> _events;
		private Mock<IProtectedReadService> _read;
		private Mock<IProtectedWriteService> _write;
		private Mock<ISignatureService> _signatures;
		private Mock<IRecordsService> _records;
		private Mock<IRecordsAuthorizationService> _recordsAuthorization;
		private Mock<IRecordsCutoverService> _recordsCutover;
		private Mock<IWorkOrdersService> _workOrders;
		private Mock<IWorkOrderAuthorizationService> _workOrderAuthorization;
		private Mock<IReadinessAccessService> _readiness;
		private Mock<ITrainingSubmissionService> _training;
		private Mock<ILmsGateService> _lmsGate;
		private Mock<ILmsAssessmentService> _lmsAssessments;
		private Mock<IShiftsService> _shifts;
		private Mock<IAuthorizationService> _authorization;
		private Mock<IApprovalChainService> _approvals;
		private Mock<IShiftLogService> _shiftLogs;
		private List<AuditLog> _audits;
		private List<ChecklistReviewWorkflowEvent> _published;
		private List<(string User, string Title, string Message)> _sent;

		private static WorkforceProAccess Access(WorkforceProSubscriptionStates state, bool offered = true) => new WorkforceProAccess
		{
			DepartmentId = Dept, Offered = offered, State = state, Packs = 1, PackSize = 25,
			SeatHolderUserIds = new HashSet<string>(new[] { Admin, Reviewer, GroupAdmin, Submitter }, StringComparer.OrdinalIgnoreCase)
		};

		[SetUp]
		public void SetUp()
		{
			_rows = new Rows();
			_clock = new Clock { Now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero) };
			_access = Access(WorkforceProSubscriptionStates.Active);
			_reviewsFlag = true; _tasksFlag = true; _canManageChecklists = true;
			_completions = new Dictionary<string, ChecklistCompletion>(StringComparer.OrdinalIgnoreCase);
			_items = new Dictionary<string, List<ChecklistCompletionItem>>(StringComparer.OrdinalIgnoreCase);

			_workforcePro = new Mock<IWorkforceProAccessService>();
			_workforcePro.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(() => _access);
			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceReviews, Dept)).ReturnsAsync(() => new FeatureFlagEvaluation { IsEnabled = _reviewsFlag });
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTasks, Dept)).ReturnsAsync(() => new FeatureFlagEvaluation { IsEnabled = _tasksFlag });

			var everyone = new[] { Admin, Reviewer, Unseated, GroupAdmin, Submitter, Member };
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" });
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string user, int department, bool _) =>
				everyone.FirstOrDefault(u => string.Equals(u, user, StringComparison.OrdinalIgnoreCase)) is { } match
					? new DepartmentMember { UserId = match, DepartmentId = department, IsAdmin = match == Admin } : null);
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(() => new HashSet<string>(everyone, StringComparer.OrdinalIgnoreCase));

			var group = new DepartmentGroup
			{
				DepartmentGroupId = GroupId, DepartmentId = Dept, Name = "Station 5",
				Members = new List<DepartmentGroupMember>
				{
					new DepartmentGroupMember { DepartmentGroupId = GroupId, DepartmentId = Dept, UserId = GroupAdmin, IsAdmin = true },
					new DepartmentGroupMember { DepartmentGroupId = GroupId, DepartmentId = Dept, UserId = Member, IsAdmin = false }
				}
			};
			_groups = new Mock<IDepartmentGroupsService>();
			_groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) => group.Members.Any(m => m.UserId == user) ? group : null);
			_groups.Setup(g => g.GetGroupByIdAsync(GroupId, It.IsAny<bool>())).ReturnsAsync(group);
			_groups.Setup(g => g.GetAllAdminsForGroupAsync(GroupId)).ReturnsAsync(group.Members.Where(m => m.IsAdmin == true).ToList());
			_groups.Setup(g => g.GetAllMembersForGroupAsync(GroupId)).ReturnsAsync(group.Members.ToList());

			var role = new PersonnelRole { PersonnelRoleId = RoleId, DepartmentId = Dept, Name = "Captain" };
			_roles = new Mock<IPersonnelRolesService>();
			_roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) =>
				user is Reviewer or Unseated or Submitter ? new List<PersonnelRole> { role } : new List<PersonnelRole>());
			_roles.Setup(r => r.GetRoleByIdAsync(RoleId)).ReturnsAsync(role);
			_roles.Setup(r => r.GetAllMembersOfRoleAsync(RoleId)).ReturnsAsync(new[] { Reviewer, Unseated, Submitter }.Select(u => new PersonnelRoleUser { UserId = u, PersonnelRoleId = RoleId }).ToList());
			_permissions = new Mock<IPermissionsService>();

			_checklists = new Mock<IChecklistRepository>();
			_checklists.Setup(c => c.GetAsync<ChecklistCompletion>(Dept, It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, string id, CancellationToken _) => _completions.TryGetValue(id, out var row) ? row : null);
			_checklists.Setup(c => c.ListAsync<ChecklistCompletionItem>(Dept, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, string id, int _, int _, CancellationToken _) => _items.TryGetValue(id, out var rows) ? rows : new List<ChecklistCompletionItem>());
			_checklists.Setup(c => c.GetAsync<ChecklistDefinition>(Dept, DefinitionId, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChecklistDefinition { Id = DefinitionId, DepartmentId = Dept, CurrentVersionId = VersionId, Content = JsonConvert.SerializeObject(new ChecklistForm { Name = "Engine daily check" }) });
			_checklists.Setup(c => c.GetAsync<ChecklistDefinitionVersion>(Dept, VersionId, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChecklistDefinitionVersion { Id = VersionId, DepartmentId = Dept, ParentId = DefinitionId, Content = JsonConvert.SerializeObject(new ChecklistForm { Name = "Engine daily check" }) });
			_checklists.Setup(c => c.GetAsync<ChecklistOccurrence>(Dept, OccurrenceId, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ChecklistOccurrence { Id = OccurrenceId, DepartmentId = Dept, Content = JsonConvert.SerializeObject(new ChecklistTarget { Name = "Engine 1" }) });
			_checklistAuthorization = new Mock<IChecklistAuthorizationService>();
			_checklistAuthorization.Setup(a => a.CanManageAsync(It.IsAny<ChecklistActor>())).ReturnsAsync(() => _canManageChecklists);
			_runs = new Mock<IChecklistsService>();

			_profiles = new Mock<IUserProfileService>();
			_profiles.Setup(p => p.GetProfileByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync((string user, bool _) => new UserProfile { UserId = user, Language = "en" });
			_profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>());
			_settings = new Mock<IDepartmentSettingsService>();

			_sent = new List<(string, string, string)>();
			_communication = new Mock<ICommunicationService>();
			_communication.Setup(c => c.SendNotificationAsync(It.IsAny<string>(), Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<bool>()))
				.Callback((string user, int _, string message, string _, Department _, string title, UserProfile _, bool _) => _sent.Add((user, title, message))).ReturnsAsync(true);

			_uow = new Mock<IUnitOfWork>();
			_audits = new List<AuditLog>();
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => _audits.Add(log))
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			_published = new List<ChecklistReviewWorkflowEvent>();
			_events = new Mock<IEventAggregator>();
			_events.Setup(e => e.SendMessage(It.IsAny<ChecklistReviewWorkflowEvent>())).Callback<ChecklistReviewWorkflowEvent>(e => _published.Add(e));

			_read = new Mock<IProtectedReadService>();
			ReadReturns(new ProtectedReadResult());
			_write = new Mock<IProtectedWriteService>();
			_write.Setup(w => w.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<ChecklistReviewAction>(), It.IsAny<ChecklistReviewAction>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<ChecklistReviewAction, string> Get, Action<ChecklistReviewAction, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ProtectedWriteResult.Allowed());
			_signatures = new Mock<ISignatureService>();
			_records = new Mock<IRecordsService>();
			_recordsAuthorization = new Mock<IRecordsAuthorizationService>();
			_recordsCutover = new Mock<IRecordsCutoverService>();
			_workOrders = new Mock<IWorkOrdersService>();
			_workOrderAuthorization = new Mock<IWorkOrderAuthorizationService>();
			_readiness = new Mock<IReadinessAccessService>();
			_training = new Mock<ITrainingSubmissionService>();
			_lmsGate = new Mock<ILmsGateService>();
			_lmsAssessments = new Mock<ILmsAssessmentService>();
			_shifts = new Mock<IShiftsService>();
			_authorization = new Mock<IAuthorizationService>();
			_approvals = new Mock<IApprovalChainService>();
			_shiftLogs = new Mock<IShiftLogService>();
		}

		private void ReadReturns(ProtectedReadResult result) =>
			_read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(ChecklistReviewAction Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<ChecklistReviewAction, string> Get, Action<ChecklistReviewAction, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<CancellationToken>()))
				.ReturnsAsync(result);

		private ChecklistReviewService Service() => new ChecklistReviewService(_rows, _workforcePro.Object, _flags.Object, _departments.Object, _groups.Object, _roles.Object,
			_permissions.Object, _checklists.Object, _checklistAuthorization.Object, new Lazy<IChecklistsService>(() => _runs.Object), _profiles.Object, _settings.Object,
			_communication.Object, _uow.Object, _audit.Object, _events.Object, new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object),
			new Lazy<ISignatureService>(() => _signatures.Object), new Lazy<IRecordsService>(() => _records.Object), new Lazy<IRecordsAuthorizationService>(() => _recordsAuthorization.Object),
			new Lazy<IRecordsCutoverService>(() => _recordsCutover.Object), new Lazy<IWorkOrdersService>(() => _workOrders.Object),
			new Lazy<IWorkOrderAuthorizationService>(() => _workOrderAuthorization.Object), new Lazy<IReadinessAccessService>(() => _readiness.Object),
			new Lazy<ITrainingSubmissionService>(() => _training.Object), new Lazy<IEnumerable<IReviewInboxLaneSource>>(() => new IReviewInboxLaneSource[] { new LmsGradingReviewInboxSource(_lmsGate.Object, _lmsAssessments.Object) }),
			new Lazy<IShiftsService>(() => _shifts.Object), new Lazy<IAuthorizationService>(() => _authorization.Object), new Lazy<IApprovalChainService>(() => _approvals.Object),
			new Lazy<IShiftLogService>(() => _shiftLogs.Object), _clock);

		private static DepartmentTaskActor As(string user) => new DepartmentTaskActor { DepartmentId = Dept, UserId = user, IpAddress = "10.0.0.9", UserAgent = "tests" };

		private string Run(int failed, string submitter = Submitter, ChecklistRunState state = ChecklistRunState.Submitted)
		{
			var id = Guid.NewGuid().ToString("D");
			_completions[id] = new ChecklistCompletion
			{
				Id = id, DepartmentId = Dept, ParentId = DefinitionId, VersionId = VersionId, OccurrenceId = OccurrenceId, CreatedBy = submitter, State = (int)state,
				SubmittedOn = state == ChecklistRunState.InProgress ? null : _clock.Now.UtcDateTime, SubmissionHash = "HASH-" + id, TargetId = "77", TargetType = 1
			};
			_items[id] = Enumerable.Range(0, 3).Select(i => new ChecklistCompletionItem { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, ParentId = id, IsFailure = i < failed }).ToList();
			return id;
		}

		private void Policy(ChecklistReviewPolicies policy, ChecklistReviewerKinds kind = ChecklistReviewerKinds.Role, string reviewerId = "7", bool allowSubmitter = false, int dueMinutes = 0,
			int? signatureLevel = null) =>
			_rows.All.Add(new ChecklistReviewPolicy
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, CreatedOn = _clock.Now.UtcDateTime, DefinitionId = DefinitionId, Policy = (int)policy, ReviewerKind = (int)kind,
				ReviewerId = reviewerId, AllowSubmitterReview = allowSubmitter, DueMinutes = dueMinutes, ApprovalSignatureLevel = signatureLevel, UpdatedOn = _clock.Now.UtcDateTime, Revision = 1
			});

		private async Task<ChecklistReview> Opened(int failed = 1, string submitter = Submitter)
		{
			var completion = Run(failed, submitter);
			await Service().OnRunSubmittedAsync(Dept, completion, submitter);
			return _rows.Of<ChecklistReview>().Single(r => r.CompletionId == completion);
		}

		private ChecklistReview Stored(string id) => _rows.Of<ChecklistReview>().Single(r => r.Id == id);

		private static async Task<DepartmentTaskException> Refused(Func<Task> action)
		{
			try { await action(); }
			catch (DepartmentTaskException ex) { return ex; }
			throw new AssertionException("Expected a DepartmentTaskException.");
		}

		private void NoChecklistWrites()
		{
			_checklists.Verify(c => c.WriteAsync(It.IsAny<ChecklistCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
			_checklists.Verify(c => c.WriteAsync(It.IsAny<ChecklistCompletionItem>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
			_checklists.Verify(c => c.WriteAsync(It.IsAny<ChecklistOccurrence>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
			_checklists.Verify(c => c.ReplaceAnswersAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<IEnumerable<ChecklistCompletionItem>>(), It.IsAny<CancellationToken>()), Times.Never);
			_checklists.Verify(c => c.DeleteFileAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- gate

		[TestCase(false, true)]
		[TestCase(true, false)]
		public async Task Reads_answer_404_without_workforce_pro_or_the_reviews_flag(bool offered, bool flag)
		{
			_access = Access(WorkforceProSubscriptionStates.Active, offered);
			_reviewsFlag = flag;
			var service = Service();

			(await Refused(() => service.GetInboxAsync(As(Reviewer)))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 404 && e.Code == "ReviewsUnavailable");
			(await Refused(() => service.GetForCompletionAsync(As(Reviewer), Run(1)))).StatusCode.Should().Be(404);
			(await Refused(() => service.GetPolicyAsync(As(Admin), DefinitionId))).StatusCode.Should().Be(404);
		}

		[Test]
		public async Task A_flag_that_cannot_be_read_fails_closed()
		{
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceReviews, Dept)).ThrowsAsync(new InvalidOperationException("flags down"));
			(await Refused(() => Service().GetInboxAsync(As(Reviewer)))).StatusCode.Should().Be(404);
		}

		[Test]
		public async Task A_lapsed_add_on_still_reads_but_every_write_is_refused_402()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			_access = Access(WorkforceProSubscriptionStates.None);
			var service = Service();

			(await service.GetInboxAsync(As(Reviewer))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.ChecklistRuns, "nobody holds a licensed seat after a lapse");
			(await service.GetForCompletionAsync(As(Reviewer), review.CompletionId)).CanAcknowledge.Should().BeFalse();
			(await Refused(() => service.AcknowledgeAsync(As(Reviewer), review.Id, 1, null))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 402 && e.Code == "WorkforceProRequired");
			(await Refused(() => service.BatchAcknowledgeAsync(As(Reviewer), new[] { review.Id }))).StatusCode.Should().Be(402);
			(await Refused(() => service.SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput { Policy = 2, ReviewerKind = 1, ReviewerId = "7", Revision = 1 }))).StatusCode.Should().Be(402);
			(await Refused(() => service.StartCorrectionAsync(As(Submitter), review.Id))).StatusCode.Should().Be(402);
		}

		[TestCase(Member, 403, "PermissionRequired")]
		[TestCase(Unseated, 403, "SeatRequired")]
		[TestCase(Submitter, 403, "SeparationOfDuties")]
		public async Task Reviewing_needs_the_reviewer_rule_the_acting_members_seat_and_separation_of_duties(string actor, int status, string code)
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened(submitter: Submitter);

			var refusal = await Refused(() => Service().AcknowledgeAsync(As(actor), review.Id, review.Revision, null));

			refusal.StatusCode.Should().Be(status);
			refusal.Code.Should().Be(code);
			Stored(review.Id).State.Should().Be((int)ChecklistReviewStates.Pending);
		}

		[TestCase(Reviewer)]
		[TestCase(Admin)]
		public async Task A_role_reviewer_or_a_department_admin_with_a_seat_reviews(string actor)
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();

			var done = await Service().AcknowledgeAsync(As(actor), review.Id, review.Revision, null);

			done.State.Should().Be((int)ChecklistReviewStates.Acknowledged);
			Stored(review.Id).ReviewedByUserId.Should().Be(actor);
			Stored(review.Id).Revision.Should().Be(review.Revision + 1);
		}

		[Test]
		public async Task Group_admin_and_person_reviewers_are_matched_by_their_rule()
		{
			Policy(ChecklistReviewPolicies.All, ChecklistReviewerKinds.GroupAdmins, GroupId.ToString());
			var review = await Opened();
			(await Refused(() => Service().AcknowledgeAsync(As(Reviewer), review.Id, 1, null))).Code.Should().Be("PermissionRequired", "a role holder is not the group's admin");
			(await Service().AcknowledgeAsync(As(GroupAdmin), review.Id, 1, null)).State.Should().Be((int)ChecklistReviewStates.Acknowledged);

			_rows.All.RemoveAll(r => r is ChecklistReviewPolicy);
			Policy(ChecklistReviewPolicies.All, ChecklistReviewerKinds.Person, GroupAdmin);
			var person = await Opened();
			(await Refused(() => Service().ApproveAsync(As(Reviewer), person.Id, 1, null))).Code.Should().Be("PermissionRequired");
			(await Service().ApproveAsync(As(GroupAdmin), person.Id, 1, null)).State.Should().Be((int)ChecklistReviewStates.Approved);
		}

		[Test]
		public async Task A_policy_that_allows_it_lets_the_submitter_review_their_own_run()
		{
			Policy(ChecklistReviewPolicies.All, allowSubmitter: true);
			var review = await Opened(submitter: Submitter);

			(await Service().AcknowledgeAsync(As(Submitter), review.Id, review.Revision, null)).State.Should().Be((int)ChecklistReviewStates.Acknowledged);
		}

		// ---------------------------------------------------------------- opening a review

		[TestCase(ChecklistReviewPolicies.FailedOnly, 0, false)]
		[TestCase(ChecklistReviewPolicies.FailedOnly, 2, true)]
		[TestCase(ChecklistReviewPolicies.All, 0, true)]
		[TestCase(ChecklistReviewPolicies.None, 3, false)]
		public async Task The_policy_decides_by_the_runs_failed_items(ChecklistReviewPolicies policy, int failed, bool opened)
		{
			Policy(policy);
			var completion = Run(failed);

			await Service().OnRunSubmittedAsync(Dept, completion, Submitter);

			_rows.Of<ChecklistReview>().Any(r => r.CompletionId == completion).Should().Be(opened);
			if (opened) _rows.Of<ChecklistReview>().Single().FailedItemCount.Should().Be(failed);
		}

		[Test]
		public async Task A_checklist_without_a_policy_is_never_reviewed()
		{
			await Service().OnRunSubmittedAsync(Dept, Run(3), Submitter);
			_rows.All.Should().BeEmpty();
			_published.Should().BeEmpty();
		}

		[Test]
		public async Task Runs_submitted_while_unlicensed_are_never_reviewed_not_even_after_renewal()
		{
			Policy(ChecklistReviewPolicies.All, dueMinutes: 10);
			_access = Access(WorkforceProSubscriptionStates.None);
			var completion = Run(2);
			await Service().OnRunSubmittedAsync(Dept, completion, Submitter);
			_reviewsFlag = false; _access = Access(WorkforceProSubscriptionStates.Active);
			await Service().OnRunSubmittedAsync(Dept, Run(2), Submitter);

			_reviewsFlag = true;
			_clock.Now = _clock.Now.AddDays(1);
			(await Service().SweepDepartmentAsync(Dept)).Should().Be(0);
			(await Service().GetInboxAsync(As(Reviewer))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns).Count.Should().Be(0);
			_rows.Of<ChecklistReview>().Should().BeEmpty("nothing replays on renewal (REQ-G2-07)");
			_published.Should().BeEmpty();
			_sent.Should().BeEmpty();
		}

		[Test]
		public async Task Opening_snapshots_the_policy_notifies_seated_reviewers_and_raises_requested_without_names_or_comments()
		{
			Policy(ChecklistReviewPolicies.FailedOnly, dueMinutes: 90);
			var review = await Opened(failed: 2);

			review.State.Should().Be((int)ChecklistReviewStates.Pending);
			review.SubmitterUserId.Should().Be(Submitter);
			review.DueOn.Should().Be(_clock.Now.UtcDateTime.AddMinutes(90));
			review.ReviewerKind.Should().Be((int)ChecklistReviewerKinds.Role);
			review.ReviewerId.Should().Be("7");
			_rows.Of<ChecklistReviewAction>().Should().ContainSingle(a => a.ReviewId == review.Id && a.Kind == (int)ChecklistReviewActionKinds.Requested);

			_sent.Select(s => s.User).Should().BeEquivalentTo(new[] { Reviewer }, "the unseated role holder cannot act and the submitter never reviews their own run");
			_sent.Single().Title.Should().Be("Checklist run to review: Engine daily check");
			_sent.Single().Message.Should().Contain("/User/Checklists/CompletionDetail/" + review.CompletionId);
			var raised = _published.Should().ContainSingle().Subject;
			raised.Change.Should().Be(ChecklistReviewWorkflowChanges.Requested);
			raised.Trigger.Should().Be(WorkflowTriggerEventType.ChecklistReviewRequested);
			raised.FailedItemCount.Should().Be(2);
			raised.ReviewPolicy.Should().Be("FailedOnly");
			raised.ForUserId.Should().BeNull("a role has no one member");
			JsonConvert.SerializeObject(raised).Should().NotContain("Engine daily check");
			_audits.Should().BeEmpty("opening a review is a routine system step (the action log is its record)");

			// A policy change applies to runs submitted afterwards: the open review keeps its snapshot.
			_rows.Of<ChecklistReviewPolicy>().Single().DueMinutes = 5;
			Stored(review.Id).DueOn.Should().Be(_clock.Now.UtcDateTime.AddMinutes(90));
		}

		[Test]
		public async Task The_hook_opens_one_review_per_run_and_only_for_submitted_runs()
		{
			Policy(ChecklistReviewPolicies.All);
			var completion = Run(0);
			await Service().OnRunSubmittedAsync(Dept, completion, Submitter);
			await Service().OnRunSubmittedAsync(Dept, completion, Submitter);
			_rows.Of<ChecklistReview>().Should().ContainSingle();

			await Service().OnRunSubmittedAsync(Dept, Run(1, state: ChecklistRunState.AwaitingWitness), Submitter);
			await Service().OnRunSubmittedAsync(Dept, Run(1, state: ChecklistRunState.InProgress), Submitter);
			await Service().OnRunSubmittedAsync(Dept, "not-a-guid", Submitter);
			_rows.Of<ChecklistReview>().Should().ContainSingle("a run awaiting its witness is reviewed once witnessed");
		}

		[Test]
		public async Task The_hook_never_throws()
		{
			Policy(ChecklistReviewPolicies.All);
			_checklists.Setup(c => c.GetAsync<ChecklistCompletion>(Dept, It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("database down"));
			await FluentActions.Awaiting(() => Service().OnRunSubmittedAsync(Dept, Guid.NewGuid().ToString("D"), Submitter)).Should().NotThrowAsync();

			_workforcePro.Setup(a => a.GetAccessAsync(Dept)).ThrowsAsync(new InvalidOperationException("billing down"));
			await FluentActions.Awaiting(() => Service().OnRunSubmittedAsync(Dept, Guid.NewGuid().ToString("D"), Submitter)).Should().NotThrowAsync();
			_rows.Of<ChecklistReview>().Should().BeEmpty();
		}

		// ---------------------------------------------------------------- decisions

		[Test]
		public async Task Return_seals_the_comment_in_the_action_audits_ids_only_tells_the_submitter_and_raises_returned_without_it()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			_sent.Clear(); _published.Clear();

			var returned = await Service().ReturnAsync(As(Reviewer), review.Id, review.Revision, Comment);

			returned.State.Should().Be((int)ChecklistReviewStates.Returned);
			var action = _rows.Of<ChecklistReviewAction>().Single(a => a.Kind == (int)ChecklistReviewActionKinds.Returned);
			action.Content.Should().Contain(Comment, "the comment is the action's private Content (sealed through ADP for protected departments)");
			_write.Verify(w => w.PrepareRecordsEntityWriteAsync(Dept, It.IsAny<ChecklistReviewAction>(), It.IsAny<ChecklistReviewAction>(), It.IsAny<string>(),
				It.IsAny<IReadOnlyDictionary<string, (Func<ChecklistReviewAction, string> Get, Action<ChecklistReviewAction, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(),
				Reviewer, false, It.IsAny<CancellationToken>()), Times.Once);

			var audit = _audits.Should().ContainSingle().Subject;
			audit.LogType.Should().Be((int)AuditLogTypes.ChecklistReviewReturned);
			audit.Data.Should().NotContain(Comment).And.Contain(review.Id).And.Contain(Submitter);
			audit.IpAddress.Should().Be("10.0.0.9");
			audit.UserAgent.Should().Be("tests");

			var raised = _published.Should().ContainSingle().Subject;
			raised.Change.Should().Be(ChecklistReviewWorkflowChanges.Returned);
			raised.ForUserId.Should().Be(Submitter);
			raised.ReviewerUserId.Should().Be(Reviewer);
			JsonConvert.SerializeObject(raised).Should().NotContain("gauge");

			_sent.Should().ContainSingle(s => s.User == Submitter && s.Title == "Checklist run returned for correction: Engine daily check");
			_sent.Single().Message.Should().NotContain("gauge");
			NoChecklistWrites();
		}

		[Test]
		public async Task Return_needs_a_comment_and_an_unprotectable_comment_is_refused()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			(await Refused(() => Service().ReturnAsync(As(Reviewer), review.Id, review.Revision, "  "))).Code.Should().Be("NoteRequired");

			_write.Setup(w => w.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<ChecklistReviewAction>(), It.IsAny<ChecklistReviewAction>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<ChecklistReviewAction, string> Get, Action<ChecklistReviewAction, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(ProtectedWriteResult.Allowed(isProtected: true));
			(await Refused(() => Service().ReturnAsync(As(Reviewer), review.Id, review.Revision, Comment))).Code.Should().Be("ProtectedDataRequired");
			Stored(review.Id).State.Should().Be((int)ChecklistReviewStates.Pending);
			_uow.Verify(u => u.DiscardChanges(), Times.AtLeastOnce);
		}

		[Test]
		public async Task A_stale_revision_conflicts_and_a_decided_review_is_closed()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			(await Refused(() => Service().AcknowledgeAsync(As(Reviewer), review.Id, review.Revision + 4, null))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 409 && e.Code == "Conflict");

			await Service().AcknowledgeAsync(As(Reviewer), review.Id, review.Revision, "Looks good");
			(await Refused(() => Service().ApproveAsync(As(Admin), review.Id, review.Revision + 1, null))).Code.Should().Be("ReviewClosed");
			_audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.ChecklistReviewsBatchAcknowledged).Which.Data.Should().NotContain("Looks good");
			_published.Should().Contain(e => e.Change == ChecklistReviewWorkflowChanges.Acknowledged && e.ForUserId == Submitter);
		}

		/// <summary>The real signing layer behind the review service's signature mock (records in memory, the strict step-up policy), with the review
		/// approval's artifact source so verification recomputes the hash from the stored review and run.</summary>
		private (SignatureService Service, Dictionary<int, SignatureRecord> Stored) RealSignatures()
		{
			var stored = new Dictionary<int, SignatureRecord>();
			var records = new Mock<ISignatureRecordsRepository>();
			records.Setup(x => x.InsertAsync(It.IsAny<SignatureRecord>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((SignatureRecord r, CancellationToken _, bool __) => { r.SignatureRecordId = 700 + stored.Count; stored[r.SignatureRecordId] = r; return r; });
			records.Setup(x => x.GetByIdForDepartmentAsync(It.IsAny<int>(), It.IsAny<int>())).ReturnsAsync((int department, int id) => stored.TryGetValue(id, out var r) && r.DepartmentId == department ? r : null);
			var service = new SignatureService(records.Object, Mock.Of<IProtocolVersionsRepository>(), Mock.Of<IPersonnelCertificationRepository>(), _profiles.Object, _roles.Object,
				Mock.Of<IEventAggregator>(), Mock.Of<IProtocolVersionFilesRepository>(), Resgrid.Tests.Security.StepUpTestPolicies.Strict(),
				new Lazy<IEnumerable<ISignatureArtifactSource>>(() => new ISignatureArtifactSource[] { new ChecklistReviewApprovalArtifactSource(_rows, _checklists.Object) }));
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Returns((SignatureRequest request, SignatureProof proof, CancellationToken ct) => service.SignAsync(request, proof, ct));
			_signatures.Setup(s => s.GetByIdAsync(It.IsAny<int>(), It.IsAny<int>())).Returns((int department, int id) => service.GetByIdAsync(department, id));
			return (service, stored);
		}

		[Test]
		public async Task An_L1_approval_signs_the_review_with_the_session_and_the_signature_verifies()
		{
			((int)SignatureSubjectKinds.ChecklistReview).Should().Be(31, "29 is ShiftLogHandover, 30 DepartmentTaskCompletion");
			SignatureUse.ChecklistReview.SubjectKind.Should().Be(SignatureSubjectKinds.ChecklistReview);
			SignatureUse.ChecklistReview.Intent.Should().Be(SignatureIntents.Review);
			Policy(ChecklistReviewPolicies.All, signatureLevel: (int)SignatureLevels.Attest);
			var review = await Opened();
			var (signatures, stored) = RealSignatures();

			(await Service().GetForCompletionAsync(As(Reviewer), review.CompletionId)).CanApprove.Should().BeTrue("the review signature subject exists");
			(await Refused(() => Service().ApproveSignedAsync(As(Reviewer), review.Id, review.Revision, null, SignatureProof.SessionOnly(GroupAdmin))))
				.Should().Match<DepartmentTaskException>(e => e.StatusCode == 409 && e.Code == "SignatureRequired", "a proof for someone else is no proof");
			stored.Should().BeEmpty();

			var approved = await Service().ApproveSignedAsync(As(Reviewer), review.Id, review.Revision, "Looks right", SignatureProof.SessionOnly(Reviewer));

			approved.State.Should().Be((int)ChecklistReviewStates.Approved);
			var record = stored.Values.Single();
			Stored(review.Id).SignatureId.Should().Be(record.SignatureRecordId.ToString());
			record.SubjectKind.Should().Be((int)SignatureSubjectKinds.ChecklistReview);
			record.SubjectId.Should().Be(review.Id);
			record.SignerUserId.Should().Be(Reviewer);
			record.Level.Should().Be((int)SignatureLevels.Attest);
			record.StatementText.Should().Be(ChecklistReviewService.DefaultApprovalStatement);
			record.ArtifactSha256.Should().Be(SignaturePolicy.HashArtifact(ChecklistReviewService.ApprovalArtifact(review, "HASH-" + review.CompletionId)));
			(await signatures.VerifyAsync(Dept, record.SignatureRecordId)).State.Should().Be(SignatureVerificationStates.Valid, "the review's GUID resolves through its artifact source");
			_audits.Single(a => a.LogType == (int)AuditLogTypes.ChecklistReviewApproved).Data.Should().Contain("\"SignatureLevel\":" + (int)SignatureLevels.Attest);
			_published.Single(e => e.Change == ChecklistReviewWorkflowChanges.Approved).SignatureLevel.Should().Be((int)SignatureLevels.Attest);
			NoChecklistWrites();
		}

		[Test]
		public async Task An_L2_approval_needs_a_fresh_step_up_and_signs_at_L2()
		{
			Policy(ChecklistReviewPolicies.All, signatureLevel: (int)SignatureLevels.StepUp);
			var review = await Opened();
			var (signatures, stored) = RealSignatures();

			(await Refused(() => Service().ApproveSignedAsync(As(Reviewer), review.Id, review.Revision, null, SignatureProof.SessionOnly(Reviewer))))
				.Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "SignatureStepUpRequired");
			Stored(review.Id).State.Should().Be((int)ChecklistReviewStates.Pending);
			stored.Should().BeEmpty("a refused signature stores nothing");

			var proof = new SignatureProof { UserId = Reviewer, StepUpVerifiedOnUtc = DateTime.UtcNow.AddMinutes(-1), StepUpMethod = 1 };
			(await Service().ApproveSignedAsync(As(Reviewer), review.Id, review.Revision, null, proof)).State.Should().Be((int)ChecklistReviewStates.Approved);
			var record = stored.Values.Single();
			record.Level.Should().Be((int)SignatureLevels.StepUp);
			record.Method.Should().Be((int)SignatureMethods.StepUp);
			(await signatures.VerifyAsync(Dept, record.SignatureRecordId)).State.Should().Be(SignatureVerificationStates.Valid);

			// A signature record made elsewhere for this review still binds through the plain Approve path; a session-level record never satisfies L2.
			Policy(ChecklistReviewPolicies.All, signatureLevel: (int)SignatureLevels.StepUp);
			var second = await Opened();
			var session = await signatures.SignAsync(new SignatureRequest
			{
				DepartmentId = Dept, Use = SignatureUse.ChecklistReview, SubjectId = second.Id, RevisionId = "1", StatementText = "ok",
				ArtifactSha256 = SignaturePolicy.HashArtifact(ChecklistReviewService.ApprovalArtifact(second, "HASH-" + second.CompletionId))
			}, SignatureProof.SessionOnly(Reviewer));
			(await Refused(() => Service().ApproveAsync(As(Reviewer), second.Id, second.Revision, null, session.Record.SignatureRecordId.ToString()))).Code.Should().Be("SignatureInvalid");
		}

		[Test]
		public async Task A_policy_without_a_signature_level_approves_without_signing_and_a_level_can_now_be_saved()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			(await Service().ApproveSignedAsync(As(Reviewer), review.Id, review.Revision, null, SignatureProof.SessionOnly(Reviewer))).State.Should().Be((int)ChecklistReviewStates.Approved);
			_signatures.Verify(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()), Times.Never);
			Stored(review.Id).SignatureId.Should().BeNull();

			var saved = await Service().SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput
			{
				Policy = 2, ReviewerKind = 1, ReviewerId = "7", ApprovalSignatureLevel = (int)SignatureLevels.Attest, Revision = 1
			});
			saved.ApprovalSignatureLevel.Should().Be((int)SignatureLevels.Attest);
		}

		[Test]
		public async Task The_training_lane_takes_the_LMS_grading_queue_through_its_lane_source()
		{
			_lmsGate.Setup(g => g.GetActorAsync(Dept, Reviewer)).ReturnsAsync(new Resgrid.Model.Lms.LmsActor
			{
				DepartmentId = Dept, UserId = Reviewer, IsCurrentMember = true, CanGrade = true, Gate = new Resgrid.Model.Lms.LmsDepartmentGate { FlagOn = true }
			});
			_lmsAssessments.Setup(a => a.GetGradingQueueAsync(It.IsAny<Resgrid.Model.Lms.LmsActor>())).ReturnsAsync(new List<Resgrid.Model.Lms.LmsGradingItem>
			{
				new Resgrid.Model.Lms.LmsGradingItem { CourseTitle = "Pump ops", LessonTitle = "Final", Attempt = new Resgrid.Model.Lms.LmsAssessmentAttempt { LmsAssessmentAttemptId = 41, UserId = Member, SubmittedOn = _clock.Now.UtcDateTime } }
			});

			var lane = (await Service().GetInboxAsync(As(Reviewer))).Lanes.Single(l => l.Lane == ReviewInboxLanes.TrainingSubmissions);
			lane.Items.Single().Id.Should().Be("41");
			lane.Items.Single().Label.Should().Be("Pump ops · Final");
			lane.Items.Single().Path.Should().Be(LmsGradingReviewInboxSource.GradingPath);

			_lmsGate.Setup(g => g.GetActorAsync(Dept, Reviewer)).ReturnsAsync(new Resgrid.Model.Lms.LmsActor { DepartmentId = Dept, UserId = Reviewer, IsCurrentMember = true, CanGrade = true, Gate = new Resgrid.Model.Lms.LmsDepartmentGate { FlagOn = false } });
			(await Service().GetInboxAsync(As(Reviewer))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.TrainingSubmissions, "the LMS flag off keeps the grading lane out");
		}

		[Test]
		public async Task Batch_acknowledge_skips_runs_with_a_failed_item_and_runs_the_actor_may_not_review()
		{
			Policy(ChecklistReviewPolicies.All);
			var clean = await Opened(failed: 0);
			var failed = await Opened(failed: 1);
			var own = await Opened(failed: 0, submitter: Reviewer);
			_published.Clear();

			var count = await Service().BatchAcknowledgeAsync(As(Reviewer), new[] { clean.Id, failed.Id, own.Id, "missing" });

			count.Should().Be(1);
			Stored(clean.Id).State.Should().Be((int)ChecklistReviewStates.Acknowledged);
			Stored(failed.Id).State.Should().Be((int)ChecklistReviewStates.Pending, "batch acknowledge never covers a run with a failed item");
			Stored(own.Id).State.Should().Be((int)ChecklistReviewStates.Pending, "separation of duties");
			var audit = _audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.ChecklistReviewsBatchAcknowledged).Subject;
			audit.Data.Should().Contain("\"Count\":1").And.Contain(clean.Id).And.NotContain(failed.Id);
			_published.Should().ContainSingle(e => e.ReviewId == clean.Id && e.Change == ChecklistReviewWorkflowChanges.Acknowledged);
			(await Refused(() => Service().BatchAcknowledgeAsync(As(Unseated), new[] { failed.Id }))).Code.Should().Be("SeatRequired");
			(await Refused(() => Service().BatchAcknowledgeAsync(As(Reviewer), Enumerable.Range(0, 201).Select(i => Guid.NewGuid().ToString("D")).ToList()))).Code.Should().Be("TooMany");
			NoChecklistWrites();
		}

		// ---------------------------------------------------------------- correction runs

		[Test]
		public async Task A_returned_run_gets_a_correction_run_linked_both_ways_while_the_returned_run_is_untouched()
		{
			Policy(ChecklistReviewPolicies.FailedOnly);
			var review = await Opened(failed: 1);
			await Service().ReturnAsync(As(Reviewer), review.Id, review.Revision, Comment);
			var returnedHash = _completions[review.CompletionId].SubmissionHash;
			string started = null;
			_runs.Setup(r => r.StartAsync(It.IsAny<ChecklistActor>(), DefinitionId, "77", It.IsAny<string>()))
				.ReturnsAsync((ChecklistActor actor, string _, string _, string id) => { actor.UserId.Should().Be(Submitter); return started = id; });

			(await Refused(() => Service().StartCorrectionAsync(As(Reviewer), review.Id))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "SubmitterOnly");
			var correction = await Service().StartCorrectionAsync(As(Submitter), review.Id);
			var again = await Service().StartCorrectionAsync(As(Submitter), review.Id);

			correction.Should().Be(started).And.Be(again, "a retry opens the same run");
			Stored(review.Id).CorrectedByCompletionId.Should().Be(correction);
			_runs.Verify(r => r.StartAsync(It.IsAny<ChecklistActor>(), DefinitionId, "77", correction), Times.Exactly(2));

			// The correction run is submitted clean: still reviewed (the reviewer asked for it), linked to the returned run.
			_completions[correction] = new ChecklistCompletion
			{
				Id = correction, DepartmentId = Dept, ParentId = DefinitionId, VersionId = VersionId, OccurrenceId = OccurrenceId, CreatedBy = Submitter,
				State = (int)ChecklistRunState.Submitted, SubmittedOn = _clock.Now.UtcDateTime, TargetId = "77"
			};
			await Service().OnRunSubmittedAsync(Dept, correction, Submitter);

			var next = _rows.Of<ChecklistReview>().Single(r => r.CompletionId == correction);
			next.CorrectsCompletionId.Should().Be(review.CompletionId);
			next.State.Should().Be((int)ChecklistReviewStates.Pending);
			_rows.Of<ChecklistReviewAction>().Should().ContainSingle(a => a.ReviewId == review.Id && a.Kind == (int)ChecklistReviewActionKinds.CorrectionLinked);
			Stored(review.Id).State.Should().Be((int)ChecklistReviewStates.Returned);
			_completions[review.CompletionId].SubmissionHash.Should().Be(returnedHash);
			_published.Should().Contain(e => e.Change == ChecklistReviewWorkflowChanges.Requested && e.CorrectsCompletionId == review.CompletionId);
			NoChecklistWrites();
		}

		[Test]
		public async Task A_correction_run_opens_with_the_returned_answers_for_the_items_the_form_still_has()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			await Service().ReturnAsync(As(Reviewer), review.Id, review.Revision, Comment);
			_runs.Setup(r => r.StartAsync(It.IsAny<ChecklistActor>(), DefinitionId, "77", It.IsAny<string>())).ReturnsAsync((ChecklistActor _, string _, string _, string id) => id);
			var keep = Guid.NewGuid().ToString("D"); var gone = Guid.NewGuid().ToString("D");
			_runs.Setup(r => r.GetRunAsync(It.IsAny<ChecklistActor>(), It.Is<string>(id => id != review.CompletionId))).ReturnsAsync(new ChecklistRunView
			{
				Completion = new ChecklistCompletion { State = (int)ChecklistRunState.InProgress, Revision = 1 },
				Form = new ChecklistForm { Sections = { new ChecklistSection { Items = { new ChecklistItem { Id = keep } } } } }, Input = new ChecklistRunInput()
			});
			_runs.Setup(r => r.GetRunAsync(It.IsAny<ChecklistActor>(), review.CompletionId)).ReturnsAsync(new ChecklistRunView
			{
				Input = new ChecklistRunInput { Answers = { new ChecklistAnswer { ItemId = keep, Value = "fail" }, new ChecklistAnswer { ItemId = gone, Value = "pass" } } }
			});
			ChecklistRunInput saved = null;
			_runs.Setup(r => r.SaveRunAsync(It.IsAny<ChecklistActor>(), It.IsAny<string>(), It.IsAny<ChecklistRunInput>(), false))
				.Callback((ChecklistActor _, string _, ChecklistRunInput input, bool _) => saved = input).ReturnsAsync(2);

			await Service().StartCorrectionAsync(As(Submitter), review.Id);

			saved.Should().NotBeNull();
			saved.Revision.Should().Be(1);
			saved.Answers.Select(a => a.ItemId).Should().Equal(keep);
			_runs.Verify(r => r.SaveRunAsync(It.IsAny<ChecklistActor>(), It.IsAny<string>(), It.IsAny<ChecklistRunInput>(), true), Times.Never);
		}

		[Test]
		public async Task Only_a_returned_review_can_start_a_correction()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			(await Refused(() => Service().StartCorrectionAsync(As(Submitter), review.Id))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 409 && e.Code == "ReviewNotReturned");
			_runs.Verify(r => r.StartAsync(It.IsAny<ChecklistActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		// ---------------------------------------------------------------- the sweep

		[Test]
		public async Task Overdue_is_raised_once_with_one_notice_to_the_reviewers()
		{
			Policy(ChecklistReviewPolicies.All, dueMinutes: 30);
			var review = await Opened();
			_sent.Clear(); _published.Clear();

			_clock.Now = _clock.Now.AddMinutes(20);
			(await Service().SweepDepartmentAsync(Dept)).Should().Be(0, "not due yet");
			(await Service().SweepDepartmentsAsync(0)).Should().BeEmpty();

			_clock.Now = _clock.Now.AddMinutes(15);
			(await Service().SweepDepartmentsAsync(0)).Should().Equal(Dept);
			(await Service().SweepDepartmentAsync(Dept)).Should().Be(1);
			(await Service().SweepDepartmentAsync(Dept)).Should().Be(0, "a re-run raises nothing");

			Stored(review.Id).OverdueRaisedOn.Should().Be(_clock.Now.UtcDateTime);
			_rows.Of<ChecklistReviewAction>().Should().ContainSingle(a => a.Kind == (int)ChecklistReviewActionKinds.Overdue);
			_published.Should().ContainSingle().Which.Change.Should().Be(ChecklistReviewWorkflowChanges.Overdue);
			_sent.Should().ContainSingle(s => s.User == Reviewer && s.Title == "Checklist review overdue: Engine daily check");
			(await Service().SweepDepartmentsAsync(0)).Should().BeEmpty();
		}

		[Test]
		public async Task The_sweep_does_nothing_while_unlicensed_or_the_flag_is_off()
		{
			Policy(ChecklistReviewPolicies.All, dueMinutes: 1);
			await Opened();
			_clock.Now = _clock.Now.AddHours(1);
			_access = Access(WorkforceProSubscriptionStates.None);
			(await Service().SweepDepartmentAsync(Dept)).Should().Be(0);
			_access = Access(WorkforceProSubscriptionStates.Active); _reviewsFlag = false;
			(await Service().SweepDepartmentAsync(Dept)).Should().Be(0);
			_rows.Of<ChecklistReview>().Single().OverdueRaisedOn.Should().BeNull();
		}

		// ---------------------------------------------------------------- policy

		[Test]
		public async Task Saving_a_policy_needs_manage_checklists_and_a_seat_validates_the_reviewer_and_audits_the_change()
		{
			var input = new ChecklistReviewPolicyInput { Policy = (int)ChecklistReviewPolicies.FailedOnly, ReviewerKind = (int)ChecklistReviewerKinds.Role, ReviewerId = "7", DueMinutes = 60 };
			(await Refused(() => Service().SavePolicyAsync(As(Unseated), DefinitionId, input))).Code.Should().Be("SeatRequired");
			_canManageChecklists = false;
			(await Refused(() => Service().SavePolicyAsync(As(Reviewer), DefinitionId, input))).Code.Should().Be("PermissionRequired");
			_canManageChecklists = true;
			(await Refused(() => Service().SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 1, ReviewerId = "99" }))).Code.Should().Be("ReviewerNotFound");
			(await Refused(() => Service().SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 3, ReviewerId = "ghost" }))).Code.Should().Be("ReviewerNotFound");
			(await Refused(() => Service().SavePolicyAsync(As(Admin), DefinitionId, new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 4, ReviewerId = "1" }))).Code.Should().Be("ReviewerNotSupported");
			(await Refused(() => Service().SavePolicyAsync(As(Admin), Guid.NewGuid().ToString("D"), input))).Code.Should().Be("ChecklistNotFound");

			var saved = await Service().SavePolicyAsync(As(Admin), DefinitionId, input);
			saved.Revision.Should().Be(1);
			(await Service().GetPolicyAsync(As(Member), DefinitionId)).DueMinutes.Should().Be(60);
			(await Refused(() => Service().SavePolicyAsync(As(Admin), DefinitionId, input))).Code.Should().Be("Conflict", "the form carried revision 0");
			input.Revision = 1; input.ReviewerKind = (int)ChecklistReviewerKinds.Person; input.ReviewerId = GroupAdmin.ToUpperInvariant();
			(await Service().SavePolicyAsync(As(Admin), DefinitionId, input)).ReviewerId.Should().Be(GroupAdmin, "the member's stored id is kept");
			_audits.Where(a => a.LogType == (int)AuditLogTypes.ChecklistReviewPolicyChanged).Should().HaveCount(2);
			_rows.Of<ChecklistReviewPolicy>().Should().ContainSingle();
		}

		[Test]
		public async Task A_definition_without_a_policy_reads_as_no_review()
		{
			var policy = await Service().GetPolicyAsync(As(Member), DefinitionId);
			policy.Policy.Should().Be((int)ChecklistReviewPolicies.None);
			policy.Revision.Should().Be(0);
		}

		// ---------------------------------------------------------------- the completion page

		[Test]
		public async Task The_completion_view_shows_the_timeline_with_notes_and_the_actors_flags()
		{
			Policy(ChecklistReviewPolicies.All);
			var review = await Opened();
			(await Service().GetForCompletionAsync(As(Reviewer), review.CompletionId)).Should().Match<ChecklistReviewView>(v => v.CanAcknowledge && v.CanReturn && v.CanApprove);
			(await Service().GetForCompletionAsync(As(Submitter), review.CompletionId)).Should().Match<ChecklistReviewView>(v => !v.CanAcknowledge && !v.CanReturn && !v.CanApprove);
			(await Refused(() => Service().GetForCompletionAsync(As(Member), review.CompletionId))).StatusCode.Should().Be(404, "a member who cannot read the run does not see its review");

			_clock.Now = _clock.Now.AddMinutes(5);
			await Service().ReturnAsync(As(Reviewer), review.Id, review.Revision, Comment);
			var view = await Service().GetForCompletionAsync(As(Submitter), review.CompletionId);
			view.Review.State.Should().Be((int)ChecklistReviewStates.Returned);
			view.Actions.Select(a => a.Kind).Should().Equal((int)ChecklistReviewActionKinds.Requested, (int)ChecklistReviewActionKinds.Returned);
			view.Actions.Last().Note.Should().Be(Comment);
			view.PrivateRedacted.Should().BeFalse();

			// Protected department, no grant: the plaintext comment is never handed out.
			ReadReturns(new ProtectedReadResult { IsProtected = true });
			var redacted = await Service().GetForCompletionAsync(As(Submitter), review.CompletionId);
			redacted.PrivateRedacted.Should().BeTrue();
			redacted.Actions.Last().NoteRedacted.Should().BeTrue();
			JsonConvert.SerializeObject(redacted).Should().NotContain("gauge");
		}

		[Test]
		public async Task A_run_without_a_review_has_no_view()
		{
			(await Service().GetForCompletionAsync(As(Reviewer), Run(1))).Should().BeNull();
		}

		// ---------------------------------------------------------------- the inbox

		[Test]
		public async Task The_checklist_lane_lists_the_pending_runs_the_actor_reviews_never_their_own()
		{
			Policy(ChecklistReviewPolicies.All, dueMinutes: 10);
			var theirs = await Opened(failed: 2);
			var mine = await Opened(failed: 0, submitter: Reviewer);
			_clock.Now = _clock.Now.AddMinutes(11);

			var lane = (await Service().GetInboxAsync(As(Reviewer))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns);
			lane.Count.Should().Be(1);
			var item = lane.Items.Single();
			item.Id.Should().Be(theirs.Id);
			item.Label.Should().Be("Engine daily check · Engine 1");
			item.FailedItemCount.Should().Be(2);
			item.Overdue.Should().BeTrue();
			item.SubmittedByUserId.Should().Be(Submitter);
			item.Path.Should().Be("/User/Checklists/CompletionDetail/" + theirs.CompletionId);

			(await Service().GetInboxAsync(As(Admin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns).Count.Should().Be(2, "department admins review every run");
			(await Service().GetInboxAsync(As(GroupAdmin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns).Count.Should().Be(0, "a seated member the rule does not name");
			Stored(mine.Id).State.Should().Be((int)ChecklistReviewStates.Pending);
		}

		[Test]
		public async Task Without_a_seat_the_workforce_pro_lanes_are_hidden_and_the_free_lanes_stay()
		{
			Policy(ChecklistReviewPolicies.All);
			await Opened();
			_approvals.Setup(a => a.GetInboxAsync(Dept, Unseated)).ReturnsAsync(new List<ApprovalInboxItem>
			{
				new ApprovalInboxItem { ApprovalRequestId = 9, Title = "Purchase request 26-0009", StepLabel = "Chief", SubmittedOn = _clock.Now.UtcDateTime, ExpiresOn = _clock.Now.UtcDateTime.AddDays(3) }
			});

			var inbox = await Service().GetInboxAsync(As(Unseated));

			inbox.Lanes.Select(l => l.Lane).Should().NotContain(new[] { ReviewInboxLanes.ChecklistRuns, ReviewInboxLanes.TaskVerification });
			var approvals = inbox.Lanes.Single(l => l.Lane == ReviewInboxLanes.ApprovalRequests);
			approvals.Items.Single().Path.Should().Be("/User/Approvals/Detail/9");
			approvals.Items.Single().Label.Should().Be("Purchase request 26-0009 · Chief");
		}

		[Test]
		public async Task Each_free_lane_keeps_its_own_module_gate()
		{
			var lanes = (await Service().GetInboxAsync(As(Reviewer))).Lanes.Select(l => l.Lane).ToList();
			lanes.Should().NotContain(new[] { ReviewInboxLanes.RecordsReviews, ReviewInboxLanes.WorkOrdersAwaitingClose, ReviewInboxLanes.TrainingSubmissions,
				ReviewInboxLanes.TradeApprovals, ReviewInboxLanes.ApprovalRequests, ReviewInboxLanes.ShiftLogs }, "no module is usable or has anything for the actor");

			_recordsCutover.Setup(c => c.GetModuleStateAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new RecordsModuleState
			{
				DepartmentId = Dept, FlagEnabled = true, Activated = true, CutoverState = RmsDepartmentCutoverState.Active
			});
			_records.Setup(r => r.QueryAsync(Dept, It.Is<Resgrid.Model.Repositories.RmsRecordQuery>(q => q.States.Single() == (int)RmsRecordState.ReadyForReview && q.ViewerUserId == Reviewer)))
				.ReturnsAsync(new List<RmsRecordSearchProjection>
				{
					new RmsRecordSearchProjection { RmsRecordSearchProjectionId = "r1", DepartmentId = Dept, RecordNumber = "RR-26-0001", ReviewerUserId = Reviewer, RecordKind = 1, AuthorUserId = Submitter },
					new RmsRecordSearchProjection { RmsRecordSearchProjectionId = "r2", DepartmentId = Dept, RecordNumber = "RR-26-0002", ReviewerUserId = Admin, RecordKind = 1 }
				});
			_readiness.Setup(r => r.CanUseMaintenanceAsync(Dept)).ReturnsAsync(true);
			_workOrderAuthorization.Setup(w => w.CanManageAsync(It.IsAny<ChecklistActor>(), It.IsAny<int?>())).ReturnsAsync((ChecklistActor _, int? group) => group == GroupId);
			_workOrders.Setup(w => w.ListAsync(It.IsAny<ChecklistActor>(), It.Is<Resgrid.Model.WorkOrders.WorkOrderFilter>(f => f.Status == Resgrid.Model.WorkOrders.WorkOrderStatus.Completed)))
				.ReturnsAsync(new Resgrid.Model.WorkOrders.WorkOrderPage
				{
					Items =
					{
						new Resgrid.Model.WorkOrders.WorkOrderSummary { Id = "w1", Number = "WO-1", Title = "Pump seal", Status = Resgrid.Model.WorkOrders.WorkOrderStatus.Completed, GroupId = GroupId },
						new Resgrid.Model.WorkOrders.WorkOrderSummary { Id = "w2", Number = "WO-2", Title = "Ladder", Status = Resgrid.Model.WorkOrders.WorkOrderStatus.Completed, GroupId = 99 }
					}
				});

			var inbox = await Service().GetInboxAsync(As(Reviewer));
			var records = inbox.Lanes.Single(l => l.Lane == ReviewInboxLanes.RecordsReviews);
			records.Items.Select(i => i.Label).Should().Equal("RR-26-0001");
			records.Items.Single().Path.Should().Be("/User/Records/Details/r1");
			var orders = inbox.Lanes.Single(l => l.Lane == ReviewInboxLanes.WorkOrdersAwaitingClose);
			orders.Items.Select(i => i.Id).Should().Equal("w1");
			orders.Items.Single().Path.Should().Be("/User/WorkOrders/Detail/w1");
		}

		[Test]
		public async Task A_failing_lane_is_left_out_and_the_inbox_still_answers()
		{
			Policy(ChecklistReviewPolicies.All);
			await Opened();
			_approvals.Setup(a => a.GetInboxAsync(Dept, Reviewer)).ThrowsAsync(new InvalidOperationException("approvals down"));
			_recordsCutover.Setup(c => c.GetModuleStateAsync(Dept, It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("records down"));

			var inbox = await Service().GetInboxAsync(As(Reviewer));

			inbox.Lanes.Single(l => l.Lane == ReviewInboxLanes.ChecklistRuns).Count.Should().Be(1);
			inbox.Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.ApprovalRequests || l.Lane == ReviewInboxLanes.RecordsReviews);
		}

		[Test]
		public async Task The_task_verification_lane_needs_the_tasks_flag_and_manage_tasks_and_skips_the_actors_own_completions()
		{
			var category = new DepartmentTaskCategory { Id = "cat-v", DepartmentId = Dept, Name = "Corrective action", RequiresVerification = true, VerifierMustDiffer = true, CreatedOn = _clock.Now.UtcDateTime };
			_rows.All.Add(category);
			_rows.All.Add(new DepartmentTaskCategory { Id = "cat-n", DepartmentId = Dept, Name = "Maintenance", CreatedOn = _clock.Now.UtcDateTime });
			DepartmentTask Done(string id, string category, string completedBy) => new DepartmentTask
			{
				Id = id, DepartmentId = Dept, DisplayNumber = "TK-" + id, Title = "Fix " + id, CategoryId = category, State = (int)DepartmentTaskStates.Done, CompletedByUserId = completedBy,
				CompletedOn = _clock.Now.UtcDateTime, AudienceKind = (int)DepartmentTaskAudienceKinds.Group, AudienceId = GroupId.ToString(), CreatedOn = _clock.Now.UtcDateTime
			};
			_rows.All.Add(Done("1", "cat-v", Member));
			_rows.All.Add(Done("2", "cat-v", GroupAdmin));
			_rows.All.Add(Done("3", "cat-n", Member));

			var lane = (await Service().GetInboxAsync(As(GroupAdmin))).Lanes.Single(l => l.Lane == ReviewInboxLanes.TaskVerification);
			lane.Items.Select(i => i.Id).Should().Equal("1");
			lane.Count.Should().Be(1);
			lane.Items.Single().Label.Should().Be("TK-1 Fix 1");
			lane.Items.Single().Path.Should().Be("/User/Tasks/View/1");

			(await Service().GetInboxAsync(As(Reviewer))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.TaskVerification, "no Manage tasks permission");
			_tasksFlag = false;
			(await Service().GetInboxAsync(As(GroupAdmin))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.TaskVerification);
		}

		// ---------------------------------------------------------------- SM12 shift logs lane (§11.5 "Shift logs | SM12 finalized logs | WP")

		[Test]
		public async Task The_shift_logs_lane_lists_the_shift_log_review_queue_with_the_window_in_the_department_zone()
		{
			var finalizedOn = new DateTime(2026, 11, 28, 1, 30, 0, DateTimeKind.Utc);
			_shiftLogs.Setup(s => s.ListAwaitingReviewAsync(It.Is<DepartmentTaskActor>(a => a.DepartmentId == Dept && a.UserId == Reviewer), 1)).ReturnsAsync(new ShiftLogReviewQueue
			{
				Count = 3, TimeZoneId = "Eastern Standard Time",
				Logs = { new ShiftLogSummary { Id = "log-1", GroupId = GroupId, GroupName = "Station 5", WindowStartUtc = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc), FinalizedOn = finalizedOn, FinalizedByUserId = Submitter } }
			});

			var lane = (await Service().GetInboxAsync(As(Reviewer), 1)).Lanes.Single(l => l.Lane == ReviewInboxLanes.ShiftLogs);

			lane.Count.Should().Be(3, "the queue's true count");
			lane.MorePath.Should().Be("/User/ShiftLogs/Index?filter=awaiting-review");
			var item = lane.Items.Single();
			item.Lane.Should().Be(ReviewInboxLanes.ShiftLogs);
			item.Id.Should().Be("log-1");
			item.Path.Should().Be("/User/ShiftLogs/View/log-1");
			item.Label.Should().Be("Station 5 — " + new DateTime(2026, 11, 27, 7, 0, 0).ToString("g", System.Globalization.CultureInfo.CurrentCulture), "07:00 EST is the window's local start");
			item.SubmittedByUserId.Should().Be(Submitter, "the member who finalized the log");
			item.SubmittedOn.Should().Be(finalizedOn);
			item.DueOn.Should().BeNull();
		}

		[Test]
		public async Task The_shift_logs_lane_needs_the_seat_and_stays_out_while_the_module_is_off_or_the_member_reviews_no_logs()
		{
			_shiftLogs.Setup(s => s.ListAwaitingReviewAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>())).ReturnsAsync(new ShiftLogReviewQueue { TimeZoneId = "UTC" });
			var empty = (await Service().GetInboxAsync(As(Reviewer))).Lanes.Single(l => l.Lane == ReviewInboxLanes.ShiftLogs);
			empty.Count.Should().Be(0, "a manager with nothing waiting still sees the lane");
			empty.MorePath.Should().BeNull();

			_shiftLogs.Invocations.Clear();
			(await Service().GetInboxAsync(As(Unseated))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.ShiftLogs, "a Workforce Pro lane: no seat, no lane");
			_access = Access(WorkforceProSubscriptionStates.None);
			(await Service().GetInboxAsync(As(Reviewer))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.ShiftLogs, "nobody holds a licensed seat after a lapse");
			_shiftLogs.Verify(s => s.ListAwaitingReviewAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>()), Times.Never);
			_access = Access(WorkforceProSubscriptionStates.Active);

			_shiftLogs.Setup(s => s.ListAwaitingReviewAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>())).ReturnsAsync((ShiftLogReviewQueue)null);
			(await Service().GetInboxAsync(As(Reviewer))).Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.ShiftLogs, "not a manager: the shift log service answers no queue");

			_shiftLogs.Setup(s => s.ListAwaitingReviewAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>())).ThrowsAsync(new ShiftLogException(404, "ShiftLogUnavailable"));
			var inbox = await Service().GetInboxAsync(As(Reviewer));
			inbox.Lanes.Should().NotContain(l => l.Lane == ReviewInboxLanes.ShiftLogs, "Workforce.ShiftLog off");
			inbox.Lanes.Should().Contain(l => l.Lane == ReviewInboxLanes.ChecklistRuns, "the rest of the inbox stands");
		}
	}
}
