using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Identity;
using Resgrid.Model.Queue;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftNotifications;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;

namespace Resgrid.Workers.Framework.Logic
{
	/// <summary>
	/// Shift notices from the shift queue (ShiftQueueItem). Recipients are targeted (shifts plan SM1, SF-19): a new shift goes to the members of its
	/// groups and its standing roster, never the whole department; a changed shift to its people. Every notice goes through
	/// <see cref="IShiftNotificationService"/>, which applies the department policy, the member's opt-outs and digest, quiet hours, approver roles
	/// and the "SH:{shiftDayId}" push code. Assignment changes for a day starting within 24 hours are urgent (never held or dropped). The text is
	/// English, as for every outbound message.
	/// </summary>
	public class ShiftNotificationLogic
	{
		public static async Task<bool> ProcessShiftQueueItem(ShiftQueueItem sqi)
		{
			if (sqi == null)
				return true;

			// Own scope per message: root-scope services would share the process-wide root unit of work.
			using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
			return await ProcessShiftQueueItemAsync(scope, sqi);
		}

		/// <summary>The testable core: the services come from <paramref name="scope"/>; <paramref name="nowUtc"/> decides urgency (now when null).</summary>
		public static async Task<bool> ProcessShiftQueueItemAsync(ILifetimeScope scope, ShiftQueueItem sqi, DateTime? nowUtc = null)
		{
			if (sqi == null)
				return true;

			var _shiftsService = scope.Resolve<IShiftsService>();
			var _userProfileService = scope.Resolve<IUserProfileService>();
			var _departmentService = scope.Resolve<IDepartmentsService>();
			var _notices = scope.Resolve<IShiftNotificationService>();

			var department = await _departmentService.GetDepartmentByIdAsync(sqi.DepartmentId, false);
			var now = DateTime.SpecifyKind(nowUtc ?? DateTime.UtcNow, DateTimeKind.Utc);

			Task Notify(IEnumerable<string> recipients, ShiftNotificationCategories category, bool urgent, DayRef day, string title, string text,
				params string[] exclude) =>
				_notices.NotifyAsync(new ShiftNotice
				{
					DepartmentId = sqi.DepartmentId,
					Department = department,
					DepartmentNumber = sqi.DepartmentNumber,
					RecipientUserIds = recipients?.ToList() ?? new List<string>(),
					ExcludeUserIds = exclude?.Where(x => !String.IsNullOrWhiteSpace(x)).ToList(),
					Category = category,
					Urgent = urgent,
					ShiftId = day?.ShiftId,
					ShiftDayId = day?.ShiftDayId,
					Title = title,
					Message = text,
					NowUtc = now
				});

			bool Within24Hours(DayRef day) => day?.StartsOnUtc != null && ShiftNotificationGate.IsWithin24Hours(day.StartsOnUtc.Value, now);

			if (sqi.Type == (int)ShiftQueueTypes.TradeRequested)
			{
				var tradeRequest = await _shiftsService.GetShiftTradeByIdAsync(sqi.ShiftSignupTradeId);
				var subject = await DescribeTradeAsync(scope, tradeRequest, department);

				if (subject == null)
					return true;

				var sourceUserProfile = await _userProfileService.GetProfileByUserIdAsync(tradeRequest.GetSourceUserId());

				// An open request goes to everyone who could take the slot; a targeted one to the people asked.
				var recipients = tradeRequest.IsOpen
					? await _shiftsService.GetTradeEligibleUserIdsAsync(tradeRequest)
					: (tradeRequest.Users ?? new List<ShiftSignupTradeUser>()).Select(x => x.UserId).ToList();

				var text = tradeRequest.IsOpen
					? $"{sourceUserProfile?.FullName?.AsFirstNameLastName} is looking for someone to take {subject.Name} on {subject.DayText}. Open Shifts to apply."
					: _shiftsService.GenerateShiftTradeNotificationText(sourceUserProfile, tradeRequest);

				await Notify(recipients, ShiftNotificationCategories.Trades, false, subject.Day, subject.Name, text);
			}
			else if (sqi.Type == (int)ShiftQueueTypes.TradeRejected && !String.IsNullOrWhiteSpace(sqi.SourceUserId))
			{
				var tradeRequest = await _shiftsService.GetShiftTradeByIdAsync(sqi.ShiftSignupTradeId);
				var subject = await DescribeTradeAsync(scope, tradeRequest, department);

				if (subject == null)
					return true;

				var targetUserProfile = await _userProfileService.GetProfileByUserIdAsync(sqi.SourceUserId);

				var text = tradeRequest.IsOpen
					? $"{targetUserProfile?.FullName?.AsFirstNameLastName} withdrew from your trade request for {subject.Name} on {subject.DayText}"
					: _shiftsService.GenerateShiftTradeRejectionText(targetUserProfile, tradeRequest);

				await Notify(new[] { tradeRequest.GetSourceUserId() }, ShiftNotificationCategories.Trades, false, subject.Day, subject.Name, text);
			}
			else if (sqi.Type == (int)ShiftQueueTypes.TradeProposed && !String.IsNullOrWhiteSpace(sqi.SourceUserId))
			{
				var tradeRequest = await _shiftsService.GetShiftTradeByIdAsync(sqi.ShiftSignupTradeId);
				var subject = await DescribeTradeAsync(scope, tradeRequest, department);

				if (subject == null)
					return true;

				var sourceUserId = tradeRequest.GetSourceUserId();
				var sourceUserProfile = await _userProfileService.GetProfileByUserIdAsync(sourceUserId);
				var proposedUserProfile = await _userProfileService.GetProfileByUserIdAsync(sqi.SourceUserId);

				var text = tradeRequest.IsOpen
					? $"{proposedUserProfile?.FullName?.AsFirstNameLastName} applied to take your {subject.Name} on {subject.DayText}"
					: _shiftsService.GenerateShiftTradeProposedText(proposedUserProfile, tradeRequest);

				await Notify(new[] { sourceUserId }, ShiftNotificationCategories.Trades, false, subject.Day, subject.Name, text);

				// When the requester may not pick the applicant themselves, the people who can need to know there is one.
				var settings = await scope.Resolve<IDepartmentSettingsService>().GetShiftTradeApproverSettingsAsync(sqi.DepartmentId);

				if (settings != null && !settings.Requester)
				{
					var approverText = $"{proposedUserProfile?.FullName?.AsFirstNameLastName} applied to take {sourceUserProfile?.FullName?.AsFirstNameLastName}'s {subject.Name} on {subject.DayText}. Pick who takes it in Shifts.";

					await Notify(await GetTradeApproverIdsAsync(scope, sqi.DepartmentId, tradeRequest.GetDepartmentGroupId()), ShiftNotificationCategories.Approvals,
						false, subject.Day, subject.Name, approverText, sourceUserId, sqi.SourceUserId);
				}
			}
			else if (sqi.Type == (int)ShiftQueueTypes.TradeFilled && !String.IsNullOrWhiteSpace(sqi.SourceUserId))
			{
				var tradeRequest = await _shiftsService.GetShiftTradeByIdAsync(sqi.ShiftSignupTradeId);
				var subject = await DescribeTradeAsync(scope, tradeRequest, department);

				if (subject == null)
					return true;

				var sourceUserId = tradeRequest.GetSourceUserId();
				var sourceUserProfile = await _userProfileService.GetProfileByUserIdAsync(sourceUserId);
				var takerUserProfile = await _userProfileService.GetProfileByUserIdAsync(sqi.SourceUserId);

				// A completed trade moves the day from one member to another: inside 24 hours it is an urgent assignment change.
				var urgent = Within24Hours(subject.Day);

				var takerText = tradeRequest.IsWorkshiftTrade()
					? $"You are taking {sourceUserProfile?.FullName?.AsFirstNameLastName}'s {subject.Name} on {subject.DayText}"
					: _shiftsService.GenerateShiftTradeFilledText(sourceUserProfile, tradeRequest);

				await Notify(new[] { sqi.SourceUserId }, ShiftNotificationCategories.Trades, urgent, subject.Day, subject.Name, takerText);

				// The person trading out is told too: with approvers picking, they may not have made the choice.
				var sourceText = $"{takerUserProfile?.FullName?.AsFirstNameLastName} will take your {subject.Name} on {subject.DayText}";
				await Notify(new[] { sourceUserId }, ShiftNotificationCategories.Trades, urgent, subject.Day, subject.Name, sourceText);
			}
			else if (sqi.Type == (int)ShiftQueueTypes.TradeCancelled)
			{
				var subject = await DescribeCancelledTradeAsync(scope, sqi, department);

				if (subject == null)
					return true;

				var actingProfile = !String.IsNullOrWhiteSpace(sqi.ActingUserId) ? await _userProfileService.GetProfileByUserIdAsync(sqi.ActingUserId) : null;
				var byText = !String.IsNullOrWhiteSpace(sqi.ActingUserId) && !String.Equals(sqi.ActingUserId, sqi.SourceUserId, StringComparison.OrdinalIgnoreCase)
					? $" by {actingProfile?.FullName?.AsFirstNameLastName}"
					: "";

				var sourceProfile = !String.IsNullOrWhiteSpace(sqi.SourceUserId) ? await _userProfileService.GetProfileByUserIdAsync(sqi.SourceUserId) : null;

				if (!String.IsNullOrWhiteSpace(sqi.SourceUserId))
					await Notify(new[] { sqi.SourceUserId }, ShiftNotificationCategories.Trades, false, subject.Day, subject.Name,
						$"Your trade request for {subject.Name} on {subject.DayText} was cancelled{byText}");

				await Notify(sqi.UserIds ?? new List<string>(), ShiftNotificationCategories.Trades, false, subject.Day, subject.Name,
					$"{sourceProfile?.FullName?.AsFirstNameLastName}'s trade request for {subject.Name} on {subject.DayText} was cancelled{byText}", sqi.SourceUserId);
			}
			else if (sqi.Type == (int)ShiftQueueTypes.SignupPendingApproval ||
			         sqi.Type == (int)ShiftQueueTypes.SignupReviewed ||
			         sqi.Type == (int)ShiftQueueTypes.DayAssigned ||
			         sqi.Type == (int)ShiftQueueTypes.DayRemoved)
			{
				var signup = await _shiftsService.GetShiftSignupByIdAsync(sqi.ShiftSignupId);
				var shift = signup != null ? await _shiftsService.GetShiftByIdAsync(signup.ShiftId) : null;

				if (signup != null && shift != null)
				{
					var day = signup.ShiftDay.ToShortDateString();
					var dayRef = await DayOfSignupAsync(_shiftsService, signup.ShiftSignupId, shift, department);
					var signupProfile = await _userProfileService.GetProfileByUserIdAsync(signup.UserId);
					var note = String.IsNullOrWhiteSpace(signup.ReviewNote) ? "" : $": {signup.ReviewNote}";

					if (sqi.Type == (int)ShiftQueueTypes.SignupPendingApproval)
					{
						var text = $"{signupProfile?.FullName?.AsFirstNameLastName} signed up for {shift.Name} on {day} and needs approval";

						await Notify(await GetShiftSupervisorIdsAsync(scope, sqi.DepartmentId, signup.DepartmentGroupId), ShiftNotificationCategories.Approvals, false,
							dayRef, shift.Name, text, signup.UserId);
					}
					else
					{
						string text;
						ShiftNotificationCategories category;

						if (sqi.Type == (int)ShiftQueueTypes.SignupReviewed)
						{
							text = signup.Denied ? $"Your signup for {shift.Name} on {day} was denied{note}" : $"Your signup for {shift.Name} on {day} was approved";
							category = ShiftNotificationCategories.SignupDecisions;
						}
						else if (sqi.Type == (int)ShiftQueueTypes.DayAssigned)
						{
							text = $"You have been added to {shift.Name} on {day}";
							category = ShiftNotificationCategories.Assignments;
						}
						else
						{
							text = $"You have been removed from {shift.Name} on {day}{note}";
							category = ShiftNotificationCategories.Assignments;
						}

						// Whether the member works a day starting within 24 hours changed: never held, digested or opted out of.
						var urgent = Within24Hours(dayRef);

						// The person acting on their own record does not need to be told about it.
						await Notify(new[] { signup.UserId }, category, urgent, dayRef, shift.Name, text, sqi.SourceUserId);
					}
				}
			}
			else if (sqi.Type == (int)ShiftQueueTypes.TradePendingApproval || sqi.Type == (int)ShiftQueueTypes.TradeReviewed)
			{
				var trade = await _shiftsService.GetShiftTradeByIdAsync(sqi.ShiftSignupTradeId);
				var subject = await DescribeTradeAsync(scope, trade, department);

				if (subject != null)
				{
					var sourceUserId = trade.GetSourceUserId();
					var takerUserId = trade.GetPickedUserId();
					var sourceProfile = await _userProfileService.GetProfileByUserIdAsync(sourceUserId);
					var takerProfile = !String.IsNullOrWhiteSpace(takerUserId) ? await _userProfileService.GetProfileByUserIdAsync(takerUserId) : null;

					if (sqi.Type == (int)ShiftQueueTypes.TradePendingApproval)
					{
						var text = $"{sourceProfile?.FullName?.AsFirstNameLastName} is trading {subject.Name} on {subject.DayText} to {takerProfile?.FullName?.AsFirstNameLastName} and needs approval";

						await Notify(await GetTradeApproverIdsAsync(scope, sqi.DepartmentId, trade.GetDepartmentGroupId()), ShiftNotificationCategories.Approvals, false,
							subject.Day, subject.Name, text, sourceUserId);
					}
					else
					{
						var note = String.IsNullOrWhiteSpace(trade.ReviewNote) ? "" : $": {trade.ReviewNote}";
						var text = trade.Denied
							? $"The shift trade for {subject.Name} on {subject.DayText} was denied{note}"
							: $"The shift trade for {subject.Name} on {subject.DayText} was approved";

						// An approved trade moves the day between the two members.
						var urgent = !trade.Denied && Within24Hours(subject.Day);
						var recipients = new List<string> { sourceUserId };
						if (takerProfile != null)
							recipients.Add(takerProfile.UserId);

						await Notify(recipients, ShiftNotificationCategories.Trades, urgent, subject.Day, subject.Name, text);
					}
				}
			}
			else if (sqi.Type == (int)ShiftQueueTypes.ShiftCreated)
			{
				var shift = await _shiftsService.GetShiftByIdAsync(sqi.ShiftId);

				if (shift == null)
					return true;

				// Targeted (SF-19): the members of the shift's groups and its standing roster, never the whole department.
				var recipients = new List<string>(StandingRosterIds(shift, department, now));
				recipients.AddRange(await GroupMemberIdsAsync(scope, shift));

				await Notify(recipients, ShiftNotificationCategories.ShiftChanges, false, NextDayOf(shift, department, now), "New Shift",
					$"New Shift {shift.Name} has been created");
			}
			else if (sqi.Type == (int)ShiftQueueTypes.ShiftUpdated || sqi.Type == (int)ShiftQueueTypes.ShiftDaysAdded)
			{
				var shift = await _shiftsService.GetShiftByIdAsync(sqi.ShiftId);

				if (shift == null)
					return true;

				// The shift's people: its standing roster and everyone with a sign-up on a day from today on.
				var recipients = new List<string>(StandingRosterIds(shift, department, now));
				recipients.AddRange(await UpcomingSignupUserIdsAsync(_shiftsService, shift, department, now));

				await Notify(recipients, ShiftNotificationCategories.ShiftChanges, false, NextDayOf(shift, department, now), shift.Name,
					$"Shift {shift.Name} has been updated");
			}

			return true;
		}

