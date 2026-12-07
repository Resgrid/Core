using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Shifts SM4 time off in a member's GDPR export ("time_off.json"): the member's own requests with the type, dates, state, hours, the
	/// reason they gave, the decision history (who decided and any note, as the request page shows the member) and the names of the files
	/// they attached. Read through <see cref="ITimeOffService.GetRequestViewAsync"/> as the member, so the export never shows more than the
	/// member sees in the product; a reason or note Advanced Data Protection withholds stays redacted. File contents are not included.
	/// </summary>
	public class TimeOffGdprExportSection : IGdprExportSection
	{
		private static readonly DateTime From = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		private readonly ITimeOffService _timeOff;

		public TimeOffGdprExportSection(ITimeOffService timeOff)
		{
			_timeOff = timeOff;
		}

		public string EntryName => "time_off.json";

		public async Task<object> BuildAsync(string userId, int departmentId)
		{
			var requests = await _timeOff.GetMemberRequestsAsync(departmentId, userId, From, DateTime.UtcNow.AddYears(10)) ?? new List<TimeOffRequest>();
			var rows = new List<object>();
			foreach (var request in requests.Where(r => r != null && r.DepartmentId == departmentId && string.Equals(r.UserId, userId, StringComparison.OrdinalIgnoreCase)))
			{
				var view = await _timeOff.GetRequestViewAsync(departmentId, request.TimeOffRequestId, userId);
				if (view?.Request == null)
					continue;
				var r = view.Request;
				rows.Add(new
				{
					r.TimeOffRequestId,
					Type = view.Type?.Name,
					r.StartsOnUtc,
					r.EndsOnUtc,
					r.IsPartial,
					r.Hours,
					r.ShiftDays,
					State = ((TimeOffRequestStates)r.State).ToString(),
					view.Reason,
					r.SubmittedOn,
					r.DecidedOn,
					r.CancelledOn,
					History = view.History.Select(h => new
					{
						Outcome = ((TimeOffDecisionOutcomes)h.Decision.Outcome).ToString(),
						By = h.ActorName,
						h.Decision.Note,
						h.Decision.OccurredOn
					}).ToList(),
					Files = view.Files.Select(f => new { f.FileName, f.ContentType, f.Size, f.UploadedOn }).ToList()
				});
			}
			return rows;
		}
	}
}
