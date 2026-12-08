using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// The shared "member is away" record (D45). Manual leave of absence (R-C2) is a date range in the department's days entered on
	/// the training page; approved Shifts time off (SM4) writes its own period through <see cref="SyncTimeOffAsync"/>. Training honours
	/// the periods that pause training (TrainingDueDates.ApplyLeave); Shifts, staffing automation and approval routing honour the
	/// off-duty ones (<see cref="MemberLeaveRules"/>).
	/// </summary>
	public class MemberLeaveService : IMemberLeaveService
	{
		/// <summary>The longest leave one period may cover.</summary>
		public const int MaxLeaveDays = 730;

		private readonly IMemberLeavePeriodsRepository _leaveRepository;
		private readonly IDepartmentsService _departmentsService;
		private readonly IEventAggregator _eventAggregator;
		// Lazy: the roster reads leave through this service. Off-duty leave changes who is on duty, so every change moves the roster to a new
		// cache version (cached on-duty buckets are never read again). Optional so callers that build the service by hand need not supply it.
		private readonly Lazy<IRosterService> _roster;

		public MemberLeaveService(IMemberLeavePeriodsRepository leaveRepository, IDepartmentsService departmentsService, IEventAggregator eventAggregator,
			Lazy<IRosterService> roster = null)
		{
			_leaveRepository = leaveRepository;
			_departmentsService = departmentsService;
			_eventAggregator = eventAggregator;
			_roster = roster;
		}

		public async Task<List<MemberLeavePeriod>> GetForDepartmentAsync(int departmentId)
		{
			return departmentId <= 0 ? new List<MemberLeavePeriod>() : await _leaveRepository.GetForDepartmentAsync(departmentId) ?? new List<MemberLeavePeriod>();
		}

		public async Task<List<MemberLeavePeriod>> GetForMemberAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return new List<MemberLeavePeriod>();

			return await _leaveRepository.GetForMemberAsync(departmentId, userId) ?? new List<MemberLeavePeriod>();
		}

		public async Task<Dictionary<string, List<MemberLeavePeriod>>> GetByMemberAsync(int departmentId)
		{
			return (await GetForDepartmentAsync(departmentId))
				.Where(l => !string.IsNullOrWhiteSpace(l.UserId))
				.GroupBy(l => l.UserId, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.OrderBy(l => l.StartsOn).ToList(), StringComparer.OrdinalIgnoreCase);
		}

		public async Task<List<MemberLeavePeriod>> GetOffDutyOverlappingAsync(int departmentId, DateTime fromUtc, DateTime toUtc)
		{
			if (departmentId <= 0 || toUtc <= fromUtc)
				return new List<MemberLeavePeriod>();

			return await _leaveRepository.GetOffDutyOverlappingAsync(departmentId, fromUtc, toUtc) ?? new List<MemberLeavePeriod>();
		}

		public async Task<MemberLeavePeriod> SaveAsync(int departmentId, string userId, DateTime startLocalDate, DateTime endLocalDate, MemberLeaveKinds kind, string note,
			string actingUserId, int memberLeavePeriodId = 0, CancellationToken cancellationToken = default, bool? offDuty = null)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || endLocalDate.Date < startLocalDate.Date || (endLocalDate.Date - startLocalDate.Date).TotalDays > MaxLeaveDays)
				return null;

			var member = await _departmentsService.GetDepartmentMemberAsync(userId, departmentId);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return null;

			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId, false);
			MemberLeavePeriod period;

			if (memberLeavePeriodId > 0)
			{
				period = await _leaveRepository.GetByIdAsync(memberLeavePeriodId);
				// Time off owns its period: it changes only through the request.
				if (period == null || period.DepartmentId != departmentId || period.IsSystemOwned)
					return null;
			}
			else
			{
				period = new MemberLeavePeriod { DepartmentId = departmentId, CreatedOn = DateTime.UtcNow, CreatedByUserId = actingUserId, Source = (int)MemberLeaveSources.Manual };
			}

			var before = memberLeavePeriodId > 0 ? JsonConvert.SerializeObject(period) : null;
			period.UserId = member.UserId;
			period.StartsOn = TrainingDueDates.StartOfLocalDayUtc(startLocalDate, department);
			period.EndsOn = TrainingDueDates.EndOfLocalDayUtc(endLocalDate, department);
			period.Kind = Enum.IsDefined(typeof(MemberLeaveKinds), kind) ? (int)kind : (int)MemberLeaveKinds.Other;
			period.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim().Length > 500 ? note.Trim().Substring(0, 500) : note.Trim();
			period.PausesTraining = true;
			period.OffDuty = offDuty ?? MemberLeaveRules.DefaultOffDuty((MemberLeaveKinds)period.Kind);

			var saved = await _leaveRepository.SaveOrUpdateAsync(period, cancellationToken, true);
			Audit(departmentId, actingUserId, before, JsonConvert.SerializeObject(saved));
			await InvalidateRosterAsync(departmentId);
			return saved;
		}

		public async Task<bool> DeleteAsync(int departmentId, int memberLeavePeriodId, string actingUserId, CancellationToken cancellationToken = default)
		{
			var period = await _leaveRepository.GetByIdAsync(memberLeavePeriodId);
			if (period == null || period.DepartmentId != departmentId || period.IsSystemOwned)
				return false;

			var deleted = await _leaveRepository.DeleteForDepartmentAsync(departmentId, memberLeavePeriodId, cancellationToken);
			if (deleted)
			{
				Audit(departmentId, actingUserId, JsonConvert.SerializeObject(period), null);
				await InvalidateRosterAsync(departmentId);
			}
			return deleted;
		}

		public async Task<MemberLeavePeriod> SaveReliefAsync(int departmentId, string userId, DateTime startsOnUtc, DateTime endsOnUtc, string actingUserId,
			CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || endsOnUtc <= startsOnUtc)
				return null;

			var member = await _departmentsService.GetDepartmentMemberAsync(userId, departmentId);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return null;

			var period = new MemberLeavePeriod
			{
				DepartmentId = departmentId,
				UserId = member.UserId,
				StartsOn = DateTime.SpecifyKind(startsOnUtc, DateTimeKind.Utc),
				EndsOn = DateTime.SpecifyKind(endsOnUtc, DateTimeKind.Utc),
				Kind = (int)MemberLeaveKinds.Other,
				Note = null,
				CreatedOn = DateTime.UtcNow,
				CreatedByUserId = actingUserId,
				Source = (int)MemberLeaveSources.Relief,
				PausesTraining = false,
				OffDuty = true
			};

			var saved = await _leaveRepository.SaveOrUpdateAsync(period, cancellationToken, true);
			await InvalidateRosterAsync(departmentId);
			return saved;
		}

		public async Task<bool> RemoveReliefAsync(int departmentId, int memberLeavePeriodId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || memberLeavePeriodId <= 0)
				return false;

			var period = await _leaveRepository.GetByIdAsync(memberLeavePeriodId);
			if (period == null || period.DepartmentId != departmentId || !period.IsFromRelief)
				return false;

			return await DeletedAsync(departmentId, await _leaveRepository.DeleteForDepartmentAsync(departmentId, memberLeavePeriodId, cancellationToken));
		}

		public async Task<MemberLeavePeriod> SyncDeploymentAsync(int departmentId, int? memberLeavePeriodId, string userId, DateTime startsOnUtc, DateTime endsOnUtc,
			string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) || endsOnUtc <= startsOnUtc)
				return null;

			var member = await _departmentsService.GetDepartmentMemberAsync(userId, departmentId);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return null;

			MemberLeavePeriod period = null;
			if (memberLeavePeriodId.HasValue && memberLeavePeriodId.Value > 0)
			{
				period = await _leaveRepository.GetByIdAsync(memberLeavePeriodId.Value);
				// Only the hold's own period moves; anything else is left alone and a new one is written.
				if (period != null && (period.DepartmentId != departmentId || !period.IsFromDeployment))
					period = null;
			}

			var starts = DateTime.SpecifyKind(startsOnUtc, DateTimeKind.Utc);
			var ends = DateTime.SpecifyKind(endsOnUtc, DateTimeKind.Utc);
			if (period != null && String.Equals(period.UserId, member.UserId, StringComparison.OrdinalIgnoreCase) && period.StartsOn == starts && period.EndsOn == ends
			    && period.OffDuty && !period.PausesTraining)
				return period;

			period ??= new MemberLeavePeriod
			{
				DepartmentId = departmentId,
				CreatedOn = DateTime.UtcNow,
				CreatedByUserId = actingUserId,
				Source = (int)MemberLeaveSources.Deployment
			};
			period.UserId = member.UserId;
			period.StartsOn = starts;
			period.EndsOn = ends;
			// Off duty only: training due dates keep running on a deployment, and other readers see only that the member is away.
			period.Kind = (int)MemberLeaveKinds.Other;
			period.Note = null;
			period.PausesTraining = false;
			period.OffDuty = true;

			var saved = await _leaveRepository.SaveOrUpdateAsync(period, cancellationToken, true);
			await InvalidateRosterAsync(departmentId);
			return saved;
		}

		public async Task<bool> RemoveDeploymentAsync(int departmentId, int memberLeavePeriodId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || memberLeavePeriodId <= 0)
				return false;

			var period = await _leaveRepository.GetByIdAsync(memberLeavePeriodId);
			if (period == null || period.DepartmentId != departmentId || !period.IsFromDeployment)
				return false;

			return await DeletedAsync(departmentId, await _leaveRepository.DeleteForDepartmentAsync(departmentId, memberLeavePeriodId, cancellationToken));
		}

		public async Task<MemberLeavePeriod> SyncTimeOffAsync(int departmentId, int timeOffRequestId, string userId, DateTime startsOnUtc, DateTime endsOnUtc,
			bool pausesTraining, string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || timeOffRequestId <= 0 || string.IsNullOrWhiteSpace(userId) || endsOnUtc <= startsOnUtc)
				return null;

			var member = await _departmentsService.GetDepartmentMemberAsync(userId, departmentId);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return null;

			var period = await _leaveRepository.GetForTimeOffRequestAsync(departmentId, timeOffRequestId);
			var before = period == null ? null : JsonConvert.SerializeObject(period);
			period ??= new MemberLeavePeriod
			{
				DepartmentId = departmentId,
				CreatedOn = DateTime.UtcNow,
				CreatedByUserId = actingUserId,
				Source = (int)MemberLeaveSources.TimeOff,
				TimeOffRequestId = timeOffRequestId
			};

			var starts = DateTime.SpecifyKind(startsOnUtc, DateTimeKind.Utc);
			var ends = DateTime.SpecifyKind(endsOnUtc, DateTimeKind.Utc);
			if (period.MemberLeavePeriodId > 0 && String.Equals(period.UserId, member.UserId, StringComparison.OrdinalIgnoreCase)
				&& period.StartsOn == starts && period.EndsOn == ends && period.PausesTraining == pausesTraining && period.OffDuty)
				return period;

			period.UserId = member.UserId;
			period.StartsOn = starts;
			period.EndsOn = ends;
			// Never the time-off type or reason (D14): other readers see only that the member is away.
			period.Kind = (int)MemberLeaveKinds.Other;
			period.Note = null;
			period.PausesTraining = pausesTraining;
			period.OffDuty = true;

			var saved = await _leaveRepository.SaveOrUpdateAsync(period, cancellationToken, true);
			Audit(departmentId, actingUserId, before, JsonConvert.SerializeObject(saved));
			await InvalidateRosterAsync(departmentId);
			return saved;
		}

		public async Task<bool> RemoveTimeOffAsync(int departmentId, int timeOffRequestId, string actingUserId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || timeOffRequestId <= 0)
				return false;

			var period = await _leaveRepository.GetForTimeOffRequestAsync(departmentId, timeOffRequestId);
			if (period == null)
				return false;

			var deleted = await _leaveRepository.DeleteForDepartmentAsync(departmentId, period.MemberLeavePeriodId, cancellationToken);
			if (deleted)
			{
				Audit(departmentId, actingUserId, JsonConvert.SerializeObject(period), null);
				await InvalidateRosterAsync(departmentId);
			}
			return deleted;
		}

		private async Task<bool> DeletedAsync(int departmentId, bool deleted)
		{
			if (deleted)
				await InvalidateRosterAsync(departmentId);
			return deleted;
		}

		/// <summary>After the change is stored: a failed cache bump is logged (the bucket still expires within minutes), never the change's failure.</summary>
		private async Task InvalidateRosterAsync(int departmentId)
		{
			if (_roster == null)
				return;

			try
			{
				await _roster.Value.InvalidateAsync(departmentId);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Member leave: the roster cache for department {departmentId} could not be cleared.");
			}
		}

		private void Audit(int departmentId, string userId, string before, string after)
		{
			_eventAggregator?.SendMessage(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = userId,
				Type = AuditLogTypes.MemberLeavePeriodChanged,
				Before = before,
				After = after,
				Successful = true
			});
		}
	}
}
