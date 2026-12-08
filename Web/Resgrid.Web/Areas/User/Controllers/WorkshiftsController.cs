using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.WebCore.Areas.User.Models.Voice;
using Resgrid.Web.Areas.User.Models.Workshifts;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;
using System;
using Resgrid.Model.Helpers;
using System.Linq;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class WorkshiftsController : SecureBaseController
	{
		private readonly IWorkShiftsService _workShiftsService;
		private readonly IAuthorizationService _authorizationService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUnitsService _unitsService;
		private readonly IUsersService _usersService;

		public WorkshiftsController(IWorkShiftsService workShiftsService, IAuthorizationService authorizationService,
			IDepartmentsService departmentsService, IUnitsService unitsService, IUsersService usersService)
		{
			_workShiftsService = workShiftsService;
			_authorizationService = authorizationService;
			_departmentsService = departmentsService;
			_unitsService = unitsService;
			_usersService = usersService;
		}

		/// <summary>There is no Workshifts index view: the static shifts list is the workspace's Static shifts page (Crews).</summary>
		[HttpGet]
		public IActionResult Index()
		{
			return RedirectToAction("Crews", "ShiftWorkspace", new { area = "User" });
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_Create)]
		public async Task<IActionResult> New()
		{
			var model = new NewWorkshiftView();
			model.Shift = new Workshift();

			var dep = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.Shift.Start = DateTime.UtcNow.TimeConverter(dep);
			model.Shift.End = DateTime.UtcNow.AddDays(1).TimeConverter(dep);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Create)]
		public async Task<IActionResult> New(NewWorkshiftView model, CancellationToken cancellationToken)
		{
			if (ModelState.IsValid)
			{
				// A new shift is always a new row with new units: posted ids would make the save update other rows by key.
				model.Shift.WorkshiftId = null;
				model.Shift.Entities = null;
				model.Shift.DepartmentId = DepartmentId;
				model.Shift.AddedOn = DateTime.UtcNow;
				model.Shift.AddedById = UserId;
				await ToUtcAsync(model.Shift);

				if (model.UnitsAssigned != null && model.UnitsAssigned.Any())
				{
					model.Shift.Entities = new List<WorkshiftEntity>();
					//List<string> unitIds = model.UnitsAssigned.Split(',').ToList();

					foreach (var unitId in model.UnitsAssigned)
					{
						var unit = new WorkshiftEntity();
						unit.BackingId = unitId;
						model.Shift.Entities.Add(unit);
					}
				}

				var savedShift = await _workShiftsService.AddWorkshiftAsync(model.Shift, cancellationToken);

				return RedirectToAction("Index", "Shifts");
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> Edit(string shiftId)
		{
			var model = new NewWorkshiftView();
			model.Shift = await _workShiftsService.GetWorkshiftByIdAsync(shiftId);

			if (model.Shift == null)
				return Unauthorized();

			if (model.Shift.DepartmentId != DepartmentId)
				return Unauthorized();

			var dep = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.Shift.Start = model.Shift.Start.TimeConverter(dep);
			model.Shift.End = model.Shift.End.TimeConverter(dep);

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Update)]
		public async Task<IActionResult> Edit(NewWorkshiftView model, CancellationToken cancellationToken)
		{
			if (ModelState.IsValid)
			{
				var existingShift = await _workShiftsService.GetWorkshiftByIdAsync(model.Shift.WorkshiftId);

				if (existingShift == null || existingShift.DepartmentId != DepartmentId)
					return Unauthorized();

				model.Shift.DepartmentId = DepartmentId;
				model.Shift.AddedOn = DateTime.UtcNow;
				model.Shift.AddedById = UserId;
				await ToUtcAsync(model.Shift);

				if (model.UnitsAssigned != null && model.UnitsAssigned.Any())
				{
					model.Shift.Entities = new List<WorkshiftEntity>();
					//List<string> unitIds = model.UnitsAssigned.Split(',').ToList();

					foreach (var unitId in model.UnitsAssigned)
					{
						var unit = new WorkshiftEntity();
						unit.BackingId = unitId;
						model.Shift.Entities.Add(unit);
					}
				}

				var savedShift = await _workShiftsService.EditWorkshiftAsync(model.Shift, UserId, IpAddressHelper.GetRequestIP(Request, true), $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}", cancellationToken);

				return RedirectToAction("Index", "Shifts");
			}

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_View)]
		public async Task<IActionResult> ViewDay(string dayId)
		{
			var model = new ViewWorkshiftDayView();
			model.Day = await _workShiftsService.GetWorkshiftDayByIdAsync(dayId);

			if (model.Day == null)
				return Unauthorized();

			model.Shift = await _workShiftsService.GetWorkshiftByIdAsync(model.Day.WorkshiftId);

			if (model.Shift == null)
				return Unauthorized();

			if (model.Shift.DepartmentId != DepartmentId)
				return Unauthorized();

			// The shift's units as they were scheduled, deleted ones included.
			model.Units = await _unitsService.GetUnitsForDepartmentIncludingDeletedAsync(DepartmentId);
			model.Personnel = await _usersService.GetUserGroupAndRolesByDepartmentIdInLimitAsync(DepartmentId, false, false, false);

			// Stored in UTC, shown in department time like the editor and the shift calendar.
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.Day.Day = model.Day.Day.TimeConverter(department);
			model.Shift.Start = model.Shift.Start.TimeConverter(department);
			model.Shift.End = model.Shift.End.TimeConverter(department);

			return View(model);
		}

		/// <summary>
		/// The editor posts department-local times; static shifts store UTC (the service's ToUniversalTime used the server's
		/// zone, which on a UTC host left the department time in place).
		/// </summary>
		private async Task ToUtcAsync(Workshift shift)
		{
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);

			shift.Start = DateTime.SpecifyKind(shift.Start, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
			shift.End = DateTime.SpecifyKind(shift.End, DateTimeKind.Unspecified).DepartmentLocalToUtc(department);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Shift_Delete)]
		public async Task<IActionResult> DeleteShift(string shiftId)
		{
			var model = new DeleteStaticShiftView();

			model.Shift = await _workShiftsService.GetWorkshiftByIdAsync(shiftId);

			if (model.Shift == null)
				return Unauthorized();

			if (model.Shift.DepartmentId != DepartmentId)
				return Unauthorized();

			return View(model);
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Shift_Delete)]
		public async Task<IActionResult> DeleteShift(DeleteStaticShiftView model, CancellationToken cancellationToken)
		{
			model.Shift = await _workShiftsService.GetWorkshiftByIdAsync(model.Shift.WorkshiftId);

			if (model.Shift == null)
				return Unauthorized();

			if (model.Shift.DepartmentId != DepartmentId)
				return Unauthorized();

			await _workShiftsService.DeleteWorkshiftByIdAsync(model.Shift.WorkshiftId, UserId, DepartmentId, IpAddressHelper.GetRequestIP(Request, true), $"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}", cancellationToken);

			return RedirectToAction("Index", "Shifts");
		}
	}
}
