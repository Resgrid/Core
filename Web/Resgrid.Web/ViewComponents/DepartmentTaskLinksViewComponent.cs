using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Framework;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Tasks;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>
	/// The tasks linked to a source page (Workforce Pro SM10b, §11.4 "Sources"): an inspection violation (source kind 3, the violation id) or a
	/// call (source kind 4, the call id), a Readiness Pro fire watch (6) or impairment (7) (their ids; 2026-12-07), listed through the source index, with "Create task" while the add-on is licensed; or a checklist
	/// completion's failed items (source kind 1, <paramref name="sourceRefs"/> = "{completionId}:{itemId}" per item that opens a task; created by
	/// the submit, so no "Create task"). Renders nothing while Workforce Pro or Workforce.Tasks is off, or when the panel cannot be read; the
	/// source page stands alone.
	/// </summary>
	public sealed class DepartmentTaskLinksViewComponent(IDepartmentTasksService tasks, IWorkforceProAccessService workforcePro, IProtectedGrantContext grant) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync(int sourceKind, string sourceRef, bool compact = false, IEnumerable<string> sourceRefs = null)
		{
			var refs = (sourceRefs ?? Enumerable.Empty<string>()).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
			var many = sourceKind == (int)DepartmentTaskSourceKinds.ChecklistItem;
			if (many ? refs.Count == 0 : sourceKind is not ((int)DepartmentTaskSourceKinds.InspectionViolation or (int)DepartmentTaskSourceKinds.Call
				or (int)DepartmentTaskSourceKinds.FireWatch or (int)DepartmentTaskSourceKinds.Impairment) || string.IsNullOrWhiteSpace(sourceRef))
				return Content(string.Empty);
			var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
			var userId = ClaimsAuthorizationHelper.GetUserId();
			DepartmentTaskLinkedTasks linked;
			try
			{
				var access = await WorkforceProRequestGate.GetAccessAsync(HttpContext, workforcePro, departmentId);
				if (access == null || !access.Offered) return Content(string.Empty);
				var actor = new DepartmentTaskActor { DepartmentId = departmentId, UserId = userId, GrantToken = grant?.GrantToken };
				linked = many ? await tasks.GetLinkedTasksAsync(actor, sourceKind, refs) : await tasks.GetLinkedTasksAsync(actor, sourceKind, sourceRef);
			}
			catch (DepartmentTaskException) { return Content(string.Empty); }
			catch (OperationCanceledException) { throw; }
			catch (Exception ex)
			{
				Logging.LogException(ex, "The linked tasks panel could not be loaded.");
				return Content(string.Empty);
			}
			if (linked == null || !linked.Offered || compact && linked.Items.Count == 0 && !linked.CanCreate) return Content(string.Empty);
			// A completion lists its failed items' tasks only when there are some (they are opened by the submit, never from this panel).
			if (many && linked.Items.Count == 0) return Content(string.Empty);
			if (many) linked.CanCreate = false;
			return View("~/Areas/User/Views/Tasks/_LinkedTasks.cshtml", new TaskLinksView { Linked = linked, SourceKind = sourceKind, SourceRef = sourceRef?.Trim(), Compact = compact });
		}
	}
}
