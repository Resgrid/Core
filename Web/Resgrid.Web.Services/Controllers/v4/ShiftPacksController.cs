using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Localization.Areas.User.ShiftPacks;
using Resgrid.Model.Helpers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.ShiftPacks;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM9 operational packs for the apps (free; department admins): which pack pages the caller may open; the ECC pack (settings, the
	/// net-available-hours calculator, console positions added to a shift, CTO/trainee pairing findings); the EMS demand curve and unit hour
	/// utilization; the EOC levels and the activation planner; deployment rotation alert settings and day counts. Every pack route is 404 while
	/// the Shifts module or the pack's flag is off, or for a caller who is not a department admin. Saves are 400 with the validation codes or 409
	/// on a stale revision. Responses that carry preset or standard figures carry the not-legal-advice LegalNotice with the figure's source.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class ShiftPacksController : V4AuthenticatedApiControllerbase
	{
		private const string DateFormat = "yyyy-MM-dd";

		private readonly IShiftPacksService _packs;
		private readonly IEccPackService _ecc;
		private readonly IEmsDemandService _ems;
		private readonly IEocPackService _eoc;
		private readonly IDeploymentAlertsService _alerts;
		private readonly IDepartmentsService _departments;

		/// <summary>Operational packs for the apps.</summary>
		public ShiftPacksController(IShiftPacksService packs, IEccPackService ecc, IEmsDemandService ems, IEocPackService eoc, IDeploymentAlertsService alerts,
			IDepartmentsService departments)
		{
			_packs = packs;
			_ecc = ecc;
			_ems = ems;
			_eoc = eoc;
			_alerts = alerts;
			_departments = departments;
		}

		/// <summary>The not-legal-advice notice in the caller's language, with the figure's source sentence when there is one.</summary>
		public static string LegalNotice(string sourceKey = null)
		{
			var notice = ShiftPacksText.Get("LegalNoticeTitle") + " " + ShiftPacksText.Get("LegalNoticeBody");
			return string.IsNullOrEmpty(sourceKey) ? notice : notice + " " + ShiftPacksText.Get(sourceKey);
		}

		// ---------------------------------------------------------------- access

		/// <summary>Which pack pages the caller may open.</summary>
		[HttpGet("GetShiftPackAccess")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		public async Task<ActionResult<GetShiftPackAccessResult>> GetShiftPackAccess()
		{
			var access = await _packs.GetAccessAsync(DepartmentId, UserId) ?? new ShiftPackAccess();
			var member = access.IsMember && access.ShiftsEnabled;
			return Reply(new GetShiftPackAccessResult
			{
				Data = new ShiftPackAccessData
				{
					ShiftsEnabled = access.ShiftsEnabled, IsDepartmentAdmin = member && access.IsDepartmentAdmin,
					ActivityPoints = member && access.ActivityPoints, CanManageActivityPoints = member && access.CanManageActivityPoints,
					ResponseObjectives = member && access.CanConfigure && access.ResponseObjectives,
					Ecc = member && OperationalPackGate.IsOn(access, ShiftPackKeys.Ecc) && access.CanConfigure,
					EmsDemand = member && OperationalPackGate.IsOn(access, ShiftPackKeys.EmsDemand) && access.CanConfigure,
					Eoc = member && OperationalPackGate.IsOn(access, ShiftPackKeys.Eoc) && access.CanConfigure,
					DeploymentAlerts = member && OperationalPackGate.IsOn(access, ShiftPackKeys.DeploymentAlerts) && access.CanConfigure,
					CanConfigure = member && access.CanConfigure
				}
			});
		}

		// ---------------------------------------------------------------- ECC

		/// <summary>The ECC settings (pairing and calculator), the saved calculator's result and the console position presets.</summary>
		[HttpGet("GetEccPack")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetEccPackResult>> GetEccPack()
		{
			try
			{
				var pack = await _ecc.GetAsync(DepartmentId, UserId);
				return Reply(new GetEccPackResult { Data = pack, LegalNotice = LegalNotice("Source.Retains") });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Saves the ECC settings; returns the new revision.</summary>
		[HttpPost("SaveEccPack")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<OperationalPackRevisionResult>> SaveEccPack([FromBody] SaveEccPackInput input)
		{
			if (input?.Settings == null) return BadRequest(new OperationalPackRefusal { Code = "InvalidSettings", Errors = new[] { "Settings" } });
			try
			{
				var revision = await _ecc.SaveSettingsAsync(DepartmentId, UserId, input.Settings, input.Revision, RequestIp(), UserAgent());
				return Reply(new OperationalPackRevisionResult { Revision = revision });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The net-available-hours / FTE calculator on any figures (nothing saved).</summary>
		[HttpPost("CalculateNetAvailableHours")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<CalculateNetAvailableHoursResult>> CalculateNetAvailableHours([FromBody] NetAvailableHoursInput input)
		{
			try
			{
				await OperationalPackGate.RequireAsync(_packs, DepartmentId, UserId, ShiftPackKeys.Ecc);
				var result = _ecc.Calculate(input);
				return Reply(new CalculateNetAvailableHoursResult { Data = result, LegalNotice = LegalNotice("Source.Retains") });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Adds console position presets to a shift as positions (a name the shift already has is never added twice).</summary>
		[HttpPost("AddEccConsolePositions")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<AddEccConsolePositionsResult>> AddEccConsolePositions([FromBody] AddEccConsolePositionsInput input,
			CancellationToken cancellationToken = default)
		{
			if (input == null) return BadRequest(new OperationalPackRefusal { Code = "InvalidSettings", Errors = new[] { "ShiftId" } });
			try
			{
				var result = await _ecc.AddConsolePositionsAsync(DepartmentId, UserId, input.ShiftId, input.PresetKeys ?? new List<string>(), cancellationToken);
				return Reply(new AddEccConsolePositionsResult { Data = result }, result.Positions.Count);
			}
			catch (ShiftPackException ex) when (ex.Code == "ShiftNotFound") { return NotFound(new OperationalPackRefusal { Code = ex.Code }); }
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Trainees with no CTO on their shift days in the next <paramref name="days"/> days (1-28, default 14).</summary>
		[HttpGet("GetEccPairingFindings")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
		public async Task<ActionResult<GetEccPairingFindingsResult>> GetEccPairingFindings(int? days, CancellationToken cancellationToken = default)
		{
			try
			{
				var view = await _ecc.GetPairingFindingsAsync(DepartmentId, UserId, EccPackService.ClampDays(days ?? EccPackService.DefaultPairingDays), cancellationToken);
				return Reply(new GetEccPairingFindingsResult { Data = view }, view.Findings.Count);
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
			catch (RosterUnavailableException)
			{
				return StatusCode(StatusCodes.Status503ServiceUnavailable, new OperationalPackRefusal { Code = "RosterUnavailable" });
			}
		}

		// ---------------------------------------------------------------- EMS demand

		/// <summary>The EMS demand settings and the department's call and unit type names.</summary>
		[HttpGet("GetEmsDemandSettings")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetEmsDemandSettingsResult>> GetEmsDemandSettings()
		{
			try
			{
				var view = await _ems.GetAsync(DepartmentId, UserId);
				return Reply(new GetEmsDemandSettingsResult { Data = view, LegalNotice = LegalNotice() });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Saves the EMS demand settings (PlannedUnits: 168 values, Sunday 00:00 first, or empty for no plan).</summary>
		[HttpPost("SaveEmsDemandSettings")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<OperationalPackRevisionResult>> SaveEmsDemandSettings([FromBody] SaveEmsDemandSettingsInput input)
		{
			if (input?.Settings == null) return BadRequest(new OperationalPackRefusal { Code = "InvalidSettings", Errors = new[] { "Settings" } });
			try
			{
				var revision = await _ems.SaveSettingsAsync(DepartmentId, UserId, input.Settings, input.Revision, RequestIp(), UserAgent());
				return Reply(new OperationalPackRevisionResult { Revision = revision });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The hour-of-week demand curve and unit hour utilization over the settings' weeks (department local time).</summary>
		[HttpGet("GetEmsDemandCurve")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetEmsDemandCurveResult>> GetEmsDemandCurve(CancellationToken cancellationToken = default)
		{
			try
			{
				var curve = await _ems.BuildCurveAsync(DepartmentId, UserId, cancellationToken);
				return Reply(new GetEmsDemandCurveResult { Data = curve, LegalNotice = LegalNotice() }, curve.Curve?.Hours.Count ?? 0);
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		// ---------------------------------------------------------------- EOC

		/// <summary>The EOC levels and period templates (the NIMS-style preset until saved), the department's roles and active member count.</summary>
		[HttpGet("GetEocPack")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetEocPackResult>> GetEocPack()
		{
			try
			{
				var pack = await _eoc.GetAsync(DepartmentId, UserId);
				return Reply(new GetEocPackResult { Data = pack, LegalNotice = LegalNotice("Source.Nims") });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Saves the EOC levels and period templates.</summary>
		[HttpPost("SaveEocPack")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<OperationalPackRevisionResult>> SaveEocPack([FromBody] SaveEocPackInput input)
		{
			if (input?.Settings == null) return BadRequest(new OperationalPackRefusal { Code = "InvalidSettings", Errors = new[] { "Settings" } });
			try
			{
				var revision = await _eoc.SaveSettingsAsync(DepartmentId, UserId, input.Settings, input.Revision, RequestIp(), UserAgent());
				return Reply(new OperationalPackRevisionResult { Revision = revision });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>An activation plan: <paramref name="level"/>, a period template key, the first day ("yyyy-MM-dd", department local; default
		/// today) and the number of periods (1-60, default 4).</summary>
		[HttpGet("GetEocPlan")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetEocPlanResult>> GetEocPlan(int level, string templateKey, string startDay, int? periods)
		{
			var start = DateTime.UtcNow.Date;
			if (!string.IsNullOrWhiteSpace(startDay) && !DateTime.TryParseExact(startDay, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out start))
				return BadRequest(new OperationalPackRefusal { Code = "InvalidSettings", Errors = new[] { "StartDay" } });
			try
			{
				if (string.IsNullOrWhiteSpace(startDay))
				{
					var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
					start = DateTime.UtcNow.TimeConverter(department).Date;
				}
				var plan = await _eoc.PlanAsync(DepartmentId, UserId, level, templateKey, start, periods ?? 4);
				return Reply(new GetEocPlanResult { Data = plan, LegalNotice = LegalNotice("Source.Nims") }, plan.Positions.Count);
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		// ---------------------------------------------------------------- deployment alerts

		/// <summary>The alert settings (the NWCG suggestion until saved; nothing is sent until then) and the presets.</summary>
		[HttpGet("GetDeploymentAlertSettings")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetDeploymentAlertSettingsResult>> GetDeploymentAlertSettings(CancellationToken cancellationToken = default)
		{
			try
			{
				var view = await _alerts.GetAsync(DepartmentId, UserId, cancellationToken);
				return Reply(new GetDeploymentAlertSettingsResult
				{
					Data = new DeploymentAlertSettingsData { Settings = view.Settings, Revision = view.Revision, Source = view.Source, Presets = DeploymentAlertPresets.All },
					LegalNotice = LegalNotice("Source.Nwcg")
				});
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Saves the alert settings (PresetKey "nwcg" or "custom"; AlertDays 1-365, at most 10).</summary>
		[HttpPost("SaveDeploymentAlertSettings")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<OperationalPackRevisionResult>> SaveDeploymentAlertSettings([FromBody] SaveDeploymentAlertSettingsInput input)
		{
			if (input?.Settings == null) return BadRequest(new OperationalPackRefusal { Code = "InvalidSettings", Errors = new[] { "Settings" } });
			try
			{
				var revision = await _alerts.SaveSettingsAsync(DepartmentId, UserId, input.Settings, input.Revision, RequestIp(), UserAgent());
				return Reply(new OperationalPackRevisionResult { Revision = revision });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Active members on Active or Demobilizing deployments and the day of the assignment they are on today.</summary>
		[HttpGet("GetDeploymentDayCounts")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetDeploymentDayCountsResult>> GetDeploymentDayCounts(CancellationToken cancellationToken = default)
		{
			try
			{
				var view = await _alerts.GetAsync(DepartmentId, UserId, cancellationToken);
				return Reply(new GetDeploymentDayCountsResult
				{
					Data = new DeploymentDayCountsData
					{
						Today = view.TodayLocal.ToString(DateFormat, CultureInfo.InvariantCulture), Deployments = view.Deployments, Members = view.Members
					},
					LegalNotice = LegalNotice("Source.Nwcg")
				}, view.Members.Count);
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		// ---------------------------------------------------------------- shared

		/// <summary>A refusal as HTTP: 404 (pack off or not a department admin), 409 on a stale revision, otherwise 400 with the codes.</summary>
		internal ActionResult Refuse(ShiftPackException ex) => ex.StatusCode switch
		{
			404 or 403 => NotFound(),
			409 => Conflict(new OperationalPackRefusal { Code = ex.Code, Errors = ex.Errors }),
			_ => BadRequest(new OperationalPackRefusal { Code = ex.Code, Errors = ex.Errors })
		};

		private string RequestIp()
		{
			try { return IpAddressHelper.GetRequestIP(Request, true); }
			catch (Exception) { return null; } // audit metadata only
		}

		private string UserAgent()
		{
			var value = Request?.Headers["User-Agent"].ToString();
			return string.IsNullOrWhiteSpace(value) ? null : value;
		}

		private OkObjectResult Reply<T>(T result, int count = 1) where T : StandardApiResponseV4Base
		{
			result.PageSize = count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}
	}
}