		/// <summary>The shift day a notice is about (its push code) and when it starts (urgency).</summary>
		public sealed class DayRef
		{
			public int? ShiftId { get; set; }

			public int? ShiftDayId { get; set; }

			public DateTime? StartsOnUtc { get; set; }
		}

		private sealed class TradeSubject
		{
			public string Name { get; set; }

			public string DayText { get; set; }

			public DayRef Day { get; set; }
		}

		/// <summary>SM2 VS9: standing rows are effective-dated; members on the shift today (department-local) or joining it later.</summary>
		private static IEnumerable<string> StandingRosterIds(Shift shift, Department department, DateTime nowUtc) =>
			Resgrid.Model.Roster.StandingRoster.OnOrAfter(shift?.Personnel, Resgrid.Model.Roster.StandingRoster.LocalToday(department, nowUtc)).Select(x => x.UserId);

		private static async Task<List<string>> GroupMemberIdsAsync(ILifetimeScope scope, Shift shift)
		{
			var ids = new List<string>();
			var groupsService = scope.Resolve<IDepartmentGroupsService>();

			foreach (var groupId in (shift?.Groups ?? new List<ShiftGroup>()).Where(x => x != null && x.DepartmentGroupId > 0).Select(x => x.DepartmentGroupId).Distinct())
			{
				foreach (var member in await groupsService.GetAllMembersForGroupAsync(groupId) ?? new List<DepartmentGroupMember>())
				{
					if (member != null && !String.IsNullOrWhiteSpace(member.UserId))
						ids.Add(member.UserId);
				}
			}

			return ids;
		}

