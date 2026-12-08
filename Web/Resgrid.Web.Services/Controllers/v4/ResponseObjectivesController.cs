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
	/// Shifts SM9 response objectives for the apps (free, R19; department admins): the objective set, its presets (NFPA 1710 style, NFPA 1720
	/// style, custom), saving it, and the report for a date range (JSON and CSV). Every route is 404 while the Shifts module or the
	/// Shifts.ResponseObjectives flag is off, or for a caller who is not a department admin. Results say how often each objective was met,
	/// never that the department complies, and carry the not-legal-advice LegalNotice.
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Shift_View)]
	public class ResponseObjectivesController : V4AuthenticatedApiControllerbase
	{
		private const string DateFormat = "yyyy-MM-dd";

		private readonly IResponseObjectivesService _objectives;

		/// <summary>Response objectives for the apps.</summary>
		public ResponseObjectivesController(IResponseObjectivesService objectives)
		{
			_objectives = objectives;
		}

		private static CultureInfo Culture => CultureInfo.CurrentUICulture;

		/// <summary>The objective set (null until saved), its revision and the presets.</summary>
		[HttpGet("GetResponseObjectivesContext")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetResponseObjectivesContextResult>> GetResponseObjectivesContext()
		{
			var context = await _objectives.GetContextAsync(DepartmentId, UserId);
			if (context == null || !context.Enabled) return NotFound();
			return Reply(new GetResponseObjectivesContextResult
			{
				Data = new ResponseObjectivesContextData
				{
					Enabled = true, Today = context.TodayLocal.ToString(DateFormat, CultureInfo.InvariantCulture), Revision = context.Revision, Set = context.Set,
					Presets = ResponseObjectivePresets.All.ToList()
				},
				LegalNotice = ShiftPackReportDocuments.ResponseObjectivesLegalNotice(context.Set?.PresetKey, Culture)
			});
		}

		/// <summary>A preset set in the caller's language, to edit before saving.</summary>
		[HttpGet("GetResponseObjectivesPreset")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetResponseObjectiveSetResult>> GetResponseObjectivesPreset(string presetKey)
		{
			var context = await _objectives.GetContextAsync(DepartmentId, UserId);
			if (context == null || !context.Enabled) return NotFound();
			var set = _objectives.BuildPreset(presetKey, Culture);
			return Reply(new GetResponseObjectiveSetResult
			{
				Data = set, PresetSource = ShiftPackReportDocuments.ResponseObjectivesPresetSource(set.PresetKey, Culture),
				LegalNotice = ShiftPackReportDocuments.ResponseObjectivesLegalNotice(set.PresetKey, Culture)
			});
		}

		/// <summary>Saves the objective set; returns the new revision.</summary>
		[HttpPost("SaveResponseObjectives")]
		[Consumes("application/json")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status409Conflict)]
		public async Task<ActionResult<ShiftPackRevisionResult>> SaveResponseObjectives([FromBody] SaveResponseObjectivesInput input)
		{
			if (input?.Set == null) return BadRequest(new ShiftPackRefusal { Code = "InvalidSettings" });
			try
			{
				var revision = await _objectives.SaveSettingsAsync(DepartmentId, UserId, input.Set, input.Revision, IpAddressHelper.GetRequestIP(Request, true),
					Request.Headers["User-Agent"].ToString());
				return Reply(new ShiftPackRevisionResult { Revision = revision });
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The report for department-local days [from, to] ("yyyy-MM-dd", both inclusive, at most 366 days).</summary>
		[HttpGet("GetResponseObjectivesReport")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<ActionResult<GetResponseObjectivesReportResult>> GetResponseObjectivesReport(string from, string to, CancellationToken cancellationToken = default)
		{
			if (!TryDate(from, out var start) || !TryDate(to, out var end)) return BadRequest(new ShiftPackRefusal { Code = "InvalidRange" });
			try
			{
				var report = await _objectives.GetReportAsync(DepartmentId, UserId, start, end, cancellationToken);
				var result = new GetResponseObjectivesReportResult
				{
					Data = report, LegalNotice = ShiftPackReportDocuments.ResponseObjectivesLegalNotice(report.PresetKey, Culture),
					Results = report.Results.Select(r => new ResponseObjectiveResultData
					{
						Result = r, MetricName = ShiftPackReportDocuments.MetricName(r.Metric, Culture), Summary = ShiftPackReportDocuments.MetSentence(r, Culture)
					}).ToList()
				};
				return Reply(result, report.Results.Count);
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		/// <summary>The report as CSV (one row per objective).</summary>
		[HttpGet("GetResponseObjectivesReportCsv")]
		[Produces("text/csv")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		public async Task<IActionResult> GetResponseObjectivesReportCsv(string from, string to, CancellationToken cancellationToken = default)
		{
			if (!TryDate(from, out var start) || !TryDate(to, out var end)) return BadRequest(new ShiftPackRefusal { Code = "InvalidRange" });
			try
			{
				var report = await _objectives.GetReportAsync(DepartmentId, UserId, start, end, cancellationToken);
				var csv = ShiftPackReportDocuments.ResponseObjectivesCsv(report, Culture);
				return File(new UTF8Encoding(true).GetBytes(csv), "text/csv", $"response-objectives-{start:yyyyMMdd}-{end:yyyyMMdd}.csv");
			}
			catch (ShiftPackException ex) { return Refuse(ex); }
		}

		private static bool TryDate(string text, out DateTime date) =>
			DateTime.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

		/// <summary>A refusal as HTTP: 404 (pack off or not a department admin), 400/409 with the code.</summary>
		internal ActionResult Refuse(ShiftPackException ex) => ex.StatusCode switch
		{
			404 or 403 => NotFound(),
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
