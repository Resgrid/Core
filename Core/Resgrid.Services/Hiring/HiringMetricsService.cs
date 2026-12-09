using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;

namespace Resgrid.Services
{
	/// <summary>
	/// Fill and equalization metrics from the charge ledger (shifts plan §4.11). System reads with no actor: the pages and the v4 API authorize
	/// first (Manage Callback Lists), and SM9 labor analytics reads these through <see cref="IHiringMetricsService"/>.
	/// </summary>
	public class HiringMetricsService : IHiringMetricsService
	{
		private readonly ICallbackListsRepository _lists;
		private readonly ICallbackListChargesRepository _ledger;
		private readonly IStaffingVacanciesRepository _vacancies;
		private readonly IVacancyCampaignsRepository _campaigns;
		private readonly IRankWeightsRepository _ranks;
		private readonly IDepartmentsService _departments;
		private readonly ICallbackHoursSource _worked;
		private readonly ICallbackListMembersRepository _members;

		public HiringMetricsService(ICallbackListsRepository lists, ICallbackListChargesRepository ledger, IStaffingVacanciesRepository vacancies,
			IVacancyCampaignsRepository campaigns, IRankWeightsRepository ranks, IDepartmentsService departments, ICallbackHoursSource worked,
			ICallbackListMembersRepository members)
		{
			_lists = lists;
			_ledger = ledger;
			_vacancies = vacancies;
			_campaigns = campaigns;
			_ranks = ranks;
			_departments = departments;
			_worked = worked;
			_members = members;
		}