		/// <summary>Members with a sign-up (pending, approved, assigned or waitlisted; not denied, not a removal) on a day from today on.</summary>
		private static async Task<List<string>> UpcomingSignupUserIdsAsync(IShiftsService shiftsService, Shift shift, Department department, DateTime nowUtc)
		{
			if (shift.Signups == null)
				await shiftsService.PopulateShiftData(shift, false, false, false, true, false);

			var today = department != null ? nowUtc.TimeConverter(department).Date : nowUtc.Date;
			return (shift.Signups ?? new List<ShiftSignup>())
				.Where(x => x != null && !x.Denied && !x.IsRemoval() && x.ShiftDay.Date >= today && !String.IsNullOrWhiteSpace(x.UserId))
				.Select(x => x.UserId)
				.ToList();
		}

		/// <summary>The shift's next day from today on (the push opens it), or none.</summary>
		private static DayRef NextDayOf(Shift shift, Department department, DateTime nowUtc)
		{
			var today = department != null ? nowUtc.TimeConverter(department).Date : nowUtc.Date;
			var next = (shift?.Days ?? new List<ShiftDay>()).Where(x => x != null && x.ShiftDayId > 0 && x.Day.Date >= today).OrderBy(x => x.Day).FirstOrDefault();
			return new DayRef { ShiftId = shift?.ShiftId, ShiftDayId = next?.ShiftDayId };
		}

