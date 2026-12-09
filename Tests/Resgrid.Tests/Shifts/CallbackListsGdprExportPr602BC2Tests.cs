using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review (fork BC2): the GDPR archive's ranking-list section reads every ledger row naming the member past the repository's
	/// one-read cap (1,000 rows for a member; 500 a page for a list), archived lists included, newest first, and says when it stopped at its own
	/// 20,000-row limit with older rows left.
	/// </summary>
	[TestFixture]
	public class CallbackListsGdprExportPr602BC2Tests
	{
		private const int Dept = 7;
		private const string Member = "member-1";

		/// <summary>A ledger that clamps as the repository does (GetForUserAsync at 1,000, GetPageForListAsync at 500), over in-memory rows.</summary>
		private static Mock<ICallbackListChargesRepository> Ledger(List<CallbackListCharge> rows)
		{
			IEnumerable<CallbackListCharge> Newest(Func<CallbackListCharge, bool> where) => rows.Where(where).OrderByDescending(r => r.Sequence);
			var ledger = new Mock<ICallbackListChargesRepository>();
			ledger.Setup(l => l.GetForUserAsync(Dept, It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync((int _, string user, int take) =>
				Newest(r => r.UserId == user).Take(Math.Max(1, Math.Min(1000, take))).ToList());
			ledger.Setup(l => l.GetPageForListAsync(Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync((int _, int listId, string user, int skip, int take) =>
					Newest(r => r.CallbackListId == listId && (user == null || r.UserId == user)).Skip(Math.Max(0, skip)).Take(Math.Max(1, Math.Min(500, take))).ToList());
			return ledger;
		}

		private static CallbackListsGdprExportSection Section(List<CallbackListCharge> rows)
		{
			var lists = new Mock<ICallbackListsRepository>();
			lists.Setup(l => l.GetForDepartmentAsync(Dept, true)).ReturnsAsync(new List<CallbackList>
			{
				new CallbackList { CallbackListId = 1, DepartmentId = Dept, Name = "Overtime", IsActive = true },
				new CallbackList { CallbackListId = 2, DepartmentId = Dept, Name = "Old overtime", IsActive = false }
			});
			var members = new Mock<ICallbackListMembersRepository>();
			members.Setup(m => m.GetForUserAsync(Dept, Member)).ReturnsAsync(new List<CallbackListMember>());
			return new CallbackListsGdprExportSection(lists.Object, members.Object, Ledger(rows).Object);
		}

		private static List<CallbackListCharge> Rows(int listId, int count, long firstSequence, string userId = Member) =>
			Enumerable.Range(0, count).Select(i => new CallbackListCharge
			{
				CallbackListChargeId = (int)(firstSequence + i), DepartmentId = Dept, CallbackListId = listId, UserId = userId, Sequence = firstSequence + i,
				Kind = (int)CallbackChargeKinds.Offered, OccurredUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(firstSequence + i)
			}).ToList();

		[Test]
		public async Task Every_row_past_the_member_read_cap_is_exported_archived_lists_included_newest_first()
		{
			var rows = Rows(1, 700, 1).Concat(Rows(2, 501, 701)).Concat(Rows(1, 30, 1202, "someone-else")).ToList();

			var archive = JObject.FromObject(await Section(rows).BuildAsync(Member, Dept));

			var charges = (JArray)archive["Charges"];
			charges.Count.Should().Be(1201, "1,201 rows name the member; one read stops at 1,000");
			charges.Select(c => (long)c["CallbackListChargeId"]).Should().BeInDescendingOrder();
			charges.Select(c => (string)c["ListName"]).Distinct().Should().BeEquivalentTo("Overtime", "Old overtime");
			((bool)archive["ChargesTruncated"]).Should().BeFalse();
		}

		[Test]
		public async Task The_export_stops_at_its_limit_with_the_newest_rows_and_says_older_ones_remain()
		{
			var rows = Rows(1, CallbackListsGdprExportSection.MaxRows + 1, 1);

			var archive = JObject.FromObject(await Section(rows).BuildAsync(Member, Dept));

			var charges = (JArray)archive["Charges"];
			charges.Count.Should().Be(CallbackListsGdprExportSection.MaxRows);
			((long)charges.First["CallbackListChargeId"]).Should().Be(CallbackListsGdprExportSection.MaxRows + 1, "newest first");
			((bool)archive["ChargesTruncated"]).Should().BeTrue();
		}
	}
}