		public async Task<HiringFillMetrics> GetFillMetricsAsync(int departmentId, DateTime fromUtc, DateTime toUtc, int? callbackListId = null,
			CancellationToken cancellationToken = default)
		{
			var metrics = new HiringFillMetrics { FromUtc = fromUtc, ToUtc = toUtc, CallbackListId = callbackListId };
			if (departmentId <= 0 || toUtc <= fromUtc)
				return metrics;
			var rows = (await _ledger.GetOccurredBetweenAsync(departmentId, fromUtc, toUtc, cancellationToken) ?? new List<CallbackListCharge>())
				.Where(r => r != null && r.DepartmentId == departmentId && (!callbackListId.HasValue || r.CallbackListId == callbackListId.Value)).ToList();
			var voided = new HashSet<int>(rows.Where(r => r.Kind == (int)CallbackChargeKinds.Correction && r.CorrectsChargeId.HasValue &&
			                                              (r.Flags & (int)CallbackChargeFlags.Void) != 0).Select(r => r.CorrectsChargeId.Value));
			var live = rows.Where(r => r.Kind != (int)CallbackChargeKinds.Correction && !voided.Contains(r.CallbackListChargeId)).ToList();
			// An hours correction adjusts the row it corrects (as the ledger fold does); the hours stay with that row's vacancy and member.
			var adjustments = rows.Where(r => r.Kind == (int)CallbackChargeKinds.Correction && r.CorrectsChargeId.HasValue && (r.Flags & (int)CallbackChargeFlags.Void) == 0)
				.GroupBy(r => r.CorrectsChargeId.Value).ToDictionary(g => g.Key, g => g.Sum(r => r.Hours));

			int Count(CallbackChargeKinds kind) => live.Count(r => r.Kind == (int)kind);
			metrics.Offers = Count(CallbackChargeKinds.Offered);
			metrics.Accepted = Count(CallbackChargeKinds.Accepted);
			metrics.Declined = Count(CallbackChargeKinds.Declined);
			metrics.NoAnswer = Count(CallbackChargeKinds.NoAnswer);
			metrics.ContactErrors = Count(CallbackChargeKinds.ContactError);
			metrics.Skipped = Count(CallbackChargeKinds.Skipped);
			metrics.Bypassed = Count(CallbackChargeKinds.Bypassed);

			// The vacancies the lists worked on in the window.
			var vacancies = new Dictionary<int, StaffingVacancy>();
			foreach (var vacancyId in live.Where(r => r.StaffingVacancyId.HasValue).Select(r => r.StaffingVacancyId.Value).Distinct())
			{
				cancellationToken.ThrowIfCancellationRequested();
				var vacancy = await _vacancies.GetByIdForDepartmentAsync(departmentId, vacancyId);
				if (vacancy != null && vacancy.DepartmentId == departmentId)
					vacancies[vacancyId] = vacancy;
			}
			metrics.Vacancies = vacancies.Count;
			var postingCampaigns = new Dictionary<int, bool>();
			var hoursToFill = new List<double>();
			foreach (var vacancy in vacancies.Values)
			{
				if (vacancy.Status == (int)VacancyStatuses.Filled)
				{
					metrics.Filled++;
					switch ((VacancyFillMethods)(vacancy.FilledVia ?? (int)VacancyFillMethods.Manual))
					{
						case VacancyFillMethods.ForcedHire:
							metrics.ForcedHires++;
							break;
						case VacancyFillMethods.Offer:
							var posting = false;
							if (vacancy.VacancyCampaignId.HasValue && !postingCampaigns.TryGetValue(vacancy.VacancyCampaignId.Value, out posting))
							{
								var campaign = await _campaigns.GetByIdForDepartmentAsync(departmentId, vacancy.VacancyCampaignId.Value);
								postingCampaigns[vacancy.VacancyCampaignId.Value] = posting = campaign?.Mode == (int)VacancyCampaignModes.Posting;
							}
							if (posting)
								metrics.FilledByPosting++;
							else
								metrics.FilledVoluntary++;
							break;
					}
					if (vacancy.FilledOn.HasValue && vacancy.FilledOn.Value >= vacancy.CreatedOn)
						hoursToFill.Add((vacancy.FilledOn.Value - vacancy.CreatedOn).TotalHours);
				}
				else if (vacancy.Status == (int)VacancyStatuses.Expired)
					metrics.Unfilled++;
			}
			var closed = metrics.Filled + metrics.Unfilled;
			metrics.FillRate = closed == 0 ? (decimal?)null : Math.Round((decimal)metrics.Filled / closed, 4);
			metrics.MedianHoursToFill = Median(hoursToFill);
			metrics.OffersPerFill = metrics.Filled == 0 ? (decimal?)null : Math.Round((decimal)metrics.Offers / metrics.Filled, 2);

			// Response time: an offer's Offered row to its answer row (both carry the offer id).
			var sent = live.Where(r => r.Kind == (int)CallbackChargeKinds.Offered && r.VacancyOfferId.HasValue)
				.GroupBy(r => r.VacancyOfferId.Value).ToDictionary(g => g.Key, g => g.Min(r => r.OccurredUtc));
			var minutes = live.Where(r => (r.Kind == (int)CallbackChargeKinds.Accepted || r.Kind == (int)CallbackChargeKinds.Declined) && r.VacancyOfferId.HasValue &&
			                              sent.ContainsKey(r.VacancyOfferId.Value))
				.Select(r => (r.OccurredUtc - sent[r.VacancyOfferId.Value]).TotalMinutes).Where(m => m >= 0).ToList();
			metrics.MedianResponseMinutes = Median(minutes);

			// Hours offered and charged by rank (the rank order: sort weight, lower first, as SM8 reads it; no rank last).
			var ranks = (await _ranks.GetRanksAsync(departmentId) ?? new List<RankWeight>()).GroupBy(r => r.RankId).ToDictionary(g => g.Key, g => g.First());
			var rankOf = new Dictionary<string, int>(await _ranks.GetMemberRanksAsync(departmentId) ?? new Dictionary<string, int>(), StringComparer.OrdinalIgnoreCase);
			var byRank = new Dictionary<int, HiringRankHours>();
			var members = new Dictionary<int, HashSet<string>>();
			foreach (var row in live.Where(r => !string.IsNullOrWhiteSpace(r.UserId)))
			{
				var key = rankOf.TryGetValue(row.UserId, out var rankId) && ranks.ContainsKey(rankId) ? rankId : 0;
				if (!byRank.TryGetValue(key, out var line))
				{
					ranks.TryGetValue(key, out var rank);
					byRank[key] = line = new HiringRankHours { RankId = key == 0 ? (int?)null : key, RankName = rank?.Name, SortWeight = rank?.SortWeight ?? 0 };
					members[key] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				}
				members[key].Add(row.UserId);
				if (row.Kind == (int)CallbackChargeKinds.Offered && row.StaffingVacancyId.HasValue && vacancies.TryGetValue(row.StaffingVacancyId.Value, out var vacancy))
					line.HoursOffered += CallbackListEngine.HoursOf(vacancy.StartsOnUtc, vacancy.EndsOnUtc);
				line.HoursCharged += row.Hours + (adjustments.TryGetValue(row.CallbackListChargeId, out var adjustment) ? adjustment : 0m);
			}
			foreach (var pair in byRank)
				pair.Value.Members = members[pair.Key].Count;
			metrics.ByRank = byRank.Values.OrderBy(r => r.RankId.HasValue ? 0 : 1).ThenBy(r => r.SortWeight).ThenBy(r => r.RankName, StringComparer.OrdinalIgnoreCase)
				.ToList();
			return metrics;
		}

