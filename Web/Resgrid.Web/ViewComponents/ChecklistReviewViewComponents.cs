using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Reviews;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.ViewComponents
{
	/// <summary>
	/// The supervisor review panel on a checklist completion page (Workforce Pro SM11): state, reviewer, times, signature level, the review history and
	/// the buttons the actor has (IChecklistReviewService's Can* flags), and "Start correction run" for the submitter of a returned run. Renders nothing
	/// while Workforce Pro or Workforce.Reviews is off, for a run with no review, or when the review cannot be read; the completion page stands alone.
	/// </summary>
	public sealed class ChecklistReviewPanelViewComponent(IChecklistReviewService reviews, IWorkforceProAccessService workforcePro, IProtectedGrantContext grant,
		IPersonnelRolesService roles, IDepartmentGroupsService groups, IDepartmentsService departments,
		IStringLocalizer<Resgrid.Localization.Areas.User.Reviews.Reviews> text) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync(string completionId)
		{
			var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
			var userId = ClaimsAuthorizationHelper.GetUserId();
			ChecklistReviewPanelModel model;
			// One boundary for the review and its display data (names, the reviewer's label): the optional panel never fails the completion page.
			try
			{
				var access = await WorkforceProRequestGate.GetAccessAsync(HttpContext, workforcePro, departmentId);
				if (access == null || !access.Offered) return Content(string.Empty);
				var view = await reviews.GetForCompletionAsync(new DepartmentTaskActor { DepartmentId = departmentId, UserId = userId, GrantToken = grant?.GrantToken }, completionId);
				if (view?.Review == null) return Content(string.Empty);

				var review = view.Review;
				var names = await ChecklistReviewDisplay.NamesAsync(departments, departmentId);
				model = new ChecklistReviewPanelModel
				{
					View = view, Names = names,
					ReviewerLabel = await ChecklistReviewDisplay.ReviewerNameAsync(roles, groups, names, departmentId, review.ReviewerKind, review.ReviewerId, text["CrewOnDuty"].Value),
					SubmitterName = review.SubmitterUserId != null && names.TryGetValue(review.SubmitterUserId, out var submitter) ? submitter : null,
					CanStartCorrection = access.Licensed && review.State == (int)ChecklistReviewStates.Returned && string.Equals(review.SubmitterUserId, userId, StringComparison.OrdinalIgnoreCase),
					OwnRun = review.State == (int)ChecklistReviewStates.Pending && !review.AllowSubmitterReview && string.Equals(review.SubmitterUserId, userId, StringComparison.OrdinalIgnoreCase),
					SeatMissing = review.State == (int)ChecklistReviewStates.Pending && access.Licensed && !access.HoldsSeat(userId),
					Message = TempData?[ReviewsController.MessageKey] as string,
					Error = TempData?[ReviewsController.ErrorKey] as string
				};
			}
			catch (DepartmentTaskException) { return Content(string.Empty); }
			catch (OperationCanceledException) { throw; }
			catch (Exception ex)
			{
				Logging.LogException(ex, "The checklist review panel could not be loaded.");
				return Content(string.Empty);
			}
			return View("~/Areas/User/Views/Shared/_ChecklistReviewPanel.cshtml", model);
		}
	}

	/// <summary>
	/// The "Review policy" section of a checklist's edit page (Workforce Pro SM11): which runs a supervisor reviews, who reviews them, the due time,
	/// separation of duties and the approval signature. Shown only while Workforce Pro and Workforce.Reviews are offered; saving needs the add-on
	/// licensed and the editor's own seat (the service also checks Manage Checklists).
	/// </summary>
	public sealed class ChecklistReviewPolicyViewComponent(IChecklistReviewService reviews, IWorkforceProAccessService workforcePro, IPersonnelRolesService roles,
		IDepartmentGroupsService groups, IDepartmentsService departments, IStringLocalizer<Resgrid.Localization.Areas.User.Reviews.Reviews> text) : ViewComponent
	{
		public async Task<IViewComponentResult> InvokeAsync(string definitionId)
		{
			var departmentId = ClaimsAuthorizationHelper.GetDepartmentId();
			var userId = ClaimsAuthorizationHelper.GetUserId();
			ChecklistReviewPolicyModel model;
			// One boundary for the policy and its reviewer choices (roles, groups, members): the optional section never fails the editor.
			try
			{
				var access = await WorkforceProRequestGate.GetAccessAsync(HttpContext, workforcePro, departmentId);
				if (access == null || !access.Offered) return Content(string.Empty);
				var policy = await reviews.GetPolicyAsync(new DepartmentTaskActor { DepartmentId = departmentId, UserId = userId }, definitionId);
				if (policy == null) return Content(string.Empty);

				var selected = string.IsNullOrWhiteSpace(policy.ReviewerId) ? null : ReviewerValue.Format(policy.ReviewerKind, policy.ReviewerId);
				model = new ChecklistReviewPolicyModel
				{
					Input = new ReviewPolicyFormInput
					{
						DefinitionId = policy.DefinitionId ?? definitionId, Policy = policy.Policy, Reviewer = selected, DueMinutes = policy.DueMinutes,
						AllowSubmitterReview = policy.AllowSubmitterReview, ApprovalSignatureLevel = policy.ApprovalSignatureLevel, Revision = policy.Revision
					},
					Reviewers = await ChecklistReviewDisplay.ReviewerChoicesAsync(roles, groups, departments, text, departmentId, selected,
						await reviews.GetCrewLabelsAsync(new DepartmentTaskActor { DepartmentId = departmentId, UserId = userId })),
					SignatureAvailable = Resgrid.Services.ChecklistReviewService.ApprovalSignatureSubject != null,
					CanSave = access.Licensed && access.HoldsSeat(userId),
					Message = TempData?[ReviewsController.MessageKey] as string,
					Error = TempData?[ReviewsController.ErrorKey] as string
				};
			}
			catch (DepartmentTaskException) { return Content(string.Empty); }
			catch (OperationCanceledException) { throw; }
			catch (Exception ex)
			{
				Logging.LogException(ex, "The checklist review policy could not be loaded.");
				return Content(string.Empty);
			}
			return View("~/Areas/User/Views/Shared/_ChecklistReviewPolicy.cshtml", model);
		}
	}

	/// <summary>Names and reviewer choices shared by the review panel and policy section (operational names only).</summary>
	internal static class ChecklistReviewDisplay
	{
		public static async Task<Dictionary<string, string>> NamesAsync(IDepartmentsService departments, int departmentId)
		{
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var person in (await departments.GetAllPersonnelNamesForDepartmentAsync(departmentId)) ?? new List<PersonName>())
				if (person != null && !string.IsNullOrWhiteSpace(person.UserId) && !names.ContainsKey(person.UserId))
					names[person.UserId] = person.Name?.Trim();
			return names;
		}

		/// <summary>The reviewer's display name: the role, the group (its admins review) or the member; null when it no longer exists.</summary>
		public static async Task<string> ReviewerNameAsync(IPersonnelRolesService roles, IDepartmentGroupsService groups, Dictionary<string, string> names, int departmentId,
			int kind, string id, string crewOnDutyText = null)
		{
			if (string.IsNullOrWhiteSpace(id)) return null;
			try
			{
				switch ((ChecklistReviewerKinds)kind)
				{
					case ChecklistReviewerKinds.Role when int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var roleId):
						var role = await roles.GetRoleByIdAsync(roleId);
						return role?.DepartmentId == departmentId ? role.Name : null;
					case ChecklistReviewerKinds.GroupAdmins when int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var groupId):
						var group = await groups.GetGroupByIdAsync(groupId, false);
						return group?.DepartmentId == departmentId ? group.Name : null;
					case ChecklistReviewerKinds.Person:
						return names.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name) ? name : null;
					case ChecklistReviewerKinds.CrewLead:
						// An SM3 crew label, or "*" for whichever crew is on duty.
						return id == Resgrid.Services.ChecklistReviewService.AnyCrew ? crewOnDutyText ?? id : id;
				}
			}
			catch (Exception ex) { Logging.LogException(ex); }
			return null;
		}

		/// <summary>Roles, group admins (by group), active members and, while the rotations bind crews, crew leads (each crew and the crew on duty) as
		/// "kind:id" values; the stored reviewer stays selectable even if it changed.</summary>
		public static async Task<List<SelectListItem>> ReviewerChoicesAsync(IPersonnelRolesService roles, IDepartmentGroupsService groups, IDepartmentsService departments,
			IStringLocalizer text, int departmentId, string selected, IReadOnlyCollection<string> crews = null)
		{
			bool Is(string value) => string.Equals(selected, value, StringComparison.OrdinalIgnoreCase);
			var items = new List<SelectListItem> { new SelectListItem(text["ReviewerChoose"].Value, string.Empty, string.IsNullOrWhiteSpace(selected)) };
			var roleGroup = new SelectListGroup { Name = text["ReviewerRoles"].Value };
			foreach (var role in ((await roles.GetRolesForDepartmentAsync(departmentId)) ?? new List<PersonnelRole>()).Where(r => r != null).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var value = ReviewerValue.Format((int)ChecklistReviewerKinds.Role, role.PersonnelRoleId.ToString(CultureInfo.InvariantCulture));
				items.Add(new SelectListItem(role.Name, value, Is(value)) { Group = roleGroup });
			}
			var adminGroup = new SelectListGroup { Name = text["ReviewerGroups"].Value };
			foreach (var group in ((await groups.GetAllGroupsForDepartmentAsync(departmentId)) ?? new List<DepartmentGroup>()).Where(g => g != null).OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var value = ReviewerValue.Format((int)ChecklistReviewerKinds.GroupAdmins, group.DepartmentGroupId.ToString(CultureInfo.InvariantCulture));
				items.Add(new SelectListItem(string.Format(CultureInfo.CurrentCulture, text["GroupAdminsOf"].Value, group.Name), value, Is(value)) { Group = adminGroup });
			}
			var names = await NamesAsync(departments, departmentId);
			var people = new SelectListGroup { Name = text["ReviewerPeople"].Value };
			foreach (var member in ((await departments.GetAllMembersForDepartmentAsync(departmentId)) ?? new List<DepartmentMember>())
				.Where(m => m != null && DepartmentMemberStateHelper.IsActiveMember(m, departmentId))
				.Select(m => (m.UserId, Name: names.TryGetValue(m.UserId ?? string.Empty, out var name) && !string.IsNullOrWhiteSpace(name) ? name : m.UserId))
				.GroupBy(m => m.UserId, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase))
			{
				var value = ReviewerValue.Format((int)ChecklistReviewerKinds.Person, member.UserId);
				items.Add(new SelectListItem(member.Name, value, Is(value)) { Group = people });
			}
			if (crews != null && crews.Count > 0)
			{
				var crewGroup = new SelectListGroup { Name = text["ReviewerCrewLeads"].Value };
				var any = ReviewerValue.Format((int)ChecklistReviewerKinds.CrewLead, Resgrid.Services.ChecklistReviewService.AnyCrew);
				items.Add(new SelectListItem(string.Format(CultureInfo.CurrentCulture, text["ReviewerKind4"].Value, text["CrewOnDuty"].Value), any, Is(any)) { Group = crewGroup });
				foreach (var crew in crews.Where(c => !string.IsNullOrWhiteSpace(c)))
				{
					var value = ReviewerValue.Format((int)ChecklistReviewerKinds.CrewLead, crew);
					items.Add(new SelectListItem(string.Format(CultureInfo.CurrentCulture, text["ReviewerKind4"].Value, crew), value, Is(value)) { Group = crewGroup });
				}
			}
			if (!string.IsNullOrWhiteSpace(selected) && items.All(i => !Is(i.Value)))
				items.Add(new SelectListItem(text["ReviewerUnavailable"].Value, selected, true));
			return items;
		}
	}
}
