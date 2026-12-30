using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Training;
using Resgrid.Web.Helpers;
using Resgrid.WebCore.Areas.User.Models.Templates;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	[DepartmentLocalTime]
	public class TemplatesController : SecureBaseController
	{
		private readonly ITemplatesService _templatesService;
		private readonly ICallsService _callsService;
		private readonly IAutofillsService _autofillsService;

		public TemplatesController(ITemplatesService templatesService, ICallsService callsService,
			IAutofillsService autofillsService)
		{
			_templatesService = templatesService;
			_callsService = callsService;
			_autofillsService = autofillsService;
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> Index()
		{
			var model = new TemplateIndexModel();
			model.CallQuickTemplates = await _templatesService.GetAllCallQuickTemplatesForDepartmentAsync(DepartmentId);

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_View)]
		public async Task<IActionResult> CallNotes()
		{
			var model = new CallNotesModel();
			model.CallNotes = await _autofillsService.GetAllAutofillsForDepartmentByTypeAsync(DepartmentId, AutofillTypes.CallNote);
			model.CallNotes = model.CallNotes.OrderBy(x => x.Sort).ToList();

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> New()
		{
			var model = new NewTemplateModel();
			model.Template = new CallQuickTemplate();

			var priorites = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId);
			model.CallPriorities = new SelectList(priorites.Select(x => new { x.DepartmentCallPriorityId, Name = x.DisplayText() }), "DepartmentCallPriorityId", "Name", priorites.FirstOrDefault(x => x.IsDefault)?.DepartmentCallPriorityId);


			List<CallType> types = new List<CallType>();
			types.Add(new CallType { CallTypeId = 0, Type = "No Type" });
			types.AddRange(await _callsService.GetCallTypesForDepartmentAsync(DepartmentId));
			model.CallTypes = CallTypeOptions(types);

			return View(model);
		}

		// The template stores the type's name, so "No Type" stays the posted value and only its label is translated.
		private static SelectList CallTypeOptions(List<CallType> types) =>
			new SelectList(types.Select(x => new { Value = x.Type, Text = x.CallTypeId == 0 ? ScreenTexts.Get("Admin2.NoType") : x.Type }), "Value", "Text");

		private async Task PopulateDropdowns(NewTemplateModel model)
		{
			var priorites = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId);
			model.CallPriorities = new SelectList(priorites.Select(x => new { x.DepartmentCallPriorityId, Name = x.DisplayText() }), "DepartmentCallPriorityId", "Name", priorites.FirstOrDefault(x => x.IsDefault)?.DepartmentCallPriorityId);

			List<CallType> types = new List<CallType>();
			types.Add(new CallType { CallTypeId = 0, Type = "No Type" });
			types.AddRange(await _callsService.GetCallTypesForDepartmentAsync(DepartmentId));
			model.CallTypes = CallTypeOptions(types);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> New(NewTemplateModel model, CancellationToken cancellationToken)
		{
			if (model?.Template == null)
				return BadRequest();

			// A new template is always a new row: a posted id would make the save update another row by key.
			model.Template.CallQuickTemplateId = 0;

			if (String.IsNullOrWhiteSpace(model.Template.CallName) &&
				String.IsNullOrWhiteSpace(model.Template.CallNature))
			{
				await PopulateDropdowns(model);
				model.Message = ScreenTexts.Get("Admin2.Templates.NameOrNatureRequired");
				return View(model);
			}

			if (ModelState.IsValid)
			{
				model.Template.DepartmentId = DepartmentId;
				model.Template.CreatedOn = DateTime.UtcNow;
				model.Template.CreatedByUserId = UserId;

				await _templatesService.SaveCallQuickTemplateAsync(model.Template, cancellationToken);
				return RedirectToAction("Index");
			}

			await PopulateDropdowns(model);
			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Edit(int id)
		{
			var model = new NewTemplateModel();
			model.Template = new CallQuickTemplate();

			model.Template = await _templatesService.GetCallQuickTemplateByIdAsync(id);

			if (model.Template == null || model.Template.DepartmentId != DepartmentId)
				return Unauthorized();	

			var priorites = await _callsService.GetActiveCallPrioritiesForDepartmentAsync(DepartmentId);
			model.CallPriorities = new SelectList(priorites.Select(x => new { x.DepartmentCallPriorityId, Name = x.DisplayText() }), "DepartmentCallPriorityId", "Name", priorites.FirstOrDefault(x => x.IsDefault));


			List<CallType> types = new List<CallType>();
			types.Add(new CallType { CallTypeId = 0, Type = "No Type" });
			types.AddRange(await _callsService.GetCallTypesForDepartmentAsync(DepartmentId));
			model.CallTypes = CallTypeOptions(types);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Edit(NewTemplateModel model, CancellationToken cancellationToken)
		{
			if (model?.Template == null)
				return BadRequest();

			// The posted id names the row to update, so it must be one of this department's templates.
			var existing = await _templatesService.GetCallQuickTemplateByIdAsync(model.Template.CallQuickTemplateId);

			if (existing == null || existing.DepartmentId != DepartmentId)
				return Unauthorized();

			if (String.IsNullOrWhiteSpace(model.Template.CallName) &&
				String.IsNullOrWhiteSpace(model.Template.CallNature))
			{
				await PopulateDropdowns(model);
				model.Message = ScreenTexts.Get("Admin2.Templates.NameOrNatureRequired");
				return View(model);
			}

			if (ModelState.IsValid)
			{
				model.Template.DepartmentId = DepartmentId;
				model.Template.CreatedOn = DateTime.UtcNow;
				model.Template.CreatedByUserId = UserId;

				await _templatesService.SaveCallQuickTemplateAsync(model.Template, cancellationToken);
				return RedirectToAction("Index");
			}

			await PopulateDropdowns(model);
			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewCallNote()
		{
			var model = new NewCallNoteModel();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> NewCallNote(NewCallNoteModel model, CancellationToken cancellationToken)
		{
			if (String.IsNullOrWhiteSpace(model.Name) &&
				String.IsNullOrWhiteSpace(model.Data))
			{
				model.Message = ScreenTexts.Get("Admin2.Templates.NameOrNatureRequired");
				return View(model);
			}

			if (ModelState.IsValid)
			{
				var autofill = new Autofill();
				autofill.Name = model.Name;
				autofill.Data = model.Data;
				autofill.Type = (int)AutofillTypes.CallNote;
				autofill.Sort = model.Sort;
				autofill.DepartmentId = DepartmentId;
				autofill.AddedByUserId = UserId;
				autofill.AddedOn = DateTime.UtcNow;

				await _autofillsService.SaveAutofillAsync(autofill, cancellationToken);
				return RedirectToAction("CallNotes");
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditCallNote(string id)
		{
			var model = new EditCallNoteModel();
			model.Autofill = await _autofillsService.GetAutofillByIdAsync(id);

			if (model.Autofill == null || model.Autofill.DepartmentId != DepartmentId)
				return Unauthorized();	

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> EditCallNote(EditCallNoteModel model, CancellationToken cancellationToken)
		{
			if (String.IsNullOrWhiteSpace(model.Autofill.Name) &&
				String.IsNullOrWhiteSpace(model.Autofill.Data))
			{
				model.Message = ScreenTexts.Get("Admin2.Templates.NameOrNatureRequired");
				return View(model);
			}

			if (ModelState.IsValid)
			{
				var existing = await _autofillsService.GetAutofillByIdAsync(model.Autofill.AutofillId);

				if (existing == null || existing.DepartmentId != DepartmentId)
					return Unauthorized();

				model.Autofill.Type = (int)AutofillTypes.CallNote;
				model.Autofill.DepartmentId = DepartmentId;
				model.Autofill.AddedByUserId = UserId;
				model.Autofill.AddedOn = DateTime.UtcNow;

				await _autofillsService.SaveAutofillAsync(model.Autofill, cancellationToken);
				return RedirectToAction("CallNotes");
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Delete(int id, CancellationToken cancellationToken)
		{
			var template = await _templatesService.GetCallQuickTemplateByIdAsync(id);

			if (template == null || template.DepartmentId != DepartmentId)
				return Unauthorized();

			await _templatesService.DeleteCallQuickTemplateAsync(id, cancellationToken);

			return RedirectToAction("Index");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> DeleteCallNote(string id, CancellationToken cancellationToken)
		{
			var template = await _autofillsService.GetAutofillByIdAsync(id);

			if (template == null || template.DepartmentId != DepartmentId)
				return Unauthorized();

			await _autofillsService.DeleteAutofillAsync(id, cancellationToken);

			return RedirectToAction("CallNotes");
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Call_View)]
		public async Task<IActionResult> GetTemplate(int id)
		{
			var template = await _templatesService.GetCallQuickTemplateByIdAsync(id);

			if (template == null || template.DepartmentId != DepartmentId)
				return Unauthorized();

			return Json(template);
		}
	}
}