		/// <summary>The saved shift day of a signup and its start instant.</summary>
		private static async Task<DayRef> DayOfSignupAsync(IShiftsService shiftsService, int shiftSignupId, Shift shift, Department department)
		{
			var dayRef = new DayRef { ShiftId = shift?.ShiftId };
			if (shiftSignupId <= 0)
				return dayRef;

			var day = await shiftsService.GetShiftDayForSignupAsync(shiftSignupId);
			if (day == null)
				return dayRef;

			dayRef.ShiftDayId = day.ShiftDayId;
			if (department != null && (shift ?? day.Shift) != null)
				dayRef.StartsOnUtc = ShiftTimes.UtcWindow(day, shift ?? day.Shift, department).StartUtc;
			else if (day.StartsOnUtc.HasValue)
				dayRef.StartsOnUtc = DateTime.SpecifyKind(day.StartsOnUtc.Value, DateTimeKind.Utc);

			return dayRef;
		}

		/// <summary>The shift (or static shift) name and day a trade is for, or null when the trade or its day is gone.</summary>
		private static async Task<TradeSubject> DescribeTradeAsync(ILifetimeScope scope, ShiftSignupTrade trade, Department department)
		{
			if (trade == null)
				return null;

			if (trade.IsWorkshiftTrade())
			{
				var workshift = await scope.Resolve<IWorkShiftsService>().GetWorkshiftByIdAsync(trade.WorkshiftId);

				if (workshift == null || !trade.SourceDay.HasValue)
					return null;

				// Static shift days have no shift day id: the push has no "SH:" code.
				return new TradeSubject { Name = workshift.Name, DayText = trade.SourceDay.Value.ToShortDateString(), Day = new DayRef() };
			}

			if (trade.SourceShiftSignup?.Shift == null)
				return null;

			var day = trade.SourceShiftSignupId.HasValue
				? await DayOfSignupAsync(scope.Resolve<IShiftsService>(), trade.SourceShiftSignupId.Value, trade.SourceShiftSignup.Shift, department)
				: new DayRef { ShiftId = trade.SourceShiftSignup.ShiftId };

			return new TradeSubject { Name = trade.SourceShiftSignup.Shift.Name, DayText = trade.SourceShiftSignup.ShiftDay.ToShortDateString(), Day = day };
		}

