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
			var (planError, plan) = await PlanAsync(request, vacancies, userId, now, cancellationToken);
			if (planError != HiringErrors.None)
				return planError == HiringErrors.Vacancy
					? HiringOutcome<RankedCampaignPreview>.FromVacancy(VacancyErrors.RosterUnavailable)
					: HiringOutcome<RankedCampaignPreview>.Fail(planError);

			var seat = plan.Seats[0];
			var delivery = BuildPreview(seat.Vacancy, plan.Settings, plan.Budget, seat.Ordered, now);
			return HiringOutcome<RankedCampaignPreview>.Ok(new RankedCampaignPreview
			{
				List = plan.List,
				Mode = plan.Mode,
				Chain = plan.Chain,
				Candidates = seat.Ordered.Where(c => !c.IsSkipped).ToList(),
				Skipped = seat.Ordered.Where(c => c.IsSkipped).ToList(),
				PostingClosesOnUtc = plan.PostingClosesOnUtc,
				Delivery = delivery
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
		/// The plan of a ranked or posting start: the list (asked for, else the first matching), its fallback chain ranked for the first vacancy,
		/// and for every vacancy the list members in chain order with SM5's checks (skips keep their reason; exempt members are skipped Exempt).
		/// Ranked waves follow the list (one member per wave by default) and start again at each new list or tier; a posting offers everyone at once.
		/// </summary>
		private async Task<(HiringErrors Error, RankedPlan Plan)> PlanAsync(RankedCampaignRequest request, List<StaffingVacancy> vacancies, string actorUserId,
			DateTime nowUtc, CancellationToken cancellationToken)
		{
			var primary = vacancies[0];
			var fillKind = (CallbackFillKinds)request.FillKind;
			var matches = await _hiring.Value.MatchListsAsync(primary, fillKind) ?? new List<CallbackList>();
			var list = request.CallbackListId.HasValue ? matches.FirstOrDefault(l => l.CallbackListId == request.CallbackListId.Value) : matches.FirstOrDefault();
			if (list == null)
				return (request.CallbackListId.HasValue ? HiringErrors.ListMismatch : HiringErrors.NotFound, null);

			var plan = new RankedPlan { List = list, Policy = CallbackListPolicy.FromJson(list.Policy), FillKind = request.FillKind };
			plan.Mode = request.Mode ?? plan.Policy.CampaignMode;
			if (plan.Mode != (int)VacancyCampaignModes.Ranked && plan.Mode != (int)VacancyCampaignModes.Posting)
				plan.Mode = (int)VacancyCampaignModes.Ranked;
			var (chain, _) = await _hiring.Value.ResolveChainAsync(list, primary);
			plan.Chain = chain ?? new List<CallbackList> { list };
			foreach (var link in plan.Chain)
			{
				var ranking = await _hiring.Value.RankForVacancyAsync(primary.DepartmentId, link.CallbackListId, primary, actorUserId, cancellationToken);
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
					Status = (int)VacancyCampaignStatuses.Running,
					Channels = plan.Settings.Channels,
					WaveSize = plan.Settings.WaveSize,
					WaveMinutes = plan.Settings.WaveMinutes,
					OfferMinutes = plan.Settings.OfferMinutes,
					CurrentWave = 0,
					// Not due until the snapshots are sealed (below).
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
					await _campaignRows.TryEndAsync(departmentId, campaign.VacancyCampaignId, (int)VacancyCampaignStatuses.Stopped, actor?.UserId, null, nowUtc,
						cancellationToken);
					continue;
				}
				vacancy.Status = (int)VacancyStatuses.Offering;
				vacancy.VacancyCampaignId = campaign.VacancyCampaignId;

				// The evidence first: each chain list's ranking as used, sealed.
				var snapshots = new Dictionary<int, int?>();
				foreach (var ranking in plan.Rankings)
				{
					var snapshot = await _hiring.Value.SnapshotAsync(ranking, CallbackSnapshotPurposes.CampaignStart, vacancy.StaffingVacancyId,
						campaign.VacancyCampaignId, actor?.UserId, cancellationToken);
					snapshots[ranking.List.CallbackListId] = snapshot?.CallbackListSnapshotId;
				}
				campaign.CallbackListSnapshotId = snapshots.TryGetValue(plan.List.CallbackListId, out var own) ? own : null;
				campaign.NextWaveOnUtc = nowUtc;
				campaign = await _campaignRows.UpdateAsync(campaign, cancellationToken, true) ?? campaign;

				var offers = new List<VacancyOffer>();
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

		public async Task<List<MyVacancyOffer>> GetBatchOffersAsync(int departmentId, string batchKey, string userId)
		{
			var result = new List<MyVacancyOffer>();
			if (string.IsNullOrWhiteSpace(batchKey) || string.IsNullOrWhiteSpace(userId) || !await IsEnabledAsync(departmentId))
				return result;
			var now = DateTime.UtcNow;
			foreach (var campaign in await _campaignRows.GetForBatchAsync(departmentId, batchKey) ?? new List<VacancyCampaign>())
			{
				if (campaign == null || campaign.DepartmentId != departmentId || !campaign.IsRunning)
					continue;
				var offer = (await _offerRows.GetForCampaignAsync(departmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>())
					.FirstOrDefault(o => Same(o.UserId, userId) && (o.Status == (int)VacancyOfferStatuses.Sent || o.Status == (int)VacancyOfferStatuses.Bid) &&
					                     (!o.ExpiresOn.HasValue || o.ExpiresOn.Value > now));
				if (offer == null)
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
					var (siblings, seats) = await BatchOffersAsync(campaign, offer.UserId);
					if (siblings.Any(o => o.VacancyOfferId != offer.VacancyOfferId && OpenOfferStatuses.Contains(o.Status)))
						return; // charged when the member's last open offer of the batch resolves
					if (siblings.Any(o => o.Status == (int)VacancyOfferStatuses.Accepted))
						return;
					kind = siblings.Any(o => o.Status == (int)VacancyOfferStatuses.Declined) ? CallbackChargeKinds.Declined
						: siblings.Any(o => o.Status == (int)VacancyOfferStatuses.Bounced) ? CallbackChargeKinds.ContactError
						: kind;
					foreach (var sibling in siblings.Where(o => o.Status != (int)VacancyOfferStatuses.Skipped))
						if (seats.TryGetValue(sibling.StaffingVacancyId, out var seat))
							highest = Math.Max(highest, CallbackListEngine.HoursOf(seat.StartsOnUtc, seat.EndsOnUtc));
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

		/// <summary>The member's offers across a campaign's batch (fresh) and the batch's vacancies.</summary>
		private async Task<(List<VacancyOffer> Offers, Dictionary<int, StaffingVacancy> Vacancies)> BatchOffersAsync(VacancyCampaign campaign, string userId)
		{
			var offers = new List<VacancyOffer>();
			var vacancies = new Dictionary<int, StaffingVacancy>();
			var campaigns = string.IsNullOrWhiteSpace(campaign?.BatchKey)
				? new List<VacancyCampaign> { campaign }
				: await _campaignRows.GetForBatchAsync(campaign.DepartmentId, campaign.BatchKey) ?? new List<VacancyCampaign>();
			foreach (var row in campaigns.Where(c => c != null && c.DepartmentId == campaign.DepartmentId))
			{
				offers.AddRange((await _offerRows.GetForCampaignAsync(row.DepartmentId, row.VacancyCampaignId) ?? new List<VacancyOffer>())
					.Where(o => o != null && Same(o.UserId, userId)));
				if (!vacancies.ContainsKey(row.StaffingVacancyId))
				{
					var vacancy = await _vacancyRows.GetByIdForDepartmentAsync(row.DepartmentId, row.StaffingVacancyId);
					if (vacancy != null)
						vacancies[row.StaffingVacancyId] = vacancy;
				}
			}
			return (offers, vacancies);
		}

		/// <summary>True when the member already holds a delivered offer elsewhere in the batch (this one is marked sent without a message).</summary>
		private async Task<bool> HeardInBatchAsync(VacancyCampaign campaign, VacancyOffer offer)
		{
			if (string.IsNullOrWhiteSpace(campaign?.BatchKey))
				return false;
			var (siblings, _) = await BatchOffersAsync(campaign, offer.UserId);
			return siblings.Any(o => o.VacancyOfferId != offer.VacancyOfferId && o.ChannelsSent > 0 &&
			                         (o.Status == (int)VacancyOfferStatuses.Sent || o.Status == (int)VacancyOfferStatuses.Bid));
		}

		/// <summary>Closes the member's other open offers of the batch with <paramref name="toStatus"/> (each logged). Returns how many.</summary>
		private async Task<int> CloseBatchSiblingsAsync(VacancyCampaign campaign, VacancyOffer offer, VacancyOfferStatuses toStatus, DateTime nowUtc,
			CancellationToken cancellationToken)
		{
			if (string.IsNullOrWhiteSpace(campaign?.BatchKey))
				return 0;
			var closed = 0;
			var (siblings, _) = await BatchOffersAsync(campaign, offer.UserId);
			foreach (var sibling in siblings.Where(o => o.VacancyOfferId != offer.VacancyOfferId && OpenOfferStatuses.Contains(o.Status)))
			{
				var to = toStatus == VacancyOfferStatuses.Declined && sibling.Status != (int)VacancyOfferStatuses.Sent ? VacancyOfferStatuses.Withdrawn : toStatus;
				if (!await _offerRows.TryTransitionAsync(sibling.DepartmentId, sibling.VacancyOfferId, sibling.Status, (int)to, nowUtc, null, cancellationToken))
					continue;
				sibling.Status = (int)to;
				closed++;
				await LogAsync(sibling.DepartmentId, sibling.StaffingVacancyId,
					to == VacancyOfferStatuses.Declined ? VacancyOfferActions.Declined : VacancyOfferActions.Withdrawn, nowUtc, offer: sibling,
					actorUserId: to == VacancyOfferStatuses.Declined ? offer.UserId : null, cancellationToken: cancellationToken);
			}
			return closed;
		}

		#endregion Ledger hooks

		#region Posting awards

		/// <summary>
		/// Postings whose bidding closed: the bidders in list order, each checked again (rostered, on leave, a labor block); the first who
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
				if (!await _vacancyRows.TryFillAsync(departmentId, vacancy.StaffingVacancyId, bid.UserId, (int)VacancyFillMethods.Offer, nowUtc, bid.UserId,
					    cancellationToken))
					break; // filled another way meanwhile; the sweep ends the campaign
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

			if (!await _offerRows.TryTransitionAsync(departmentId, winner.VacancyOfferId, (int)VacancyOfferStatuses.Bid, (int)VacancyOfferStatuses.Accepted, nowUtc,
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
			await AssignAsync(vacancy, winner.UserId, campaign.StartedByUserId, cancellationToken);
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
			var offersSent = (await _offerRows.GetForCampaignAsync(departmentId, campaign.VacancyCampaignId) ?? new List<VacancyOffer>()).Count(o => o.SentOn.HasValue);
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
			return await ForceHireCoreAsync(vacancy, list, request, null, true, DateTime.UtcNow, cancellationToken);
		}

		public async Task<HiringOutcome<ForcedHireResult>> ForceHireAsync(ForcedHireRequest request, VacancyActor actor, CancellationToken cancellationToken = default)
		{
			var (error, outcome, vacancy, list) = await ForcedHireTargetAsync(request, actor?.UserId);
			if (error != HiringErrors.None)
				return outcome;
			return await ForceHireCoreAsync(vacancy, list, request, actor, false, DateTime.UtcNow, cancellationToken);
		}

		/// <summary>
		/// The vacancy (managed by the actor, open, not over) and the mandatory list (asked for, else the vacancy's first matching one). Forced
		/// hire needs Manage Callback Lists (shifts plan §9: the permission covers forced hire) on top of Manage Vacancies on the vacancy, a
		/// licensed add-on and the actor's seat.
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
			if (!vacancy.IsOpen)
				return (HiringErrors.Vacancy, HiringOutcome<ForcedHireResult>.FromVacancy(VacancyErrors.NotOpen), null, null);
			// A holdover keeps someone past the end of their shift: the seat may already have started; otherwise it must not have.
			if (vacancy.EndsOnUtc <= now || (!request.IsHoldover && vacancy.StartsOnUtc <= now))
				return (HiringErrors.Vacancy, HiringOutcome<ForcedHireResult>.FromVacancy(VacancyErrors.AlreadyStarted), null, null);

			var list = await MandatoryListAsync(vacancy, request.CallbackListId);
			if (list == null)
				return (request.CallbackListId.HasValue ? HiringErrors.ListMismatch : HiringErrors.NotFound,
					Fail(request.CallbackListId.HasValue ? HiringErrors.ListMismatch : HiringErrors.NotFound), vacancy, null);
			return (HiringErrors.None, null, vacancy, list);
		}

		private async Task<CallbackList> MandatoryListAsync(StaffingVacancy vacancy, int? callbackListId)
		{
			if (callbackListId.HasValue)
			{
				var list = await _hiring.Value.FindListAsync(vacancy.DepartmentId, callbackListId.Value);
				return list != null && list.IsActive && (list.FillKinds & (int)CallbackFillKinds.Mandatory) != 0 ? list : null;
			}
			return (await _hiring.Value.MatchListsAsync(vacancy, CallbackFillKinds.Mandatory) ?? new List<CallbackList>()).FirstOrDefault();
		}

		/// <summary>
		/// Forced hire from a mandatory list: the next member (in list order, passing over members who cannot take the seat, each with the reason),
		/// or the chosen member with an override reason (eligible members above are bypassed). <paramref name="preview"/>: no writes. A system
		/// forced hire (escalation, the chain's last step; null actor) takes no chosen member and passes over anyone a labor rule stops.
		/// </summary>
		private async Task<HiringOutcome<ForcedHireResult>> ForceHireCoreAsync(StaffingVacancy vacancy, CallbackList list, ForcedHireRequest request,
			VacancyActor actor, bool preview, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var departmentId = vacancy.DepartmentId;
			var ranking = await _hiring.Value.RankForVacancyAsync(departmentId, list.CallbackListId, vacancy, actor?.UserId, cancellationToken);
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

			var chosen = string.IsNullOrWhiteSpace(request?.ChosenUserId) ? null : request.ChosenUserId.Trim();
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
				if (reason == VacancySkipReasons.NotRested && actor != null)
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
			if (!await _vacancyRows.TryFillAsync(departmentId, vacancy.StaffingVacancyId, userId, (int)VacancyFillMethods.ForcedHire, nowUtc, actor?.UserId,
				    cancellationToken))
				return HiringOutcome<ForcedHireResult>.FromVacancy(VacancyErrors.NotOpen);
			vacancy.Status = (int)VacancyStatuses.Filled;
			vacancy.FilledByUserId = userId;
			vacancy.FilledVia = (int)VacancyFillMethods.ForcedHire;
			vacancy.FilledOn = nowUtc;
			if (gate != null)
			{
				try
				{
					await _labor.Value.CompleteGateAsync(gate, actor?.UserId, cancellationToken);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, "Hiring assistant: the labor rule override of a forced hire could not be recorded.");
				}
			}

			// The ledger: every member passed over with the reason, then the forced hire (no hours by default).
			foreach (var line in passed)
				await _hiring.Value.RecordOutcomeAsync(departmentId, list.CallbackListId, line.UserId,
					line.Bypassed ? CallbackChargeKinds.Bypassed : CallbackChargeKinds.Skipped, vacancy, null, null, snapshot?.CallbackListSnapshotId,
					line.Bypassed ? overrideReason : (int)line.SkipReason, actor?.UserId, 0m, CallbackChargeFlags.Mandatory, cancellationToken);
			await _hiring.Value.RecordOutcomeAsync(departmentId, list.CallbackListId, userId, CallbackChargeKinds.ForcedHire, vacancy, null, null,
				snapshot?.CallbackListSnapshotId, passed.Any(p => p.Bypassed) ? overrideReason : (int?)null, actor?.UserId, 0m, CallbackChargeFlags.Mandatory,
				cancellationToken);

			await AssignAsync(vacancy, userId, actor?.UserId, cancellationToken);
			await LogAsync(departmentId, vacancy.StaffingVacancyId, VacancyOfferActions.ForcedHire, nowUtc, runningCampaignId, userId: userId,
				reasonCode: passed.Any(p => p.Bypassed) ? overrideReason : (int?)null, actorUserId: actor?.UserId, cancellationToken: cancellationToken);

			VacancyCampaign campaign = null;
			if (runningCampaignId.HasValue)
			{
				campaign = await _campaignRows.GetByIdForDepartmentAsync(departmentId, runningCampaignId.Value);
				if (campaign != null && campaign.IsRunning)
					await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Filled, actor?.UserId, null, nowUtc, cancellationToken);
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
			await NotifyForcedHireAsync(vacancy, userId, cancellationToken);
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
				var (_, forcedHireLast) = await _hiring.Value.ResolveChainAsync(list, vacancy);
				if (!forcedHireLast)
					return;
				var fresh = await _vacancyRows.GetByIdForDepartmentAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId);
				if (fresh == null || fresh.Status != (int)VacancyStatuses.Open || fresh.StartsOnUtc <= nowUtc)
					return;
				var policy = CallbackListPolicy.FromJson(list.Policy);
				var mandatory = await MandatoryListAsync(fresh, policy.MandatoryListId);
				if (mandatory == null)
					return;
				var outcome = await ForceHireCoreAsync(fresh, mandatory, new ForcedHireRequest { DepartmentId = fresh.DepartmentId, StaffingVacancyId = fresh.StaffingVacancyId },
					null, false, nowUtc, cancellationToken);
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
		/// Voluntary ranked callbacks still unfilled at their list's escalation lead: logged once per vacancy (Escalated), then managers are told
		/// (Notify) or the running campaign stops and the seat is forced from the mandatory list (Automatic; managers are told if that fails).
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

				await LogAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId, VacancyOfferActions.Escalated, nowUtc, campaign.VacancyCampaignId,
					reasonCode: policy.EscalationMode, cancellationToken: cancellationToken);
				var forced = false;
				if (policy.EscalationMode == (int)CallbackEscalationModes.Automatic)
				{
					if (campaign.IsRunning)
						await EndCampaignAsync(campaign, vacancy, VacancyCampaignStatuses.Stopped, null, (int)VacancyReasonCodes.Escalated, nowUtc, cancellationToken,
							VacancyOfferActions.CampaignStopped);
					var fresh = await _vacancyRows.GetByIdForDepartmentAsync(vacancy.DepartmentId, vacancy.StaffingVacancyId) ?? vacancy;
					var mandatory = fresh.Status == (int)VacancyStatuses.Open ? await MandatoryListAsync(fresh, policy.MandatoryListId) : null;
					if (mandatory != null)
					{
						var outcome = await ForceHireCoreAsync(fresh, mandatory,
							new ForcedHireRequest { DepartmentId = fresh.DepartmentId, StaffingVacancyId = fresh.StaffingVacancyId }, null, false, nowUtc, cancellationToken);
						forced = outcome.Succeeded;
					}
				}
				if (!forced)
					await NotifyEscalationAsync(vacancy, cancellationToken);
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
