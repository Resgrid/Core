using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ShiftCallbacks;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Identity;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Services
{
	public partial class VacancyService
	{
		/// <summary>Most departments whose offer log one pass verifies (the rest wait for the next pass).</summary>
		public const int VerifyDepartmentsPerPass = 25;

		/// <summary>Notice event code prefix: "VAC:{vacancyId}" (and "VACLOG:{departmentId}" for an offer log break).</summary>
		public const string NoticeEventCode = "VAC:";

		public async Task<int> RunAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var enabled = new Dictionary<int, bool>();
			async Task<bool> On(int departmentId)
			{
				if (!enabled.TryGetValue(departmentId, out var on))
					enabled[departmentId] = on = await IsEnabledAsync(departmentId);
				return on;
			}

			var changes = 0;
			changes += await StepAsync("stalled start", () => RecoverStalledStartsAsync(nowUtc, cancellationToken), cancellationToken);
			changes += await StepAsync("due wave", () => RunDueWavesAsync(nowUtc, On, cancellationToken), cancellationToken);
			changes += await StepAsync("offer timeout", () => RunOfferTimeoutsAsync(nowUtc, On, cancellationToken), cancellationToken);
			changes += await StepAsync("posting award", () => RunPostingAwardsAsync(nowUtc, On, cancellationToken), cancellationToken);
			changes += await StepAsync("campaign sweep", () => RunCampaignSweepAsync(nowUtc, On, cancellationToken), cancellationToken);
			changes += await StepAsync("vacancy sweep", () => RunVacancySweepAsync(nowUtc, On, cancellationToken), cancellationToken);
			// Automatic opens every 10 minutes, the weekly offer log verify offset by 5 (a few departments per pass).
			if (nowUtc.Minute % 10 == 0)
				changes += await StepAsync("automatic open", () => RunAutomaticOpensAsync(nowUtc, On, cancellationToken), cancellationToken);
			if (nowUtc.Minute % 10 == 5)
				changes += await StepAsync("offer log verify", () => RunChainVerifyAsync(nowUtc, cancellationToken), cancellationToken);

			// Workforce Pro SM6 Hiring Assistant (licensed departments only): escalation, auto-start, then the ranking lists' own pass.
			if (nowUtc.Minute % 5 == EscalationMinute)
				changes += await StepAsync("hiring escalation", () => RunEscalationsAsync(nowUtc, On, cancellationToken), cancellationToken);
			if (nowUtc.Minute % 10 == AutoStartMinute)
				changes += await StepAsync("hiring auto-start", () => RunAutoStartsAsync(nowUtc, On, cancellationToken), cancellationToken);
			changes += await StepAsync("ranking lists", () => _hiring.Value.RunAsync(nowUtc, cancellationToken), cancellationToken);
			return changes;
		}

		private static async Task<int> StepAsync(string name, Func<Task<int>> step, CancellationToken cancellationToken)
		{
			try
			{
				return await step();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Shifts callbacks: the {name} pass failed.");
				return 0;
			}
		}

		private static async Task<int> EachAsync<T>(IEnumerable<T> items, string what, Func<T, Task<int>> work, CancellationToken cancellationToken)
		{
			var changes = 0;
			foreach (var item in items ?? Enumerable.Empty<T>())
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					changes += await work(item);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					// One failing item never stops the rest.
					Logging.LogException(ex, $"Shifts callbacks: a {what} could not be processed.");
				}
			}
			return changes;
		}

		#region Waves, timeouts and campaign ends

		private async Task<int> RunDueWavesAsync(DateTime nowUtc, Func<int, Task<bool>> on, CancellationToken cancellationToken)
		{
			var due = await _campaignRows.GetDueAsync(nowUtc, cancellationToken) ?? new List<VacancyCampaign>();
			return await EachAsync(due.Where(c => c != null && c.IsRunning), "due wave", async campaign =>
			{
				if (!await on(campaign.DepartmentId))
					return 0;
				var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(campaign.DepartmentId, campaign.StaffingVacancyId);
				if (vacancy == null || !vacancy.IsOpen || vacancy.StartsOnUtc <= nowUtc)
					return 0; // the sweep ends it
				return await SendDueWaveAsync(campaign, vacancy, nowUtc, cancellationToken);
			}, cancellationToken);
		}

		private async Task<int> RunOfferTimeoutsAsync(DateTime nowUtc, Func<int, Task<bool>> on, CancellationToken cancellationToken)
		{
			var expired = await _offerRows.GetSentExpiredAsync(nowUtc, cancellationToken) ?? new List<VacancyOffer>();
			return await EachAsync(expired.Where(o => o != null), "offer timeout", async offer =>
			{
				if (!await on(offer.DepartmentId))
					return 0;
				// A ranked or posting offer's charge needs its campaign and vacancy: both are read before the offer leaves Sent, so a failed
				// read leaves the timeout (and its charge) to the next pass instead of committing NoAnswer with the charge lost.
				VacancyCampaign campaign = null;
				StaffingVacancy vacancy = null;
				if (offer.CallbackListId.HasValue)
				{
					campaign = await _campaignRows.GetByIdForDepartmentAsync(offer.DepartmentId, offer.VacancyCampaignId);
					vacancy = await _vacancyRows.GetByIdForDepartmentAsync(offer.DepartmentId, offer.StaffingVacancyId);
				}
				if (!await _offerRows.TryTransitionAsync(offer.DepartmentId, offer.VacancyOfferId, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.NoAnswer,
					    nowUtc, null, cancellationToken))
					return 0;
				offer.Status = (int)VacancyOfferStatuses.NoAnswer;
				await LogAsync(offer.DepartmentId, offer.StaffingVacancyId, VacancyOfferActions.NoAnswer, nowUtc, offer: offer, cancellationToken: cancellationToken);
				if (offer.CallbackListId.HasValue)
					await ChargeAsync(campaign, vacancy, offer, CallbackChargeKinds.NoAnswer, null, cancellationToken);
				return 1;
			}, cancellationToken);
		}

		/// <summary>
		/// Running campaigns: ended Expired at the vacancy start (or when the vacancy is no longer open), held offers sent once quiet hours end,
		/// and ended Exhausted (nothing queued or sent) or CapReached (the same, after the caps bounced offers).
		/// </summary>
		private async Task<int> RunCampaignSweepAsync(DateTime nowUtc, Func<int, Task<bool>> on, CancellationToken cancellationToken)
		{
			var running = await _campaignRows.GetRunningAsync(cancellationToken) ?? new List<VacancyCampaign>();
			return await EachAsync(running.Where(c => c != null && c.IsRunning), "campaign", async campaign =>
			{
				if (!await on(campaign.DepartmentId))
					return 0;
				var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(campaign.DepartmentId, campaign.StaffingVacancyId);
				if (vacancy == null || !vacancy.IsOpen)
				{
					var status = vacancy?.Status == (int)VacancyStatuses.Filled ? VacancyCampaignStatuses.Filled
						: vacancy?.Status == (int)VacancyStatuses.Expired ? VacancyCampaignStatuses.Expired : VacancyCampaignStatuses.Stopped;
					return await EndCampaignAsync(campaign, vacancy, status, null, null, nowUtc, cancellationToken) ? 1 : 0;
				}
				if (vacancy.StartsOnUtc <= nowUtc)
					return await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Expired, null, null, nowUtc, cancellationToken) ? 1 : 0;

				var changes = 0;
				var offers = await _offerRows.GetForCampaignAsync(campaign.DepartmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>();
				var held = offers.Where(o => o.Status == (int)VacancyOfferStatuses.Queued && o.Wave > 0 && o.Wave <= campaign.CurrentWave)
					.OrderBy(o => o.Wave).ThenBy(o => o.ListPosition).ToList();
				if (held.Count > 0)
				{
					changes += await SendOffersAsync(campaign, vacancy, held, nowUtc, cancellationToken);
					offers = await _offerRows.GetForCampaignAsync(campaign.DepartmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>();
				}
				if (offers.Any(o => o.Status == (int)VacancyOfferStatuses.Queued || o.Status == (int)VacancyOfferStatuses.Sent))
					return changes;
				// Workforce Pro SM6 posting: open until bidding closes; standing bids wait for the award pass.
				if (campaign.Mode == (int)VacancyCampaignModes.Posting &&
				    ((campaign.PostingClosesOnUtc.HasValue && campaign.PostingClosesOnUtc.Value > nowUtc) || offers.Any(o => o.Status == (int)VacancyOfferStatuses.Bid)))
					return changes;

				var end = await CapsBouncedAsync(campaign, offers, nowUtc) ? VacancyCampaignStatuses.CapReached : VacancyCampaignStatuses.Exhausted;
				var ended = await EndCampaignAsync(campaign, vacancy, end, null, null, nowUtc, cancellationToken);
				if (ended)
					await AfterExhaustedAsync(campaign, vacancy, nowUtc, cancellationToken);
				return changes + (ended ? 1 : 0);
			}, cancellationToken);
		}

		/// <summary>The campaign bounced offers and its SMS or voice allowance is used up: the caps, not the members, ran it out.</summary>
		private async Task<bool> CapsBouncedAsync(VacancyCampaign campaign, List<VacancyOffer> offers, DateTime nowUtc)
		{
			if (!offers.Any(o => o.Status == (int)VacancyOfferStatuses.Bounced))
				return false;
			var channels = (OutreachChannels)campaign.Channels;
			if (!channels.HasFlag(OutreachChannels.Sms) && !channels.HasFlag(OutreachChannels.Voice))
				return false;
			var budget = await GetBudgetAsync(campaign.DepartmentId, nowUtc);
			var policy = budget.Policy ?? new VacancyDeliveryPolicy();
			var smsLeft = VacancyCampaignRules.Least(VacancyCampaignRules.Remaining(campaign.SmsCap ?? policy.CampaignSmsCap, campaign.SmsSent), budget.MonthlySmsRemaining);
			var voiceLeft = VacancyCampaignRules.Least(VacancyCampaignRules.Remaining(campaign.VoiceCap ?? policy.CampaignVoiceCap, campaign.VoiceCalls),
				budget.MonthlyVoiceRemaining);
			return (channels.HasFlag(OutreachChannels.Sms) && smsLeft.HasValue && smsLeft.Value <= 0) ||
			       (channels.HasFlag(OutreachChannels.Voice) && voiceLeft.HasValue && voiceLeft.Value <= 0);
		}

		#endregion Waves, timeouts and campaign ends

		#region Expiry and the unfilled alert

		/// <summary>
		/// Open vacancies near their start: expired at the start (the running campaign ends Expired), and VacancyUnfilled raised once per
		/// vacancy at the policy's lead (<see cref="VacancyDeliveryPolicy.UnfilledAlertHours"/>; 0: at the start) with a notice to the
		/// department's admins and the seat group's admins.
		/// </summary>
		private async Task<int> RunVacancySweepAsync(DateTime nowUtc, Func<int, Task<bool>> on, CancellationToken cancellationToken)
		{
			var lead = TimeSpan.FromHours(14 * 24 + 1);
			var open = await _vacancyRows.GetOpenStartingBeforeAsync(nowUtc + lead, cancellationToken) ?? new List<StaffingVacancy>();
			var policies = new Dictionary<int, VacancyDeliveryPolicy>();
			return await EachAsync(open.Where(v => v != null && v.IsOpen).OrderBy(v => v.StartsOnUtc), "vacancy", async vacancy =>
			{
				if (!await on(vacancy.DepartmentId))
					return 0;
				if (!policies.TryGetValue(vacancy.DepartmentId, out var policy))
					policies[vacancy.DepartmentId] = policy = await GetDeliveryPolicyAsync(vacancy.DepartmentId);

				var changes = 0;
				if (vacancy.StartsOnUtc <= nowUtc)
				{
					changes += await ExpireAsync(vacancy, nowUtc, cancellationToken);
					if (vacancy.Status == (int)VacancyStatuses.Expired && !vacancy.UnfilledNotifiedOn.HasValue)
						changes += await NotifyUnfilledAsync(vacancy, nowUtc, cancellationToken);
					return changes;
				}
				if (!vacancy.UnfilledNotifiedOn.HasValue && policy.UnfilledAlertHours > 0 &&
				    vacancy.StartsOnUtc - nowUtc <= TimeSpan.FromHours(policy.UnfilledAlertHours))
					changes += await NotifyUnfilledAsync(vacancy, nowUtc, cancellationToken);
				return changes;
			}, cancellationToken);
		}

		private async Task<int> ExpireAsync(StaffingVacancy vacancy, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (vacancy.Status == (int)VacancyStatuses.Offering && vacancy.VacancyCampaignId.HasValue)
			{
				var campaign = await _campaignRows.GetByIdForDepartmentAsync(vacancy.DepartmentId, vacancy.VacancyCampaignId.Value);
				if (campaign != null && campaign.IsRunning)
					await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Expired, null, null, nowUtc, cancellationToken);
			}
			foreach (var from in new[] { VacancyStatuses.Open, VacancyStatuses.Offering })
				if (await _vacancyRows.TryTransitionAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId, (int)from, (int)VacancyStatuses.Expired, null, null, null,
					    nowUtc, cancellationToken))
				{
					vacancy.Status = (int)VacancyStatuses.Expired;
					await LogAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.VacancyExpired, nowUtc, cancellationToken: cancellationToken);
					return 1;
				}
			return 0;
		}

		private async Task<int> NotifyUnfilledAsync(StaffingVacancy vacancy, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (!await _vacancyRows.TryMarkUnfilledNotifiedAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId, nowUtc, cancellationToken))
				return 0;
			vacancy.UnfilledNotifiedOn = nowUtc;
			Publish(vacancy, VacancyWorkflowChanges.VacancyUnfilled, null, null, nowUtc);

			var recipients = await AdminsAsync(vacancy.DepartmentId, await SeatGroupsAsync(vacancy));
			var names = await NamesAsync(vacancy);
			var label = Label(names);
			await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, vacancy.DepartmentId, recipients,
				(culture, department) => new ContentNoticeDelivery.Notice(
					ShiftCallbacksText.Get("Notice.Unfilled.Title", culture),
					ShiftCallbacksText.Format("Notice.Unfilled.Message", culture, string.IsNullOrWhiteSpace(label) ? ShiftCallbacksText.Get("Notice.Seat", culture) : label,
						LocalTime(vacancy.StartsOnUtc, department, culture), LocalTime(vacancy.EndsOnUtc, department, culture))),
				NoticeEventCode + Id(vacancy.StaffingVacancyId), "Shifts callbacks: an unfilled vacancy notice could not be sent.", cancellationToken);
			return 1;
		}

		/// <summary>The department's active admins and the admins of the given groups.</summary>
		private async Task<List<string>> AdminsAsync(int departmentId, IEnumerable<int> groupIds)
		{
			var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var admin in await _departments.GetActiveAdminsForDepartmentAsync(departmentId) ?? new List<IdentityUser>())
				if (admin != null && !string.IsNullOrWhiteSpace(admin.Id))
					ids.Add(admin.Id);
			var groups = new HashSet<int>(groupIds ?? Enumerable.Empty<int>());
			if (groups.Count > 0)
				foreach (var member in await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId) ?? new List<DepartmentGroupMember>())
					if (member != null && member.IsAdmin == true && groups.Contains(member.DepartmentGroupId) && !string.IsNullOrWhiteSpace(member.UserId))
						ids.Add(member.UserId);
			return ids.ToList();
		}

		private static string LocalTime(DateTime utc, Department department, CultureInfo culture)
		{
			var value = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
			var local = department == null ? value : value.TimeConverter(department);
			return local.ToString("g", culture ?? ShiftCallbacksText.English);
		}

		#endregion Expiry and the unfilled alert

		#region Automatic opens

		private async Task<int> RunAutomaticOpensAsync(DateTime nowUtc, Func<int, Task<bool>> on, CancellationToken cancellationToken)
		{
			var departments = await _alerts.GetDepartmentIdsWithShiftDaysAsync(nowUtc.Date.AddDays(-1), nowUtc.Date.AddDays(15), cancellationToken) ?? new List<int>();
			return await EachAsync(departments.Distinct(), "department's automatic vacancies", async departmentId =>
			{
				if (!await on(departmentId))
					return 0;
				var policy = await GetDeliveryPolicyAsync(departmentId);
				var changes = 0;
				changes += await StepAsync("time-off vacancy", () => SyncTimeOffAsync(departmentId, policy, nowUtc, cancellationToken), cancellationToken);
				changes += await StepAsync("analyzer vacancy", () => SyncAnalyzerAsync(departmentId, policy, nowUtc, cancellationToken), cancellationToken);
				return changes;
			}, cancellationToken);
		}

		/// <summary>
		/// Approved time off over seats the member holds in the next 14 days opens one vacancy per seat (Cause Absence); a vacancy whose request
		/// is no longer approved (or no longer covers its window) is cancelled.
		/// </summary>
		public async Task<int> SyncTimeOffAsync(int departmentId, VacancyDeliveryPolicy policy, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var changes = 0;
			// Cancel first: a withdrawn or shortened request frees its seats.
			foreach (var vacancy in await _vacancyRows.GetOpenBySourceAsync(departmentId, (int)VacancySources.TimeOff) ?? new List<StaffingVacancy>())
			{
				if (vacancy == null || !vacancy.IsOpen || !int.TryParse(vacancy.SourceId, NumberStyles.None, CultureInfo.InvariantCulture, out var requestId))
					continue;
				var request = await _timeOff.GetForDepartmentAsync(departmentId, requestId);
				VacancyReasonCodes? reason = null;
				if (request == null || request.State != (int)TimeOffRequestStates.Approved)
					reason = VacancyReasonCodes.MemberReturned;
				else if (request.EndsOnUtc <= vacancy.StartsOnUtc || request.StartsOnUtc >= vacancy.EndsOnUtc)
					reason = VacancyReasonCodes.NoLongerNeeded;
				if (reason.HasValue && await CancelOneAsync(vacancy, reason.Value, null, nowUtc, cancellationToken))
					changes++;
			}

			if (policy == null || !policy.OpenFromTimeOff)
				return changes;
			var to = nowUtc + VacancyCampaignRules.TimeOffLookAhead;
			var requests = (await _timeOff.GetOverlappingAsync(departmentId, nowUtc, to, new[] { (int)TimeOffRequestStates.Approved }) ?? new List<TimeOffRequest>())
				.Where(r => r != null && r.State == (int)TimeOffRequestStates.Approved && !string.IsNullOrWhiteSpace(r.UserId)).ToList();
			if (requests.Count == 0)
				return changes;

			var window = await _roster.Value.ResolveAsync(departmentId, nowUtc, to, new RosterResolveOptions { NowUtc = nowUtc }, cancellationToken);
			var segments = (window?.Segments ?? new List<RosterSegment>())
				.Where(s => s != null && s.ShiftDayId.HasValue && s.IsShiftDaySource && s.State == RosterSegmentStates.Confirmed).ToList();
			foreach (var request in requests)
			{
				var held = segments.Where(s => Same(s.UserId, request.UserId) && s.Overlaps(request.StartsOnUtc, request.EndsOnUtc))
					.GroupBy(s => (s.ShiftDayId.Value, s.GroupId, s.PositionId)).Select(g => g.First());
				foreach (var segment in held)
				{
					var starts = segment.StartsOnUtc > request.StartsOnUtc ? segment.StartsOnUtc : request.StartsOnUtc;
					var ends = segment.EndsOnUtc < request.EndsOnUtc ? segment.EndsOnUtc : request.EndsOnUtc;
					if (ends <= starts || starts <= nowUtc)
						continue;
					var key = VacancyCampaignRules.TimeOffKey(request.TimeOffRequestId, segment.ShiftDayId.Value, segment.GroupId, segment.PositionId);
					var existed = await _vacancyRows.GetByDedupeKeyAsync(departmentId, key);
					if (existed != null)
						continue;
					var opened = await OpenAutomaticAsync(new AutomaticVacancyRequest
					{
						DepartmentId = departmentId,
						Source = VacancySources.TimeOff,
						Cause = VacancyCauses.Absence,
						SourceId = Id(request.TimeOffRequestId),
						DedupeKey = key,
						ShiftId = segment.ShiftId,
						ShiftDayId = segment.ShiftDayId,
						ShiftPositionId = segment.PositionId,
						RoleId = segment.RoleId,
						DepartmentGroupId = segment.GroupId,
						StartsOnUtc = starts,
						EndsOnUtc = ends,
						ReplacesUserId = request.UserId
					}, cancellationToken);
					if (opened != null)
						changes++;
				}
			}
			return changes;
		}

		/// <summary>
		/// Open coverage alerts in the next 7 days open vacancies (Cause Understaffed) for the shortfall not already being worked (open
		/// vacancies of the alert or of another source on the same seat, recent fills); an alert no longer open cancels its open vacancies.
		/// </summary>
		public async Task<int> SyncAnalyzerAsync(int departmentId, VacancyDeliveryPolicy policy, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			if (!await _coverage.Value.IsEnabledAsync(departmentId))
				return 0;
			var alerts = (await _coverage.Value.GetOpenAlertsAsync(departmentId, VacancyCampaignRules.AnalyzerDaysAhead) ?? new List<ShiftCoverageAlert>())
				.Where(a => a != null && a.DepartmentId == departmentId && !a.ResolvedOn.HasValue).ToList();
			var openIds = new HashSet<string>(alerts.Select(a => Id(a.ShiftCoverageAlertId)));

			var changes = 0;
			foreach (var vacancy in await _vacancyRows.GetOpenBySourceAsync(departmentId, (int)VacancySources.Analyzer) ?? new List<StaffingVacancy>())
				if (vacancy != null && vacancy.IsOpen && vacancy.StartsOnUtc > nowUtc && !openIds.Contains(vacancy.SourceId ?? string.Empty) &&
				    await CancelOneAsync(vacancy, VacancyReasonCodes.CoveredAnotherWay, null, nowUtc, cancellationToken))
					changes++;

			if (policy == null || !policy.OpenFromAnalyzer)
				return changes;
			var pending = alerts.Where(a => a.Shortfall > 0 && a.StartsOnUtc > nowUtc).ToList();
			if (pending.Count == 0)
				return changes;
			var sameDays = await _vacancyRows.GetForShiftDaysAsync(departmentId, pending.Select(a => a.ShiftDayId).Distinct()) ?? new List<StaffingVacancy>();
			foreach (var alert in pending)
			{
				var mine = await _vacancyRows.GetBySourceAsync(departmentId, (int)VacancySources.Analyzer, Id(alert.ShiftCoverageAlertId)) ?? new List<StaffingVacancy>();
				// Another source's vacancy counts while it is open, and once filled until the analyzer has looked again: the alert's shortfall
				// is as of LastSeenOn and still includes that seat.
				var others = sameDays.Count(v => v.Source != (int)VacancySources.Analyzer && v.ShiftDayId == alert.ShiftDayId && SameSeat(v, alert) &&
					(v.IsOpen || (v.Status == (int)VacancyStatuses.Filled && v.FilledOn > alert.LastSeenOn)));
				var need = VacancyCampaignRules.AnalyzerNeed(alert.Shortfall, alert.LastSeenOn, mine) - others;
				var index = mine.Select(v => VacancyCampaignRules.AnalyzerKeyIndex(v.DedupeKey)).DefaultIfEmpty(0).Max();
				for (var i = 0; i < need; i++)
				{
					var opened = await OpenAutomaticAsync(new AutomaticVacancyRequest
					{
						DepartmentId = departmentId,
						Source = VacancySources.Analyzer,
						Cause = VacancyCauses.Understaffed,
						SourceId = Id(alert.ShiftCoverageAlertId),
						DedupeKey = VacancyCampaignRules.AnalyzerKey(alert.ShiftCoverageAlertId, index + i + 1),
						ShiftId = alert.ShiftId,
						ShiftDayId = alert.ShiftDayId,
						ShiftPositionId = alert.ShiftPositionId,
						RoleId = alert.RoleId,
						DepartmentGroupId = alert.DepartmentGroupId,
						StartsOnUtc = alert.StartsOnUtc,
						EndsOnUtc = alert.EndsOnUtc
					}, cancellationToken);
					if (opened != null)
						changes++;
				}
			}
			return changes;
		}

		private static bool SameSeat(StaffingVacancy vacancy, ShiftCoverageAlert alert)
		{
			if (alert.ShiftPositionId.HasValue)
				return vacancy.ShiftPositionId == alert.ShiftPositionId;
			return vacancy.DepartmentGroupId == alert.DepartmentGroupId && (!alert.RoleId.HasValue || !vacancy.RoleId.HasValue || vacancy.RoleId == alert.RoleId);
		}

		#endregion Automatic opens

		#region Offer log verify

		private async Task<int> RunChainVerifyAsync(DateTime nowUtc, CancellationToken cancellationToken)
		{
			var departments = await _log.GetDepartmentIdsAsync(cancellationToken) ?? new List<int>();
			var verified = 0;
			foreach (var departmentId in departments.Distinct().OrderBy(d => d))
			{
				if (verified >= VerifyDepartmentsPerPass)
					break;
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					var checkpoint = await _checkpoints.GetAsync(departmentId);
					if (checkpoint != null && checkpoint.VerifiedOn > nowUtc - VacancyCampaignRules.VerifyEvery)
						continue;
					verified++;
					await VerifyDepartmentChainAsync(departmentId, nowUtc, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Shifts callbacks: the offer log of department {departmentId} could not be verified.");
				}
			}
			return verified;
		}

		/// <summary>
		/// Reads the department's whole offer log 1000 rows at a time and checks every link and hash against the checkpoint (a chain shorter
		/// than the checkpoint, or another hash at its sequence, is a break). Intact: the checkpoint moves to the tail. Broken: the checkpoint
		/// keeps its last good mark, IsBroken is set and the admins get one notice (not again while it stays broken).
		/// </summary>
		public async Task<VacancyChainStatus> VerifyDepartmentChainAsync(int departmentId, DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var checkpoint = await _checkpoints.GetAsync(departmentId);
			var verdict = VacancyCampaignRules.StartVerify();
			long after = 0;
			while (true)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var page = await _log.ReadAsync(departmentId, after, VacancyCampaignRules.VerifyPageSize, cancellationToken) ?? new List<VacancyOfferEvent>();
				if (page.Count == 0 || !VacancyCampaignRules.VerifyPage(departmentId, page, checkpoint, verdict))
					break;
				after = page[page.Count - 1].Sequence;
				if (page.Count < VacancyCampaignRules.VerifyPageSize)
					break;
			}
			VacancyCampaignRules.FinishVerify(verdict, checkpoint);

			var wasBroken = checkpoint?.IsBroken == true;
			var next = verdict.IsBroken
				? new VacancyOfferChainCheckpoint
				{
					DepartmentId = departmentId,
					Sequence = checkpoint?.Sequence ?? 0,
					Hash = checkpoint?.Hash ?? VacancyOfferChain.Genesis,
					VerifiedOn = nowUtc,
					IsBroken = true
				}
				: new VacancyOfferChainCheckpoint
				{
					DepartmentId = departmentId,
					Sequence = verdict.TailSequence,
					Hash = verdict.TailHash,
					VerifiedOn = nowUtc,
					IsBroken = false
				};
			await _checkpoints.UpsertAsync(next, cancellationToken);

			if (verdict.IsBroken && !wasBroken)
			{
				Logging.LogError($"Shifts callbacks: the offer log of department {departmentId} failed verification at sequence {verdict.BrokenAtSequence}.");
				var at = verdict.BrokenAtSequence ?? 0;
				await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, departmentId, await AdminsAsync(departmentId, null),
					(culture, department) => new ContentNoticeDelivery.Notice(
						ShiftCallbacksText.Get("Notice.ChainBroken.Title", culture),
						ShiftCallbacksText.Format("Notice.ChainBroken.Message", culture, at)),
					"VACLOG:" + Id(departmentId), "Shifts callbacks: an offer log break notice could not be sent.", cancellationToken);
			}
			return ChainStatus(departmentId, next, verdict);
		}

		#endregion Offer log verify
	}
}
