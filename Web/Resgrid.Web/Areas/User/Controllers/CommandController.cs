using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Areas.User.Models.Command;
using Microsoft.AspNetCore.Authorization;
using Resgrid.Providers.Claims;
using Resgrid.Model.CommandBoards;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Command definition templates: the department's pre-configured incident command boards. Each
	/// definition is keyed to a call type (or "Any Call Type") and its assignments/lanes seed the live
	/// command board when command is established on a call of that type.
	/// </summary>
	[Area("User")]
	public class CommandController : SecureBaseController
	{
		#region Private Members and Constructors

		private readonly ICallsService _callsService;
		private readonly ICommandsService _commandsService;
		private readonly IUnitsService _unitsService;
		private readonly IPersonnelRolesService _personnelRolesService;

		public CommandController(ICallsService callsService, ICommandsService commandsService,
			IUnitsService unitsService, IPersonnelRolesService personnelRolesService)
		{
			_callsService = callsService;
			_commandsService = commandsService;
			_unitsService = unitsService;
			_personnelRolesService = personnelRolesService;
		}

		#endregion Private Members and Constructors

		[HttpGet]
		[Authorize(Policy = ResgridResources.Command_View)]
		public async Task<IActionResult> Index()
		{
			var model = new CommandIndexView();
			model.Commands = await _commandsService.GetAllCommandsForDepartmentAsync(DepartmentId);
			model.CallTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Command_Create)]
		public IActionResult Templates()
		{
			return View(CommandBoardTemplateCatalog.All);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Command_Create)]
		public async Task<IActionResult> New(string templateId = null)
		{
			var model = new NewCommandView();
			model.Command = new CommandDefinition();

			await PopulateSupportingDataAsync(model);

			if (!string.IsNullOrWhiteSpace(templateId))
			{
				var template = CommandBoardTemplateCatalog.GetById(templateId);
				if (template != null)
					model.Command = CommandBoardTemplateText.Word(template.CreateDefinition(model.UnitTypes, model.PersonnelRoles), template);
			}

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Command_Create)]
		public async Task<IActionResult> New(NewCommandView model, IFormCollection form, CancellationToken cancellationToken)
		{
			if (model.Command == null)
				model.Command = new CommandDefinition();

			// Always a new row: a posted id would make the save take over that board, whoever owns it.
			model.Command.CommandDefinitionId = 0;
			model.Command.Assignments = ParseAssignmentsFromForm(form);

			if (string.IsNullOrWhiteSpace(model.Command?.Name))
				ModelState.AddModelError("Command.Name", ScreenTexts.Get("Command.NameRequired"));

			if (ModelState.IsValid)
			{
				model.Command.DepartmentId = DepartmentId;
				model.Command.CallTypeId = await ResolveCallTypeIdAsync(model.SelectedType);

				await _commandsService.Save(model.Command, cancellationToken);

				return RedirectToAction("Index");
			}

			await PopulateSupportingDataAsync(model);
			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Command_Update)]
		public async Task<IActionResult> Edit(int commandId)
		{
			var command = await _commandsService.GetCommandByIdAsync(commandId);

			if (command == null || command.DepartmentId != DepartmentId)
				return RedirectToAction("Index");

			var model = new NewCommandView();
			model.Command = command;
			model.SelectedType = command.CallTypeId ?? 0;

			await PopulateSupportingDataAsync(model);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Command_Update)]
		public async Task<IActionResult> Edit(NewCommandView model, IFormCollection form, CancellationToken cancellationToken)
		{
			if (model.Command == null)
				model.Command = new CommandDefinition();

			var command = await _commandsService.GetCommandByIdAsync(model.Command.CommandDefinitionId);

			if (command == null || command.DepartmentId != DepartmentId)
				return RedirectToAction("Index");

			var postedAssignments = ParseAssignmentsFromForm(form);

			if (string.IsNullOrWhiteSpace(model.Command?.Name))
				ModelState.AddModelError("Command.Name", ScreenTexts.Get("Command.NameRequired"));

			if (ModelState.IsValid)
			{
				command.Name = model.Command.Name;
				command.Description = model.Command.Description;
				command.CallTypeId = await ResolveCallTypeIdAsync(model.SelectedType);
				command.Timer = model.Command.Timer;
				command.TimerMinutes = model.Command.TimerMinutes;
				command.Assignments = postedAssignments;

				await _commandsService.Save(command, cancellationToken);

				return RedirectToAction("Index");
			}

			model.Command.CommandDefinitionId = command.CommandDefinitionId;
			model.Command.Assignments = postedAssignments;
			await PopulateSupportingDataAsync(model);
			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Command_View)]
		public async Task<IActionResult> View(int commandId)
		{
			var command = await _commandsService.GetCommandByIdAsync(commandId);

			if (command == null || command.DepartmentId != DepartmentId)
				return RedirectToAction("Index");

			var model = new NewCommandView();
			model.Command = command;
			model.SelectedType = command.CallTypeId ?? 0;
			await PopulateSupportingDataAsync(model);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Command_Delete)]
		public async Task<IActionResult> Delete(int commandId, CancellationToken cancellationToken)
		{
			var command = await _commandsService.GetCommandByIdAsync(commandId);

			if (command != null && command.DepartmentId == DepartmentId)
				await _commandsService.DeleteAsync(command, cancellationToken);

			return RedirectToAction("Index");
		}

		#region Private Helpers

		private async Task PopulateSupportingDataAsync(NewCommandView model)
		{
			model.CallTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);

			var types = new List<CallType>();
			types.Add(new CallType() { Type = HttpContext.WithDepartmentTerms(ScreenTexts.Get("Command.AnyCallType")) });
			if (model.CallTypes != null)
				types.AddRange(model.CallTypes);

			model.Types = new SelectList(types, "CallTypeId", "Type", model.SelectedType);

			model.UnitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId) ?? new List<UnitType>();
			model.PersonnelRoles = await _personnelRolesService.GetRolesForDepartmentAsync(DepartmentId) ?? new List<PersonnelRole>();
		}

		/// <summary>
		/// Resolves the posted call-type selection to a value that belongs to the current department.
		/// "Any Call Type" (0) or any id not owned by the department resolves to null, preventing a
		/// caller from binding a command definition to another department's call type.
		/// </summary>
		private async Task<int?> ResolveCallTypeIdAsync(int selectedType)
		{
			if (selectedType == 0)
				return null;

			var callTypes = await _callsService.GetCallTypesForDepartmentAsync(DepartmentId);
			if (callTypes != null && callTypes.Any(ct => ct.CallTypeId == selectedType))
				return selectedType;

			return null;
		}

		/// <summary>
		/// Parses the dynamic assignment/lane rows out of the posted form. Rows are indexed form fields
		/// (assignmentName_N, assignmentDescription_N, ...); SortOrder is assigned from the row order so
		/// the board seeds lanes in the order they appear in the editor.
		/// </summary>
		private static List<CommandDefinitionRole> ParseAssignmentsFromForm(IFormCollection form)
		{
			var assignments = new List<CommandDefinitionRole>();

			var indexes = form.Keys
				.Where(k => k.StartsWith("assignmentName_", StringComparison.OrdinalIgnoreCase))
				.Select(k => int.TryParse(k.Substring("assignmentName_".Length), out var i) ? i : (int?)null)
				.Where(i => i.HasValue)
				.Select(i => i.Value)
				.OrderBy(i => i)
				.ToList();

			int sortOrder = 0;
			foreach (var i in indexes)
			{
				string name = form[$"assignmentName_{i}"];
				if (string.IsNullOrWhiteSpace(name))
					continue;

				var assignment = new CommandDefinitionRole();
				assignment.Name = name.Trim();
				assignment.Description = form[$"assignmentDescription_{i}"];
				assignment.SortOrder = sortOrder++;

				if (int.TryParse(form[$"assignmentId_{i}"], out var roleId))
					assignment.CommandDefinitionRoleId = roleId;

				if (int.TryParse(form[$"assignmentLaneType_{i}"], out var laneType) && Enum.IsDefined(typeof(CommandNodeType), laneType))
					assignment.LaneType = laneType;

				assignment.ForceRequirements = form[$"assignmentLock_{i}"]
					.Any(value => bool.TryParse(value, out var forceRequirements) && forceRequirements);

				// Optional lane limits — blank/invalid values mean "no limit" (0).
				assignment.MinUnits = ParseLimitField(form[$"assignmentMinUnits_{i}"]);
				assignment.MaxUnits = ParseLimitField(form[$"assignmentMaxUnits_{i}"]);
				assignment.MinUnitPersonnel = ParseLimitField(form[$"assignmentMinUnitPersonnel_{i}"]);
				assignment.MaxUnitPersonnel = ParseLimitField(form[$"assignmentMaxUnitPersonnel_{i}"]);
				assignment.MinTimeInRole = ParseLimitField(form[$"assignmentMinTimeInRole_{i}"]);
				assignment.MaxTimeInRole = ParseLimitField(form[$"assignmentMaxTimeInRole_{i}"]);

				// Lane identification color — only well-formed hex values are persisted.
				string color = form[$"assignmentColor_{i}"];
				assignment.Color = !string.IsNullOrWhiteSpace(color) && System.Text.RegularExpressions.Regex.IsMatch(color.Trim(), "^#[0-9a-fA-F]{3,8}$")
					? color.Trim()
					: null;

				// The form is a full document: absent/empty pickers clear the lane's requirements.
				assignment.RequiredUnitTypes = ParseIdCsv(form[$"assignmentUnitTypes_{i}"])
					.Select(id => new CommandDefinitionRoleUnitType { UnitTypeId = id }).ToList();
				assignment.RequiredRoles = ParseIdCsv(form[$"assignmentRoles_{i}"])
					.Select(id => new CommandDefinitionRolePersonnelRole { PersonnelRoleId = id }).ToList();

				assignments.Add(assignment);
			}

			return assignments;
		}

		/// <summary>Parses an optional non-negative lane-limit field; blank or invalid input means "no limit" (0).</summary>
		private static int ParseLimitField(string value)
		{
			return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : 0;
		}

		private static List<int> ParseIdCsv(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return new List<int>();

			return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(x => int.TryParse(x, out var id) ? id : 0)
				.Where(id => id > 0)
				.Distinct()
				.ToList();
		}

		#endregion Private Helpers
	}
}
