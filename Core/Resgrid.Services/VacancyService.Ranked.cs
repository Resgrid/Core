using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Localization.Areas.User.ShiftCallbacks;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Hiring;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Services
{
	// Workforce Pro SM6 Hiring Assistant on top of SM5 campaigns (shifts plan §4.11): ranked campaigns (list order, waves by list and tier,
	// the fallback chain), overtime postings (members bid, list order awards), multi-vacancy batches (one message, the member picks a seat),
	// forced hire (mandatory overtime and holdover), escalation and auto-start. Every offer, skip, bypass and outcome is charged on the list's
	// ledger with its reason; every start and forced hire seals a snapshot of the ranking it used. Licensed only (D32: first-come stays free).
	public partial class VacancyService
	{
		/// <summary>Most vacancies one batch offers together.</summary>
		public const int MaxBatchVacancies = 10;

		/// <summary>A ranked campaign offers one member at a time unless the start form asks for more.</summary>
		public const int RankedWaveSize = 1;

		/// <summary>The minute of each ten auto-start runs on (after the automatic opens on minute 0).</summary>
		public const int AutoStartMinute = 1;

		/// <summary>The minute of each five the escalation pass runs on.</summary>
		public const int EscalationMinute = 3;

		/// <summary>A ranked or posting start still <see cref="VacancyCampaignStatuses.Starting"/> this long after it began never finished: the worker stops it.</summary>
		public const int StalledStartMinutes = 10;

		private static readonly int[] OpenOfferStatuses = { (int)VacancyOfferStatuses.Queued, (int)VacancyOfferStatuses.Sent, (int)VacancyOfferStatuses.Bid };

		private sealed class RankedPick
		{
			public int ChainIndex;
			public int CallbackListId;
			public int ListRank;
			public int Tier;
		}

		private sealed class RankedSeat
		{
			public StaffingVacancy Vacancy;
			public List<CampaignCandidate> Ordered = new List<CampaignCandidate>();
			public Dictionary<string, RankedPick> Picks = new Dictionary<string, RankedPick>(StringComparer.OrdinalIgnoreCase);
		}

		private sealed class RankedPlan
		{
			public CallbackList List;
			public CallbackListPolicy Policy;
			public int Mode;
			public int FillKind;
			public List<CallbackList> Chain = new List<CallbackList>();
			public List<CallbackRanking> Rankings = new List<CallbackRanking>();
			public List<RankedSeat> Seats = new List<RankedSeat>();
			public CampaignSettings Settings;
			public OutreachBudget Budget;
			public DateTime? PostingClosesOnUtc;
		}

		#region Ranked and posting campaigns

		public async Task<HiringOutcome<RankedCampaignPreview>> PreviewRankedCampaignAsync(RankedCampaignRequest request, string userId,
			CancellationToken cancellationToken = default)
		{
			var now = DateTime.UtcNow;
			var (error, vacancyError, vacancies) = await RankedVacanciesAsync(request, userId, now);
			if (error != HiringErrors.None)
				return error == HiringErrors.Vacancy ? HiringOutcome<RankedCampaignPreview>.FromVacancy(vacancyError) : HiringOutcome<RankedCampaignPreview>.Fail(error);
			var (planError, plan) = await PlanAsync(request, vacancies, userId, now, cancellationToken, preview: true);
			if (planError != HiringErrors.None)
				return planError == HiringErrors.Vacancy
					? HiringOutcome<RankedCampaignPreview>.FromVacancy(VacancyErrors.RosterUnavailable)
					: HiringOutcome<RankedCampaignPreview>.Fail(planError);

			// Each seat keeps its own members; the start goes ahead when any seat has one (StartPlanAsync starts every seat that has), so an
			// empty first seat never hides a viable later one. The summary shows the first seat with a member to offer.
			var seats = plan.Seats.Select(s => new RankedSeatPreview
			{
				StaffingVacancyId = s.Vacancy.StaffingVacancyId,
				Candidates = s.Ordered.Where(c => !c.IsSkipped).ToList(),
				Skipped = s.Ordered.Where(c => c.IsSkipped).ToList()
			}).ToList();
			var seat = plan.Seats.FirstOrDefault(s => s.Ordered.Any(c => !c.IsSkipped)) ?? plan.Seats[0];
			var delivery = BuildPreview(seat.Vacancy, plan.Settings, plan.Budget, seat.Ordered, now);
			return HiringOutcome<RankedCampaignPreview>.Ok(new RankedCampaignPreview
			{
				List = plan.List,
				Mode = plan.Mode,
				Chain = plan.Chain,
				Candidates = seat.Ordered.Where(c => !c.IsSkipped).ToList(),
				Skipped = seat.Ordered.Where(c => c.IsSkipped).ToList(),
				PostingClosesOnUtc = plan.PostingClosesOnUtc,
				Delivery = delivery,
				CanStart = seats.Any(s => s.Candidates.Count > 0),
				Seats = seats
			});
		}

		public async Task<HiringOutcome<List<VacancyCampaign>>> StartRankedCampaignAsync(RankedCampaignRequest request, VacancyActor actor,
			CancellationToken cancellationToken = default)
		{
			var now = DateTime.UtcNow;
			var (error, vacancyError, vacancies) = await RankedVacanciesAsync(request, actor?.UserId, now);
			if (error != HiringErrors.None)
				return error == HiringErrors.Vacancy ? HiringOutcome<List<VacancyCampaign>>.FromVacancy(vacancyError) : HiringOutcome<List<VacancyCampaign>>.Fail(error);
			var (planError, plan) = await PlanAsync(request, vacancies, actor?.UserId, now, cancellationToken);
			if (planError != HiringErrors.None)
				return planError == HiringErrors.Vacancy
					? HiringOutcome<List<VacancyCampaign>>.FromVacancy(VacancyErrors.RosterUnavailable)
					: HiringOutcome<List<VacancyCampaign>>.Fail(planError);
			return await StartPlanAsync(plan, actor, now, cancellationToken);
		}

		/// <summary>The vacancies of a ranked start, each managed by the actor and startable; the actor holds a seat on a licensed department.</summary>
		private async Task<(HiringErrors Error, VacancyErrors VacancyError, List<StaffingVacancy> Vacancies)> RankedVacanciesAsync(RankedCampaignRequest request,
			string userId, DateTime nowUtc)
		{
			var vacancies = new List<StaffingVacancy>();
			if (request == null)
				return (HiringErrors.NotFound, VacancyErrors.None, vacancies);
			if (request.FillKind != (int)CallbackFillKinds.Voluntary && request.FillKind != (int)CallbackFillKinds.Mandatory)
				return (HiringErrors.InvalidPolicy, VacancyErrors.None, vacancies);
			if (request.Mode.HasValue && request.Mode.Value != (int)VacancyCampaignModes.Ranked && request.Mode.Value != (int)VacancyCampaignModes.Posting)
				return (HiringErrors.InvalidPolicy, VacancyErrors.None, vacancies);
			var ids = (request.StaffingVacancyIds ?? new List<int>()).Where(i => i > 0).Distinct().ToList();
			if (ids.Count == 0 || ids.Count > MaxBatchVacancies)
				return (HiringErrors.Vacancy, VacancyErrors.NotFound, vacancies);

			var hiring = await _hiring.Value.GetAccessAsync(request.DepartmentId, userId);
			if (!hiring.Offered)
				return (HiringErrors.Unavailable, VacancyErrors.None, vacancies);
			if (!hiring.Licensed)
				return (HiringErrors.WorkforceProRequired, VacancyErrors.None, vacancies);
			if (!hiring.HoldsSeat)
				return (HiringErrors.SeatRequired, VacancyErrors.None, vacancies);

			foreach (var id in ids)
			{
				var (error, _, vacancy) = await ManagedVacancyAsync(request.DepartmentId, id, userId);
				if (error != VacancyErrors.None)
					return (HiringErrors.Vacancy, error, vacancies);
				var refusal = CanStart(vacancy, nowUtc);
				if (refusal != VacancyErrors.None)
					return (HiringErrors.Vacancy, refusal, vacancies);
				vacancies.Add(vacancy);
			}
			return (HiringErrors.None, VacancyErrors.None, vacancies);
		}

		/// <summary>
		/// The plan of a ranked or posting start: the list (asked for, else the first matching; either way it must match every seat of a batch,
		/// else ListMismatch), its fallback chain ranked for the first vacancy,
		/// and for every vacancy the list members in chain order with SM5's checks (skips keep their reason; exempt members are skipped Exempt).
		/// Ranked waves follow the list (one member per wave by default) and start again at each new list or tier; a posting offers everyone at once.
		/// The chain's oncoming-shift step takes only a list that supports the request's fill kind. <paramref name="preview"/>: the rankings write
		/// nothing (the membership sync a start would append is folded in memory).
		/// </summary>
		private async Task<(HiringErrors Error, RankedPlan Plan)> PlanAsync(RankedCampaignRequest request, List<StaffingVacancy> vacancies, string actorUserId,
			DateTime nowUtc, CancellationToken cancellationToken, bool preview = false)
		{
			var primary = vacancies[0];
			var fillKind = (CallbackFillKinds)request.FillKind;
			var matches = (await _hiring.Value.MatchListsAsync(primary, fillKind) ?? new List<CallbackList>()).Where(l => l != null).ToList();
			var primaryMatched = matches.Count > 0;
			// A batch takes only a list that covers every seat (a list scoped to one shift never ranks another shift's seat), in the first seat's order.
			for (var index = 1; index < vacancies.Count && matches.Count > 0; index++)
			{
				var covers = new HashSet<int>((await _hiring.Value.MatchListsAsync(vacancies[index], fillKind) ?? new List<CallbackList>())
					.Where(l => l != null).Select(l => l.CallbackListId));
				matches = matches.Where(l => covers.Contains(l.CallbackListId)).ToList();
			}
			var list = request.CallbackListId.HasValue ? matches.FirstOrDefault(l => l.CallbackListId == request.CallbackListId.Value) : matches.FirstOrDefault();
			if (list == null)
				return (request.CallbackListId.HasValue || primaryMatched ? HiringErrors.ListMismatch : HiringErrors.NotFound, null);

			var plan = new RankedPlan { List = list, Policy = CallbackListPolicy.FromJson(list.Policy), FillKind = request.FillKind };
			plan.Mode = request.Mode ?? plan.Policy.CampaignMode;
			if (plan.Mode != (int)VacancyCampaignModes.Ranked && plan.Mode != (int)VacancyCampaignModes.Posting)
				plan.Mode = (int)VacancyCampaignModes.Ranked;
			var (chain, _) = await _hiring.Value.ResolveChainAsync(list, primary, fillKind);
			plan.Chain = chain ?? new List<CallbackList> { list };
			foreach (var link in plan.Chain)
			{
				var ranking = await _hiring.Value.RankForVacancyAsync(primary.DepartmentId, link.CallbackListId, primary, actorUserId, cancellationToken, preview);
				if (ranking != null)
					plan.Rankings.Add(ranking);
			}
			if (plan.Rankings.Count == 0)
				return (HiringErrors.NotFound, null);

			plan.Budget = await GetBudgetAsync(primary.DepartmentId, nowUtc);
			plan.Settings = SettingsFor(request.Options, plan.Budget.Policy);
			if (plan.Mode == (int)VacancyCampaignModes.Posting)
			{
				var minutes = Math.Min(CallbackListPolicyRules.MaxPostingMinutes,
					Math.Max(CallbackListPolicyRules.MinPostingMinutes, request.PostingMinutes ?? plan.Policy.PostingMinutes));
				var closes = nowUtc.AddMinutes(minutes);
				var firstStart = vacancies.Min(v => v.StartsOnUtc);
				if (firstStart < closes)
					closes = firstStart;
				plan.PostingClosesOnUtc = closes;
				plan.Settings.WaveSize = 0;
				plan.Settings.OfferMinutes = Math.Max(1, (int)Math.Ceiling((closes - nowUtc).TotalMinutes));
			}
			else if (!(request.Options?.WaveSize).HasValue)
				plan.Settings.WaveSize = RankedWaveSize;

			foreach (var vacancy in vacancies)
			{
				List<CampaignCandidate> evaluated;
				try
				{
					evaluated = await EvaluateCandidatesAsync(vacancy, plan.Settings.Channels, 0, nowUtc, cancellationToken);
				}
				catch (RosterUnavailableException)
				{
					return (HiringErrors.Vacancy, null);
				}
				plan.Seats.Add(Seat(plan, vacancy, evaluated));
			}
			return (HiringErrors.None, plan);
		}

		/// <summary>One vacancy's ordered list members (chain order, a member counted on their first list only) with waves and offer order.</summary>
		private static RankedSeat Seat(RankedPlan plan, StaffingVacancy vacancy, List<CampaignCandidate> evaluated)
		{
			var seat = new RankedSeat { Vacancy = vacancy };
			var byUser = new Dictionary<string, CampaignCandidate>(StringComparer.OrdinalIgnoreCase);
			foreach (var candidate in evaluated ?? new List<CampaignCandidate>())
				if (candidate != null && !string.IsNullOrWhiteSpace(candidate.UserId) && !byUser.ContainsKey(candidate.UserId))
					byUser[candidate.UserId] = candidate;

			for (var index = 0; index < plan.Rankings.Count; index++)
			{
				var ranking = plan.Rankings[index];
				foreach (var entry in ranking.Entries.OrderBy(e => e.Position))
				{
					if (seat.Picks.ContainsKey(entry.UserId))
						continue;
					var candidate = byUser.TryGetValue(entry.UserId, out var found)
						? found
						// Not a candidate at all (hidden, or no longer an active member): passed over as excluded, with the reason recorded.
						: new CampaignCandidate { UserId = entry.UserId, Name = entry.Name ?? entry.UserId, SkipReason = VacancySkipReasons.Excluded };
					if (!candidate.IsSkipped && ranking.Exempt.Contains(entry.UserId))
						candidate.SkipReason = VacancySkipReasons.Exempt;
					candidate.CallbackListId = ranking.List.CallbackListId;
					candidate.ListRank = entry.Position;
					seat.Ordered.Add(candidate);
					seat.Picks[entry.UserId] = new RankedPick
					{
						ChainIndex = index,
						CallbackListId = ranking.List.CallbackListId,
						ListRank = entry.Position,
						Tier = ranking.Policy?.UseTiers == true ? entry.Tier : 0
					};
				}
			}

			int position = 0, wave = 0, inWave = 0;
			(int, int)? last = null;
			foreach (var candidate in seat.Ordered)
			{
				if (candidate.IsSkipped)
				{
					candidate.ListPosition = 0;
					candidate.Wave = 0;
					continue;
				}
				var pick = seat.Picks[candidate.UserId];
				var key = (pick.ChainIndex, pick.Tier);
				if (plan.Mode == (int)VacancyCampaignModes.Posting)
					wave = 1;
				else if (wave == 0 || last != key || (plan.Settings.WaveSize > 0 && inWave >= plan.Settings.WaveSize))
				{
					wave++;
					inWave = 0;
				}
				inWave++;
				last = key;
				candidate.Wave = wave;
				candidate.ListPosition = ++position;
			}
			return seat;
		}

		/// <summary>
		/// Starts the plan: one campaign per vacancy (sharing a batch key when several), a sealed snapshot of every chain list per campaign, the
		/// offers (queued or skipped with their list and place), the skips charged on the ledger, and wave 1 sent.
		/// </summary>
		private async Task<HiringOutcome<List<VacancyCampaign>>> StartPlanAsync(RankedPlan plan, VacancyActor actor, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			if (plan.Seats.All(s => s.Ordered.All(c => c.IsSkipped)))
				return HiringOutcome<List<VacancyCampaign>>.FromVacancy(VacancyErrors.NoCandidates);
			var batchKey = plan.Seats.Count(s => s.Ordered.Any(c => !c.IsSkipped)) > 1 ? Guid.NewGuid().ToString("N") : null;
			var started = new List<(VacancyCampaign Campaign, StaffingVacancy Vacancy)>();

			foreach (var seat in plan.Seats)
			{
				var vacancy = seat.Vacancy;
				var departmentId = vacancy.DepartmentId;
				var offered = seat.Ordered.Where(c => !c.IsSkipped).ToList();
				if (offered.Count == 0)
					continue;

				var estimate = VacancyCampaignRules.Estimate(offered);
				var campaign = await _campaignRows.InsertAsync(new VacancyCampaign
				{
					DepartmentId = departmentId,
					StaffingVacancyId = vacancy.StaffingVacancyId,
					Mode = plan.Mode,
					// Starting: the worker's wave, sweep and award passes read Running only, so none of them sees the campaign before its
					// snapshots and offers are written; TryActivateAsync makes it Running (and due) after that.
					Status = (int)VacancyCampaignStatuses.Starting,
					Channels = plan.Settings.Channels,
					WaveSize = plan.Settings.WaveSize,
					WaveMinutes = plan.Settings.WaveMinutes,
					OfferMinutes = plan.Settings.OfferMinutes,
					CurrentWave = 0,
					NextWaveOnUtc = null,
					RespectQuietHours = plan.Settings.RespectQuietHours,
					SmsCap = plan.Settings.SmsCap,
					VoiceCap = plan.Settings.VoiceCap,
					EstimatedSms = estimate.Sms,
					EstimatedVoice = estimate.Voice,
					StartedOn = nowUtc,
					StartedByUserId = actor?.UserId,
					CallbackListId = plan.List.CallbackListId,
					BatchKey = batchKey,
					FillKind = plan.FillKind,
					PostingClosesOnUtc = plan.PostingClosesOnUtc
				}, cancellationToken, true);

				if (!await _vacancyRows.TryTransitionAsync(departmentId, vacancy.StaffingVacancyId, (int)VacancyStatuses.Open, (int)VacancyStatuses.Offering,
					    campaign.VacancyCampaignId, null, actor?.UserId, nowUtc, cancellationToken))
				{
					await _campaignRows.TryAbandonStartAsync(departmentId, campaign.VacancyCampaignId, actor?.UserId, null, nowUtc, CancellationToken.None);
					continue;
				}
				vacancy.Status = (int)VacancyStatuses.Offering;
				vacancy.VacancyCampaignId = campaign.VacancyCampaignId;

				var offers = new List<VacancyOffer>();
				try
				{
					// The evidence first: each chain list's ranking as used, sealed.
					var snapshots = new Dictionary<int, int?>();
					foreach (var ranking in plan.Rankings)
					{
						var snapshot = await _hiring.Value.SnapshotAsync(ranking, CallbackSnapshotPurposes.CampaignStart, vacancy.StaffingVacancyId,
							campaign.VacancyCampaignId, actor?.UserId, cancellationToken);
						snapshots[ranking.List.CallbackListId] = snapshot?.CallbackListSnapshotId;
					}

					foreach (var candidate in seat.Ordered)
					{
						var pick = seat.Picks[candidate.UserId];
						offers.Add(await _offerRows.InsertAsync(new VacancyOffer
						{
							DepartmentId = departmentId,
							VacancyCampaignId = campaign.VacancyCampaignId,
							StaffingVacancyId = vacancy.StaffingVacancyId,
							UserId = candidate.UserId,
							Wave = candidate.Wave,
							ListPosition = candidate.ListPosition,
							Status = (int)(candidate.IsSkipped ? VacancyOfferStatuses.Skipped : VacancyOfferStatuses.Queued),
							SkipReason = (int)candidate.SkipReason,
							ChannelsSent = 0,
							Token = VacancyCampaignRules.NewToken(),
							CallbackListId = pick.CallbackListId,
							CallbackListSnapshotId = snapshots.TryGetValue(pick.CallbackListId, out var snapshotId) ? snapshotId : null,
							ListRank = pick.ListRank
						}, cancellationToken, true));
					}

					// Ready: the snapshots and every offer are written, so the campaign becomes Running and due now (one conditional write).
					var own = snapshots.TryGetValue(plan.List.CallbackListId, out var ownId) ? ownId : null;
					if (!await _campaignRows.TryActivateAsync(departmentId, campaign.VacancyCampaignId, own, nowUtc, cancellationToken))
						throw new InvalidOperationException($"Campaign {campaign.VacancyCampaignId} was no longer starting when its offers were written.");
					campaign.Status = (int)VacancyCampaignStatuses.Running;
					campaign.CallbackListSnapshotId = own;
					campaign.NextWaveOnUtc = nowUtc;
				}
				catch (Exception ex)
				{
					// Undo what this seat's start wrote (best effort); a start that cannot even do that is stopped by the worker's stalled-start pass.
					if (!(ex is OperationCanceledException))
						Logging.LogException(ex, $"Hiring assistant: the start of campaign {campaign.VacancyCampaignId} failed; it is stopped and the seat reopened.");
					await AbandonStartAsync(campaign, actor?.UserId, nowUtc);
					throw;
				}

				await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.CampaignStarted, nowUtc, campaign.VacancyCampaignId,
					channel: plan.Settings.Channels, actorUserId: actor?.UserId, cancellationToken: cancellationToken);
				foreach (var skipped in offers.Where(o => o.Status == (int)VacancyOfferStatuses.Skipped))
				{
					await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Skipped, nowUtc, campaign.VacancyCampaignId, skipped,
						reasonCode: skipped.SkipReason, actorUserId: actor?.UserId, cancellationToken: cancellationToken);
					await ChargeAsync(campaign, vacancy, skipped, CallbackChargeKinds.Skipped, actor?.UserId, cancellationToken, skipped.SkipReason);
				}
				Audit(departmentId, actor, AuditLogTypes.CampaignStarted, null, CampaignSnapshot(campaign, offered.Count, seat.Ordered.Count - offered.Count));
				started.Add((campaign, vacancy));
			}

			if (started.Count == 0)
				return HiringOutcome<List<VacancyCampaign>>.FromVacancy(VacancyErrors.NotOpen);
			foreach (var (campaign, vacancy) in started)
			{
				try
				{
					await SendDueWaveAsync(campaign, vacancy, nowUtc, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "Hiring assistant: wave 1 of a ranked campaign could not be sent at start; the worker will send it.");
				}
			}
			var result = new List<VacancyCampaign>();
			foreach (var (campaign, _) in started)
				result.Add(await _campaignRows.GetByIdForDepartmentAsync(campaign.DepartmentId, campaign.VacancyCampaignId) ?? campaign);
			return HiringOutcome<List<VacancyCampaign>>.Ok(result);
		}

		/// <summary>
		/// The worker's stalled-start pass: starts (first-come, ranked and posting) still <see cref="VacancyCampaignStatuses.Starting"/>
		/// <see cref="StalledStartMinutes"/> after they began (the starting process died between the campaign insert and its activation) are
		/// stopped, their seats reopened and their queued offers withdrawn.
		/// </summary>
		public async Task<int> RecoverStalledStartsAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			var stalled = await _campaignRows.GetStartingBeforeAsync(nowUtc.AddMinutes(-StalledStartMinutes), cancellationToken) ?? new List<VacancyCampaign>();
			return await EachAsync(stalled.Where(c => c != null && c.Status == (int)VacancyCampaignStatuses.Starting), "stalled start",
				async campaign => await AbandonStartAsync(campaign, null, nowUtc) ? 1 : 0, cancellationToken);
		}

		/// <summary>
		/// Undoes a start that did not finish. The seat goes back to Open first (only while this campaign still holds it), so a failure part way
		/// leaves the campaign Starting for the stalled-start pass to retry; then Starting → Stopped (conditional: a campaign that became Running is
		/// never stopped here, and the campaign sweep ends one whose seat was reopened), its queued offers withdrawn, and the stop logged. Never throws,
		/// and the writes are not cut off by the caller's cancellation.
		/// </summary>
		private async Task<bool> AbandonStartAsync(VacancyCampaign campaign, string actorUserId, DateTime nowUtc)
		{
			var none = CancellationToken.None;
			try
			{
				var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(campaign.DepartmentId, campaign.StaffingVacancyId);
				if (vacancy != null && vacancy.Status == (int)VacancyStatuses.Offering && vacancy.VacancyCampaignId == campaign.VacancyCampaignId)
					await _vacancyRows.TryTransitionAsync(campaign.DepartmentId, vacancy.StaffingVacancyId, (int)VacancyStatuses.Offering, (int)VacancyStatuses.Open,
						null, null, actorUserId, nowUtc, none);
				if (!await _campaignRows.TryAbandonStartAsync(campaign.DepartmentId, campaign.VacancyCampaignId, actorUserId, null, nowUtc, none))
					return false;
				campaign.Status = (int)VacancyCampaignStatuses.Stopped;
				await _offerRows.WithdrawOpenAsync(campaign.DepartmentId, campaign.VacancyCampaignId, nowUtc, none);
				await LogAsync(campaign.DepartmentId, campaign.StaffingVacancyId, VacancyOfferActions.CampaignStopped, nowUtc, campaign.VacancyCampaignId,
					actorUserId: actorUserId, cancellationToken: none);
				return true;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Hiring assistant: the unfinished start of campaign {campaign.VacancyCampaignId} could not be undone; the stalled-start pass retries.");
				return false;
			}
		}

		public async Task<List<MyVacancyOffer>> GetBatchOffersAsync(int departmentId, string batchKey, string userId)
		{
			var result = new List<MyVacancyOffer>();
			if (string.IsNullOrWhiteSpace(batchKey) || string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return result;
			var now = DateTime.UtcNow;
			var campaigns = new Dictionary<int, VacancyCampaign>();
			foreach (var campaign in await _campaignRows.GetForBatchAsync(departmentId, batchKey) ?? new List<VacancyCampaign>())
				if (campaign != null && campaign.DepartmentId == departmentId && campaign.IsRunning)
					campaigns[campaign.VacancyCampaignId] = campaign;
			if (campaigns.Count == 0)
				return result;
			var mine = (await _offerRows.GetForBatchUserAsync(departmentId, batchKey, userId) ?? new List<VacancyOffer>())
				.Where(o => o != null && o.DepartmentId == departmentId && Same(o.UserId, userId)).ToList();
			// A member holds one seat of a batch: once they hold one, the others are not theirs to answer (even if the sibling cleanup did not run).
			if (mine.Any(o => o.Status == (int)VacancyOfferStatuses.Accepted))
				return result;
			foreach (var offer in mine.OrderBy(o => o.VacancyOfferId))
			{
				if (!campaigns.TryGetValue(offer.VacancyCampaignId, out var campaign) || result.Any(r => r.Campaign.VacancyCampaignId == campaign.VacancyCampaignId))
					continue;
				// A standing bid waits for the award however long that takes; only an unanswered offer runs out.
				var standing = offer.Status == (int)VacancyOfferStatuses.Bid ||
				               (offer.Status == (int)VacancyOfferStatuses.Sent && (!offer.ExpiresOn.HasValue || offer.ExpiresOn.Value > now));
				if (!standing)
					continue;
				var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(departmentId, offer.StaffingVacancyId);
				if (vacancy != null && vacancy.IsOpen)
					result.Add(new MyVacancyOffer { Offer = offer, Vacancy = vacancy, Campaign = campaign });
			}
			return result.OrderBy(r => r.Vacancy.StartsOnUtc).ThenBy(r => r.Offer.VacancyOfferId).ToList();
		}

		#endregion Ranked and posting campaigns

		#region Ledger hooks

		/// <summary>
		/// Charges an offer's outcome on its list (ranked and posting campaigns only; first-come campaigns carry no list). In a batch the member's
		/// refusal is charged once, when their last open offer of the batch resolves, at the most hours offered to them across it.
		/// </summary>
		private async Task ChargeAsync(VacancyCampaign campaign, StaffingVacancy vacancy, VacancyOffer offer, CallbackChargeKinds kind, string actorUserId,
			CancellationToken cancellationToken, int? reasonCode = null)
		{
			if (campaign?.CallbackListId == null || offer?.CallbackListId == null || string.IsNullOrWhiteSpace(offer.UserId))
				return;
			try
			{
				var highest = vacancy == null ? 0m : CallbackListEngine.HoursOf(vacancy.StartsOnUtc, vacancy.EndsOnUtc);
				var refusal = kind == CallbackChargeKinds.Declined || kind == CallbackChargeKinds.NoAnswer || kind == CallbackChargeKinds.ContactError;
				if (refusal && !string.IsNullOrWhiteSpace(campaign.BatchKey))
				{
					var siblings = await MemberBatchOffersAsync(campaign, offer.UserId, cancellationToken);
					if (siblings.Any(o => o.VacancyOfferId != offer.VacancyOfferId && OpenOfferStatuses.Contains(o.Status)))
						return; // charged when the member's last open offer of the batch resolves
					// Took a seat, or bid on one (a bid that was outranked is still a yes): not a refusal of the batch.
					if (siblings.Any(o => o.Status == (int)VacancyOfferStatuses.Accepted || o.Status == (int)VacancyOfferStatuses.NotAwarded))
						return;
					// One refusal per batch and member, however many seats resolve at once: the conditional stamp on the member's first offer of
					// the batch picks the one hook that charges it (at most once: a failed append after the claim is logged, never charged twice).
					var anchor = siblings.Select(o => o.VacancyOfferId).DefaultIfEmpty(offer.VacancyOfferId).Min();
					if (!await _offerRows.TryClaimBatchRefusalAsync(campaign.DepartmentId, anchor, DateTime.UtcNow, cancellationToken))
						return;
					kind = siblings.Any(o => o.Status == (int)VacancyOfferStatuses.Declined) ? CallbackChargeKinds.Declined
						: siblings.Any(o => o.Status == (int)VacancyOfferStatuses.Bounced) ? CallbackChargeKinds.ContactError
						: kind;
					foreach (var seatId in siblings.Where(o => o.Status != (int)VacancyOfferStatuses.Skipped && o.StaffingVacancyId != vacancy?.StaffingVacancyId)
						         .Select(o => o.StaffingVacancyId).Distinct())
					{
						var seat = await _vacancyRows.GetByIdForDepartmentAsync(campaign.DepartmentId, seatId);
						if (seat != null)
							highest = Math.Max(highest, CallbackListEngine.HoursOf(seat.StartsOnUtc, seat.EndsOnUtc));
					}
				}
				var flags = CallbackChargeFlags.None;
				if (campaign.Mode == (int)VacancyCampaignModes.Posting)
					flags |= CallbackChargeFlags.Posting;
				if (campaign.FillKind == (int)CallbackFillKinds.Mandatory)
					flags |= CallbackChargeFlags.Mandatory;
				await _hiring.Value.RecordOutcomeAsync(campaign.DepartmentId, offer.CallbackListId.Value, offer.UserId, kind, vacancy, campaign.VacancyCampaignId,
					offer.VacancyOfferId, offer.CallbackListSnapshotId, reasonCode, actorUserId, highest, flags, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				// The ledger is evidence: a failed charge is logged and never undoes the answer it records.
				Logging.LogException(ex, "Hiring assistant: an offer outcome could not be charged on its list.");
			}
		}

		/// <summary>The member's offers across a campaign's batch (fresh, one targeted read); empty for a campaign outside a batch.</summary>
		private async Task<List<VacancyOffer>> MemberBatchOffersAsync(VacancyCampaign campaign, string userId, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(campaign?.BatchKey) || string.IsNullOrWhiteSpace(userId))
				return new List<VacancyOffer>();
			return (await _offerRows.GetForBatchUserAsync(campaign.DepartmentId, campaign.BatchKey, userId, cancellationToken) ?? new List<VacancyOffer>())
				.Where(o => o != null && o.DepartmentId == campaign.DepartmentId && Same(o.UserId, userId)).ToList();
		}

		/// <summary>True when the member already holds a delivered offer elsewhere in the batch (this one is marked sent without a message).</summary>
		private async Task<bool> HeardInBatchAsync(VacancyCampaign campaign, VacancyOffer offer)
		{
			if (string.IsNullOrWhiteSpace(campaign?.BatchKey))
				return false;
			var siblings = await MemberBatchOffersAsync(campaign, offer.UserId, CancellationToken.None);
			return siblings.Any(o => o.VacancyOfferId != offer.VacancyOfferId && o.ChannelsSent > 0 &&
			                         (o.Status == (int)VacancyOfferStatuses.Sent || o.Status == (int)VacancyOfferStatuses.Bid));
		}

		/// <summary>
		/// True when the member already holds a seat of the batch (an accepted offer other than <paramref name="offer"/>): an accept path refuses a
		/// second seat with it, so a member holds one seat even when the sibling cleanup after their first accept did not run.
		/// </summary>
		private async Task<bool> HoldsBatchSeatAsync(VacancyCampaign campaign, VacancyOffer offer, CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(campaign?.BatchKey) || offer == null)
				return false;
			return (await MemberBatchOffersAsync(campaign, offer.UserId, cancellationToken))
				.Any(o => o.VacancyOfferId != offer.VacancyOfferId && o.Status == (int)VacancyOfferStatuses.Accepted);
		}

		/// <summary>
		/// Closes the member's other open offers of the batch with <paramref name="toStatus"/> (each logged). Returns how many. A decline closes
		/// the seats still waiting for an answer and leaves a standing bid alone (a bid is an answer already: it stands until the award). Runs after
		/// the member's answer is committed, so it never throws into the caller (the roster assignment follows it) and is not cut off by the caller's
		/// cancellation; an offer it could not close still resolves by itself (answered, timed out or withdrawn with its campaign).
		/// </summary>
		private async Task<int> CloseBatchSiblingsAsync(VacancyCampaign campaign, VacancyOffer offer, VacancyOfferStatuses toStatus, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(campaign?.BatchKey))
				return 0;
			var none = CancellationToken.None;
			var closed = 0;
			try
			{
				var siblings = await MemberBatchOffersAsync(campaign, offer.UserId, none);
				foreach (var sibling in siblings.Where(o => o.VacancyOfferId != offer.VacancyOfferId && OpenOfferStatuses.Contains(o.Status)))
				{
					if (toStatus == VacancyOfferStatuses.Declined && sibling.Status == (int)VacancyOfferStatuses.Bid)
						continue;
					var to = toStatus == VacancyOfferStatuses.Declined && sibling.Status != (int)VacancyOfferStatuses.Sent ? VacancyOfferStatuses.Withdrawn : toStatus;
					try
					{
						if (!await _offerRows.TryTransitionAsync(sibling.DepartmentId, sibling.VacancyOfferId, sibling.Status, (int)to, nowUtc, null, none))
							continue;
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Hiring assistant: batch offer {sibling.VacancyOfferId} could not be closed after the member answered another seat.");
						continue;
					}
					sibling.Status = (int)to;
					closed++;
					await LogAsync(sibling.DepartmentId, sibling.StaffingVacancyId,
						to == VacancyOfferStatuses.Declined ? VacancyOfferActions.Declined : VacancyOfferActions.Withdrawn, nowUtc, offer: sibling,
						actorUserId: to == VacancyOfferStatuses.Declined ? offer.UserId : null, cancellationToken: none);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: the member's other batch offers could not be read after they answered a seat.");
			}
			return closed;
		}

		#endregion Ledger hooks

		#region Posting awards

		/// <summary>
		/// Postings whose bidding closed: the bidders in list order, each checked again (still an active member, rostered, on leave, a labor block); the first who
		/// passes wins the seat. Bidders who fail the check are charged skipped with the reason; the others are not awarded (outranked).
		/// </summary>
		private async Task<int> RunPostingAwardsAsync(DateTime nowUtc, Func<int, Task<bool>> on, CancellationToken cancellationToken)
		{
			var running = await _campaignRows.GetRunningAsync(cancellationToken) ?? new List<VacancyCampaign>();
			return await EachAsync(running.Where(c => c != null && c.IsRunning && c.Mode == (int)VacancyCampaignModes.Posting && c.PostingClosesOnUtc.HasValue &&
			                                          c.PostingClosesOnUtc.Value <= nowUtc), "posting award", async campaign =>
			{
				if (!await on(campaign.DepartmentId))
					return 0;
				var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(campaign.DepartmentId, campaign.StaffingVacancyId);
				if (vacancy == null || !vacancy.IsOpen || vacancy.EndsOnUtc <= nowUtc)
					return 0; // the campaign sweep ends it
				return await AwardPostingAsync(campaign, vacancy, nowUtc, cancellationToken);
			}, cancellationToken);
		}

		private async Task<int> AwardPostingAsync(VacancyCampaign campaign, StaffingVacancy vacancy, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var departmentId = campaign.DepartmentId;
			var offers = await _offerRows.GetForCampaignAsync(departmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>();
			var bids = offers.Where(o => o.Status == (int)VacancyOfferStatuses.Bid).OrderBy(o => o.ListPosition).ThenBy(o => o.VacancyOfferId).ToList();
			var laborOn = await _labor.Value.IsEnabledAsync(departmentId);
			VacancyOffer winner = null;
			foreach (var bid in bids)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var reason = VacancySkipReasons.None;
				// A bidder who left the department (or was disabled or hidden) since bidding is not awarded the seat.
				var member = await _departments.GetDepartmentMemberAsync(bid.UserId, departmentId, false);
				if (!DepartmentMemberStateHelper.IsActiveMember(member, departmentId))
					reason = VacancySkipReasons.Excluded;
				if (reason == VacancySkipReasons.None)
				{
					try
					{
						var conflict = await MemberConflictAsync(vacancy, bid.UserId, nowUtc, cancellationToken);
						if (conflict == VacancyErrors.OnLeave)
							reason = VacancySkipReasons.OnLeave;
						else if (conflict == VacancyErrors.Conflict)
							reason = VacancySkipReasons.Conflict;
					}
					catch (RosterUnavailableException ex)
					{
						Logging.LogException(ex, "Hiring assistant: the roster could not be read at a posting award; the award goes ahead.");
					}
				}
				if (reason == VacancySkipReasons.None && laborOn)
				{
					var check = await LaborCheckAsync(vacancy, bid.UserId, LaborRulePoints.Offer, cancellationToken);
					if (check != null && check.IsBlocked)
						reason = VacancySkipReasons.NotRested;
				}
				if (reason != VacancySkipReasons.None)
				{
					if (await _offerRows.TryTransitionAsync(departmentId, bid.VacancyOfferId, (int)VacancyOfferStatuses.Bid, (int)VacancyOfferStatuses.NotAwarded,
						    nowUtc, null, cancellationToken))
					{
						bid.Status = (int)VacancyOfferStatuses.NotAwarded;
						await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.NotAwarded, nowUtc, offer: bid, reasonCode: (int)reason,
							cancellationToken: cancellationToken);
						await ChargeAsync(campaign, vacancy, bid, CallbackChargeKinds.Skipped, null, cancellationToken, (int)reason);
					}
					continue;
				}
				// Workforce Pro SM6 batch: one claimed seat per member, the same claim the accept path takes. A bidder who already holds another
				// seat of the batch is passed over for the next bidder in list order.
				if (!await TryClaimBatchSeatAsync(campaign, bid, cancellationToken))
					continue;
				// One statement: the seat is still this campaign's, the campaign still runs and this bid still stands. A stop (which withdraws
				// the bids and reopens the seat), a withdrawn bid or a fill another way meanwhile all leave the seat alone.
				bool filled;
				try
				{
					var claim = await ClaimAsync(vacancy, bid.UserId, campaign.StartedByUserId, null, () =>
						_vacancyRows.TryFillForCampaignAsync(departmentId, vacancy.StaffingVacancyId, campaign.VacancyCampaignId, bid.VacancyOfferId,
							bid.UserId, (int)VacancyFillMethods.Offer, nowUtc, bid.UserId, cancellationToken), cancellationToken);
					filled = claim.Error == VacancyErrors.None;
				}
				catch
				{
					await ReleaseBatchSeatAsync(campaign, bid);
					throw;
				}
				if (!filled)
				{
					await ReleaseBatchSeatAsync(campaign, bid);
					// Only this bid went (the member took another seat of the batch): the next bidder in list order. Otherwise the stop or the
					// sweep ends the campaign, and nobody is told they won.
					var current = await _campaignRows.GetByIdForDepartmentAsync(departmentId, campaign.VacancyCampaignId);
					var seatNow = await _vacancyRows.GetByIdForDepartmentAsync(departmentId, vacancy.StaffingVacancyId);
					if (current != null && current.IsRunning && seatNow != null && seatNow.Status == (int)VacancyStatuses.Offering &&
					    seatNow.VacancyCampaignId == campaign.VacancyCampaignId)
						continue;
					return 0;
				}
				winner = bid;
				break;
			}

			var names = await NamesAsync(vacancy);
			if (winner == null)
			{
				if (!await IsFilledAsync(vacancy))
				{
					var ended = await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Exhausted, null, null, nowUtc, cancellationToken);
					if (ended)
						await AfterExhaustedAsync(campaign, vacancy, nowUtc, cancellationToken);
					return ended ? 1 : 0;
				}
				return 0;
			}

			// The fill committed with the bid standing; a stop that landed just after it withdrew the bid, and the seat is still the member's.
			if (!await _offerRows.TryTransitionAsync(departmentId, winner.VacancyOfferId, (int)VacancyOfferStatuses.Bid, (int)VacancyOfferStatuses.Accepted, nowUtc,
				    null, cancellationToken) &&
			    !await _offerRows.TryTransitionAsync(departmentId, winner.VacancyOfferId, (int)VacancyOfferStatuses.Withdrawn, (int)VacancyOfferStatuses.Accepted, nowUtc,
				    null, cancellationToken))
				Logging.LogError($"Hiring assistant: posting offer {winner.VacancyOfferId} won the seat but could not be marked accepted.");
			winner.Status = (int)VacancyOfferStatuses.Accepted;
			vacancy.Status = (int)VacancyStatuses.Filled;
			vacancy.FilledByUserId = winner.UserId;
			vacancy.FilledVia = (int)VacancyFillMethods.Offer;
			vacancy.FilledOn = nowUtc;
			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Awarded, nowUtc, offer: winner, cancellationToken: cancellationToken);
			await ChargeAsync(campaign, vacancy, winner, CallbackChargeKinds.Accepted, winner.UserId, cancellationToken);
			Publish(vacancy, VacancyWorkflowChanges.OfferAccepted, campaign, winner.UserId, nowUtc);
			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Filled, nowUtc, offer: winner, actorUserId: winner.UserId,
				cancellationToken: cancellationToken);
			await CloseBatchSiblingsAsync(campaign, winner, VacancyOfferStatuses.Withdrawn, nowUtc, cancellationToken);

			foreach (var other in bids.Where(b => b.VacancyOfferId != winner.VacancyOfferId && b.Status == (int)VacancyOfferStatuses.Bid))
			{
				if (!await _offerRows.TryTransitionAsync(departmentId, other.VacancyOfferId, (int)VacancyOfferStatuses.Bid, (int)VacancyOfferStatuses.NotAwarded, nowUtc,
					    null, cancellationToken))
					continue;
				other.Status = (int)VacancyOfferStatuses.NotAwarded;
				await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.NotAwarded, nowUtc, offer: other,
					reasonCode: (int)VacancySkipReasons.OutrankedBid, cancellationToken: cancellationToken);
				await SendOutcomeAsync(campaign, vacancy, other, false, names, nowUtc, cancellationToken);
			}
			await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Filled, winner.UserId, null, nowUtc, cancellationToken);
			var offersSent = (await _offerRows.GetForCampaignAsync(departmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>()).Count(WasDelivered);
			Publish(vacancy, VacancyWorkflowChanges.VacancyFilled, campaign, winner.UserId, nowUtc, offersSent);
			await SendOutcomeAsync(campaign, vacancy, winner, true, names, nowUtc, cancellationToken);
			return 1;
		}

		#endregion Posting awards

		#region Forced hire

		public async Task<HiringOutcome<ForcedHireResult>> PreviewForcedHireAsync(ForcedHireRequest request, string userId, CancellationToken cancellationToken = default)
		{
			var (error, outcome, vacancy, list) = await ForcedHireTargetAsync(request, userId);
			if (error != HiringErrors.None)
				return outcome;
			// The manager's selection, exactly as ForceHireAsync makes it, so the member the confirmation shows is the member it assigns.
			return await ForceHireCoreAsync(vacancy, list, request, null, true, false, DateTime.UtcNow, cancellationToken);
		}

		public async Task<HiringOutcome<ForcedHireResult>> ForceHireAsync(ForcedHireRequest request, VacancyActor actor, CancellationToken cancellationToken = default)
		{
			var (error, outcome, vacancy, list) = await ForcedHireTargetAsync(request, actor?.UserId);
			if (error != HiringErrors.None)
				return outcome;
			return await ForceHireCoreAsync(vacancy, list, request, actor, false, false, DateTime.UtcNow, cancellationToken);
		}

		/// <summary>
		/// The vacancy (managed by the actor, open, not over; a holdover may also take a started seat the start-time sweep expired unfilled) and
		/// the mandatory list (asked for, else the vacancy's first matching one; either way one that matches the vacancy). Forced hire needs Manage
		/// Callback Lists (shifts plan §9: the permission covers forced hire) on top of Manage Vacancies on the vacancy, a licensed add-on and the
		/// actor's seat.
		/// </summary>
		private async Task<(HiringErrors Error, HiringOutcome<ForcedHireResult> Outcome, StaffingVacancy Vacancy, CallbackList List)> ForcedHireTargetAsync(
			ForcedHireRequest request, string userId)
		{
			HiringOutcome<ForcedHireResult> Fail(HiringErrors error) => HiringOutcome<ForcedHireResult>.Fail(error);
			if (request == null)
				return (HiringErrors.NotFound, Fail(HiringErrors.NotFound), null, null);
			var hiring = await _hiring.Value.GetAccessAsync(request.DepartmentId, userId);
			var refusal = !hiring.Offered ? HiringErrors.Unavailable : !hiring.Licensed ? HiringErrors.WorkforceProRequired
				: !hiring.HasPermission ? HiringErrors.NotAllowed : !hiring.HoldsSeat ? HiringErrors.SeatRequired : HiringErrors.None;
			if (refusal != HiringErrors.None)
				return (refusal, Fail(refusal), null, null);

			var (error, _, vacancy) = await ManagedVacancyAsync(request.DepartmentId, request.StaffingVacancyId, userId);
			if (error != VacancyErrors.None)
				return (HiringErrors.Vacancy, HiringOutcome<ForcedHireResult>.FromVacancy(error), null, null);
			var now = DateTime.UtcNow;
			// A holdover keeps someone past the end of their shift: the seat may already have started (and the start-time sweep may have marked
			// it Expired unfilled) until it ends; otherwise it must be open and not started. Cancelled and filled seats never qualify.
			if (!vacancy.IsOpen && !(request.IsHoldover && vacancy.Status == (int)VacancyStatuses.Expired))
				return (HiringErrors.Vacancy, HiringOutcome<ForcedHireResult>.FromVacancy(VacancyErrors.NotOpen), null, null);
			if (vacancy.EndsOnUtc <= now || (!request.IsHoldover && vacancy.StartsOnUtc <= now))
				return (HiringErrors.Vacancy, HiringOutcome<ForcedHireResult>.FromVacancy(VacancyErrors.AlreadyStarted), null, null);

			var list = await MandatoryListAsync(vacancy, request.CallbackListId);
			if (list == null)
				return (request.CallbackListId.HasValue ? HiringErrors.ListMismatch : HiringErrors.NotFound,
					Fail(request.CallbackListId.HasValue ? HiringErrors.ListMismatch : HiringErrors.NotFound), vacancy, null);
			return (HiringErrors.None, null, vacancy, list);
		}

		/// <summary>
		/// The mandatory list for the vacancy: <paramref name="callbackListId"/> when it is one of the vacancy's matching mandatory lists (active,
		/// mandatory, and its shift, role and group rules cover the seat), else none; with no id the first matching one.
		/// </summary>
		private async Task<CallbackList> MandatoryListAsync(StaffingVacancy vacancy, int? callbackListId)
		{
			var matches = (await _hiring.Value.MatchListsAsync(vacancy, CallbackFillKinds.Mandatory) ?? new List<CallbackList>()).Where(l => l != null).ToList();
			return callbackListId.HasValue ? matches.FirstOrDefault(l => l.CallbackListId == callbackListId.Value) : matches.FirstOrDefault();
		}

		/// <summary>
		/// The mandatory list a voluntary list's forced hire (escalation, the chain's last step) uses: the policy's when it names one, else the list
		/// itself when it ranks mandatory fills (<see cref="CallbackListPolicy.MandatoryListId"/>), else null (the vacancy's first matching one).
		/// </summary>
		private static int? ForcedHireListId(CallbackList source, CallbackListPolicy policy) =>
			policy?.MandatoryListId ?? (source != null && (source.FillKinds & (int)CallbackFillKinds.Mandatory) != 0 ? source.CallbackListId : (int?)null);

		/// <summary>
		/// Forced hire from a mandatory list: the next member (in list order, passing over members who cannot take the seat, each with the reason),
		/// or the chosen member with an override reason (eligible members above are bypassed). <paramref name="preview"/>: no writes. A manager's
		/// selection (preview and forced hire alike) keeps a member a labor rule stops at offer, since the assignment goes through the labor gate
		/// with its reason; a <paramref name="systemSelection"/> (escalation, the chain's last step) takes no chosen member and passes over anyone a
		/// labor rule stops. <see cref="ForcedHireRequest.ExpectedUserId"/> is checked before any write: a different pick fails Conflict.
		/// </summary>
		private async Task<HiringOutcome<ForcedHireResult>> ForceHireCoreAsync(StaffingVacancy vacancy, CallbackList list, ForcedHireRequest request,
			VacancyActor actor, bool preview, bool systemSelection, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var departmentId = vacancy.DepartmentId;
			var ranking = await _hiring.Value.RankForVacancyAsync(departmentId, list.CallbackListId, vacancy, actor?.UserId, cancellationToken, preview);
			if (ranking == null)
				return HiringOutcome<ForcedHireResult>.Fail(HiringErrors.NotFound);
			List<CampaignCandidate> evaluated;
			try
			{
				evaluated = await EvaluateCandidatesAsync(vacancy, (int)AllChannels, 0, nowUtc, cancellationToken);
			}
			catch (RosterUnavailableException)
			{
				return HiringOutcome<ForcedHireResult>.FromVacancy(VacancyErrors.RosterUnavailable);
			}
			var byUser = new Dictionary<string, CampaignCandidate>(StringComparer.OrdinalIgnoreCase);
			foreach (var candidate in evaluated.Where(c => c != null && !string.IsNullOrWhiteSpace(c.UserId)))
				byUser[candidate.UserId] = candidate;

			var chosen = systemSelection || string.IsNullOrWhiteSpace(request?.ChosenUserId) ? null : request.ChosenUserId.Trim();
			var passed = new List<CampaignCandidate>();
			CallbackRankedEntry pick = null;
			foreach (var entry in ranking.Entries.OrderBy(e => e.Position))
			{
				var candidate = byUser.TryGetValue(entry.UserId, out var found) ? found : null;
				var reason = candidate == null ? VacancySkipReasons.Excluded
					: ranking.Exempt.Contains(entry.UserId) ? VacancySkipReasons.Exempt
					// A forced hire is an assignment, not an offer: being unreachable never passes a member over.
					: candidate.SkipReason == VacancySkipReasons.NoChannel ? VacancySkipReasons.None
					: candidate.SkipReason;
				// A manager's forced hire goes through the labor gate with its reason; only the system passes over a member a rule stops.
				if (reason == VacancySkipReasons.NotRested && !systemSelection)
					reason = VacancySkipReasons.None;
				var line = new CampaignCandidate
				{
					UserId = entry.UserId,
					Name = candidate?.Name ?? entry.Name ?? entry.UserId,
					SkipReason = reason,
					CallbackListId = list.CallbackListId,
					ListRank = entry.Position
				};
				if (chosen != null && Same(entry.UserId, chosen))
				{
					if (reason == VacancySkipReasons.Excluded || reason == VacancySkipReasons.NotQualified)
						return HiringOutcome<ForcedHireResult>.Fail(HiringErrors.InvalidMember);
					pick = entry;
					break;
				}
				if (reason != VacancySkipReasons.None)
				{
					passed.Add(line);
					continue;
				}
				if (chosen == null)
				{
					pick = entry;
					break;
				}
				line.Bypassed = true;
				passed.Add(line);
			}
			if (pick == null)
				return chosen != null ? HiringOutcome<ForcedHireResult>.Fail(HiringErrors.InvalidMember) : HiringOutcome<ForcedHireResult>.Fail(HiringErrors.NoCandidates);
			var overrideReason = request?.OverrideReason ?? 0;
			if (passed.Any(p => p.Bypassed) && (overrideReason == 0 || !Enum.IsDefined(typeof(CallbackOverrideReasons), overrideReason)))
				return HiringOutcome<ForcedHireResult>.Fail(HiringErrors.InvalidReason);

			var result = new ForcedHireResult
			{
				Vacancy = vacancy,
				UserId = pick.UserId,
				Name = (byUser.TryGetValue(pick.UserId, out var picked) ? picked.Name : null) ?? pick.Name ?? pick.UserId,
				ListPosition = pick.Position,
				CallbackListId = list.CallbackListId,
				ListName = list.Name,
				PassedOver = passed
			};
			if (preview)
				return HiringOutcome<ForcedHireResult>.Ok(result);
			// The confirmation showed one member: when the order now picks someone else, nobody is assigned and the manager sees the new pick.
			if (!string.IsNullOrWhiteSpace(request?.ExpectedUserId) && !Same(pick.UserId, request.ExpectedUserId.Trim()))
				return HiringOutcome<ForcedHireResult>.Fail(HiringErrors.Conflict);

			var member = await _departments.GetDepartmentMemberAsync(pick.UserId, departmentId, false);
			if (!DepartmentMemberStateHelper.IsCurrentMember(member, departmentId))
				return HiringOutcome<ForcedHireResult>.Fail(HiringErrors.InvalidMember);
			var userId = member.UserId;
			try
			{
				var conflict = await MemberConflictAsync(vacancy, userId, nowUtc, cancellationToken);
				if (conflict != VacancyErrors.None)
					return HiringOutcome<ForcedHireResult>.FromVacancy(conflict);
			}
			catch (RosterUnavailableException)
			{
				return HiringOutcome<ForcedHireResult>.FromVacancy(VacancyErrors.RosterUnavailable);
			}
			LaborRuleGate gate = null;
			if (await _labor.Value.IsEnabledAsync(departmentId))
			{
				gate = await _labor.Value.GateAsync(new[] { LaborInput(vacancy, userId, LaborRulePoints.Assign) }, actor?.UserId, request?.LaborRuleReason,
					cancellationToken);
				if (gate != null && !gate.Proceeds)
					return HiringOutcome<ForcedHireResult>.FromVacancy(gate.Outcome == LaborRuleGateOutcomes.ReasonRequired
						? VacancyErrors.LaborRuleReasonRequired
						: VacancyErrors.LaborRuleBlocked, gate);
			}

			var before = Snapshot(vacancy);
			var runningCampaignId = vacancy.Status == (int)VacancyStatuses.Offering ? vacancy.VacancyCampaignId : null;
			var snapshot = await _hiring.Value.SnapshotAsync(ranking, CallbackSnapshotPurposes.ForcedHire, vacancy.StaffingVacancyId, null, actor?.UserId,
				cancellationToken);
			result.Snapshot = snapshot;
			// A holdover of a seat the start-time sweep expired unfilled takes it from Expired (only while it has not ended); otherwise Open/Offering.
			var claim = await ClaimAsync(vacancy, userId, actor?.UserId, request?.LaborRuleReason, async () => vacancy.Status == (int)VacancyStatuses.Expired
				? request?.IsHoldover == true && await _vacancyRows.TryFillHoldoverAsync(departmentId, vacancy.StaffingVacancyId, userId,
					(int)VacancyFillMethods.ForcedHire, nowUtc, actor?.UserId, cancellationToken)
				: await _vacancyRows.TryFillAsync(departmentId, vacancy.StaffingVacancyId, userId, (int)VacancyFillMethods.ForcedHire, nowUtc, actor?.UserId,
					cancellationToken), cancellationToken);
			if (claim.Error != VacancyErrors.None)
				return HiringOutcome<ForcedHireResult>.FromVacancy(claim.Error, claim.Gate);
			vacancy.Status = (int)VacancyStatuses.Filled;
			vacancy.FilledByUserId = userId;
			vacancy.FilledVia = (int)VacancyFillMethods.ForcedHire;
			vacancy.FilledOn = nowUtc;

			// The vacancy and assignment have committed. Finish the audit and ledger even if the caller disconnects.
			var committed = CancellationToken.None;
			if (gate != null)
			{
				try
				{
					await _labor.Value.CompleteGateAsync(gate, actor?.UserId, committed);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "Hiring assistant: the labor rule override of a forced hire could not be recorded.");
				}
			}

			// The ledger: every member passed over with the reason, then the forced hire (no hours by default). Evidence: a failed charge is
			// logged and never undoes the hire.
			async Task Charge(string memberId, CallbackChargeKinds kind, int? reasonCode)
			{
				try
				{
					await _hiring.Value.RecordOutcomeAsync(departmentId, list.CallbackListId, memberId, kind, vacancy, null, null, snapshot?.CallbackListSnapshotId,
						reasonCode, actor?.UserId, 0m, CallbackChargeFlags.Mandatory, committed);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Hiring assistant: a forced hire charge ({kind}) for vacancy {vacancy.StaffingVacancyId} could not be recorded.");
				}
			}
			foreach (var line in passed)
				await Charge(line.UserId, line.Bypassed ? CallbackChargeKinds.Bypassed : CallbackChargeKinds.Skipped,
					line.Bypassed ? overrideReason : (int)line.SkipReason);
			await Charge(userId, CallbackChargeKinds.ForcedHire, passed.Any(p => p.Bypassed) ? overrideReason : (int?)null);

			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.ForcedHire, nowUtc, runningCampaignId, userId: userId,
				reasonCode: passed.Any(p => p.Bypassed) ? overrideReason : (int?)null, actorUserId: actor?.UserId, cancellationToken: committed);

			VacancyCampaign campaign = null;
			if (runningCampaignId.HasValue)
			{
				try
				{
					campaign = await _campaignRows.GetByIdForDepartmentAsync(departmentId, runningCampaignId.Value);
					if (campaign != null && campaign.IsRunning)
						await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Filled, actor?.UserId, null, nowUtc, committed);
				}
				catch (Exception ex)
				{
					// The campaign sweep ends a running campaign whose seat is filled.
					Logging.LogException(ex, $"Hiring assistant: the campaign of force-hired vacancy {vacancy.StaffingVacancyId} could not be ended.");
				}
			}

			Audit(departmentId, actor, AuditLogTypes.ForcedHireAssigned, before, new
			{
				vacancy.StaffingVacancyId,
				vacancy.ShiftId,
				vacancy.ShiftDayId,
				vacancy.StartsOnUtc,
				vacancy.EndsOnUtc,
				vacancy.Status,
				vacancy.FilledByUserId,
				vacancy.FilledVia,
				list.CallbackListId,
				CallbackListSnapshotId = snapshot?.CallbackListSnapshotId,
				ListPosition = pick.Position,
				PassedOver = passed.Count,
				IsHoldover = request?.IsHoldover == true,
				LaborRuleOverride = gate?.RecordsOverride == true
			}, userId);
			if (passed.Any(p => p.Bypassed))
				Audit(departmentId, actor, AuditLogTypes.CallbackOrderOverridden, null, new
				{
					vacancy.StaffingVacancyId,
					list.CallbackListId,
					ChosenUserId = userId,
					ListPosition = pick.Position,
					Bypassed = passed.Where(p => p.Bypassed).Select(p => p.UserId).ToList(),
					OverrideReason = overrideReason
				}, userId);
			Publish(vacancy, VacancyWorkflowChanges.VacancyFilled, campaign, actor?.UserId, nowUtc);
			_hiring.Value.PublishForcedHire(list, vacancy, userId, actor?.UserId, nowUtc);
			await NotifyForcedHireAsync(vacancy, userId, committed);
			return HiringOutcome<ForcedHireResult>.Ok(result);
		}

		private async Task NotifyForcedHireAsync(StaffingVacancy vacancy, string userId, CancellationToken cancellationToken)
		{
			try
			{
				var label = Label(await NamesAsync(vacancy));
				await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, vacancy.DepartmentId, new List<string> { userId },
					(culture, department) => new ContentNoticeDelivery.Notice(
						ShiftCallbacksText.Get("Notice.ForcedHire.Title", culture),
						ShiftCallbacksText.Format("Notice.ForcedHire.Message", culture, string.IsNullOrWhiteSpace(label) ? ShiftCallbacksText.Get("Notice.Seat", culture) : label,
							LocalTime(vacancy.StartsOnUtc, department, culture), LocalTime(vacancy.EndsOnUtc, department, culture))),
					NoticeEventCode + Id(vacancy.StaffingVacancyId), "Hiring assistant: a forced hire notice could not be sent.", cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: a forced hire notice could not be sent.");
			}
		}

		/// <summary>A ranked or posting campaign ran out: when its list's fallback chain ends in a forced hire, the system forces the seat now.</summary>
		private async Task AfterExhaustedAsync(VacancyCampaign campaign, StaffingVacancy vacancy, DateTime nowUtc, CancellationToken cancellationToken)
		{
			if (campaign?.CallbackListId == null || vacancy == null || campaign.FillKind == (int)CallbackFillKinds.Mandatory)
				return;
			try
			{
				if (!await _hiring.Value.IsLicensedAsync(campaign.DepartmentId))
					return;
				var list = await _hiring.Value.FindListAsync(campaign.DepartmentId, campaign.CallbackListId.Value);
				if (list == null)
					return;
				var (_, forcedHireLast) = await _hiring.Value.ResolveChainAsync(list, vacancy, (CallbackFillKinds)campaign.FillKind);
				if (!forcedHireLast)
					return;
				var fresh = await _vacancyRows.GetByIdForDepartmentAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId);
				if (fresh == null || fresh.Status != (int)VacancyStatuses.Open || fresh.StartsOnUtc <= nowUtc)
					return;
				var policy = CallbackListPolicy.FromJson(list.Policy);
				var mandatory = await MandatoryListAsync(fresh, ForcedHireListId(list, policy));
				if (mandatory == null)
					return;
				var outcome = await ForceHireCoreAsync(fresh, mandatory, new ForcedHireRequest { DepartmentId = fresh.DepartmentId, StaffingVacancyId = fresh.StaffingVacancyId },
					null, false, true, nowUtc, cancellationToken);
				if (!outcome.Succeeded)
					Logging.LogInfo($"Hiring assistant: the chain's forced hire for vacancy {fresh.StaffingVacancyId} did not go ahead ({outcome.Error}/{outcome.VacancyError}).");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Hiring assistant: the chain's forced hire failed.");
			}
		}

		#endregion Forced hire

		#region Escalation and auto-start

		/// <summary>
		/// Voluntary ranked callbacks still unfilled at their list's escalation lead: managers are told (Notify) or the running campaign stops and
		/// the seat is forced from the mandatory list (Automatic; managers are told if that fails), then the vacancy is logged Escalated (once: a
		/// vacancy with the record is done; one without it is still pending and the next pass resumes it).
		/// </summary>
		private async Task<int> RunEscalationsAsync(DateTime nowUtc, Func<int, Task<bool>> on, CancellationToken cancellationToken)
		{
			var horizon = TimeSpan.FromHours(CallbackListPolicyRules.MaxEscalationLeadHours + 1);
			var open = await _vacancyRows.GetOpenStartingBeforeAsync(nowUtc + horizon, cancellationToken) ?? new List<StaffingVacancy>();
			var licensed = new Dictionary<int, bool>();
			return await EachAsync(open.Where(v => v != null && v.IsOpen && v.StartsOnUtc > nowUtc).OrderBy(v => v.StartsOnUtc), "escalation", async vacancy =>
			{
				if (!licensed.TryGetValue(vacancy.DepartmentId, out var on2))
					licensed[vacancy.DepartmentId] = on2 = await on(vacancy.DepartmentId) && await _hiring.Value.IsLicensedAsync(vacancy.DepartmentId);
				if (!on2)
					return 0;
				var campaign = (await _campaignRows.GetForVacancyAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId) ?? new List<VacancyCampaign>())
					.Where(c => c != null && c.CallbackListId.HasValue && c.FillKind == (int)CallbackFillKinds.Voluntary)
					.OrderByDescending(c => c.StartedOn).ThenByDescending(c => c.VacancyCampaignId).FirstOrDefault();
				if (campaign == null)
					return 0;
				var list = await _hiring.Value.FindListAsync(vacancy.DepartmentId, campaign.CallbackListId.Value);
				var policy = list == null ? null : CallbackListPolicy.FromJson(list.Policy);
				if (policy == null || policy.EscalationMode == (int)CallbackEscalationModes.None ||
				    vacancy.StartsOnUtc - nowUtc > TimeSpan.FromHours(policy.EscalationLeadHours))
					return 0;
				var log = await _log.GetForVacancyAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId) ?? new List<VacancyOfferEvent>();
				if (log.Any(e => e != null && e.Action == (int)VacancyOfferActions.Escalated))
					return 0;

				// Escalated is the completion record: it is written after the hire or the notice, so a pass cut off part way leaves the
				// vacancy pending and the next pass resumes it (the stop and the forced hire are conditional writes, safe to repeat; the notice
				// can go twice only if the pass dies between sending it and writing the record).
				var forced = false;
				if (policy.EscalationMode == (int)CallbackEscalationModes.Automatic)
				{
					if (campaign.IsRunning)
						await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Stopped, null, (int)VacancyReasonCodes.Escalated, nowUtc, cancellationToken,
							VacancyOfferActions.CampaignStopped);
					var fresh = await _vacancyRows.GetByIdForDepartmentAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId) ?? vacancy;
					var mandatory = fresh.Status == (int)VacancyStatuses.Open ? await MandatoryListAsync(fresh, ForcedHireListId(list, policy)) : null;
					if (mandatory != null)
					{
						var outcome = await ForceHireCoreAsync(fresh, mandatory,
							new ForcedHireRequest { DepartmentId = fresh.DepartmentId, StaffingVacancyId = fresh.StaffingVacancyId }, null, false, true, nowUtc,
							cancellationToken);
						forced = outcome.Succeeded;
					}
				}
				if (!forced)
					await NotifyEscalationAsync(vacancy, cancellationToken);
				await LogAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Escalated, nowUtc, campaign.VacancyCampaignId,
					reasonCode: policy.EscalationMode, cancellationToken: CancellationToken.None);
				return 1;
			}, cancellationToken);
		}

		private async Task NotifyEscalationAsync(StaffingVacancy vacancy, CancellationToken cancellationToken)
		{
			var recipients = await AdminsAsync(vacancy.DepartmentId, await SeatGroupsAsync(vacancy));
			var label = Label(await NamesAsync(vacancy));
			await ContentNoticeDelivery.SendAsync(_communication.Value, _departments, _settings, _profiles, vacancy.DepartmentId, recipients,
				(culture, department) => new ContentNoticeDelivery.Notice(
					ShiftCallbacksText.Get("Notice.Escalation.Title", culture),
					ShiftCallbacksText.Format("Notice.Escalation.Message", culture, string.IsNullOrWhiteSpace(label) ? ShiftCallbacksText.Get("Notice.Seat", culture) : label,
						LocalTime(vacancy.StartsOnUtc, department, culture), LocalTime(vacancy.EndsOnUtc, department, culture))),
				NoticeEventCode + Id(vacancy.StaffingVacancyId), "Hiring assistant: an escalation notice could not be sent.", cancellationToken);
		}

		/// <summary>
		/// Open automatic vacancies (coverage look-ahead, approved time off) with no campaign yet: the first matching voluntary list whose policy
		/// auto-starts that source starts a ranked (or posting) campaign by itself.
		/// </summary>
		private async Task<int> RunAutoStartsAsync(DateTime nowUtc, Func<int, Task<bool>> on, CancellationToken cancellationToken)
		{
			var open = await _vacancyRows.GetOpenStartingBeforeAsync(nowUtc + TimeSpan.FromDays(14), cancellationToken) ?? new List<StaffingVacancy>();
			var licensed = new Dictionary<int, bool>();
			return await EachAsync(open.Where(v => v != null && v.Status == (int)VacancyStatuses.Open && !v.VacancyCampaignId.HasValue &&
			                                       v.StartsOnUtc > nowUtc.AddMinutes(15) &&
			                                       (v.Source == (int)VacancySources.Analyzer || v.Source == (int)VacancySources.TimeOff))
				.OrderBy(v => v.StartsOnUtc), "auto-start", async vacancy =>
			{
				if (!licensed.TryGetValue(vacancy.DepartmentId, out var allowed))
					licensed[vacancy.DepartmentId] = allowed = await on(vacancy.DepartmentId) && await _hiring.Value.IsLicensedAsync(vacancy.DepartmentId);
				if (!allowed)
					return 0;
				if ((await _campaignRows.GetForVacancyAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId) ?? new List<VacancyCampaign>()).Count > 0)
					return 0; // a manager ran (or stopped) one; never restart by itself
				var flag = vacancy.Source == (int)VacancySources.Analyzer ? CallbackAutoStartSources.Analyzer : CallbackAutoStartSources.TimeOff;
				var list = (await _hiring.Value.MatchListsAsync(vacancy, CallbackFillKinds.Voluntary) ?? new List<CallbackList>())
					.FirstOrDefault(l => (CallbackListPolicy.FromJson(l.Policy).AutoStart & (int)flag) != 0);
				if (list == null)
					return 0;
				var request = new RankedCampaignRequest
				{
					DepartmentId = vacancy.DepartmentId,
					StaffingVacancyIds = new List<int> { vacancy.StaffingVacancyId },
					CallbackListId = list.CallbackListId,
					FillKind = (int)CallbackFillKinds.Voluntary
				};
				var (error, plan) = await PlanAsync(request, new List<StaffingVacancy> { vacancy }, null, nowUtc, cancellationToken);
				if (error != HiringErrors.None)
					return 0;
				var outcome = await StartPlanAsync(plan, null, nowUtc, cancellationToken);
				return outcome.Succeeded ? 1 : 0;
			}, cancellationToken);
		}

		#endregion Escalation and auto-start
	}
}
