using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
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
	[TestFixture]
	public partial class DepartmentTasksServiceTests
	{
		/// <summary>In-memory IWorkforceRowRepository with the contract's semantics (filters AND, arrays IN, append-only, conditional revision).
		/// The SM10b members (recurrence anchors, file metadata, the report read) are in DepartmentTasksServiceSm10bTests.cs.</summary>
		private sealed partial class Rows : IWorkforceRowRepository
		{
			public readonly List<WorkforceRow> All = new List<WorkforceRow>();
			public int Locks;
			/// <summary>Runs before a conditional update is applied (simulates a concurrent writer that got there first).</summary>
			public Action<WorkforceRow> BeforeUpdate;

			private static T Copy<T>(T row) where T : WorkforceRow => (T)JsonConvert.DeserializeObject(JsonConvert.SerializeObject(row), row.GetType());

			private static bool Matches(WorkforceRow row, object filter)
			{
				if (filter == null) return true;
				foreach (var property in filter.GetType().GetProperties())
				{
					var column = row.GetType().GetProperty(property.Name) ?? throw new ArgumentException("Unknown column " + property.Name);
					var expected = property.GetValue(filter); var actual = column.GetValue(row);
					if (expected == null) { if (actual != null) return false; continue; }
					if (expected is IEnumerable sequence && !(expected is string)) { if (!sequence.Cast<object>().Any(i => Equals(i, actual))) return false; continue; }
					if (!Equals(expected, actual)) return false;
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
				All.Add(Copy(row)); return Task.CompletedTask;
			}
			public Task<bool> UpdateAsync<T>(T row, int? expectedRevision = null) where T : WorkforceRow
			{
				if (WorkforceTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException("append-only");
				var index = All.FindIndex(r => r.GetType() == typeof(T) && r.Id == row.Id && r.DepartmentId == row.DepartmentId);
				if (index < 0) return Task.FromResult(false);
				BeforeUpdate?.Invoke(All[index]);
				if (expectedRevision.HasValue && (int)typeof(T).GetProperty("Revision").GetValue(All[index]) != expectedRevision.Value) return Task.FromResult(false);
				All[index] = Copy(row); return Task.FromResult(true);
			}
			public Task<int> DeleteAsync<T>(int departmentId, string id) where T : WorkforceRow
			{
				if (WorkforceTables.AppendOnly.Contains(typeof(T))) throw new InvalidOperationException("append-only");
				return Task.FromResult(All.RemoveAll(r => r is T && r.DepartmentId == departmentId && r.Id == id));
			}
			public Task LockDepartmentAsync(int departmentId) { Locks++; return Task.CompletedTask; }

			private static readonly int[] ListStates = { 1, 2, 3, 4 };
			private static int Order(DepartmentTask a, DepartmentTask b)
			{
				if (a.DueOn.HasValue != b.DueOn.HasValue) return a.DueOn.HasValue ? -1 : 1;
				if (a.DueOn.HasValue && a.DueOn != b.DueOn) return a.DueOn.Value.CompareTo(b.DueOn.Value);
				return b.CreatedOn != a.CreatedOn ? b.CreatedOn.CompareTo(a.CreatedOn) : string.CompareOrdinal(a.Id, b.Id);
			}
			public Task<(List<DepartmentTask> Items, int Total)> QueryTasksAsync(int departmentId, IReadOnlyCollection<int> states, IReadOnlyCollection<(int Kind, string Id)> audiences,
				string claimedBy, string createdBy, bool unclaimedOnly, string categoryId, DateTime? dueBefore, int skip, int take)
			{
				if (skip < 0 || take <= 0 || take > 5000) throw new ArgumentException("page");
				var wanted = states ?? ListStates;
				var rows = Of<DepartmentTask>().Where(t => t.DepartmentId == departmentId && wanted.Contains(t.State)
					&& (audiences == null || audiences.Any(a => a.Kind == t.AudienceKind && string.Equals(a.Id, t.AudienceId, StringComparison.OrdinalIgnoreCase)))
					&& (claimedBy == null || t.ClaimedByUserId == claimedBy) && (createdBy == null || t.CreatedBy == createdBy)
					&& (!unclaimedOnly || t.ClaimedByUserId == null && t.AudienceKind != (int)DepartmentTaskAudienceKinds.Person)
					&& (categoryId == null || t.CategoryId == categoryId) && (dueBefore == null || t.DueOn != null && t.DueOn <= dueBefore)).ToList();
				rows.Sort(Order);
				return Task.FromResult((rows.Skip(skip).Take(take).Select(Copy).ToList(), rows.Count));
			}
			public Task<List<DepartmentTask>> DueTasksAsync(int departmentId, DateTime horizon, int take = 1000) => Task.FromResult(Of<DepartmentTask>()
				.Where(t => t.DepartmentId == departmentId && t.State is 1 or 2 or 3 && t.DueOn != null && t.DueOn <= horizon).OrderBy(t => t.DueOn).Take(take).Select(Copy).ToList());
			public Task<List<int>> DepartmentsWithDueTasksAsync(DateTime horizon, int afterDepartmentId, int take = 500) => Task.FromResult(Of<DepartmentTask>()
				.Where(t => t.State is 1 or 2 or 3 && t.DueOn != null && t.DueOn <= horizon && t.DepartmentId > afterDepartmentId).Select(t => t.DepartmentId).Distinct().OrderBy(d => d).Take(take).ToList());
			public Task<int> NextTaskNumberAsync(int departmentId, int year) =>
				Task.FromResult(Of<DepartmentTask>().Where(t => t.DepartmentId == departmentId && t.NumberYear == year).Select(t => t.NumberSequence).DefaultIfEmpty(0).Max() + 1);
			public Task<List<DepartmentTaskEvent>> EventsForTaskAsync(int departmentId, string taskId, int take = 1000) =>
				// The newest page, handed back oldest first (insertion order breaks CreatedOn ties, as the frozen test clock makes many).
				Task.FromResult(Of<DepartmentTaskEvent>().Where(e => e.DepartmentId == departmentId && e.TaskId == taskId).Select((e, i) => (Event: e, Index: i))
					.OrderByDescending(x => x.Event.CreatedOn).ThenByDescending(x => x.Index).Take(take).Reverse().Select(x => Copy(x.Event)).ToList());
			public Task<List<(string TaskId, int Kind, int Step)>> SentStepsAsync(int departmentId, IReadOnlyCollection<string> taskIds) => Task.FromResult(Of<DepartmentTaskEvent>()
				.Where(e => e.DepartmentId == departmentId && taskIds.Contains(e.TaskId) && (e.Kind == (int)DepartmentTaskEventKinds.ReminderSent || e.Kind == (int)DepartmentTaskEventKinds.Escalated))
				.Select(e => (e.TaskId, e.Kind, e.Step)).Distinct().ToList());
		}

		private sealed class Clock : TimeProvider
		{
			public DateTimeOffset Now;
			public override DateTimeOffset GetUtcNow() => Now;
		}

		private const int Dept = 41;
		private const string Admin = "admin-user";
		private const string Manager = "manager-user";       // group admin of group 5, seated
		private const string Officer = "officer-user";       // group admin of group 5, no seat
		private const string SeatedMember = "seated-user";   // seated, no permission
		private const string Member = "member-user";         // role 7, group 5, no seat
		private const string Member2 = "member2-user";       // role 7, no seat
		private const string Outsider = "outsider-user";     // no role, no group
		private const int RoleId = 7;
		private const int GroupId = 5;

		private Rows _rows;
		private Clock _clock;
		private WorkforceProAccess _access;
		private bool _tasksFlag;
		private HashSet<string> _inactive;
		private Permission _rule;
		private Mock<IWorkforceProAccessService> _workforcePro;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IPermissionsService> _permissions;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IPersonnelRolesService> _roles;
		private Mock<IUnitsService> _units;
		private Mock<IChecklistAssignmentService> _audiences;
		private Mock<IUserProfileService> _profiles;
		private Mock<IDepartmentSettingsService> _settings;
		private Mock<ICommunicationService> _communication;
		private Mock<IUnitOfWork> _uow;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IEventAggregator> _events;
		private Mock<IProtectedReadService> _read;
		private Mock<IProtectedWriteService> _write;
		private Mock<IRecordWorkAssignmentsService> _recordWork;
		private List<AuditLog> _audits;
		private List<DepartmentTaskWorkflowEvent> _published;
		private List<(string User, string Title, string Message)> _sent;
		private int _commits;

		private static WorkforceProAccess Access(WorkforceProSubscriptionStates state, bool offered = true, params string[] seats) => new WorkforceProAccess
		{
			DepartmentId = Dept, Offered = offered, State = state, Packs = 1, PackSize = 25,
			SeatHolderUserIds = new HashSet<string>(seats, StringComparer.OrdinalIgnoreCase)
		};

		[SetUp]
		public void SetUp()
		{
			_rows = new Rows();
			_clock = new Clock { Now = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero) };
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Manager, SeatedMember);
			_tasksFlag = true;
			_inactive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			_rule = null;

			_workforcePro = new Mock<IWorkforceProAccessService>();
			_workforcePro.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(() => _access);
			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTasks, Dept)).ReturnsAsync(() => new FeatureFlagEvaluation { IsEnabled = _tasksFlag });
			_permissions = new Mock<IPermissionsService>();
			_permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ManageTasks)).ReturnsAsync(() => _rule);

			var everyone = new[] { Admin, Manager, Officer, SeatedMember, Member, Member2, Outsider };
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" });
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string user, int department, bool _) =>
				everyone.Contains(user) ? new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == Admin, IsDisabled = _inactive.Contains(user) } : null);
			_departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(() => new HashSet<string>(everyone.Where(u => !_inactive.Contains(u)), StringComparer.OrdinalIgnoreCase));
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(() => everyone.Select(u => new DepartmentMember { UserId = u, DepartmentId = Dept, IsAdmin = u == Admin, IsDisabled = _inactive.Contains(u) }).ToList());

			var group = new DepartmentGroup
			{
				DepartmentGroupId = GroupId, DepartmentId = Dept, Name = "Station 5",
				Members = new List<DepartmentGroupMember>
				{
					new DepartmentGroupMember { DepartmentGroupId = GroupId, DepartmentId = Dept, UserId = Manager, IsAdmin = true },
					new DepartmentGroupMember { DepartmentGroupId = GroupId, DepartmentId = Dept, UserId = Officer, IsAdmin = true },
					new DepartmentGroupMember { DepartmentGroupId = GroupId, DepartmentId = Dept, UserId = Member, IsAdmin = false }
				}
			};
			_groups = new Mock<IDepartmentGroupsService>();
			_groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) => group.Members.Any(m => m.UserId == user) ? group : null);
			_groups.Setup(g => g.GetGroupByIdAsync(GroupId, It.IsAny<bool>())).ReturnsAsync(group);
			_groups.Setup(g => g.GetAllMembersForGroupAsync(GroupId)).ReturnsAsync(group.Members.ToList());

			var role = new PersonnelRole { PersonnelRoleId = RoleId, DepartmentId = Dept, Name = "Engineer" };
			_roles = new Mock<IPersonnelRolesService>();
			_roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) => user is Member or Member2 ? new List<PersonnelRole> { role } : new List<PersonnelRole>());
			_roles.Setup(r => r.GetRoleByIdAsync(RoleId)).ReturnsAsync(role);

			_units = new Mock<IUnitsService>();
			_units.Setup(u => u.GetAllActiveRolesForUnitsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<UnitActiveRole>());
			_units.Setup(u => u.GetUnitsForDepartmentAsync(Dept)).ReturnsAsync(new List<Unit>());

			_audiences = new Mock<IChecklistAssignmentService>();
			_audiences.Setup(a => a.ValidateAsync(Dept, It.IsAny<int>(), It.IsAny<string>())).Returns((int _, int type, string id) =>
				type == (int)ChecklistAssignmentType.Role && id == RoleId.ToString() || type == (int)ChecklistAssignmentType.Group && id == GroupId.ToString()
					? Task.CompletedTask : throw new ChecklistException(400, "AssignmentUnavailable"));
			_audiences.Setup(a => a.MembersAsync(Dept, It.IsAny<int>(), It.IsAny<string>())).ReturnsAsync((int _, int type, string id) =>
				type == (int)ChecklistAssignmentType.Role && id == RoleId.ToString() ? new HashSet<string> { Member, Member2 }
				: type == (int)ChecklistAssignmentType.Group && id == GroupId.ToString() ? new HashSet<string> { Manager, Officer, Member }
				: type == (int)ChecklistAssignmentType.User ? new HashSet<string> { id } : new HashSet<string>());

			_profiles = new Mock<IUserProfileService>();
			_profiles.Setup(p => p.GetProfileByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync((string user, bool _) => new UserProfile { UserId = user, Language = "en" });
			_profiles.Setup(p => p.GetAllProfilesForDepartmentAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Dictionary<string, UserProfile>());
			_settings = new Mock<IDepartmentSettingsService>();

			_sent = new List<(string, string, string)>();
			_communication = new Mock<ICommunicationService>();
			_communication.Setup(c => c.SendNotificationAsync(It.IsAny<string>(), Dept, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Department>(), It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<bool>()))
				.Callback((string user, int _, string message, string _, Department _, string title, UserProfile _, bool _) => _sent.Add((user, title, message))).ReturnsAsync(true);

			_commits = 0;
			_uow = new Mock<IUnitOfWork>();
			_uow.Setup(u => u.CommitChanges()).Callback(() => _commits++);
			_audits = new List<AuditLog>();
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => _audits.Add(log))
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			_published = new List<DepartmentTaskWorkflowEvent>();
			_events = new Mock<IEventAggregator>();
			_events.Setup(e => e.SendMessage(It.IsAny<DepartmentTaskWorkflowEvent>())).Callback<DepartmentTaskWorkflowEvent>(e => _published.Add(e));

			_read = new Mock<IProtectedReadService>();
			ReadReturns<DepartmentTask>(new ProtectedReadResult());
			ReadReturns<DepartmentTaskEvent>(new ProtectedReadResult());
			_write = new Mock<IProtectedWriteService>();
			WriteReturns<DepartmentTask>(ProtectedWriteResult.Allowed());
			WriteReturns<DepartmentTaskEvent>(ProtectedWriteResult.Allowed());
			_recordWork = new Mock<IRecordWorkAssignmentsService>();
			SetUpSm10b();
			SetUpCrewsAndFire();
		}

		private void ReadReturns<T>(ProtectedReadResult result, Action<IReadOnlyList<(T Entity, string RowKey)>> apply = null) where T : WorkforceRow =>
			_read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(T Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((int _, IReadOnlyList<(T Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)> _, string _, string _, CancellationToken _) => apply?.Invoke(rows))
				.ReturnsAsync(result);

		private void WriteReturns<T>(ProtectedWriteResult result) where T : WorkforceRow =>
			_write.Setup(w => w.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<T>(), It.IsAny<T>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<T, string> Get, Action<T, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(result);

		private DepartmentTasksService Service() => new DepartmentTasksService(_rows, _workforcePro.Object, _flags.Object, _permissions.Object, _departments.Object, _groups.Object,
			_roles.Object, _units.Object, _audiences.Object, _profiles.Object, _settings.Object, _communication.Object, _uow.Object, _audit.Object, _events.Object,
			new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object), new Lazy<IRecordWorkAssignmentsService>(() => _recordWork.Object), _clock);

		private static DepartmentTaskActor As(string user) => new DepartmentTaskActor { DepartmentId = Dept, UserId = user, IpAddress = "10.0.0.9", UserAgent = "tests" };

		private static DepartmentTaskInput For(string user, string title = "Replace SCBA cylinder", string description = null, string category = null, DateTime? due = null) =>
			new DepartmentTaskInput { Title = title, Description = description, AudienceKind = (int)DepartmentTaskAudienceKinds.Person, AudienceId = user, CategoryId = category, DueOn = due };

		private static DepartmentTaskInput ForRole(string title = "Check hydrant 12") =>
			new DepartmentTaskInput { Title = title, AudienceKind = (int)DepartmentTaskAudienceKinds.Role, AudienceId = RoleId.ToString() };

		private async Task<string> CategoryAsync(Action<DepartmentTaskCategory> change)
		{
			var category = new DepartmentTaskCategory { Id = Guid.NewGuid().ToString("D"), DepartmentId = Dept, Name = "Checks", CreatedOn = _clock.Now.UtcDateTime, UpdatedOn = _clock.Now.UtcDateTime };
			change(category);
			await _rows.InsertAsync(category);
			return category.Id;
		}

		private DepartmentTask Stored(string id) => _rows.Of<DepartmentTask>().Single(t => t.Id == id);

		private static async Task<DepartmentTaskException> Refused(Func<Task> action)
		{
			try { await action(); }
			catch (DepartmentTaskException ex) { return ex; }
			Assert.Fail("Expected a DepartmentTaskException.");
			return null;
		}

		private void Advance(TimeSpan by) => _clock.Now = _clock.Now.Add(by);

		private static string Title(string key, string task) => DepartmentTasksService.NoticeTitle(key, task, CultureInfo.GetCultureInfo("en"));

		// ---------------------------------------------------------------- gate matrix (§11.3)

		[Test]
		public async Task Not_offered_or_tasks_flag_off_is_404_for_reads()
		{
			_access = Access(WorkforceProSubscriptionStates.Active, false);
			(await Refused(() => Service().ListAsync(As(Member), new DepartmentTaskQuery()))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 404 && e.Code == "TasksUnavailable");

			_access = Access(WorkforceProSubscriptionStates.Active, true, Manager);
			_tasksFlag = false;
			(await Refused(() => Service().GetCategoriesAsync(As(Member)))).Code.Should().Be("TasksUnavailable");
			(await Service().GetAccessAsync(As(Member))).Offered.Should().BeFalse();
		}

		[Test]
		public async Task A_non_member_is_refused_403()
		{
			(await Refused(() => Service().ListAsync(As("stranger"), new DepartmentTaskQuery()))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "MembershipRequired");
		}

		[Test]
		public async Task Offered_but_unlicensed_reads_work_and_writes_are_402_and_no_presets_are_written()
		{
			var service = Service();
			var task = await service.CreateAsync(As(Member), For(Member));
			_access = Access(WorkforceProSubscriptionStates.None, true);

			(await service.ListAsync(As(Member), new DepartmentTaskQuery())).Items.Should().ContainSingle(t => t.Id == task.Id);
			(await service.GetAsync(As(Member), task.Id)).Can.CanComplete.Should().BeFalse("read-only after a lapse (D34)");
			(await Refused(() => service.CreateAsync(As(Member), For(Member)))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 402 && e.Code == "WorkforceProRequired");
			(await Refused(() => service.CompleteAsync(As(Member), task.Id, task.Revision, null))).StatusCode.Should().Be(402);
			(await service.GetCategoriesAsync(As(Admin))).Should().BeEmpty();
			_rows.Of<DepartmentTaskCategory>().Should().BeEmpty();
			var access = await service.GetAccessAsync(As(Member));
			access.Offered.Should().BeTrue(); access.ReadOnly.Should().BeTrue(); access.Writable.Should().BeFalse();
		}

		[Test]
		public async Task Dunning_grace_is_licensed()
		{
			_access = Access(WorkforceProSubscriptionStates.DunningGrace, true, Manager);
			var created = await Service().CreateAsync(As(Manager), For(Member));
			created.Should().NotBeNull();
			(await Service().GetAccessAsync(As(Manager))).InDunningGrace.Should().BeTrue();
		}

		[Test]
		public async Task Unseated_member_creates_a_self_task_but_assigning_to_another_needs_a_seat()
		{
			var self = await Service().CreateAsync(As(Member), For(Member));
			self.AudienceId.Should().Be(Member);
			(await Refused(() => Service().CreateAsync(As(Member), For(Member2)))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "SeatRequired");
			(await Refused(() => Service().CreateAsync(As(Member), ForRole()))).Code.Should().Be("SeatRequired");
		}

		[Test]
		public async Task Seated_without_the_permission_is_403_PermissionRequired()
		{
			(await Refused(() => Service().CreateAsync(As(SeatedMember), For(Member)))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "PermissionRequired");
		}

		[Test]
		public async Task Seated_group_admin_holds_manage_tasks_by_the_no_row_default()
		{
			var created = await Service().CreateAsync(As(Manager), For(Member));
			created.AudienceId.Should().Be(Member);
			(await Service().GetAccessAsync(As(Manager))).CanManage.Should().BeTrue();
			// A saved rule replaces the default: admins only now.
			_rule = new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ManageTasks, Action = (int)PermissionActions.DepartmentAdminsOnly };
			(await Refused(() => Service().CreateAsync(As(Manager), For(Member)))).Code.Should().Be("PermissionRequired");
		}

		[Test]
		public async Task Group_admin_without_a_seat_cannot_manage()
		{
			(await Refused(() => Service().CreateAsync(As(Officer), For(Member)))).Code.Should().Be("SeatRequired");
			var access = await Service().GetAccessAsync(As(Officer));
			access.HasManagePermission.Should().BeTrue(); access.HoldsSeat.Should().BeFalse(); access.CanManage.Should().BeFalse();
		}

		[Test]
		public async Task Department_admin_holds_the_permission_but_still_needs_a_seat()
		{
			_access = Access(WorkforceProSubscriptionStates.Active, true, Manager);
			(await Refused(() => Service().CreateAsync(As(Admin), For(Member)))).Code.Should().Be("SeatRequired");
			_access = Access(WorkforceProSubscriptionStates.Active, true, Manager, Admin);
			(await Service().CreateAsync(As(Admin), For(Member))).Should().NotBeNull();
		}

		[Test]
		public async Task Locked_to_group_manager_reaches_only_their_group()
		{
			_rule = new Permission { DepartmentId = Dept, PermissionType = (int)PermissionTypes.ManageTasks, Action = (int)PermissionActions.DepartmentAndGroupAdmins, LockToGroup = true };
			(await Service().CreateAsync(As(Manager), For(Member))).Should().NotBeNull("Member is in group 5");
			(await Refused(() => Service().CreateAsync(As(Manager), For(Member2)))).Code.Should().Be("PermissionRequired");
			(await Refused(() => Service().CreateAsync(As(Manager), ForRole()))).Code.Should().Be("PermissionRequired");
		}

		[Test]
		public async Task Crew_audiences_need_a_crew_the_rotations_bind()
		{
			var input = new DepartmentTaskInput { Title = "x", AudienceKind = (int)DepartmentTaskAudienceKinds.Crew, AudienceId = "A" };
			(await Refused(() => Service().CreateAsync(As(Manager), input))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 400 && e.Code == "AudienceNotSupported");
			_inactive.Add(Member2);
			(await Refused(() => Service().CreateAsync(As(Manager), For(Member2)))).Code.Should().Be("AudienceNotFound");
		}

		// ---------------------------------------------------------------- creation, numbering, idempotency

		[Test]
		public async Task Tasks_are_numbered_per_department_local_year_and_write_a_created_event()
		{
			var first = await Service().CreateAsync(As(Member), For(Member));
			var second = await Service().CreateAsync(As(Member), For(Member));
			first.DisplayNumber.Should().Be("TSK-2026-000001");
			second.DisplayNumber.Should().Be("TSK-2026-000002");
			_rows.Of<DepartmentTaskEvent>().Where(e => e.TaskId == first.Id).Select(e => e.Kind).Should().Equal((int)DepartmentTaskEventKinds.Created);
			_rows.Locks.Should().BeGreaterThan(0);
		}

		[Test]
		public async Task A_resent_request_id_stores_the_task_once()
		{
			var input = For(Member); input.RequestId = "omni-1234";
			var first = await Service().CreateAsync(As(Member), input);
			var again = await Service().CreateAsync(As(Member), input);
			again.Id.Should().Be(first.Id);
			_rows.Of<DepartmentTask>().Should().ContainSingle();
			Stored(first.Id).RequestId.Should().Be("omni-1234", "the request id has its own column (M0433)");
			Stored(first.Id).SourceRef.Should().BeNull("SourceRef names a source, never the request");
		}

		// ---------------------------------------------------------------- shared audiences and concurrency

		[Test]
		public async Task Two_members_claiming_the_same_role_task_get_one_winner()
		{
			var task = await Service().CreateAsync(As(Manager), ForRole());
			var won = await Service().ClaimAsync(As(Member), task.Id, task.Revision);
			won.ClaimedByUserId.Should().Be(Member);
			won.State.Should().Be((int)DepartmentTaskStates.InProgress);
			(await Refused(() => Service().ClaimAsync(As(Member2), task.Id, task.Revision))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 409 && e.Code == "Conflict");
			Stored(task.Id).ClaimedByUserId.Should().Be(Member);
		}

		[Test]
		public async Task A_claim_that_loses_the_conditional_write_is_409()
		{
			var task = await Service().CreateAsync(As(Manager), ForRole());
			// Another sweep or claimer bumps the stored revision between the read and the write.
			_rows.BeforeUpdate = row => { if (row is DepartmentTask t) t.Revision += 1; };
			(await Refused(() => Service().ClaimAsync(As(Member2), task.Id, task.Revision))).Code.Should().Be("Conflict");
			_rows.BeforeUpdate = null;
			Stored(task.Id).ClaimedByUserId.Should().BeNull();
		}

		[Test]
		public async Task Outside_the_audience_a_member_neither_sees_nor_claims_a_shared_task()
		{
			var task = await Service().CreateAsync(As(Manager), ForRole());
			(await Refused(() => Service().ClaimAsync(As(Outsider), task.Id, task.Revision))).StatusCode.Should().Be(404);
			(await Service().ListAsync(As(Member2), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.MyAudiences })).Items.Should().ContainSingle(t => t.Id == task.Id);
			(await Service().ListAsync(As(Outsider), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.MyAudiences })).Items.Should().BeEmpty();
		}

		[Test]
		public async Task The_claimer_or_a_manager_releases_a_shared_task()
		{
			var task = await Service().CreateAsync(As(Manager), ForRole());
			var claimed = await Service().ClaimAsync(As(Member), task.Id, task.Revision);
			(await Refused(() => Service().ReleaseAsync(As(Member2), task.Id, claimed.Revision))).Code.Should().Be("SeatRequired");
			var released = await Service().ReleaseAsync(As(Manager), task.Id, claimed.Revision);
			released.State.Should().Be((int)DepartmentTaskStates.Open);
			released.ClaimedByUserId.Should().BeNull();
			var again = await Service().ClaimAsync(As(Member2), task.Id, released.Revision);
			(await Service().ReleaseAsync(As(Member2), task.Id, again.Revision)).ClaimedByUserId.Should().BeNull();
		}

		// ---------------------------------------------------------------- transitions

		[Test]
		public async Task Stale_revision_is_409_and_invalid_transition_is_400()
		{
			var task = await Service().CreateAsync(As(Member), For(Member));
			(await Refused(() => Service().StartAsync(As(Member), task.Id, task.Revision + 5))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 409 && e.Code == "Conflict");
			var done = await Service().CompleteAsync(As(Member), task.Id, task.Revision, null);
			done.State.Should().Be((int)DepartmentTaskStates.Done);
			done.Revision.Should().Be(task.Revision + 1);
			(await Refused(() => Service().BlockAsync(As(Member), task.Id, done.Revision, "waiting"))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 400 && e.Code == "InvalidTransition");
		}

		[Test]
		public async Task A_category_can_require_a_completion_note()
		{
			var category = await CategoryAsync(c => c.CompletionNoteRequired = true);
			var task = await Service().CreateAsync(As(Member), For(Member, category: category));
			(await Refused(() => Service().CompleteAsync(As(Member), task.Id, task.Revision, "  "))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 400 && e.Code == "NoteRequired");
			var done = await Service().CompleteAsync(As(Member), task.Id, task.Revision, "Cylinder replaced");
			done.State.Should().Be((int)DepartmentTaskStates.Done);
			JsonConvert.DeserializeObject<DepartmentTaskContent>(Stored(task.Id).Content).CompletionNote.Should().Be("Cylinder replaced");
		}

		[Test]
		public async Task Verification_needs_a_seated_manager_who_did_not_complete_it()
		{
			var category = await CategoryAsync(c => { c.RequiresVerification = true; c.VerifierMustDiffer = true; });
			var task = await Service().CreateAsync(As(Manager), For(Member, category: category));
			var done = await Service().CompleteAsync(As(Manager), task.Id, task.Revision, null); // a manager completes on the member's behalf
			done.AwaitingVerification.Should().BeTrue();
			(await Refused(() => Service().VerifyAsync(As(Member), task.Id, done.Revision))).Code.Should().Be("SeatRequired");
			(await Refused(() => Service().VerifyAsync(As(Manager), task.Id, done.Revision))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "SeparationOfDuties");
			var verified = await Service().VerifyAsync(As(Admin), task.Id, done.Revision);
			verified.State.Should().Be((int)DepartmentTaskStates.Verified);
			Stored(task.Id).VerifiedByUserId.Should().Be(Admin);
		}

		[Test]
		public async Task Separation_of_duties_can_be_switched_off_per_category()
		{
			var category = await CategoryAsync(c => { c.RequiresVerification = true; c.VerifierMustDiffer = false; });
			var task = await Service().CreateAsync(As(Manager), For(Manager, category: category));
			var done = await Service().CompleteAsync(As(Manager), task.Id, task.Revision, null);
			(await Service().VerifyAsync(As(Manager), task.Id, done.Revision)).State.Should().Be((int)DepartmentTaskStates.Verified);
		}

		[Test]
		public async Task Verify_without_a_verifying_category_is_an_invalid_transition()
		{
			var task = await Service().CreateAsync(As(Manager), For(Member));
			var done = await Service().CompleteAsync(As(Member), task.Id, task.Revision, null);
			(await Refused(() => Service().VerifyAsync(As(Admin), task.Id, done.Revision))).Code.Should().Be("InvalidTransition");
		}

		[Test]
		public async Task A_verifier_returns_done_work_with_a_note()
		{
			var category = await CategoryAsync(c => c.RequiresVerification = true);
			var task = await Service().CreateAsync(As(Manager), For(Member, category: category));
			var done = await Service().CompleteAsync(As(Member), task.Id, task.Revision, null);
			(await Refused(() => Service().ReturnAsync(As(Manager), task.Id, done.Revision, null))).Code.Should().Be("NoteRequired");
			var back = await Service().ReturnAsync(As(Manager), task.Id, done.Revision, "Photo missing");
			back.State.Should().Be((int)DepartmentTaskStates.InProgress);
			_rows.Of<DepartmentTaskEvent>().Should().Contain(e => e.TaskId == task.Id && e.Kind == (int)DepartmentTaskEventKinds.Returned);
		}

		[Test]
		public async Task Reopen_is_a_seated_manager_action_and_audited()
		{
			var task = await Service().CreateAsync(As(Manager), For(Member));
			var done = await Service().CompleteAsync(As(Member), task.Id, task.Revision, null);
			(await Refused(() => Service().ReopenAsync(As(Member), task.Id, done.Revision, null))).Code.Should().Be("SeatRequired");
			var reopened = await Service().ReopenAsync(As(Manager), task.Id, done.Revision, "Not fixed");
			reopened.State.Should().Be((int)DepartmentTaskStates.Open);
			Stored(task.Id).CompletedByUserId.Should().BeNull();
			_audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.DepartmentTaskReopened && a.ObjectId == task.Id);
		}

		[Test]
		public async Task A_member_cancels_their_own_self_task_but_not_one_given_to_them()
		{
			var own = await Service().CreateAsync(As(Member), For(Member));
			(await Service().CancelAsync(As(Member), own.Id, own.Revision, null)).State.Should().Be((int)DepartmentTaskStates.Cancelled);
			_audits.Should().BeEmpty("a member's own self task is routine (§12.3)");

			var given = await Service().CreateAsync(As(Manager), For(Member));
			(await Refused(() => Service().CancelAsync(As(Member), given.Id, given.Revision, null))).Code.Should().Be("SeatRequired");
			var cancelled = await Service().CancelAsync(As(Manager), given.Id, given.Revision, "Duplicate");
			cancelled.State.Should().Be((int)DepartmentTaskStates.Cancelled);
			Stored(given.Id).CancelKind.Should().Be((int)DepartmentTaskCancelKinds.Cancelled);
			_audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.DepartmentTaskCancelledByManager && a.ObjectId == given.Id);
		}

		[Test]
		public async Task Reassign_moves_open_work_resets_the_claim_and_is_audited()
		{
			var task = await Service().CreateAsync(As(Manager), ForRole());
			var claimed = await Service().ClaimAsync(As(Member), task.Id, task.Revision);
			(await Refused(() => Service().ReassignAsync(As(Member), task.Id, claimed.Revision, (int)DepartmentTaskAudienceKinds.Person, Member2))).Code.Should().Be("SeatRequired");
			var moved = await Service().ReassignAsync(As(Manager), task.Id, claimed.Revision, (int)DepartmentTaskAudienceKinds.Person, Member2);
			moved.AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Person);
			moved.ClaimedByUserId.Should().BeNull();
			moved.State.Should().Be((int)DepartmentTaskStates.Open);
			_audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.DepartmentTaskReassigned);
			_sent.Should().Contain(s => s.User == Member2 && s.Title == Title(DepartmentTasksService.NotifyAssignedKey, "Check hydrant 12"));
		}

		[Test]
		public async Task Audit_rows_carry_ids_and_states_never_private_text()
		{
			var category = await CategoryAsync(c => c.RequiresVerification = true);
			var task = await Service().CreateAsync(As(Manager), For(Member, description: "SECRET-DESCRIPTION", category: category));
			var done = await Service().CompleteAsync(As(Member), task.Id, task.Revision, "SECRET-COMPLETION");
			var reopened = await Service().ReopenAsync(As(Manager), task.Id, done.Revision, "SECRET-REOPEN");
			var moved = await Service().ReassignAsync(As(Manager), task.Id, reopened.Revision, (int)DepartmentTaskAudienceKinds.Role, RoleId.ToString());
			await Service().CommentAsync(As(Member2), task.Id, "SECRET-COMMENT");
			await Service().CancelAsync(As(Manager), task.Id, moved.Revision, "SECRET-CANCEL");

			_audits.Select(a => a.LogType).Should().BeEquivalentTo(new[] { (int)AuditLogTypes.DepartmentTaskReopened, (int)AuditLogTypes.DepartmentTaskReassigned, (int)AuditLogTypes.DepartmentTaskCancelledByManager });
			foreach (var audit in _audits)
			{
				audit.Data.Should().NotContain("SECRET");
				audit.Data.Should().NotContain("Replace SCBA");
				audit.IpAddress.Should().Be("10.0.0.9"); audit.UserAgent.Should().Be("tests");
				audit.ServerName.Should().NotBeNullOrEmpty(); audit.ObjectId.Should().Be(task.Id);
			}
			// The notes are kept, privately, on the timeline.
			_rows.Of<DepartmentTaskEvent>().Count(e => e.Content != null && e.Content.Contains("SECRET")).Should().Be(4);
		}

		[Test]
		public async Task Category_changes_are_admin_and_seat_only_and_audited()
		{
			var input = new DepartmentTaskCategoryInput { Name = "Hydrants", Color = "#123abc", RequiresVerification = true };
			(await Refused(() => Service().SaveCategoryAsync(As(Manager), null, input))).Code.Should().Be("PermissionRequired");
			var saved = await Service().SaveCategoryAsync(As(Admin), null, input);
			saved.Name.Should().Be("Hydrants");
			input.Revision = saved.Revision; input.IsArchived = true;
			(await Service().SaveCategoryAsync(As(Admin), saved.Id, input)).IsArchived.Should().BeTrue();
			_audits.Should().HaveCount(2).And.OnlyContain(a => a.LogType == (int)AuditLogTypes.DepartmentTaskCategoryChanged);
			(await Refused(() => Service().SaveCategoryAsync(As(Admin), saved.Id, input))).Code.Should().Be("Conflict", "the revision moved on");
		}

		// ---------------------------------------------------------------- workflow (§12.2)

		[Test]
		public async Task Assignment_to_others_publishes_once_without_title_or_description_and_a_self_task_publishes_nothing()
		{
			await Service().CreateAsync(As(Member), For(Member, description: "private words"));
			_published.Should().BeEmpty();
			_sent.Should().BeEmpty();

			var task = await Service().CreateAsync(As(Manager), For(Member, title: "Pump test bay 2", description: "private words"));
			_published.Should().ContainSingle();
			var evt = _published[0];
			evt.Change.Should().Be(DepartmentTaskWorkflowChanges.Assigned);
			evt.TaskId.Should().Be(task.Id);
			evt.TaskNumber.Should().Be(task.DisplayNumber);
			evt.AudienceKind.Should().Be("Person"); evt.Priority.Should().Be("Normal"); evt.State.Should().Be("Open"); evt.SourceKind.Should().Be("Manual");
			evt.AssigneeUserId.Should().Be(Member); evt.ActorUserId.Should().Be(Manager);
			var json = JsonConvert.SerializeObject(evt);
			json.Should().NotContain("Pump test bay 2").And.NotContain("private words");

			_sent.Should().ContainSingle(s => s.User == Member);
			_sent[0].Title.Should().Be(Title(DepartmentTasksService.NotifyAssignedKey, "Pump test bay 2")).And.Contain("Pump test bay 2");
			_sent[0].Message.Should().Contain("/User/Tasks/View/" + task.Id).And.NotContain("private words");
		}

		[Test]
		public async Task Completion_verification_and_cancellation_are_published()
		{
			var category = await CategoryAsync(c => c.RequiresVerification = true);
			var task = await Service().CreateAsync(As(Member), For(Member, category: category));
			var done = await Service().CompleteAsync(As(Member), task.Id, task.Revision, null);
			await Service().VerifyAsync(As(Manager), task.Id, done.Revision);
			var other = await Service().CreateAsync(As(Member), For(Member));
			await Service().CancelAsync(As(Member), other.Id, other.Revision, null);
			_published.Select(e => e.Change).Should().Equal(DepartmentTaskWorkflowChanges.Completed, DepartmentTaskWorkflowChanges.Verified, DepartmentTaskWorkflowChanges.Cancelled);
			_published.Last().CancelKind.Should().Be("Cancelled");
		}

		[Test]
		public async Task Notices_skip_inactive_members_of_a_shared_audience()
		{
			_inactive.Add(Member2);
			await Service().CreateAsync(As(Manager), ForRole());
			_sent.Select(s => s.User).Should().Equal(Member);
		}

		// ---------------------------------------------------------------- ADP (§12.5)

		[Test]
		public async Task Protected_department_without_a_grant_shows_the_detail_redacted()
		{
			var task = await Service().CreateAsync(As(Member), For(Member, description: "Leaking valve near locker 4"));
			await Service().CommentAsync(As(Member), task.Id, "Called the vendor");
			ReadReturns<DepartmentTask>(new ProtectedReadResult { IsProtected = true, RedactedFields = { "departmenttasks.content" } },
				rows => { foreach (var (row, _) in rows) row.Content = ProtectedDataEnvelope.RedactionValue; });
			ReadReturns<DepartmentTaskEvent>(new ProtectedReadResult { IsProtected = true, RedactedFields = { "departmenttaskevents.content" } },
				rows => { foreach (var (row, _) in rows) row.Content = ProtectedDataEnvelope.RedactionValue; });
			// Stored as an envelope in a protected department.
			foreach (var row in _rows.All.OfType<DepartmentTask>()) row.Content = ProtectedDataEnvelope.Prefix + "sealed";
			foreach (var row in _rows.All.OfType<DepartmentTaskEvent>().Where(e => e.Content != null)) row.Content = ProtectedDataEnvelope.Prefix + "sealed";

			var detail = await Service().GetAsync(As(Member), task.Id);
			detail.PrivateRedacted.Should().BeTrue();
			detail.Description.Should().Be(ProtectedDataEnvelope.RedactionValue);
			detail.Timeline.Single(t => t.Kind == (int)DepartmentTaskEventKinds.Commented).NoteRedacted.Should().BeTrue();
			detail.Task.Title.Should().Be("Replace SCBA cylinder", "the title is operational metadata");
		}

		[Test]
		public async Task Unprotected_detail_reveals_description_and_notes()
		{
			var task = await Service().CreateAsync(As(Member), For(Member, description: "Leaking valve"));
			await Service().CommentAsync(As(Member), task.Id, "Called the vendor");
			var detail = await Service().GetAsync(As(Member), task.Id);
			detail.PrivateRedacted.Should().BeFalse();
			detail.Description.Should().Be("Leaking valve");
			detail.Timeline.Single(t => t.Kind == (int)DepartmentTaskEventKinds.Commented).Note.Should().Be("Called the vendor");
			detail.Can.CanComplete.Should().BeTrue(); detail.Can.CanReassign.Should().BeFalse();
		}

		[Test]
		public async Task A_write_that_cannot_be_sealed_is_refused_403_ProtectedDataRequired()
		{
			WriteReturns<DepartmentTask>(ProtectedWriteResult.Blocked("step_up_required"));
			(await Refused(() => Service().CreateAsync(As(Member), For(Member, description: "private")))).Should().Match<DepartmentTaskException>(e => e.StatusCode == 403 && e.Code == "ProtectedDataRequired");
			_rows.Of<DepartmentTask>().Should().BeEmpty();
		}

		// ---------------------------------------------------------------- categories

		[Test]
		public async Task Presets_are_inserted_once_on_first_use_while_licensed()
		{
			var first = await Service().GetCategoriesAsync(As(Member));
			first.Select(c => c.Name).Should().Equal("Corrective action", "Maintenance", "Administrative", "Follow-up");
			var second = await Service().GetCategoriesAsync(As(Member2));
			second.Select(c => c.Id).Should().Equal(first.Select(c => c.Id));
			_rows.Of<DepartmentTaskCategory>().Should().HaveCount(4);
		}

		// ---------------------------------------------------------------- lists

		[Test]
		public async Task Lanes_split_mine_audiences_created_and_board()
		{
			var self = await Service().CreateAsync(As(Member), For(Member));
			var given = await Service().CreateAsync(As(Manager), For(Member));
			var shared = await Service().CreateAsync(As(Manager), ForRole());
			(await Service().ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Mine })).Items.Select(i => i.Id).Should().BeEquivalentTo(new[] { self.Id, given.Id });
			(await Service().ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.MyAudiences })).Items.Select(i => i.Id).Should().Equal(shared.Id);
			(await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.CreatedByMe })).Total.Should().Be(2);
			(await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board })).Total.Should().Be(3);
			(await Refused(() => Service().ListAsync(As(Officer), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board }))).Code.Should().Be("SeatRequired");
			(await Refused(() => Service().ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board }))).Code.Should().Be("PermissionRequired");
			(await Service().GetMyOpenTasksAsync(As(Member))).Select(i => i.Id).Should().BeEquivalentTo(new[] { self.Id, given.Id, shared.Id });

			await Service().ClaimAsync(As(Member), shared.Id, shared.Revision);
			(await Service().ListAsync(As(Member), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Mine })).Total.Should().Be(3);
			(await Service().ListAsync(As(Member2), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.MyAudiences })).Items.Should().BeEmpty();
		}

		[Test]
		public async Task Board_counts_open_overdue_blocked_owners_and_verification()
		{
			var category = await CategoryAsync(c => c.RequiresVerification = true);
			var now = _clock.Now.UtcDateTime;
			var late = await Service().CreateAsync(As(Manager), For(Member, due: now.AddHours(1)));
			var blocked = await Service().CreateAsync(As(Manager), For(Member2));
			await Service().BlockAsync(As(Member2), blocked.Id, blocked.Revision, "Parts");
			var verify = await Service().CreateAsync(As(Manager), For(Member, category: category));
			await Service().CompleteAsync(As(Member), verify.Id, verify.Revision, null);
			Advance(TimeSpan.FromHours(2));
			_inactive.Add(Member2);
			var counts = await Service().GetBoardCountsAsync(As(Manager));
			counts.Open.Should().Be(2); counts.Overdue.Should().Be(1); counts.Blocked.Should().Be(1); counts.NeedsOwner.Should().Be(1); counts.AwaitingVerification.Should().Be(1);
			late.Should().NotBeNull();
		}

		[Test]
		public async Task Record_work_maps_the_open_queue_and_is_empty_on_error()
		{
			_recordWork.Setup(r => r.GetQueueAsync(Dept, Member, It.IsAny<FieldRecordContext>(), 0)).ReturnsAsync(new List<RmsRecordWorkAssignment>
			{
				new RmsRecordWorkAssignment { RmsRecordWorkAssignmentId = "a1", DepartmentId = Dept, RecordId = "r1", Purpose = "Review", State = (int)RmsWorkAssignmentState.Open },
				new RmsRecordWorkAssignment { RmsRecordWorkAssignmentId = "a2", DepartmentId = Dept, RecordId = "r2", Purpose = "complete", State = (int)RmsWorkAssignmentState.Completed }
			});
			var items = await Service().GetRecordWorkAsync(As(Member));
			items.Should().ContainSingle(i => i.AssignmentId == "a1" && i.Purpose == "review");
			_recordWork.Setup(r => r.GetQueueAsync(Dept, Member, It.IsAny<FieldRecordContext>(), 0)).ThrowsAsync(new InvalidOperationException("boom"));
			(await Service().GetRecordWorkAsync(As(Member))).Should().BeEmpty();
		}

		// ---------------------------------------------------------------- sweep

		[Test]
		public async Task Sweep_sends_each_reminder_and_rung_once_and_raises_overdue_once()
		{
			var category = await CategoryAsync(c => { c.DueSoonMinutes = 60; c.EscalationJson = JsonConvert.SerializeObject(new[] { new DepartmentTaskEscalationStep { AfterMinutes = 30, TargetKind = 0 } }); });
			var task = await Service().CreateAsync(As(Manager), For(Member, category: category, due: _clock.Now.UtcDateTime.AddMinutes(45)));
			_sent.Clear(); _published.Clear();

			var first = await Service().SweepDepartmentAsync(Dept);
			first.RemindersSent.Should().Be(1);
			_sent.Should().ContainSingle(s => s.User == Member && s.Title == Title(DepartmentTasksService.NotifyDueSoonKey, "Replace SCBA cylinder"));
			(await Service().SweepDepartmentAsync(Dept)).RemindersSent.Should().Be(0);
			_sent.Should().HaveCount(1);

			Advance(TimeSpan.FromMinutes(50)); // 5 minutes past due
			var due = await Service().SweepDepartmentAsync(Dept);
			due.RemindersSent.Should().Be(1); due.OverdueRaised.Should().Be(1); due.Escalations.Should().Be(0);
			Stored(task.Id).OverdueRaisedOn.Should().NotBeNull();
			_published.Should().ContainSingle(e => e.Change == DepartmentTaskWorkflowChanges.Overdue && e.ActorUserId == null);
			_sent.Should().Contain(s => s.User == Member && s.Title == Title(DepartmentTasksService.NotifyDueKey, "Replace SCBA cylinder"));
			_sent.Should().Contain(s => s.User == Manager && s.Title == Title(DepartmentTasksService.NotifyOverdueKey, "Replace SCBA cylinder"), "the creator hears it is overdue");

			Advance(TimeSpan.FromMinutes(30)); // 35 minutes past due: the rung
			var rung = await Service().SweepDepartmentAsync(Dept);
			rung.Escalations.Should().Be(1); rung.OverdueRaised.Should().Be(0); rung.RemindersSent.Should().Be(0);
			_sent.Should().Contain(s => s.User == Admin && s.Title == Title(DepartmentTasksService.NotifyEscalatedKey, "Replace SCBA cylinder"));

			var again = await Service().SweepDepartmentAsync(Dept);
			(again.RemindersSent + again.Escalations + again.OverdueRaised + again.OwnersInactive).Should().Be(0);
			_published.Count(e => e.Change == DepartmentTaskWorkflowChanges.Overdue).Should().Be(1);
			_rows.Of<DepartmentTaskEvent>().Count(e => e.Kind == (int)DepartmentTaskEventKinds.Escalated).Should().Be(1);
		}

		[Test]
		public async Task Sweep_flags_an_inactive_owner_once_and_tells_the_creator()
		{
			var task = await Service().CreateAsync(As(Manager), For(Member2, due: _clock.Now.UtcDateTime.AddDays(3)));
			// Not yet within the horizon.
			Advance(TimeSpan.FromDays(3).Subtract(TimeSpan.FromMinutes(30)));
			_inactive.Add(Member2);
			_sent.Clear();
			var first = await Service().SweepDepartmentAsync(Dept);
			first.OwnersInactive.Should().Be(1);
			_sent.Should().Contain(s => s.User == Manager && s.Title == Title(DepartmentTasksService.NotifyOwnerInactiveKey, "Replace SCBA cylinder"));
			_sent.Should().NotContain(s => s.User == Member2, "inactive members get no notices");
			(await Service().SweepDepartmentAsync(Dept)).OwnersInactive.Should().Be(0);
			_rows.Of<DepartmentTaskEvent>().Count(e => e.TaskId == task.Id && e.Kind == (int)DepartmentTaskEventKinds.OwnerInactive).Should().Be(1);
			(await Service().ListAsync(As(Manager), new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Board })).Items.Single().OwnerInactive.Should().BeTrue();
		}

		[Test]
		public async Task Sweep_does_nothing_while_unlicensed_or_with_the_tasks_flag_off()
		{
			await Service().CreateAsync(As(Manager), For(Member, due: _clock.Now.UtcDateTime.AddMinutes(-10)));
			_sent.Clear(); _published.Clear();
			var events = _rows.Of<DepartmentTaskEvent>().Count();

			_access = Access(WorkforceProSubscriptionStates.None, true);
			(await Service().SweepDepartmentAsync(Dept)).RemindersSent.Should().Be(0);
			_access = Access(WorkforceProSubscriptionStates.Active, true, Manager);
			_tasksFlag = false;
			(await Service().SweepDepartmentAsync(Dept)).OverdueRaised.Should().Be(0);

			_sent.Should().BeEmpty(); _published.Should().BeEmpty();
			_rows.Of<DepartmentTaskEvent>().Count().Should().Be(events, "nothing is queued for later (no backfill)");
		}

		[Test]
		public async Task Sweep_departments_come_from_the_repository_with_a_one_day_horizon()
		{
			await Service().CreateAsync(As(Member), For(Member, due: _clock.Now.UtcDateTime.AddHours(20)));
			(await Service().SweepDepartmentsAsync(0)).Should().Equal(Dept);
			(await Service().SweepDepartmentsAsync(Dept)).Should().BeEmpty();
		}
	}
}
