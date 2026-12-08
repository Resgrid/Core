using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Services
{
	/// <summary>System reads for timecard building (<see cref="IWorkforcePaySources"/>). Repositories are read directly (no permission
	/// checks): the pay service gates every caller before it builds a card.</summary>
	public sealed class WorkforcePaySources : IWorkforcePaySources
	{
		private readonly IShiftSegmentAdjustmentsRepository _segments;
		private readonly IStaffingVacanciesRepository _vacancies;
		private readonly IRecallsRepository _recalls;
		private readonly IRecallResponsesRepository _recallResponses;
		private readonly IActionLogsService _actionLogs;
		private readonly ICheckInRecordRepository _checkIns;
		private readonly IDepartmentGroupsService _groups;
		private readonly IGeoService _geo;

		public WorkforcePaySources(IShiftSegmentAdjustmentsRepository segments, IStaffingVacanciesRepository vacancies, IRecallsRepository recalls,
			IRecallResponsesRepository recallResponses, IActionLogsService actionLogs, ICheckInRecordRepository checkIns, IDepartmentGroupsService groups, IGeoService geo)
		{
			_segments = segments; _vacancies = vacancies; _recalls = recalls; _recallResponses = recallResponses; _actionLogs = actionLogs; _checkIns = checkIns;
			_groups = groups; _geo = geo;
		}

		public async Task<List<ShiftSegmentAdjustment>> GetSegmentAdjustmentsAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
			((await _segments.GetForDepartmentAsync(departmentId, fromUtc, toUtc)) ?? new List<ShiftSegmentAdjustment>())
				.Where(a => a != null && !a.IsDeleted && a.DepartmentId == departmentId).ToList();

		public async Task<List<StaffingVacancy>> GetFilledVacanciesAsync(int departmentId, DateTime fromUtc, DateTime toUtc) =>
			((await _vacancies.GetForDepartmentAsync(departmentId, fromUtc, toUtc, false)) ?? new List<StaffingVacancy>())
				.Where(v => v != null && v.DepartmentId == departmentId && v.Status == (int)VacancyStatuses.Filled && !string.IsNullOrWhiteSpace(v.FilledByUserId))
				.ToList();

		public async Task<List<WorkforceRecallCallback>> GetRecallCallbacksAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var result = new List<WorkforceRecallCallback>();
			foreach (var recall in ((await _recalls.GetForDepartmentAsync(departmentId, fromUtc, toUtc)) ?? new List<Recall>())
				.Where(r => r != null && r.DepartmentId == departmentId && r.Kind == (int)RecallKinds.Emergency))
			{
				foreach (var response in (await _recallResponses.GetForRecallAsync(departmentId, recall.RecallId)) ?? new List<RecallResponse>())
				{
					if (response == null || response.Answer != (int)RecallAnswers.Coming || string.IsNullOrWhiteSpace(response.UserId)) continue;
					result.Add(new WorkforceRecallCallback
					{
						RecallId = recall.RecallId, UserId = response.UserId, RespondedOnUtc = response.RespondedOn ?? recall.StartedOn, EtaMinutes = response.EtaMinutes,
						CallId = recall.CallId
					});
				}
			}
			return result;
		}

		public async Task<List<WorkforceCallActivity>> GetCallActivityAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			var byKey = new Dictionary<(int, string), WorkforceCallActivity>();
			void Add(int callId, string userId, DateTime onUtc, bool responded, bool checkedIn)
			{
				if (callId <= 0 || string.IsNullOrWhiteSpace(userId)) return;
				var key = (callId, userId.ToLowerInvariant());
				if (!byKey.TryGetValue(key, out var activity))
					byKey[key] = activity = new WorkforceCallActivity { CallId = callId, UserId = userId, FirstOnUtc = onUtc };
				if (onUtc < activity.FirstOnUtc) activity.FirstOnUtc = onUtc;
				activity.Responded |= responded;
				activity.CheckedIn |= checkedIn;
			}

			foreach (var log in (await _actionLogs.GetAllActionLogsInDateRangeAsync(departmentId, fromUtc, toUtc)) ?? new List<ActionLog>())
			{
				if (log == null || log.DepartmentId != departmentId || !log.DestinationId.HasValue) continue;
				// A status set toward a call: the call as destination, or Responding to Scene with a destination (the scene is a call).
				var toCall = log.DestinationType == (int)DestinationEntityTypes.Call || log.DestinationType == null && log.ActionTypeId == (int)ActionTypes.RespondingToScene;
				if (toCall) Add(log.DestinationId.Value, log.UserId, log.Timestamp, true, false);
			}
			foreach (var checkIn in (await _checkIns.GetByDepartmentIdAndDateRangeAsync(departmentId, fromUtc, toUtc)) ?? Enumerable.Empty<CheckInRecord>())
				if (checkIn != null && checkIn.DepartmentId == departmentId && !string.IsNullOrWhiteSpace(checkIn.UserId))
					Add(checkIn.CallId, checkIn.UserId, checkIn.Timestamp, false, true);
			return byKey.Values.OrderBy(a => a.FirstOnUtc).ToList();
		}

		public async Task<List<(int DepartmentGroupId, GeoMath.GeoPoint Point)>> GetStationPointsAsync(int departmentId)
		{
			var points = new List<(int, GeoMath.GeoPoint)>();
			foreach (var group in (await _groups.GetAllStationGroupsForDepartmentAsync(departmentId)) ?? new List<DepartmentGroup>())
			{
				if (group == null || group.DepartmentId != departmentId) continue;
				var point = await _geo.GetStationCoordinatesAsync(group);
				if (point.HasValue) points.Add((group.DepartmentGroupId, point.Value));
			}
			return points;
		}
	}
}
