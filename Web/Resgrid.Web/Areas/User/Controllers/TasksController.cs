using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Tasks;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Workforce Pro SM10a Tasks (shifts-scheduling-modernization-plan.md §11.3, §11.4): My tasks, the supervisor board, the task page with its
	/// timeline and actions, the task form and the department's categories. The pages 404 while Workforce.Pro or Workforce.Tasks is off
	/// (WorkforceProRequestGate, then the service's module access); a lapsed add-on leaves them read-only. Plain forms with post-redirect-get;
	/// a refused command comes back as a message on the page it was sent from. IDepartmentTasksService enforces every rule (gate, seat,
	/// permission, separation of duties, ADP); this controller only shapes pages and maps its refusals.
	/// Under Advanced Data Protection the private text (description, notes, comments) is redacted until the member unlocks it: the unlock and
	/// the note forms carry the grant (bound by the reveal module) and Reopen renders the page from that POST, as Work Orders does.
	/// </summary>
	[Area("User"), Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None), RequestSizeLimit(256 * 1024)]
	[DepartmentLocalTime]
	public sealed partial class TasksController : SecureBaseController
	{
		public const string ErrorKey = "TasksError";
		public const string MessageKey = "TasksMessage";
		public const string ShellKey = "TaskShell";
		public const int LaneSize = 50;
		public const int BoardPageSize = 25;
		public const int EscalationRows = 5;

		private static readonly HashSet<string> Commands = new HashSet<string>(StringComparer.Ordinal)
		{
			"claim", "release", "start", "block", "unblock", "complete", "verify", "return", "cancel", "reopen", "reassign"
		};

		private readonly IDepartmentTasksService _tasks;
		private readonly IWorkforceProAccessService _workforcePro;
		private readonly IProtectedGrantContext _grant;
		private readonly IDepartmentDataProtectionService _protection;
		private readonly IDepartmentsService _departments;
		private readonly IPersonnelRolesService _roles;
		private readonly IDepartmentGroupsService _groups;
		private readonly IUnitsService _units;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Tasks.Tasks> _strings;
		private readonly IShiftsService _shifts;
		private readonly IWorkShiftsService _workshifts;

		private DepartmentTaskModuleAccess _access;
		private bool _protectionEnforced;
		private Dictionary<string, string> _names;

		public TasksController(IDepartmentTasksService tasks, IWorkforceProAccessService workforcePro, IProtectedGrantContext grant, IDepartmentDataProtectionService protection,
			IDepartmentsService departments, IPersonnelRolesService roles, IDepartmentGroupsService groups, IUnitsService units,
			IStringLocalizer<Resgrid.Localization.Areas.User.Tasks.Tasks> strings, IShiftsService shifts, IWorkShiftsService workshifts)
		{
			_tasks = tasks; _workforcePro = workforcePro; _grant = grant; _protection = protection; _departments = departments; _roles = roles; _groups = groups;
			_units = units; _strings = strings; _shifts = shifts; _workshifts = workshifts;
		}

		// ---------------------------------------------------------------- request plumbing

		/// <summary>The acting member, with the ADP grant the request carried (header or the bound form's field) and the audit metadata.</summary>
		internal DepartmentTaskActor Actor => new DepartmentTaskActor
		{
			DepartmentId = DepartmentId, UserId = UserId, GrantToken = _grant?.GrantToken, IpAddress = RequestIp(),
			UserAgent = Request?.Headers["User-Agent"].ToString() is { Length: > 0 } agent ? (agent.Length > 500 ? agent.Substring(0, 500) : agent) : null
		};

		private string RequestIp()
		{
			if (Request == null) return null;
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; }
		}

		private DepartmentTaskModuleAccess Access => _access ?? new DepartmentTaskModuleAccess();

		private DepartmentTime Time => DepartmentTime.From(ViewData);

		public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
		{
			Response.Headers["Cache-Control"] = "no-store";

			// Workforce Pro (§11.3): invisible while the Workforce.Pro flag is off; the service adds the Workforce.Tasks child flag.
			var workforcePro = await WorkforceProRequestGate.GetAccessAsync(HttpContext, _workforcePro, DepartmentId);
			if (workforcePro == null || !workforcePro.Offered)
			{
				context.Result = NotFound();
				return;
			}

			try
			{
				_access = await _tasks.GetAccessAsync(Actor);
			}
			catch (DepartmentTaskException refused)
			{
				context.Result = refused.StatusCode == 404 ? NotFound() : View("Unavailable", new TaskUnavailableView { Message = Message(refused.Code), StatusCode = refused.StatusCode });
				return;
			}

			if (_access == null || !_access.Offered)
			{
				context.Result = NotFound();
				return;
			}

			ViewData[ShellKey] = new TaskShellView
			{
				Access = _access,
				GraceEndsUtc = _access.IsDepartmentAdmin && _access.InDunningGrace ? workforcePro.GraceEndsUtc : null,
				Message = TempData?[MessageKey] as string,
				Error = TempData?[ErrorKey] as string
			};
			_protectionEnforced = await _protection.IsProtectionEnforcedAsync(DepartmentId);
			ViewBag.ProtectionEnforced = _protectionEnforced;
			ViewBag.ProtectedGrant = _grant?.GrantToken;
			ViewBag.GrantExpiresOn = Request != null && Request.HasFormContentType ? HttpProtectedGrantContext.ReadExpiry(Request) : null;

			var executed = await next();
			if (executed?.Exception is not DepartmentTaskException ex || executed.ExceptionHandled)
				return;

			executed.ExceptionHandled = true;
			if (IsGet)
			{
				var unavailable = new TaskUnavailableView { Message = Message(ex.Code), StatusCode = ex.StatusCode };
				// A page that needs the protected-data grant offers the unlock, which reopens the same page from a POST carrying it.
				var action = context.RouteData?.Values["action"]?.ToString();
				if (ex.Code == "ProtectedDataRequired" && action is "View" or "Edit")
				{
					unavailable.UnlockDestination = action;
					unavailable.UnlockId = context.RouteData.Values["id"]?.ToString() ?? Request.Query["id"].ToString();
				}
				executed.Result = ex.StatusCode == 404 ? NotFound() : View("Unavailable", unavailable);
			}
			else
			{
				Flash(error: Message(ex.Code));
				executed.Result = BackOrIndex();
			}
		}

		private bool IsGet => string.Equals(Request?.Method, "GET", StringComparison.OrdinalIgnoreCase);

		/// <summary>A refusal's localized message ("Error{code}"), or the generic one.</summary>
		internal string Message(string code)
		{
			if (!string.IsNullOrWhiteSpace(code))
			{
				var text = _strings["Error" + code];
				if (text != null && !text.ResourceNotFound)
					return text.Value;
			}
			return _strings["ErrorGeneric"].Value;
		}

		private string L(string key) => _strings[key].Value;

		private void Flash(string message = null, string error = null)
		{
			if (TempData == null) return;
			if (!string.IsNullOrWhiteSpace(message)) TempData[MessageKey] = message;
			if (!string.IsNullOrWhiteSpace(error)) TempData[ErrorKey] = error;
		}

		/// <summary>Back to the page the form was posted from (same host only), else My tasks.</summary>
		private IActionResult BackOrIndex()
		{
			var back = Request?.Headers.Referer.ToString();
			if (!string.IsNullOrEmpty(back) && Uri.TryCreate(back, UriKind.Absolute, out var uri) && string.Equals(uri.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase)
				&& uri.AbsolutePath.StartsWith("/User/Tasks", StringComparison.OrdinalIgnoreCase))
				return Redirect(uri.PathAndQuery);
			return RedirectToAction("Index");
		}

		private void RequireWritable()
		{
			if (!Access.Writable) throw new DepartmentTaskException(402, "WorkforceProRequired");
		}

		/// <summary>Managing (bulk actions, assigning to others, recurrences): Manage tasks + a seat held by the acting member + licensed (D33). Reading the
		/// board, the Recurring tab and the report is <see cref="RequireManagerRead"/>.</summary>
		private void RequireManager()
		{
			if (Access.CanManage) return;
			if (!Access.Writable) throw new DepartmentTaskException(402, "WorkforceProRequired");
			throw new DepartmentTaskException(403, Access.HasManagePermission && !Access.HoldsSeat ? "SeatRequired" : "PermissionRequired");
		}

		private void RequireDepartmentAdmin()
		{
			if (!Access.IsDepartmentAdmin) throw new DepartmentTaskException(403, "PermissionRequired");
		}

		// ---------------------------------------------------------------- choices

		private async Task<Dictionary<string, string>> NamesAsync()
		{
			if (_names != null) return _names;
			_names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var person in (await _departments.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId) && !_names.ContainsKey(person.UserId))
					_names[person.UserId] = person.Name?.Trim();
			return _names;
		}

		private async Task<List<(string UserId, string Name)>> ActiveMembersAsync()
		{
			var names = await NamesAsync();
			return ((await _departments.GetAllMembersForDepartmentAsync(DepartmentId)) ?? new List<DepartmentMember>())
				.Where(m => m != null && DepartmentMemberStateHelper.IsActiveMember(m, DepartmentId))
				.Select(m => (m.UserId, names.TryGetValue(m.UserId ?? string.Empty, out var name) && !string.IsNullOrWhiteSpace(name) ? name : m.UserId))
				.GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
				.OrderBy(m => m.Item2, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		/// <summary>Who a task can be for: "Myself" always; people, roles, groups and units when the actor may assign to others.</summary>
		internal async Task<List<SelectListItem>> AudienceChoicesAsync(bool others, string selected)
		{
			var self = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Person, UserId);
			var items = new List<SelectListItem> { new SelectListItem(L("Myself"), self, string.IsNullOrWhiteSpace(selected) || string.Equals(selected, self, StringComparison.OrdinalIgnoreCase)) };
			if (!others) return items;

			bool Is(string value) => string.Equals(selected, value, StringComparison.OrdinalIgnoreCase);
			var people = new SelectListGroup { Name = L("People") };
			foreach (var member in (await ActiveMembersAsync()).Where(m => !string.Equals(m.UserId, UserId, StringComparison.OrdinalIgnoreCase)))
			{
				var value = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Person, member.UserId);
				items.Add(new SelectListItem(member.Name, value, Is(value)) { Group = people });
			}
			items.AddRange(await RoleAndGroupChoicesAsync(Is, includeUnits: true));
			// SM3 crews (D28): each crew label, and whoever is on duty for any crew. Only while the rotations bind a crew.
			var crews = await CrewChoicesAsync();
			if (crews.Count > 0)
			{
				var crewGroup = new SelectListGroup { Name = L("Crews") };
				foreach (var crew in crews)
				{
					var value = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Crew, crew.Crew);
					items.Add(new SelectListItem(CrewText(crew), value, Is(value)) { Group = crewGroup });
				}
				var onDuty = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.OnDutyCrew, DepartmentTaskAudiences.AnyCrew);
				items.Add(new SelectListItem(L("Audience6"), onDuty, Is(onDuty)) { Group = crewGroup });
			}
			return items;
		}

		/// <summary>The crews the rotations bind now (empty when they are off or the read fails: the crew choices are then left out).</summary>
		private async Task<List<DepartmentTaskCrewChoice>> CrewChoicesAsync()
		{
			try { return (await _tasks.GetCrewChoicesAsync(Actor)) ?? new List<DepartmentTaskCrewChoice>(); }
			catch (DepartmentTaskException) { return new List<DepartmentTaskCrewChoice>(); }
		}

		/// <summary>A crew choice's text: the label, then its shifts ("B · B Shift"), marked while it is on duty.</summary>
		private string CrewText(DepartmentTaskCrewChoice crew)
		{
			var text = crew.ShiftNames == null || crew.ShiftNames.Count == 0 ? crew.Crew : crew.Crew + " · " + string.Join(", ", crew.ShiftNames);
			return crew.OnDutyNow ? text + " (" + L("OnDutyNow") + ")" : text;
		}

		/// <summary>The sources a task is created from on the source's page (SM10b; fire watches and impairments 2026-12-07).</summary>
		private static bool IsCreatableSource(int? sourceKind) => sourceKind is (int)DepartmentTaskSourceKinds.InspectionViolation or (int)DepartmentTaskSourceKinds.Call
			or (int)DepartmentTaskSourceKinds.RecordRow or (int)DepartmentTaskSourceKinds.FireWatch or (int)DepartmentTaskSourceKinds.Impairment;

		private async Task<List<SelectListItem>> RoleAndGroupChoicesAsync(Func<string, bool> isSelected, bool includeUnits)
		{
			var items = new List<SelectListItem>();
			var roles = new SelectListGroup { Name = L("Roles") };
			foreach (var role in ((await _roles.GetRolesForDepartmentAsync(DepartmentId)) ?? new List<PersonnelRole>()).Where(r => r != null).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var value = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Role, role.PersonnelRoleId.ToString(System.Globalization.CultureInfo.InvariantCulture));
				items.Add(new SelectListItem(role.Name, value, isSelected(value)) { Group = roles });
			}
			var groups = new SelectListGroup { Name = L("Groups") };
			foreach (var group in ((await _groups.GetAllGroupsForDepartmentAsync(DepartmentId)) ?? new List<DepartmentGroup>()).Where(g => g != null).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var value = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Group, group.DepartmentGroupId.ToString(System.Globalization.CultureInfo.InvariantCulture));
				items.Add(new SelectListItem(group.Name, value, isSelected(value)) { Group = groups });
			}
			if (!includeUnits) return items;
			var units = new SelectListGroup { Name = L("Units") };
			foreach (var unit in ((await _units.GetUnitsForDepartmentAsync(DepartmentId)) ?? new List<Unit>()).Where(u => u != null && !u.IsDeleted).OrderBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var value = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Unit, unit.UnitId.ToString(System.Globalization.CultureInfo.InvariantCulture));
				items.Add(new SelectListItem(unit.Name, value, isSelected(value)) { Group = units });
			}
			return items;
		}

		/// <summary>Escalation targets: department admins ("0:"), people, roles, groups.</summary>
		private async Task<List<SelectListItem>> EscalationTargetsAsync()
		{
			var items = new List<SelectListItem> { new SelectListItem(L("DepartmentAdmins"), TaskAudienceValue.Format(0, null)) };
			var people = new SelectListGroup { Name = L("People") };
			foreach (var member in await ActiveMembersAsync())
				items.Add(new SelectListItem(member.Name, TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Person, member.UserId)) { Group = people });
			items.AddRange(await RoleAndGroupChoicesAsync(_ => false, includeUnits: false));
			return items;
		}

		private async Task<List<DepartmentTaskCategory>> ActiveCategoriesAsync() =>
			((await _tasks.GetCategoriesAsync(Actor, false)) ?? new List<DepartmentTaskCategory>()).Where(c => c != null && !c.IsArchived)
				.OrderBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

		// ---------------------------------------------------------------- module navigation (POST tabs carry the ADP grant)

		/// <summary>The section strip and the unlock forms post here, so a page can be rendered from a request that carries the ADP grant.</summary>
		[HttpPost, ValidateAntiForgeryToken]
		public Task<IActionResult> Reopen(string destination, string id) => destination switch
		{
			"Board" => Board(new TaskBoardFilter()),
			"Categories" => Categories(false),
			"View" => Detail(id),
			"Edit" => Edit(id),
			"New" => New(),
			"Index" => Index(),
			"Recurring" => Recurring(false),
			"EditRecurrence" => EditRecurrence(id),
			"Reports" => Reports(new TaskReportFilter()),
			_ => Task.FromResult<IActionResult>(RedirectToAction("Index"))
		};

		// ---------------------------------------------------------------- my tasks

		[HttpGet]
		public async Task<IActionResult> Index()
		{
			var actor = Actor;
			var view = new TaskIndexView
			{
				Mine = await _tasks.ListAsync(actor, new DepartmentTaskQuery { Lane = DepartmentTaskLanes.Mine, Take = LaneSize }) ?? new DepartmentTaskPage(),
				Audiences = await _tasks.ListAsync(actor, new DepartmentTaskQuery { Lane = DepartmentTaskLanes.MyAudiences, Take = LaneSize }) ?? new DepartmentTaskPage(),
				Created = await _tasks.ListAsync(actor, new DepartmentTaskQuery { Lane = DepartmentTaskLanes.CreatedByMe, Take = LaneSize }) ?? new DepartmentTaskPage(),
				CanWrite = Access.Writable
			};
			try { view.RecordWork = await _tasks.GetRecordWorkAsync(actor) ?? new List<DepartmentTaskRecordWorkItem>(); }
			catch (DepartmentTaskException) { view.RecordWork = new List<DepartmentTaskRecordWorkItem>(); }
			return View("Index", view);
		}

		// ---------------------------------------------------------------- board

		[HttpGet]
		public async Task<IActionResult> Board(TaskBoardFilter filter)
		{
			// Read-only after a lapse (D34), as the service's board read: Manage tasks, and the seat while licensed. Bulk actions stay CanManage.
			RequireManagerRead();
			filter ??= new TaskBoardFilter();
			filter.Page = Math.Max(0, filter.Page);
			var actor = Actor;
			var view = new TaskBoardView { Filter = filter, Counts = await _tasks.GetBoardCountsAsync(actor) ?? new DepartmentTaskBoardCounts(), Categories = await ActiveCategoriesAsync() };
			var query = new DepartmentTaskQuery
			{
				Lane = DepartmentTaskLanes.Board,
				States = filter.State.HasValue ? new List<int> { filter.State.Value } : null,
				CategoryId = string.IsNullOrWhiteSpace(filter.Category) ? null : filter.Category,
				AudienceKind = filter.Audience,
				OverdueOnly = filter.Overdue,
				// The "awaiting verification" tile's list: Done tasks in verification-required categories only, so it matches the tile's count.
				AwaitingVerificationOnly = filter.AwaitingVerification,
				// The "needs an owner" tile's list: the owner-inactive predicate runs before the count and the page, as the tile counts it.
				OwnerInactiveOnly = filter.NeedsOwner,
				Skip = filter.Page * BoardPageSize, Take = BoardPageSize
			};
			view.Page = await _tasks.ListAsync(actor, query) ?? new DepartmentTaskPage();
			view.Page.Skip = query.Skip;
			view.CanBulk = Access.CanManage && view.Page.Items.Count > 0;
			if (view.CanBulk) view.Audiences = await AudienceChoicesAsync(true, "-"); // nothing pre-selected: the manager picks the target
			return View("Board", view);
		}

		// ---------------------------------------------------------------- one task

		[HttpGet, ActionName("View")]
		public async Task<IActionResult> Detail(string id)
		{
			if (string.IsNullOrWhiteSpace(id)) throw new DepartmentTaskException(404, "TaskNotFound");
			var detail = await _tasks.GetAsync(Actor, id);
			if (detail?.Task == null) throw new DepartmentTaskException(404, "TaskNotFound");
			var view = new TaskDetailView
			{
				Detail = detail, Names = await NamesAsync(), ProtectionEnforced = _protectionEnforced, CanWrite = Access.Writable
			};
			if (Access.Writable && detail.Can?.CanReassign == true)
				view.Audiences = await AudienceChoicesAsync(true, detail.Task == null ? null : TaskAudienceValue.Format(detail.Task.AudienceKind, detail.Task.AudienceId));
			return View("Detail", view);
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Command(string id, int revision, string command, string note, string audience, string returnTo = null)
		{
			RequireWritable();
			if (string.IsNullOrWhiteSpace(id) || command == null || !Commands.Contains(command)) throw new DepartmentTaskException(400, "InvalidInput");
			var actor = Actor;
			note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
			switch (command)
			{
				case "claim": await _tasks.ClaimAsync(actor, id, revision); break;
				case "release": await _tasks.ReleaseAsync(actor, id, revision); break;
				case "start": await _tasks.StartAsync(actor, id, revision); break;
				case "block": await _tasks.BlockAsync(actor, id, revision, note); break;
				case "unblock": await _tasks.UnblockAsync(actor, id, revision); break;
				case "complete": await _tasks.CompleteAsync(actor, id, revision, note); break;
				case "verify": await _tasks.VerifyAsync(actor, id, revision); break;
				case "return": await _tasks.ReturnAsync(actor, id, revision, note); break;
				case "cancel": await _tasks.CancelAsync(actor, id, revision, note); break;
				case "reopen": await _tasks.ReopenAsync(actor, id, revision, note); break;
				case "reassign":
					if (!TaskAudienceValue.TryParse(audience, out var kind, out var audienceId) || kind == 0) throw new DepartmentTaskException(400, "InvalidInput");
					await _tasks.ReassignAsync(actor, id, revision, kind, audienceId);
					break;
			}
			Flash(L("TaskUpdated"));
			return string.Equals(returnTo, "Index", StringComparison.Ordinal) ? RedirectToAction("Index") : RedirectToAction("View", new { id });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Comment(string id, string note)
		{
			RequireWritable();
			if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(note)) throw new DepartmentTaskException(400, "NoteRequired");
			await _tasks.CommentAsync(Actor, id, note.Trim());
			Flash(L("CommentAdded"));
			return RedirectToAction("View", new { id });
		}

		// ---------------------------------------------------------------- the task form

		/// <summary>The task form; with a source (an inspection violation 3, a call 4) it is pre-filled from it (SM10b): the corrective action goes
		/// into the description only when the member's grant revealed it, and the title stays generic.</summary>
		[HttpGet]
		public async Task<IActionResult> New(int? sourceKind = null, string sourceRef = null)
		{
			RequireWritable();
			var view = new TaskEditView
			{
				Input = new TaskFormInput { RequestId = Guid.NewGuid().ToString("D"), Audience = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Person, UserId) },
				Categories = await ActiveCategoriesAsync(), CanAssignOthers = Access.CanManage, ProtectionEnforced = _protectionEnforced
			};
			if (IsCreatableSource(sourceKind) && !string.IsNullOrWhiteSpace(sourceRef))
			{
				var draft = await _tasks.GetSourceDraftAsync(Actor, sourceKind.Value, sourceRef.Trim());
				if (draft != null)
				{
					view.Input.Title = draft.Title; view.Input.Description = draft.Description; view.Input.DueOn = Time.Local(draft.DueOn);
					view.Input.SourceKind = draft.SourceKind; view.Input.SourceRef = draft.SourceRef; view.Input.CallId = draft.CallId; view.Input.SourceLabel = draft.SourceLabel;
					view.SourceDescriptionRedacted = draft.DescriptionRedacted;
					// A Records row's Person column: the owner, when the member may assign others (or it is the member).
					if (!string.IsNullOrWhiteSpace(draft.OwnerUserId) && (view.CanAssignOthers || string.Equals(draft.OwnerUserId, UserId, StringComparison.OrdinalIgnoreCase)))
						view.Input.Audience = TaskAudienceValue.Format(DepartmentTaskAudienceKinds.Person, draft.OwnerUserId);
				}
			}
			view.Audiences = await AudienceChoicesAsync(view.CanAssignOthers, view.Input.Audience);
			return View("Edit", view);
		}

		[HttpGet]
		public async Task<IActionResult> Edit(string id)
		{
			RequireWritable();
			if (string.IsNullOrWhiteSpace(id)) throw new DepartmentTaskException(404, "TaskNotFound");
			var detail = await _tasks.GetAsync(Actor, id);
			if (detail?.Task == null) throw new DepartmentTaskException(404, "TaskNotFound");
			if (detail.Can?.CanEdit != true) throw new DepartmentTaskException(403, "PermissionRequired");
			var task = detail.Task;
			var categories = await ActiveCategoriesAsync();
			if (!string.IsNullOrWhiteSpace(task.CategoryId) && categories.All(c => c.Id != task.CategoryId))
				categories.Add(new DepartmentTaskCategory { Id = task.CategoryId, Name = task.CategoryName ?? task.CategoryId, Color = task.CategoryColor });
			return View("Edit", new TaskEditView
			{
				Input = new TaskFormInput
				{
					Id = task.Id, Title = task.Title, Description = detail.PrivateRedacted ? null : detail.Description, CategoryId = task.CategoryId, Priority = task.Priority,
					DueOn = Time.Local(task.DueOn), Revision = task.Revision
				},
				Categories = categories, AudienceLabel = task.AudienceLabel, Locked = detail.PrivateRedacted, ProtectionEnforced = _protectionEnforced
			});
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> Save(TaskFormInput input)
		{
			RequireWritable();
			if (input == null || string.IsNullOrWhiteSpace(input.Title)) throw new DepartmentTaskException(400, "InvalidInput");
			var due = Time.ToUtc(input.DueOn);
			var title = input.Title.Trim();
			var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
			var category = string.IsNullOrWhiteSpace(input.CategoryId) ? null : input.CategoryId;

			if (string.IsNullOrWhiteSpace(input.Id))
			{
				var kind = (int)DepartmentTaskAudienceKinds.Person;
				var audienceId = UserId;
				if (!string.IsNullOrWhiteSpace(input.Audience) && !TaskAudienceValue.TryParse(input.Audience, out kind, out audienceId))
					throw new DepartmentTaskException(400, "InvalidInput");
				if (kind == 0) throw new DepartmentTaskException(400, "InvalidInput");
				var sourced = IsCreatableSource(input.SourceKind);
				var created = await _tasks.CreateAsync(Actor, new DepartmentTaskInput
				{
					Title = title, Description = description, CategoryId = category, Priority = input.Priority, DueOn = due, AudienceKind = kind, AudienceId = audienceId,
					SourceKind = sourced ? input.SourceKind : (int)DepartmentTaskSourceKinds.Manual, SourceRef = sourced ? input.SourceRef : null,
					CallId = input.SourceKind == (int)DepartmentTaskSourceKinds.Call ? input.CallId : null,
					RequestId = sourced ? null : string.IsNullOrWhiteSpace(input.RequestId) ? Guid.NewGuid().ToString("D") : input.RequestId
				});
				Flash(L("TaskCreated"));
				return RedirectToAction("View", new { id = created?.Id });
			}

			await _tasks.EditAsync(Actor, input.Id, new DepartmentTaskEdit
			{
				Title = title, Description = description, CategoryId = category, Priority = input.Priority ?? (int)DepartmentTaskPriorities.Normal, DueOn = due, Revision = input.Revision
			});
			Flash(L("TaskSaved"));
			return RedirectToAction("View", new { id = input.Id });
		}

		// ---------------------------------------------------------------- categories (department admins)

		[HttpGet]
		public async Task<IActionResult> Categories(bool archived = false)
		{
			RequireDepartmentAdmin();
			var categories = ((await _tasks.GetCategoriesAsync(Actor, archived)) ?? new List<DepartmentTaskCategory>()).Where(c => c != null)
				.OrderBy(c => c.IsArchived).ThenBy(c => c.SortOrder).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
			return View("Categories", new TaskCategoriesView { Categories = categories, ShowArchived = archived, CanWrite = Access.Writable });
		}

		[HttpGet]
		public async Task<IActionResult> EditCategory(string id = null)
		{
			RequireDepartmentAdmin();
			RequireWritable();
			var input = new TaskCategoryFormInput();
			if (!string.IsNullOrWhiteSpace(id))
			{
				var row = ((await _tasks.GetCategoriesAsync(Actor, true)) ?? new List<DepartmentTaskCategory>()).FirstOrDefault(c => c != null && c.Id == id)
					?? throw new DepartmentTaskException(404, "CategoryNotFound");
				input = new TaskCategoryFormInput
				{
					Id = row.Id, Name = row.Name, Color = string.IsNullOrWhiteSpace(row.Color) ? "#1c84c6" : row.Color, SortOrder = row.SortOrder, DefaultPriority = row.DefaultPriority,
					RequiresVerification = row.RequiresVerification, VerifierMustDiffer = row.VerifierMustDiffer, CompletionNoteRequired = row.CompletionNoteRequired,
					CompletionPhotoRequired = row.CompletionPhotoRequired, CompletionSignatureLevel = row.CompletionSignatureLevel,
					DueSoonMinutes = row.DueSoonMinutes, IsArchived = row.IsArchived, Revision = row.Revision,
					Escalation = DepartmentTaskRules.Ladder(row.EscalationJson).Select(s => new TaskEscalationRowInput { AfterMinutes = s.AfterMinutes, Target = TaskAudienceValue.Format(s.TargetKind, s.TargetId) }).ToList()
				};
			}
			while (input.Escalation.Count < EscalationRows) input.Escalation.Add(new TaskEscalationRowInput());
			var targets = await EscalationTargetsAsync();
			return View("EditCategory", new TaskCategoryEditView { Input = input, Targets = targets, CanWrite = Access.Writable });
		}

		[HttpPost, ValidateAntiForgeryToken]
		public async Task<IActionResult> SaveCategory(TaskCategoryFormInput input)
		{
			RequireDepartmentAdmin();
			RequireWritable();
			if (input == null || string.IsNullOrWhiteSpace(input.Name)) throw new DepartmentTaskException(400, "InvalidInput");
			await _tasks.SaveCategoryAsync(Actor, string.IsNullOrWhiteSpace(input.Id) ? null : input.Id, ToCategoryInput(input));
			Flash(L("CategorySaved"));
			return RedirectToAction("Categories");
		}

		/// <summary>The form's rows as the service's input: blank rows dropped, at most five steps, targets parsed from "kind:id".</summary>
		public static DepartmentTaskCategoryInput ToCategoryInput(TaskCategoryFormInput input)
		{
			var steps = new List<DepartmentTaskEscalationStep>();
			foreach (var row in (input.Escalation ?? new List<TaskEscalationRowInput>()).Where(r => r != null && r.AfterMinutes.HasValue && !string.IsNullOrWhiteSpace(r.Target)))
			{
				if (!TaskAudienceValue.TryParse(row.Target, out var kind, out var targetId) || row.AfterMinutes.Value < 0)
					throw new DepartmentTaskException(400, "InvalidInput");
				steps.Add(new DepartmentTaskEscalationStep { AfterMinutes = row.AfterMinutes.Value, TargetKind = kind, TargetId = kind == 0 ? null : targetId });
			}
			if (steps.Count > EscalationRows) throw new DepartmentTaskException(400, "InvalidInput");
			return new DepartmentTaskCategoryInput
			{
				Name = input.Name.Trim(), Color = string.IsNullOrWhiteSpace(input.Color) ? null : input.Color.Trim(), SortOrder = input.SortOrder, DefaultPriority = input.DefaultPriority,
				RequiresVerification = input.RequiresVerification, VerifierMustDiffer = input.VerifierMustDiffer, CompletionNoteRequired = input.CompletionNoteRequired,
				CompletionPhotoRequired = input.CompletionPhotoRequired,
				CompletionSignatureLevel = input.CompletionSignatureLevel is (int)SignatureLevels.Attest or (int)SignatureLevels.StepUp ? input.CompletionSignatureLevel : null,
				DueSoonMinutes = Math.Max(0, input.DueSoonMinutes), IsArchived = input.IsArchived, Revision = input.Revision,
				Escalation = steps.OrderBy(s => s.AfterMinutes).ToList()
			};
		}
	}
}
