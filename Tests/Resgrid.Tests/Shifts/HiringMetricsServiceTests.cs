using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.Vacancies;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// SM6 fill metrics by rank: the rank order is the sort weight, lower first (D11, as SM8 reads it), equal weights by name, and members with
	/// no rank (or a rank that is not the department's) last in one line.
	/// </summary>
	[TestFixture]
	public class HiringMetricsServiceTests
	{
		private const int Dept = 7;
		private const int ListId = 3;
		private const int VacancyId = 100;
		private static readonly DateTime From = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

		[Test]
		public async Task Hours_by_rank_go_in_rank_order_lower_sort_weight_first_with_no_rank_last()
		{
			var ledger = new FakeCallbackLedger();
			async Task Row(string userId, CallbackChargeKinds kind, decimal hours = 0m) =>
				await ledger.AppendAsync(new CallbackListCharge
				{
					DepartmentId = Dept, CallbackListId = ListId, UserId = userId, Kind = (int)kind, Hours = hours, StaffingVacancyId = VacancyId,
					OccurredUtc = From.AddDays(1)
				});
			foreach (var user in new[] { "ff-1", "capt", "none", "chief", "batt", "ff-2", "gone" })
				await Row(user, CallbackChargeKinds.Offered);
			await Row("ff-1", CallbackChargeKinds.Declined, 12m);
			await Row("none", CallbackChargeKinds.Declined, 12m);

			var vacancies = new Mock<IStaffingVacanciesRepository>();
			vacancies.Setup(v => v.GetByIdForDepartmentAsync(Dept, VacancyId)).ReturnsAsync(new StaffingVacancy
			{
				StaffingVacancyId = VacancyId, DepartmentId = Dept, StartsOnUtc = From.AddDays(2), EndsOnUtc = From.AddDays(2).AddHours(12),
				Status = (int)VacancyStatuses.Open, CreatedOn = From
			});
			var ranks = new Mock<IRankWeightsRepository>();
			// The repository reads in rank order; the service must not depend on it.
			ranks.Setup(r => r.GetRanksAsync(Dept)).ReturnsAsync(new List<RankWeight>
			{
				new RankWeight { RankId = 4, Name = "Firefighter", SortWeight = 90 },
				new RankWeight { RankId = 2, Name = "Captain", SortWeight = 50 },
				new RankWeight { RankId = 1, Name = "Chief", SortWeight = 10 },
				new RankWeight { RankId = 3, Name = "battalion", SortWeight = 50 }
			});
			ranks.Setup(r => r.GetMemberRanksAsync(Dept)).ReturnsAsync(new Dictionary<string, int>
			{
				["FF-1"] = 4, ["ff-2"] = 4, ["capt"] = 2, ["chief"] = 1, ["batt"] = 3, ["gone"] = 99
			});
			var service = new HiringMetricsService(new Mock<ICallbackListsRepository>().Object, ledger, vacancies.Object,
				new Mock<IVacancyCampaignsRepository>().Object, ranks.Object, new Mock<IDepartmentsService>().Object, new Mock<ICallbackHoursSource>().Object,
				new Mock<ICallbackListMembersRepository>().Object);

			var metrics = await service.GetFillMetricsAsync(Dept, From, From.AddDays(30));

			metrics.ByRank.Select(r => r.RankName).Should().Equal(new[] { "Chief", "battalion", "Captain", "Firefighter", null },
				"the lowest sort weight is the highest rank; equal weights go by name; no rank last");
			metrics.ByRank.Select(r => r.RankId).Should().Equal(1, 3, 2, 4, null);
			metrics.ByRank.Select(r => r.SortWeight).Should().Equal(10, 50, 50, 90, 0);
			metrics.ByRank.Select(r => r.Members).Should().Equal(new[] { 1, 1, 1, 2, 2 },
				"the user id matches the rank map in any case, and a rank that is not the department's counts as no rank");
			metrics.ByRank.Select(r => r.HoursOffered).Should().Equal(12m, 12m, 12m, 24m, 24m);
			metrics.ByRank.Select(r => r.HoursCharged).Should().Equal(0m, 0m, 0m, 12m, 12m);
		}
	}
}