		/// <summary>A cancelled trade is deleted, so its subject comes from the source signup or static shift day it was for.</summary>
		private static async Task<TradeSubject> DescribeCancelledTradeAsync(ILifetimeScope scope, ShiftQueueItem sqi, Department department)
		{
			if (!String.IsNullOrWhiteSpace(sqi.WorkshiftDayId))
			{
				var workShiftsService = scope.Resolve<IWorkShiftsService>();
				var day = await workShiftsService.GetWorkshiftDayByIdAsync(sqi.WorkshiftDayId);
				var workshift = day != null ? await workShiftsService.GetWorkshiftByIdAsync(day.WorkshiftId) : null;

				if (workshift == null)
					return null;

				// Static shift days are stored in UTC.
				var localDay = department != null ? day.Day.TimeConverter(department) : day.Day;

				return new TradeSubject { Name = workshift.Name, DayText = localDay.ToShortDateString(), Day = new DayRef() };
			}

			if (sqi.ShiftSignupId <= 0)
				return null;

			var shiftsService = scope.Resolve<IShiftsService>();
			var signup = await shiftsService.GetShiftSignupByIdAsync(sqi.ShiftSignupId);
			var shift = signup != null ? await shiftsService.GetShiftByIdAsync(signup.ShiftId) : null;

			if (shift == null)
				return null;

			return new TradeSubject
			{
				Name = shift.Name,
				DayText = signup.ShiftDay.ToShortDateString(),
				Day = await DayOfSignupAsync(shiftsService, signup.ShiftSignupId, shift, department)
			};
		}

