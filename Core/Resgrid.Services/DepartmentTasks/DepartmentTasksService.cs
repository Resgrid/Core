using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Localization;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Workforce Pro SM10a Tasks (shifts-scheduling-modernization-plan.md §11.3-§11.4, §12). The gate contract is on
	/// <see cref="IDepartmentTasksService"/>: reads need Workforce.Pro and Workforce.Tasks (fresh, fail closed) and active membership; every
	/// write needs the add-on licensed; managing others needs Manage tasks (no-row default: department and group admins) AND a seat held by
	/// the ACTING member (D33); self tasks need only the licence (D35). Writes run in one transaction under the department lock with their
	/// append-only event rows and audit rows; workflow events and notifications go out after commit. Private text (description, notes,
	/// comments) lives in the wholly private Content of the task and event rows and is ADP-sealed for protected departments.
	/// </summary>
	public sealed partial class DepartmentTasksService : IDepartmentTasksService
	{
		private static readonly ResourceManager Strings = new ResourceManager("Resgrid.Localization.Areas.User.Tasks.Tasks", typeof(SupportedLocales).Assembly);

		/// <summary>The most rows a lane merges in memory (Mine, Created by me) and the board reads for its "needs an owner" tile.</summary>
		public const int MemoryCap = 1000;
		public const int MaxTake = 200;
		public const int DefaultDueSoonMinutes = 60;
		public const string SystemUserId = "system";
		/// <summary>How a manual task's SourceRef carried the client's request id before M0433 moved it to <see cref="DepartmentTask.RequestId"/>
		/// (the migration's backfill reads it; nothing writes it now).</summary>
		public const string RequestRefPrefix = "req:";

		private static readonly int[] OpenWork = { (int)DepartmentTaskStates.Open, (int)DepartmentTaskStates.InProgress, (int)DepartmentTaskStates.Blocked };

		private readonly IWorkforceRowRepository _rows;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IFeatureToggleService _flags;
		private readonly IPermissionsService _permissions;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IUnitsService _units;
		private readonly IChecklistAssignmentService _audiences;
		private readonly IUserProfileService _profiles;
		private readonly IDepartmentSettingsService _settings;
		private readonly ICommunicationService _communication;
		private readonly IUnitOfWork _uow;
		private readonly IAuditLogsRepository _audit;
		private readonly IEventAggregator _events;
		private readonly Lazy<IProtectedReadService> _read;
		private readonly Lazy<IProtectedWriteService> _write;
		private readonly Lazy<IRecordWorkAssignmentsService> _recordWork;
		private readonly TimeProvider _clock;
		// SM10b: promote (Readiness Pro work orders), completion signatures, file scanning, and the call and inspection-violation sources. Lazy
		// where the other module may reach back here; Autofac supplies all of them (the defaults only keep older test factories compiling).
		private readonly Lazy<IWorkOrdersService> _workOrders;
		private readonly Lazy<IReadinessAccessService> _readiness;
		private readonly Lazy<ISignatureService> _signatures;
		private readonly IRecordAttachmentScanner _scanner;
		private readonly Lazy<ICallsService> _calls;
		private readonly Lazy<IAuthorizationService> _authorization;
		private readonly Lazy<IRecordsInspectionsService> _inspections;
		private readonly Lazy<IRmsViolationsRepository> _violations;
		// SM10b part 2: the Records row source (a row the member can read, its draft values).
		private readonly Lazy<IRecordsService> _records;
		private readonly Lazy<IRecordsAuthorizationService> _recordsAuthorization;
		// 2026-12-07 (§15.1): SM3 crews for the Crew/OnDutyCrew audiences and per-crew recurrence, and the Readiness Pro fire watch and impairment
		// sources. Lazy: rotations reach the roster resolver and fire protection reaches Records permits.
		private readonly Lazy<IShiftRotationService> _rotations;
		private readonly Lazy<IFireProtectionService> _fireProtection;

		public DepartmentTasksService(IWorkforceRowRepository rows, IWorkforceProAccessService workforcePro, IFeatureToggleService flags, IPermissionsService permissions,
			IDepartmentsService departments, IDepartmentGroupsService groups, IPersonnelRolesService roles, IUnitsService units, IChecklistAssignmentService audiences,
			IUserProfileService profiles, IDepartmentSettingsService settings, ICommunicationService communication, IUnitOfWork uow, IAuditLogsRepository audit,
			IEventAggregator events, Lazy<IProtectedReadService> read, Lazy<IProtectedWriteService> write, Lazy<IRecordWorkAssignmentsService> recordWork,
			TimeProvider clock = null, Lazy<IWorkOrdersService> workOrders = null, Lazy<IReadinessAccessService> readiness = null, Lazy<ISignatureService> signatures = null,
			IRecordAttachmentScanner scanner = null, Lazy<ICallsService> calls = null, Lazy<IAuthorizationService> authorization = null,
			Lazy<IRecordsInspectionsService> inspections = null, Lazy<IRmsViolationsRepository> violations = null, Lazy<IRecordsService> records = null,
			Lazy<IRecordsAuthorizationService> recordsAuthorization = null, Lazy<IShiftRotationService> rotations = null, Lazy<IFireProtectionService> fireProtection = null)
		{
			_rows = rows; _workforcePro = workforcePro; _flags = flags; _permissions = permissions; _departments = departments; _groups = groups; _roles = roles;
			_units = units; _audiences = audiences; _profiles = profiles; _settings = settings; _communication = communication; _uow = uow; _audit = audit;
			_events = events; _read = read; _write = write; _recordWork = recordWork;
			_clock = clock ?? TimeProvider.System;
			_workOrders = workOrders; _readiness = readiness; _signatures = signatures; _scanner = scanner; _calls = calls; _authorization = authorization;
			_inspections = inspections; _violations = violations; _records = records; _recordsAuthorization = recordsAuthorization;
			_rotations = rotations; _fireProtection = fireProtection;
		}

		private DateTime Now => _clock.GetUtcNow().UtcDateTime;

		private static DepartmentTaskException Fail(int status, string code) => new DepartmentTaskException(status, code);

		private static bool Same(string a, string b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static string AudienceKey(int kind, string id) => kind.ToString(CultureInfo.InvariantCulture) + ":" + (id ?? string.Empty);

		private static bool IsShared(DepartmentTask task) => task.AudienceKind != (int)DepartmentTaskAudienceKinds.Person;

		/// <summary>The member the task is with: who claimed it, or the Person audience.</summary>
		private static string OwnerOf(DepartmentTask task) =>
			!string.IsNullOrWhiteSpace(task.ClaimedByUserId) ? task.ClaimedByUserId : task.AudienceKind == (int)DepartmentTaskAudienceKinds.Person ? task.AudienceId : null;

		/// <summary>A task a member made for themselves (D35).</summary>
		private static bool IsSelfTask(DepartmentTask task) => task.AudienceKind == (int)DepartmentTaskAudienceKinds.Person && Same(task.AudienceId, task.CreatedBy);

		private static string EnumName<TEnum>(int? value) where TEnum : struct, Enum
		{
			if (!value.HasValue) return null;
			var typed = (TEnum)Enum.ToObject(typeof(TEnum), value.Value);
			return Enum.IsDefined(typeof(TEnum), typed) ? typed.ToString() : value.Value.ToString(CultureInfo.InvariantCulture);
		}

		// ---------------------------------------------------------------- gate

		/// <summary>One gate evaluation for the acting member (§11.3): the Workforce Pro access, admin and group-admin standing, the Manage tasks
		/// right and the member's own audiences (person, roles, group, staffed units).</summary>
		private sealed class Ctx
		{
			public DepartmentTaskActor Actor { get; init; }
			public WorkforceProAccess Access { get; init; }
			public bool IsAdmin { get; init; }
			public bool IsGroupAdmin { get; init; }
			public int? GroupId { get; init; }
			public bool HasPermission { get; init; }
			/// <summary>The rule's "lock to group" applies (never to department admins): a manager manages only their own group's audiences.</summary>
			public bool LockedToGroup { get; init; }
			public HashSet<string> Audiences { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			public List<(int Kind, string Id)> SharedAudiences { get; init; } = new List<(int Kind, string Id)>();
			public int DepartmentId => Actor.DepartmentId;
			public string UserId => Actor.UserId;
			public bool Licensed => Access.Licensed;
			public bool Seated => Access.HoldsSeat(Actor.UserId);
			public bool CanManage => Licensed && Seated && HasPermission;
			public bool InAudience(int kind, string id) => !string.IsNullOrWhiteSpace(id) && Audiences.Contains(AudienceKey(kind, id));
		}

		private async Task<WorkforceProAccess> WorkforceProAsync(int departmentId)
		{
			try { return await _workforcePro.GetAccessAsync(departmentId) ?? WorkforceProAccess.NotOffered(departmentId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); return WorkforceProAccess.NotOffered(departmentId); }
		}

		/// <summary>Workforce.Tasks evaluated fresh (no flag cache); any failure reads as off.</summary>
		private async Task<bool> TasksFlagAsync(int departmentId)
		{
			try { return (await _flags.EvaluateFreshAsync(FeatureFlagKeys.WorkforceTasks, departmentId))?.IsEnabled == true; }
			catch (Exception ex) { Framework.Logging.LogException(ex); return false; }
		}

		/// <summary>Reads: Workforce.Pro offered, Workforce.Tasks on, an active member (404 TasksUnavailable / 403 MembershipRequired).</summary>
		private async Task<Ctx> ReadGateAsync(DepartmentTaskActor actor)
		{
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) throw Fail(403, "MembershipRequired");
			var access = await WorkforceProAsync(actor.DepartmentId);
			if (!access.Offered || !await TasksFlagAsync(actor.DepartmentId)) throw Fail(404, "TasksUnavailable");
			var member = await _departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, true);
			if (!DepartmentMemberStateHelper.IsActiveMember(member, actor.DepartmentId)) throw Fail(403, "MembershipRequired");
			return await ContextAsync(actor, access, member);
		}

		private async Task<Ctx> ContextAsync(DepartmentTaskActor actor, WorkforceProAccess access, DepartmentMember member)
		{
			var departmentId = actor.DepartmentId;
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			var isAdmin = member.IsAdmin == true || Same(department?.ManagingUserId, actor.UserId);
			var group = await _groups.GetGroupForUserAsync(actor.UserId, departmentId);
			if (group != null && group.DepartmentId != departmentId) group = null;
			var isGroupAdmin = group?.IsUserGroupAdmin(actor.UserId) == true;
			var roles = ((await _roles.GetRolesForUserAsync(actor.UserId, departmentId)) ?? new List<PersonnelRole>())
				.Where(r => r != null && r.DepartmentId == departmentId).ToList();
			var rule = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.ManageTasks);
			// PermissionRights.Holds treats a missing row as "department admins only"; Manage tasks' no-row default is department AND group
			// admins (§12.4), so the row's action (or that default) is evaluated here directly. Admins always hold it.
			var holds = RecordPermissionEvaluation.IsSatisfied(rule?.Action ?? (int)PermissionActions.DepartmentAndGroupAdmins, rule?.Data, isAdmin, isGroupAdmin, roles);

			var shared = new List<(int Kind, string Id)>();
			foreach (var role in roles) shared.Add(((int)DepartmentTaskAudienceKinds.Role, role.PersonnelRoleId.ToString(CultureInfo.InvariantCulture)));
			if (group != null) shared.Add(((int)DepartmentTaskAudienceKinds.Group, group.DepartmentGroupId.ToString(CultureInfo.InvariantCulture)));
			// Unit audience: the units the member is staffed on now (the unit's active roles, as checklist Unit assignments resolve).
			foreach (var unitRole in (await _units.GetAllActiveRolesForUnitsByDepartmentIdAsync(departmentId)) ?? new List<UnitActiveRole>())
				if (unitRole != null && unitRole.DepartmentId == departmentId && Same(unitRole.UserId, actor.UserId))
					shared.Add(((int)DepartmentTaskAudienceKinds.Unit, unitRole.UnitId.ToString(CultureInfo.InvariantCulture)));
			// Crew and OnDutyCrew audiences (SM3), resolved now: the crews the member stands on, and the on-duty crew when they are on duty.
			shared.AddRange(await CrewAudiencesOfAsync(departmentId, actor.UserId));
			shared = shared.Distinct().ToList();

			var audiences = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AudienceKey((int)DepartmentTaskAudienceKinds.Person, actor.UserId) };
			foreach (var (kind, id) in shared) audiences.Add(AudienceKey(kind, id));

			return new Ctx
			{
				Actor = actor, Access = access, IsAdmin = isAdmin, IsGroupAdmin = isGroupAdmin, GroupId = group?.DepartmentGroupId, HasPermission = holds,
				LockedToGroup = rule?.LockToGroup == true && !isAdmin, Audiences = audiences, SharedAudiences = shared
			};
		}

		/// <summary>Writes: the add-on licensed (402 WorkforceProRequired; read-only after a lapse, grace is licensed).</summary>
		private async Task<Ctx> WriteGateAsync(DepartmentTaskActor actor)
		{
			var ctx = await ReadGateAsync(actor);
			if (!ctx.Licensed) throw Fail(402, "WorkforceProRequired");
			return ctx;
		}

		/// <summary>Managing others: licensed, the ACTING member's seat (D33) and Manage tasks (department admins hold it but still need a seat).</summary>
		private static void RequireManage(Ctx ctx)
		{
			try { ctx.Access.EnsureSeatedActor(ctx.UserId); }
			catch (WorkforceProAccessException ex)
			{
				if (ex.Code == WorkforceProCodes.Unavailable) throw Fail(404, "TasksUnavailable");
				if (ex.Code == WorkforceProCodes.Required) throw Fail(402, "WorkforceProRequired");
				throw Fail(403, "SeatRequired");
			}
			if (!ctx.HasPermission) throw Fail(403, "PermissionRequired");
		}

		/// <summary>Whether a locked-to-group manager reaches the audience: their group, a member of it, or a unit stationed in it (roles and
		/// crews are department-wide, so never). Department-wide managers reach everything.</summary>
		private async Task<bool> InScopeAsync(Ctx ctx, int kind, string id)
		{
			if (!ctx.LockedToGroup) return true;
			if (!ctx.GroupId.HasValue || string.IsNullOrWhiteSpace(id)) return false;
			switch ((DepartmentTaskAudienceKinds)kind)
			{
				case DepartmentTaskAudienceKinds.Person:
					var group = await _groups.GetGroupForUserAsync(id, ctx.DepartmentId);
					return group != null && group.DepartmentId == ctx.DepartmentId && group.DepartmentGroupId == ctx.GroupId.Value;
				case DepartmentTaskAudienceKinds.Group:
					return id == ctx.GroupId.Value.ToString(CultureInfo.InvariantCulture);
				case DepartmentTaskAudienceKinds.Unit:
					if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var unitId)) return false;
					var unit = await _units.GetUnitByIdAsync(unitId);
					return unit != null && unit.DepartmentId == ctx.DepartmentId && unit.StationGroupId == ctx.GroupId.Value;
				default:
					return false;
			}
		}

		private async Task RequireManageAsync(Ctx ctx, int kind, string id)
		{
			RequireManage(ctx);
			if (!await InScopeAsync(ctx, kind, id)) throw Fail(403, "PermissionRequired");
		}

		private async Task<bool> CanManageTaskAsync(Ctx ctx, DepartmentTask task) => ctx.CanManage && await InScopeAsync(ctx, task.AudienceKind, task.AudienceId);

		/// <summary>Who sees a task: its audience, its claimer, creator and completer, and members holding Manage tasks (within their scope).</summary>
		private async Task<bool> CanSeeAsync(Ctx ctx, DepartmentTask task) =>
			ctx.InAudience(task.AudienceKind, task.AudienceId) || Same(task.ClaimedByUserId, ctx.UserId) || Same(task.CreatedBy, ctx.UserId)
			|| Same(task.CompletedByUserId, ctx.UserId) || ctx.HasPermission && await InScopeAsync(ctx, task.AudienceKind, task.AudienceId);

		/// <summary>The member does the work: the person it is for, its claimer, or (unclaimed shared task) any member of its audience.</summary>
		private static bool IsWorker(Ctx ctx, DepartmentTask task) =>
			Same(OwnerOf(task), ctx.UserId) || IsShared(task) && string.IsNullOrWhiteSpace(task.ClaimedByUserId) && ctx.InAudience(task.AudienceKind, task.AudienceId);

		private async Task<DepartmentTask> TaskRowAsync(Ctx ctx, string taskId)
		{
			if (string.IsNullOrWhiteSpace(taskId) || taskId.Length > 64) throw Fail(404, "TaskNotFound");
			var row = await _rows.GetAsync<DepartmentTask>(ctx.DepartmentId, taskId);
			if (row == null || row.DepartmentId != ctx.DepartmentId || !await CanSeeAsync(ctx, row)) throw Fail(404, "TaskNotFound");
			return row;
		}

		private async Task<DepartmentTaskCategory> CategoryAsync(int departmentId, string categoryId)
		{
			if (string.IsNullOrWhiteSpace(categoryId)) return null;
			var category = await _rows.GetAsync<DepartmentTaskCategory>(departmentId, categoryId);
			return category?.DepartmentId == departmentId ? category : null;
		}

		public async Task<DepartmentTaskModuleAccess> GetAccessAsync(DepartmentTaskActor actor)
		{
			var none = new DepartmentTaskModuleAccess();
			if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId)) return none;
			try
			{
				var ctx = await ReadGateAsync(actor);
				return new DepartmentTaskModuleAccess
				{
					Offered = true, Writable = ctx.Licensed, ReadOnly = !ctx.Licensed, InDunningGrace = ctx.Access.InDunningGrace, HoldsSeat = ctx.Seated,
					HasManagePermission = ctx.HasPermission, IsDepartmentAdmin = ctx.IsAdmin
				};
			}
			catch (DepartmentTaskException) { return none; }
		}

		// ---------------------------------------------------------------- writes

		/// <summary>One transaction under the department's Workforce Pro lock; the after-commit steps (workflow, notifications) run once it commits.
		/// <paramref name="cancellationToken"/> (the sweep's; member writes pass none) can stop the connection, the lock wait and the command before
		/// the commit, never after it.</summary>
		private async Task<T> WriteAsync<T>(int departmentId, Func<List<Func<Task>>, Task<T>> command, CancellationToken cancellationToken = default)
		{
			if (_uow.Transaction != null) throw new InvalidOperationException("Task commands own their transaction.");
			var after = new List<Func<Task>>();
			T result;
			try
			{
				await _uow.CreateOrGetConnectionAsync(cancellationToken);
				await _rows.LockDepartmentAsync(departmentId, cancellationToken);
				result = await command(after);
				cancellationToken.ThrowIfCancellationRequested();
				_uow.CommitChanges();
			}
			catch
			{
				_uow.DiscardChanges();
				throw;
			}
			foreach (var step in after)
			{
				try { await step(); }
				catch (Exception ex) { Framework.Logging.LogException(ex); /* workflows and notices are not the record (§12.2 rule 7) */ }
			}
			return result;
		}

		/// <summary>Seals the wholly private Content through ADP (WorkOrdersService's non-split path): refused 403 ProtectedDataRequired when the
		/// department enforces protection and the text could not be enveloped.</summary>
		private async Task SealAsync<T>(DepartmentTaskActor actor, T row) where T : WorkforceRow
		{
			var fields = WorkforceTables.Fields<T>();
			if (fields.Count == 0) return;
			if (fields.Values.All(f => string.IsNullOrEmpty(f.Get(row)))) return;
			ProtectedWriteResult result;
			try
			{
				result = await _write.Value.PrepareRecordsEntityWriteAsync(row.DepartmentId, row, (T)null, row.Id, fields, () => MarkProtected(row), actor?.GrantToken, actor?.UserId, false);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				throw Fail(403, "ProtectedDataRequired");
			}
			if (result?.Success != true || result.IsProtected && fields.Values.Any(f => !string.IsNullOrEmpty(f.Get(row)) && !ProtectedDataEnvelope.HasEnvelopePrefix(f.Get(row))))
				throw Fail(403, "ProtectedDataRequired");
		}

		private static void MarkProtected(WorkforceRow row)
		{
			if (row is DepartmentTask task) task.IsProtected = true;
			else if (row is DepartmentTaskEvent evt) evt.IsProtected = true;
			else if (row is DepartmentTaskRecurrence recurrence) recurrence.IsProtected = true;
			else if (row is DepartmentTaskFile file) file.IsProtected = true;
		}

		/// <summary>The task's private members for a write that changes them: opened through the grant (never the display path); a sealed
		/// Content that cannot be opened refuses the write.</summary>
		private async Task<DepartmentTaskContent> OpenContentForWriteAsync(DepartmentTaskActor actor, DepartmentTask row)
		{
			if (string.IsNullOrEmpty(row.Content)) return new DepartmentTaskContent();
			if (ProtectedDataEnvelope.HasEnvelopePrefix(row.Content))
			{
				ProtectedReadResult result;
				try { result = await _read.Value.ResolveRecordsEntitiesForReadAsync(row.DepartmentId, new[] { (row, row.Id) }, WorkforceTables.Fields<DepartmentTask>(), actor.GrantToken, actor.UserId); }
				catch (Exception ex) { Framework.Logging.LogException(ex); throw Fail(403, "ProtectedDataRequired"); }
				if (result == null || result.RedactedFields.Count > 0 || ProtectedDataEnvelope.HasEnvelopePrefix(row.Content) || row.Content == ProtectedDataEnvelope.RedactionValue)
					throw Fail(403, "ProtectedDataRequired");
			}
			return Decode<DepartmentTaskContent>(row.Content) ?? new DepartmentTaskContent();
		}

		private static T Decode<T>(string json) where T : class
		{
			if (string.IsNullOrWhiteSpace(json)) return null;
			try { return JsonConvert.DeserializeObject<T>(json); }
			catch (JsonException) { return null; }
		}

		private static string Encode(DepartmentTaskContent content) =>
			content == null || string.IsNullOrEmpty(content.Description) && string.IsNullOrEmpty(content.CompletionNote) && string.IsNullOrEmpty(content.BlockReason) && string.IsNullOrEmpty(content.CancelNote)
				? null
				: JsonConvert.SerializeObject(content, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

		/// <summary>Bumps Revision and UpdatedOn and writes the row only when the stored revision is still the one read (409 Conflict otherwise).</summary>
		private async Task SaveTaskAsync(DepartmentTaskActor actor, DepartmentTask row, bool contentChanged)
		{
			if (contentChanged) await SealAsync(actor, row);
			var expected = row.Revision;
			row.Revision = expected + 1;
			row.UpdatedOn = Now;
			if (!await _rows.UpdateAsync(row, expected)) throw Fail(409, "Conflict");
		}

		/// <summary>Appends a timeline row; a note goes in its private Content as {"Note": ...}, sealed like the task's.</summary>
		private async Task<DepartmentTaskEvent> AppendEventAsync(DepartmentTaskActor actor, DepartmentTask task, DepartmentTaskEventKinds kind, int? fromState, int? toState,
			string note = null, string subjectUserId = null, int step = 0, int recipients = 0)
		{
			var row = new DepartmentTaskEvent
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = task.DepartmentId, CreatedOn = Now, CreatedBy = actor?.UserId, TaskId = task.Id, Kind = (int)kind, Step = step,
				FromState = fromState, ToState = toState, SubjectUserId = subjectUserId, Recipients = recipients
			};
			if (!string.IsNullOrWhiteSpace(note))
			{
				row.Content = JsonConvert.SerializeObject(new DepartmentTaskEventContent { Note = note });
				await SealAsync(actor, row);
			}
			await _rows.InsertAsync(row);
			return row;
		}

		/// <summary>An audit row (§12.3): ids, states and audience only, never the task's description, notes or comments.</summary>
		private async Task AuditAsync(DepartmentTaskActor actor, AuditLogTypes type, string objectId, object data)
		{
			await _audit.InsertAsync(new AuditLog
			{
				DepartmentId = actor.DepartmentId, ObjectDepartmentId = actor.DepartmentId, UserId = actor.UserId ?? SystemUserId, ObjectId = objectId, LogType = (int)type,
				LoggedOn = Now, Successful = true, Message = type.ToString(), Data = JsonConvert.SerializeObject(data), ServerName = Environment.MachineName,
				IpAddress = actor.IpAddress, UserAgent = actor.UserAgent
			}, CancellationToken.None);
		}

		/// <summary>
		/// An audit row for a type the lead appends to <see cref="AuditLogTypes"/> at merge (DepartmentTaskRecurrenceChanged, DepartmentTaskPromoted):
		/// resolved by name so this slice compiles before the value exists, and skipped (logged) until it does.
		/// </summary>
		private async Task AuditByNameAsync(DepartmentTaskActor actor, string typeName, string objectId, object data)
		{
			if (Enum.TryParse<AuditLogTypes>(typeName, false, out var type) && Enum.IsDefined(typeof(AuditLogTypes), type))
				await AuditAsync(actor, type, objectId, data);
			else
				Framework.Logging.LogDebug($"Audit type {typeName} is not defined yet; the task change was stored without an audit row.");
		}

		private static string Text(string value, int max, bool required = false)
		{
			var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
			if (trimmed == null && required) throw Fail(400, "InvalidInput");
			if (trimmed != null && trimmed.Length > max) throw Fail(400, "TextTooLong");
			return trimmed;
		}

		private static DateTime? Due(DateTime? value)
		{
			if (!value.HasValue) return null;
			if (value.Value.Year < 2000 || value.Value.Year > 2200) throw Fail(400, "InvalidInput");
			return value.Value.Kind == DateTimeKind.Local ? value.Value.ToUniversalTime() : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);
		}

		// ---------------------------------------------------------------- audiences

		/// <summary>Validates and normalizes an audience: Person must be an active member, Role/Group/Unit the department's own (the checklist
		/// assignment validation); Crew a crew label the department's rotations bind now (stored with the binding's spelling) and OnDutyCrew
		/// <see cref="DepartmentTaskAudiences.AnyCrew"/>, both only while the rotations have a crew (400 AudienceNotSupported otherwise).</summary>
		private async Task<(int Kind, string Id)> AudienceAsync(int departmentId, int kind, string id)
		{
			if (kind == (int)DepartmentTaskAudienceKinds.Crew || kind == (int)DepartmentTaskAudienceKinds.OnDutyCrew) return await CrewAudienceAsync(departmentId, kind, id);
			if (!Enum.IsDefined(typeof(DepartmentTaskAudienceKinds), kind)) throw Fail(400, "InvalidInput");
			var trimmed = string.IsNullOrWhiteSpace(id) ? null : id.Trim();
			if (trimmed == null || trimmed.Length > 128) throw Fail(400, "AudienceNotFound");
			if (kind == (int)DepartmentTaskAudienceKinds.Person)
			{
				var member = await _departments.GetDepartmentMemberAsync(trimmed, departmentId, true);
				if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId)) throw Fail(400, "AudienceNotFound");
				return (kind, member.UserId);
			}
			if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) || numeric <= 0) throw Fail(400, "AudienceNotFound");
			var normalized = numeric.ToString(CultureInfo.InvariantCulture);
			try { await _audiences.ValidateAsync(departmentId, kind, normalized); }
			catch (ChecklistException) { throw Fail(400, "AudienceNotFound"); }
			return (kind, normalized);
		}

		/// <summary>The active members (not deleted, disabled or hidden) of an audience: the inactive-member policy for every notice.</summary>
		private async Task<HashSet<string>> AudienceMembersAsync(int departmentId, int kind, string id, HashSet<string> active)
		{
			var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (string.IsNullOrWhiteSpace(id)) return members;
			if (kind == (int)DepartmentTaskAudienceKinds.Person) members.Add(id);
			else if (kind is (int)DepartmentTaskAudienceKinds.Role or (int)DepartmentTaskAudienceKinds.Group or (int)DepartmentTaskAudienceKinds.Unit)
				members.UnionWith((await _audiences.MembersAsync(departmentId, kind, id)) ?? new HashSet<string>());
			else if (kind is (int)DepartmentTaskAudienceKinds.Crew or (int)DepartmentTaskAudienceKinds.OnDutyCrew)
				members.UnionWith(await CrewMembersAsync(departmentId, kind, id));
			members.IntersectWith(active);
			return members;
		}

		private async Task<HashSet<string>> ActiveMembersAsync(int departmentId) =>
			new HashSet<string>((await _departments.GetActiveMemberUserIdsAsync(departmentId)) ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);

		// ---------------------------------------------------------------- notifications and workflow

		/// <summary>A Tasks string in the member's language; the English fallback while the resource (or the key) is missing.</summary>
		public static string Localized(string key, string fallback, CultureInfo culture)
		{
			try { return Strings.GetString(key, culture) ?? fallback; }
			catch (MissingManifestResourceException) { return fallback; }
			catch (MissingSatelliteAssemblyException) { return fallback; }
		}

		private static CultureInfo CultureFor(UserProfile profile)
		{
			try
			{
				var culture = CultureInfo.GetCultureInfo(profile?.Language ?? "en");
				return SupportedLocales.GetSupportedCultures().Contains(culture.TwoLetterISOLanguageName) ? culture : CultureInfo.GetCultureInfo("en");
			}
			catch (CultureNotFoundException) { return CultureInfo.GetCultureInfo("en"); }
		}

		public const string NotifyAssignedKey = "NotifyAssignedTitle";
		public const string NotifyDueSoonKey = "NotifyDueSoonTitle";
		public const string NotifyDueKey = "NotifyDueTitle";
		public const string NotifyOverdueKey = "NotifyOverdueTitle";
		public const string NotifyEscalatedKey = "NotifyEscalatedTitle";
		public const string NotifyOwnerInactiveKey = "NotifyOwnerInactiveTitle";

		private static readonly IReadOnlyDictionary<string, string> English = new Dictionary<string, string>
		{
			[NotifyAssignedKey] = "Task assigned: {0}",
			[NotifyDueSoonKey] = "Task due soon: {0}",
			[NotifyDueKey] = "Task due now: {0}",
			[NotifyOverdueKey] = "Task overdue: {0}",
			[NotifyEscalatedKey] = "Task escalated: {0}",
			[NotifyOwnerInactiveKey] = "Task needs an owner: {0}"
		};

		public static string TaskLink(string taskId) => (Config.SystemBehaviorConfig.ResgridBaseUrl ?? string.Empty).TrimEnd('/') + "/User/Tasks/View/" + taskId;

		/// <summary>A notice title ("Task assigned: {title}") in the member's language, the English text while the Tasks resource lacks the key.</summary>
		public static string NoticeTitle(string key, string taskTitle, CultureInfo culture)
		{
			var fallback = English.TryGetValue(key ?? string.Empty, out var english) ? english : "{0}";
			try { return string.Format(culture, Localized(key, fallback, culture), taskTitle); }
			catch (FormatException) { return string.Format(culture, fallback, taskTitle); }
		}

		/// <summary>An audience's active members as of the call (for <see cref="NotifyAsync"/>'s handoff re-check).</summary>
		private Func<HashSet<string>, Task<HashSet<string>>> MembersNow(int departmentId, int kind, string id) =>
			active => AudienceMembersAsync(departmentId, kind, id, active);

		/// <summary>
		/// One notice per active member over the paths they have on. The text is the task's title (plaintext metadata) and a link to it, never
		/// its description or notes. Membership is read again here, at the handoff: a recipient chosen before the write who was deactivated (or
		/// removed) since gets nothing, and with <paramref name="audienceNow"/> (the members the notice is meant for, read now: the task's role,
		/// group or unit, an escalation target) one who left that audience since gets nothing either. The re-check only narrows the recipients
		/// chosen with the write, never adds to them. Returns how many members could be sent to; one member's failure never stops the rest.
		/// </summary>
		private async Task<int> NotifyAsync(int departmentId, IEnumerable<string> userIds, string key, DepartmentTask task,
			Func<HashSet<string>, Task<HashSet<string>>> audienceNow = null)
		{
			var recipients = (userIds ?? Enumerable.Empty<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (recipients.Count == 0) return 0;
			var active = await ActiveMembersAsync(departmentId);
			recipients = recipients.Where(active.Contains).ToList();
			if (recipients.Count == 0) return 0;
			if (audienceNow != null)
			{
				var current = new HashSet<string>((await audienceNow(active)) ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
				recipients = recipients.Where(current.Contains).ToList();
				if (recipients.Count == 0) return 0;
			}
			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null) return 0;
			var number = await _settings.GetTextToCallNumberForDepartmentAsync(departmentId);
			var sent = 0;
			foreach (var userId in recipients)
			{
				try
				{
					var profile = await _profiles.GetProfileByUserIdAsync(userId);
					var title = NoticeTitle(key, task.Title, CultureFor(profile));
					if (await _communication.SendNotificationAsync(userId, departmentId, title + " " + TaskLink(task.Id), number, department, title, profile))
						sent++;
				}
				catch (Exception ex)
				{
					// Provider errors can carry content or credentials; only routing and the exception type leave this boundary.
					Framework.Logging.LogError($"Task notice failed for department {departmentId}: {ex.GetType().FullName}.");
				}
			}
			return sent;
		}

		/// <summary>The F12 payload (§12.2): ids, names of configuration, enum names, instants. Never the title, description or notes.</summary>
		private DepartmentTaskWorkflowEvent Workflow(DepartmentTask task, DepartmentTaskCategory category, DepartmentTaskWorkflowChanges change, string actorUserId) => new DepartmentTaskWorkflowEvent
		{
			DepartmentId = task.DepartmentId, Change = change, TaskId = task.Id, TaskNumber = task.DisplayNumber, CategoryId = task.CategoryId, CategoryName = category?.Name,
			Priority = EnumName<DepartmentTaskPriorities>(task.Priority), State = EnumName<DepartmentTaskStates>(task.State),
			AudienceKind = EnumName<DepartmentTaskAudienceKinds>(task.AudienceKind), AudienceId = task.AudienceId, AssigneeUserId = OwnerOf(task), DueOn = task.DueOn,
			SourceKind = EnumName<DepartmentTaskSourceKinds>(task.SourceKind),
			SourceId = task.SourceKind == (int)DepartmentTaskSourceKinds.Manual ? null : task.SourceRef,
			CallId = task.CallId, WorkOrderId = task.PromotedWorkOrderId, RecurrenceId = task.RecurrenceId, CancelKind = EnumName<DepartmentTaskCancelKinds>(task.CancelKind),
			ActorUserId = actorUserId, OccurredOn = Now
		};

		/// <summary>Raised after commit, only while the add-on is licensed (§12.2 rule 5); never fatal.</summary>
		private void Publish(WorkforceProAccess access, DepartmentTaskWorkflowEvent workflowEvent)
		{
			if (access?.Licensed != true) return;
			ContentWorkflowContext.Publish(_events, workflowEvent);
		}

		// ---------------------------------------------------------------- summaries

		private sealed class Labels
		{
			public Dictionary<string, DepartmentTaskCategory> Categories = new Dictionary<string, DepartmentTaskCategory>(StringComparer.OrdinalIgnoreCase);
			public Dictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			public Dictionary<string, string> Audiences = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			public HashSet<string> Active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		}

		private async Task<Labels> LabelsAsync(int departmentId, IReadOnlyCollection<DepartmentTask> tasks)
		{
			var labels = new Labels();
			if (tasks.Count == 0) return labels;
			// The categories the listed tasks reference (bounded by the page), never the department's first rows of a growing list: a task in any
			// category keeps its name and its verification policy.
			var categoryIds = tasks.Select(t => t.CategoryId).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (categoryIds.Count > 0)
				foreach (var category in await _rows.GetManyAsync<DepartmentTaskCategory>(departmentId, categoryIds) ?? new List<DepartmentTaskCategory>())
					if (category != null && category.DepartmentId == departmentId) labels.Categories[category.Id] = category;
			labels.Active = await ActiveMembersAsync(departmentId);
			var people = tasks.Select(t => t.ClaimedByUserId).Concat(tasks.Where(t => t.AudienceKind == (int)DepartmentTaskAudienceKinds.Person).Select(t => t.AudienceId))
				.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (people.Count > 0)
			{
				var profiles = await _profiles.GetAllProfilesForDepartmentAsync(departmentId) ?? new Dictionary<string, UserProfile>();
				foreach (var id in people)
					labels.Names[id] = profiles.TryGetValue(id, out var profile) && profile != null ? profile.FullName?.AsFirstNameLastName?.Trim() ?? string.Empty : string.Empty;
			}
			foreach (var (kind, id) in tasks.Where(IsShared).Select(t => (t.AudienceKind, t.AudienceId)).Distinct())
			{
				if (kind is (int)DepartmentTaskAudienceKinds.Crew or (int)DepartmentTaskAudienceKinds.OnDutyCrew)
				{
					labels.Audiences[AudienceKey(kind, id)] = await CrewAudienceLabelAsync(departmentId, kind, id);
					continue;
				}
				if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)) continue;
				string name = null;
				try
				{
					switch ((DepartmentTaskAudienceKinds)kind)
					{
						case DepartmentTaskAudienceKinds.Role:
							var role = await _roles.GetRoleByIdAsync(numeric); name = role?.DepartmentId == departmentId ? role.Name : null; break;
						case DepartmentTaskAudienceKinds.Group:
							var group = await _groups.GetGroupByIdAsync(numeric, false); name = group?.DepartmentId == departmentId ? group.Name : null; break;
						case DepartmentTaskAudienceKinds.Unit:
							var unit = await _units.GetUnitByIdAsync(numeric); name = unit?.DepartmentId == departmentId ? unit.Name : null; break;
					}
				}
				catch (Exception ex) { Framework.Logging.LogException(ex); }
				labels.Audiences[AudienceKey(kind, id)] = name ?? string.Empty;
			}
			return labels;
		}

		private DepartmentTaskSummary Summary(DepartmentTask task, Labels labels)
		{
			labels.Categories.TryGetValue(task.CategoryId ?? string.Empty, out var category);
			var requiresVerification = category?.RequiresVerification == true;
			var owner = OwnerOf(task);
			string audienceLabel;
			if (task.AudienceKind == (int)DepartmentTaskAudienceKinds.Person) labels.Names.TryGetValue(task.AudienceId ?? string.Empty, out audienceLabel);
			else labels.Audiences.TryGetValue(AudienceKey(task.AudienceKind, task.AudienceId), out audienceLabel);
			string claimedName = null;
			if (!string.IsNullOrWhiteSpace(task.ClaimedByUserId)) labels.Names.TryGetValue(task.ClaimedByUserId, out claimedName);
			return new DepartmentTaskSummary
			{
				Id = task.Id, DisplayNumber = task.DisplayNumber, Title = task.Title, CategoryId = task.CategoryId, CategoryName = category?.Name, CategoryColor = category?.Color,
				Priority = task.Priority, State = task.State, DueOn = task.DueOn, Overdue = DepartmentTaskRules.IsOverdue(task, Now), AudienceKind = task.AudienceKind,
				AudienceId = task.AudienceId, AudienceLabel = audienceLabel, ClaimedByUserId = task.ClaimedByUserId, ClaimedByName = claimedName, CreatedBy = task.CreatedBy,
				CreatedOn = task.CreatedOn, SourceKind = task.SourceKind, SourceLabel = task.SourceLabel,
				SourceRef = task.SourceKind == (int)DepartmentTaskSourceKinds.Manual ? null : task.SourceRef,
				OwnerInactive = DepartmentTaskRules.IsOpenWork((DepartmentTaskStates)task.State) && owner != null && !labels.Active.Contains(owner),
				AwaitingVerification = task.State == (int)DepartmentTaskStates.Done && requiresVerification, Revision = task.Revision
			};
		}

		private async Task<DepartmentTaskSummary> SummaryAsync(int departmentId, DepartmentTask task) => Summary(task, await LabelsAsync(departmentId, new[] { task }));
	}
}
