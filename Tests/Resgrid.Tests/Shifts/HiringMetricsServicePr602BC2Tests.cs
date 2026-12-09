using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
	/// PR #602 review (fork BC2) on the Hiring Assistant metrics: an hours correction changes the hours charged in the fill report (kept on the
	/// corrected row's rank), equalization numbers members in the list's policy order (not ledger order) with exempt members last and
	/// unnumbered, and an as-of on the calendar's last day reads worked hours without overflowing.
	/// </summary>
	[TestFixture]
	public class HiringMetricsServicePr602BC2Tests
	{
		private const int Dept = 7;
		private const int VacancyId = 100;
		private static readonly DateTime From = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

		private FakeCallbackLedger _ledger;
		private FakeCallbackLists _lists;
		private FakeCallbackListMembers _members;
		private Mock<ICallbackHoursSource> _worked;
		private Mock<IDepartmentsService> _departments;

		[SetUp]
		public void SetUp()
		{
			_ledger = new FakeCallbackLedger();
			_lists = new FakeCallbackLists();
			_members = new FakeCallbackListMembers();
			_worked = new Mock<ICallbackHoursSource>();
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(new List<PersonName>());
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, TimeZone = "UTC" });
		}

		private HiringMetricsService Service(IStaffingVacanciesRepository vacancies = null, IRankWeightsRepository ranks = null) =>
			new HiringMetricsService(_lists, _ledger, vacancies ?? new Mock<IStaffingVacanciesRepository>().Object, new Mock<IVacancyCampaignsRepository>().Object,
				ranks ?? new Mock<IRankWeightsRepository>().Object, _departments.Object, _worked.Object, _members);

		private CallbackList List(CallbackListPolicy policy) => _lists.InsertAsync(new CallbackList
		{
			DepartmentId = Dept, Name = "Overtime", Style = policy.Style, IsActive = true, Policy = policy.ToJson(), CreatedOn = From.AddDays(-30)
		}, CancellationToken.None, true).Result;

		private Task<CallbackListCharge> Row(CallbackList list, string userId, CallbackChargeKinds kind, decimal hours = 0m, long? sortValue = null,
			int? corrects = null, int flags = 0, DateTime? at = null) =>
			_ledger.AppendAsync(new CallbackListCharge
			{
				DepartmentId = Dept, CallbackListId = list.CallbackListId, UserId = userId, Kind = (int)kind, Hours = hours, SortValue = sortValue,
				CorrectsChargeId = corrects, Flags = flags, StaffingVacancyId = kind == CallbackChargeKinds.Placed ? (int?)null : VacancyId,
				OccurredUtc = at ?? From.AddDays(1)
			});

		[Test]
		public async Task An_hours_correction_changes_the_hours_charged_and_stays_on_the_corrected_rows_rank()
		{
			var list = List(new CallbackListPolicy { Style = (int)CallbackListStyles.HoursBased });
			var declined = await Row(list, "a", CallbackChargeKinds.Declined, 8m);
			await Row(list, "a", CallbackChargeKinds.Correction, -3m, corrects: declined.CallbackListChargeId, at: From.AddDays(2));
			var voided = await Row(list, "b", CallbackChargeKinds.Declined, 4m);
			await Row(list, "b", CallbackChargeKinds.Correction, 0m, corrects: voided.CallbackListChargeId, flags: (int)CallbackChargeFlags.Void, at: From.AddDays(2));
			var ranks = new Mock<IRankWeightsRepository>();
			ranks.Setup(r => r.GetRanksAsync(Dept)).ReturnsAsync(new List<RankWeight> { new RankWeight { RankId = 2, Name = "Captain", SortWeight = 50 } });
			ranks.Setup(r => r.GetMemberRanksAsync(Dept)).ReturnsAsync(new Dictionary<string, int> { ["a"] = 2 });

			var metrics = await Service(ranks: ranks.Object).GetFillMetricsAsync(Dept, From, From.AddDays(30));

			metrics.Declined.Should().Be(1, "the voided refusal is not counted");
			var captain = metrics.ByRank.Single(r => r.RankId == 2);
			captain.HoursCharged.Should().Be(5m, "eight hours corrected by minus three, as the ledger fold charges them");
			metrics.ByRank.Where(r => r.RankId != 2).Sum(r => r.HoursCharged).Should().Be(0m, "the correction row adds no line of its own");
		}

		[Test]
		public async Task Equalization_positions_follow_the_policy_order_with_exempt_members_last()
		{
			var list = List(new CallbackListPolicy { Style = (int)CallbackListStyles.HoursBased });
			await Row(list, "a", CallbackChargeKinds.Placed, sortValue: 1);
			await Row(list, "b", CallbackChargeKinds.Placed, sortValue: 2);
			await Row(list, "c", CallbackChargeKinds.Placed, sortValue: 3);
			await Row(list, "a", CallbackChargeKinds.Declined, 8m);
			await _members.InsertAsync(new CallbackListMember { DepartmentId = Dept, CallbackListId = list.CallbackListId, UserId = "c", IsExempt = true, ExemptReasonCode = 1 },
				CancellationToken.None, true);

			var equalization = await Service().GetEqualizationAsync(Dept, list.CallbackListId, From.AddDays(5));

			equalization.Members.Select(m => (m.UserId, m.Position, m.IsExempt)).Should().Equal(("b", 1, false), ("a", 2, false), ("c", 0, true));
			equalization.Members.Single(m => m.UserId == "a").Hours.Should().Be(8m);
		}

		[Test]
		public async Task Equalization_as_of_the_last_day_of_the_calendar_reads_worked_hours_without_overflowing()
		{
			var list = List(new CallbackListPolicy { Style = (int)CallbackListStyles.HoursBased, HoursBasis = (int)CallbackHoursBases.ChargedPlusWorked });
			await Row(list, "a", CallbackChargeKinds.Placed, sortValue: 1);
			_worked.Setup(w => w.GetWorkedHoursAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new Dictionary<string, decimal> { ["a"] = 4m });

			var equalization = await Service().GetEqualizationAsync(Dept, list.CallbackListId, DateTime.MaxValue.AddHours(-1));

			equalization.Should().NotBeNull();
			equalization.Members.Single().WorkedHours.Should().Be(4m);
			_worked.Verify(w => w.GetWorkedHoursAsync(Dept, It.IsAny<DateTime>(), DateTime.MaxValue, It.IsAny<CancellationToken>()), Times.Once);
		}
	}
}