		public async Task<CallbackEqualization> GetEqualizationAsync(int departmentId, int callbackListId, DateTime asOfUtc,
			CancellationToken cancellationToken = default)
		{
			var list = await _lists.GetByIdForDepartmentAsync(departmentId, callbackListId);
			if (list == null || list.DepartmentId != departmentId)
				return null;
			var policy = CallbackListPolicy.FromJson(list.Policy);
			var rows = (await _ledger.GetForListAsync(departmentId, callbackListId, cancellationToken) ?? new List<CallbackListCharge>())
				.Where(r => r.OccurredUtc <= asOfUtc).ToList();
			var fold = CallbackListLedger.Fold(rows);
			var result = new CallbackEqualization
			{
				CallbackListId = list.CallbackListId,
				ListName = list.Name,
				AsOfUtc = asOfUtc,
				PeriodStartedOn = fold.PeriodStartedOn
			};

			var worked = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
			var countsWorked = policy.Style == (int)CallbackListStyles.HoursBased && policy.HoursBasis == (int)CallbackHoursBases.ChargedPlusWorked;
			if (countsWorked)
			{
				var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
				DateTime Local(DateTime utc) => (department == null ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc).TimeConverter(department)).Date;
				// The exclusive end is the day after the as-of day; the last representable day has none, so it ends at its own end.
				var asOfDay = Local(asOfUtc);
				var untilDay = asOfDay < DateTime.MaxValue.Date ? asOfDay.AddDays(1) : DateTime.MaxValue;
				foreach (var pair in await _worked.GetWorkedHoursAsync(departmentId, Local(fold.PeriodStartedOn ?? list.CreatedOn), untilDay,
					         cancellationToken) ?? new Dictionary<string, decimal>())
					worked[pair.Key] = pair.Value;
			}
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var person in await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				if (person != null)
					names[person.UserId] = person.Name;

			// Positions follow the list's policy (tiers, hours, seniority or rotation) as the list detail ranks them, not the ledger's insertion
			// order; the seed is the one the ledger placed the member with. Exempt members are listed after the ranking with no position.
			var config = new Dictionary<string, CallbackListMember>(StringComparer.OrdinalIgnoreCase);
			foreach (var row in await _members.GetForListAsync(departmentId, callbackListId) ?? new List<CallbackListMember>())
				if (row != null && !string.IsNullOrWhiteSpace(row.UserId))
					config[row.UserId] = row;
			long SeedOf(string userId) => fold.SeedKeys.TryGetValue(userId, out var key) ? key
				: (CallbackSeedSources)policy.SeedSource == CallbackSeedSources.LeastSeniorFirst ? long.MinValue + 1 : long.MaxValue - 1;
			var ranked = CallbackListEngine.Rank(policy, fold, fold.Order.Select(userId => new CallbackRankInput
			{
				UserId = userId,
				Name = names.TryGetValue(userId, out var name) ? name : userId,
				Tier = config.TryGetValue(userId, out var member) ? member.Tier : 1,
				SeedKey = SeedOf(userId),
				WorkedHours = worked.TryGetValue(userId, out var w) ? w : 0m
			}));
			var position = 0;
			var exempt = new List<CallbackListLine>();
			foreach (var entry in ranked)
			{
				var isExempt = config.TryGetValue(entry.UserId, out var member) && member.IsExempt;
				var line = new CallbackListLine
				{
					Position = isExempt ? 0 : ++position,
					UserId = entry.UserId,
					Name = entry.Name ?? entry.UserId,
					Tier = entry.Tier,
					ChargedHours = entry.ChargedHours,
					WorkedHours = entry.WorkedHours,
					Hours = entry.RankHours,
					IsExempt = isExempt,
					ExemptReasonCode = isExempt ? member.ExemptReasonCode : 0,
					LastChargedOn = entry.LastChargedOn
				};
				if (isExempt)
					exempt.Add(line);
				else
					result.Members.Add(line);
			}
			result.Members.AddRange(exempt);
			var (spread, deviation) = CallbackListEngine.Equalization(result.Members.Select(m => m.Hours));
			result.Spread = spread;
			result.StandardDeviation = deviation;
			result.Average = result.Members.Count == 0 ? 0m : Math.Round(result.Members.Average(m => m.Hours), 2, MidpointRounding.AwayFromZero);
			return result;
		}

		private static double? Median(List<double> values)
		{
			if (values == null || values.Count == 0)
				return null;
			var sorted = values.OrderBy(v => v).ToList();
			var mid = sorted.Count / 2;
			return Math.Round(sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2, 1);
		}
	}
}