		/// <summary>
		/// Who decides trades for a slot under the department's trade approver settings: department admins, the slot's group
		/// admins (and those above them) when group admins may decide, and members of the approver roles. (The shift notice policy's
		/// approver roles are added by the notification service.)
		/// </summary>
		private static async Task<List<string>> GetTradeApproverIdsAsync(ILifetimeScope scope, int departmentId, int? departmentGroupId)
		{
			var settings = await scope.Resolve<IDepartmentSettingsService>().GetShiftTradeApproverSettingsAsync(departmentId) ?? ShiftTradeApproverSettings.Default();
			var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			var admins = await scope.Resolve<IDepartmentsService>().GetAllAdminsForDepartmentAsync(departmentId);
			foreach (var admin in admins ?? new List<IdentityUser>())
				ids.Add(admin.Id);

			if (settings.GroupAdmins && departmentGroupId.HasValue)
			{
				var groupAdmins = await scope.Resolve<IDepartmentGroupsService>().GetAllAdminsForGroupAndAncestorsAsync(departmentGroupId.Value);
				foreach (var groupAdmin in groupAdmins ?? new List<DepartmentGroupMember>())
					ids.Add(groupAdmin.UserId);
			}

			if (settings.HasRoles)
			{
				var rolesService = scope.Resolve<IPersonnelRolesService>();

				foreach (var roleId in settings.RoleIds.Distinct())
				{
					foreach (var member in await rolesService.GetAllMembersOfRoleAsync(roleId) ?? new List<PersonnelRoleUser>())
						ids.Add(member.UserId);
				}
			}

			return ids.Where(x => !String.IsNullOrWhiteSpace(x)).ToList();
		}

		/// <summary>
		/// Who approves shift changes for a group: department admins plus the admins of the group and any group above it. (The shift notice
		/// policy's approver roles are added by the notification service.)
		/// </summary>
		private static async Task<List<string>> GetShiftSupervisorIdsAsync(ILifetimeScope scope, int departmentId, int? departmentGroupId)
		{
			var departmentsService = scope.Resolve<IDepartmentsService>();
			var departmentGroupsService = scope.Resolve<IDepartmentGroupsService>();

			var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			var admins = await departmentsService.GetAllAdminsForDepartmentAsync(departmentId);
			foreach (var admin in admins ?? new List<IdentityUser>())
				ids.Add(admin.Id);

			if (departmentGroupId.HasValue)
			{
				var groupAdmins = await departmentGroupsService.GetAllAdminsForGroupAndAncestorsAsync(departmentGroupId.Value);
				foreach (var groupAdmin in groupAdmins ?? new List<DepartmentGroupMember>())
					ids.Add(groupAdmin.UserId);
			}

			return ids.Where(x => !String.IsNullOrWhiteSpace(x)).ToList();
		}
	}
}
