using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftPacks;
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Services.Helpers;
using Resgrid.Web.Services.Models.v4;
using Resgrid.Web.Services.Models.v4.ShiftPackReports;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Shifts SM9 volunteer activity points for the apps (free, R15): the caller's rights and the program, presets, saving the program, the
	/// credit sync, the ledger with manual credits and reversals, correction requests and decisions, and the annual service-credit report (JSON
	/// and CSV). Every route is 404 while the Shifts module or the Shifts.ActivityPoints flag is off; <see cref="IActivityPointsService"/> decides
	/// every right (Manage Activity Points 154 or department admin; members see their own points while the program allows it). Results that
	/// carry program numbers include the not-legal-advice LegalNotice.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class ActivityPointsController : V4AuthenticatedApiControllerbase
	{
		private const string DateFormat = "yyyy-MM-dd";

		private readonly IActivityPointsService _points;

		/// <summary>Activity points for the apps.</summary>
		public ActivityPointsController(IActivityPointsService points)
		{
			_points = points;
		}

		private static CultureInfo Culture => CultureInfo.CurrentUICulture;

		private async Task<ActivityPointsContext> ContextAsync()
		{
			var context = await _points.GetContextAsync(DepartmentId, UserId);
			return context != null && context.Enabled ? context : null;
		}

		/// <summary>The caller's rights, the program (when they may read it) and the presets.</summary>
		[HttpGet("GetActivityPointsContext")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetActivityPointsContextResult>> GetActivityPointsContext()
		{
			var context = await ContextAsync();
			if (context == null) return NotFound();
			return Reply(new GetActivityPointsContextResult
			{
				Data = new ActivityPointsContextData
				{
					Enabled = true, CanManage = context.CanManage, CanSeeOwn = context.CanSeeOwn, CurrentYear = context.CurrentYear,
					Today = context.TodayLocal.ToString(DateFormat, CultureInfo.InvariantCulture), Revision = context.Revision,
					Program = context.CanManage || context.CanSeeOwn ? context.Program : null, Presets = ActivityPointsPresets.All.ToList()
				},
				LegalNotice = ShiftPackReportDocuments.ActivityPointsLegalNotice(context.Program?.PresetKey, Culture)
			});
		}

		/// <summary>A preset program (losap-style, custom) in the caller's language, to edit before saving (managers).</summary>
		[HttpGet("GetActivityPointsPreset")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetActivityPointsProgramResult>> GetActivityPointsPreset(string presetKey, string name = null)
		{
			var context = await ContextAsync();
			if (context == null || !context.CanManage) return NotFound();
			var program = _points.BuildPreset(presetKey, name, Culture);
			return Reply(new GetActivityPointsProgramResult
			{
				Data = program, PresetSource = ShiftPackReportDocuments.ActivityPointsPresetSource(program.PresetKey, Culture),
				LegalNotice = ShiftPackReportDocuments.ActivityPointsLegalNotice(program.PresetKey, Culture)
			});
		}

		/// <summary>Saves the program (managers); returns the new revision.</summary>
		[HttpPost("SaveActivityPointsProgram")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<ShiftPackRevisionResult>> SaveActivityPointsProgram([FromBody] SaveActivityPointsProgramInput input)
		{
			if (input?.Program == null) return BadRequest(new ShiftPackRefusal { Code = "InvalidSettings" });
			try
			{
				var revision = await _points.SaveProgramAsync(DepartmentId, UserId, input.Program, input.Revision, IpAddressHelper.GetRequestIP(Request, true),
					Request.Headers["User-Agent"].ToString());
				return Reply(new ShiftPackRevisionResult { Revision = revision });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Writes the credits the program derives for a program year (managers), bounded per run.</summary>
		[HttpPost("SyncActivityPoints")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<ActivityPointsSyncApiResult>> SyncActivityPoints(int year, CancellationToken cancellationToken)
		{
			try { return Reply(new ActivityPointsSyncApiResult { Data = await _points.SyncAsync(DepartmentId, UserId, year, cancellationToken) }); }
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The ledger for a program year: managers any member (or all), members their own.</summary>
		[HttpGet("GetActivityCredits")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetActivityCreditsResult>> GetActivityCredits(int year, string memberUserId = null, string categoryKey = null, int skip = 0, int take = 100)
		{
			try
			{
				var page = await _points.GetCreditsAsync(DepartmentId, UserId, year, memberUserId, categoryKey, skip, take);
				return Reply(new GetActivityCreditsResult { Data = page }, page.Items.Count);
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>A manual credit (managers).</summary>
		[HttpPost("AddActivityCredit")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<ActivityCreditEntryResult>> AddActivityCredit([FromBody] ActivityCreditInput input)
		{
			if (input == null) return BadRequest(new ShiftPackRefusal { Code = "InvalidInput" });
			if (!DateTime.TryParseExact(input.OccurredOn, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
				return BadRequest(new ShiftPackRefusal { Code = "InvalidDate" });
			try
			{
				var entry = await _points.AddManualCreditAsync(DepartmentId, UserId,
					new ActivityManualCreditInput { UserId = input.UserId, CategoryKey = input.CategoryKey, OccurredOn = date, Quantity = input.Quantity, Label = input.Label },
					IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString());
				return Reply(new ActivityCreditEntryResult { Data = entry });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Reverses a credit (managers): a reversing credit with the negative quantity.</summary>
		[HttpPost("ReverseActivityCredit")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<ActivityCreditEntryResult>> ReverseActivityCredit(string entryId)
		{
			try
			{
				var entry = await _points.ReverseEntryAsync(DepartmentId, UserId, entryId, IpAddressHelper.GetRequestIP(Request, true), Request.Headers["User-Agent"].ToString());
				return Reply(new ActivityCreditEntryResult { Data = entry });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The caller asks for a correction of their own credits.</summary>
		[HttpPost("RequestActivityCorrection")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<ActivityCorrectionResult>> RequestActivityCorrection([FromBody] ActivityCorrectionApiInput input)
		{
			if (input == null) return BadRequest(new ShiftPackRefusal { Code = "InvalidInput" });
			var date = default(DateTime);
			if (!string.IsNullOrWhiteSpace(input.OccurredOn) && !DateTime.TryParseExact(input.OccurredOn, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
				return BadRequest(new ShiftPackRefusal { Code = "InvalidDate" });
			try
			{
				var correction = await _points.RequestCorrectionAsync(DepartmentId, UserId,
					new ActivityCorrectionInput { EntryId = input.EntryId, CategoryKey = input.CategoryKey, OccurredOn = date, Quantity = input.Quantity, Reason = input.Reason });
				return Reply(new ActivityCorrectionResult { Data = correction });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The caller withdraws their own pending request.</summary>
		[HttpPost("WithdrawActivityCorrection")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<ActivityCorrectionResult>> WithdrawActivityCorrection(string correctionId, int revision)
		{
			try { return Reply(new ActivityCorrectionResult { Data = await _points.WithdrawCorrectionAsync(DepartmentId, UserId, correctionId, revision) }); }
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Approves or denies a pending request (managers).</summary>
		[HttpPost("DecideActivityCorrection")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<ActivityCorrectionResult>> DecideActivityCorrection(string correctionId, bool approve, int revision)
		{
			try
			{
				var correction = await _points.DecideCorrectionAsync(DepartmentId, UserId, correctionId, approve, revision, IpAddressHelper.GetRequestIP(Request, true),
					Request.Headers["User-Agent"].ToString());
				return Reply(new ActivityCorrectionResult { Data = correction });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>Correction requests: managers every member's (or one member's), members their own.</summary>
		[HttpGet("GetActivityCorrections")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetActivityCorrectionsResult>> GetActivityCorrections(bool pendingOnly = true, string memberUserId = null)
		{
			try
			{
				var items = await _points.GetCorrectionsAsync(DepartmentId, UserId, pendingOnly, memberUserId);
				return Reply(new GetActivityCorrectionsResult { Data = items }, items.Count);
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The annual service-credit report: managers every member (a bounded sync first unless sync is false), members their own row.</summary>
		[HttpGet("GetActivityPointsReport")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetActivityPointsReportResult>> GetActivityPointsReport(int year, bool sync = true, CancellationToken cancellationToken = default)
		{
			try
			{
				var report = await _points.GetReportAsync(DepartmentId, UserId, year, sync, cancellationToken);
				return Reply(new GetActivityPointsReportResult { Data = report, LegalNotice = ShiftPackReportDocuments.ActivityPointsLegalNotice(report.PresetKey, Culture) },
					report.Members.Count);
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The annual service-credit report as CSV (one row per member and category).</summary>
		[HttpGet("GetActivityPointsReportCsv")]
		[Produces("text/csv")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<IActionResult> GetActivityPointsReportCsv(int year, CancellationToken cancellationToken = default)
		{
			try
			{
				var report = await _points.GetReportAsync(DepartmentId, UserId, year, true, cancellationToken);
				var csv = ShiftPackReportDocuments.ActivityPointsCsv(report, Culture);
				return File(new UTF8Encoding(true).GetBytes(csv), "text/csv", $"service-credit-{year.ToString(CultureInfo.InvariantCulture)}.csv");
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		// ---------------------------------------------------------------- helpers

		/// <summary>A refusal as HTTP: 404 (pack off), 403 (no right), 400/409 with the code.</summary>
		internal ActionResult Refuse(ShiftPackException ex) => ex.StatusCode switch
		{
			404 => NotFound(),
			403 => StatusCode(StatusCodes.Status403Forbidden),
			409 => Conflict(new ShiftPackRefusal { Code = ex.Code, Errors = ex.Errors }),
			_ => BadRequest(new ShiftPackRefusal { Code = ex.Code, Errors = ex.Errors })
		};

		private OkObjectResult Reply<T>(T result, int count = 1) where T : StandardApiResponseV4Base
		{
			result.PageSize = count;
			result.Status = ResponseHelper.Success;
			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}
	}
}
