using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model.ShiftBids;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// PR #602 review fixes (fork A2) to the bids and seniority GDPR export section: a member's ledger past one 5,000-row page is exported whole
	/// (no silent truncation); a page that fails names its section in NotRead and keeps the rows read before it; and round details are read
	/// through the store's chunked id lookup, so thousands of rounds never become one IN list past SQL Server's parameter limit.
	/// </summary>
	[TestFixture]
	public class ShiftBidsGdprExportPr602A2Tests
	{
		private const int Dept = 7;
		private const string Member = "member-1";
		private static readonly DateTime Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

		private static void Pick(Pr602A2PageCappedRows rows, string roundId, int sequence, string userId = Member) =>
			rows.Inner.All.Add(new WorkforceBidPick
			{
				Id = "pick-" + roundId + "-" + sequence + "-" + userId, DepartmentId = Dept, RoundId = roundId, BidderId = "b-" + userId, UserId = userId, Sequence = sequence,
				Kind = (int)ShiftBidPickKinds.Pick, ActorUserId = userId, CreatedOn = Start.AddMinutes(sequence)
			});

		private static async Task<JObject> Export(Pr602A2PageCappedRows rows) =>
			JObject.Parse(JsonConvert.SerializeObject(await new ShiftBidsGdprExportSection(rows).BuildAsync(Member, Dept)));

		[Test]
		public async Task A_ledger_past_one_page_is_exported_whole()
		{
			var rows = new Pr602A2PageCappedRows();
			rows.Inner.All.Add(new WorkforceBidRound { Id = "round-1", DepartmentId = Dept, Name = "Summer", CreatedOn = Start });
			for (var i = 1; i <= Pr602A2PageCappedRows.MaxPage + 1; i++)
				Pick(rows, "round-1", i);
			Pick(rows, "round-1", 1, "someone-else");

			var export = await Export(rows);

			((JArray)export["Picks"]).Count.Should().Be(Pr602A2PageCappedRows.MaxPage + 1, "the 5,001st pick is on the second page");
			((JArray)export["NotRead"]).Should().BeEmpty();
			rows.Pages.Where(p => p.Type == typeof(WorkforceBidPick)).Should().HaveCount(2).And.OnlyContain(p => p.Take <= Pr602A2PageCappedRows.MaxPage);
		}

		[Test]
		public async Task A_page_that_fails_names_its_section_and_keeps_the_rows_read_before_it()
		{
			var rows = new Pr602A2PageCappedRows();
			rows.Inner.All.Add(new WorkforceBidRound { Id = "round-1", DepartmentId = Dept, Name = "Summer", CreatedOn = Start });
			for (var i = 1; i <= Pr602A2PageCappedRows.MaxPage + 1; i++)
				Pick(rows, "round-1", i);
			rows.FailPage = (type, skip) => type == typeof(WorkforceBidPick) && skip > 0 ? new InvalidOperationException("The store went away.") : null;

			var export = await Export(rows);

			export["NotRead"].Values<string>().Should().Equal("Picks");
			((JArray)export["Picks"]).Count.Should().Be(Pr602A2PageCappedRows.MaxPage, "the first page is kept and the section is marked incomplete");
		}

		[Test]
		public async Task Round_details_for_thousands_of_rounds_come_from_the_chunked_lookup()
		{
			var rows = new Pr602A2PageCappedRows();
			const int Rounds = 2101;
			for (var i = 0; i < Rounds; i++)
			{
				var id = "round-" + i.ToString("D5");
				rows.Inner.All.Add(new WorkforceBidRound
				{
					Id = id, DepartmentId = Dept, Name = "Round " + i, Kind = (int)ShiftBidRoundKinds.Vacation, Status = (int)ShiftBidRoundStatuses.Closed, CreatedOn = Start
				});
				rows.Inner.All.Add(new WorkforceBidder { Id = "bidder-" + i, DepartmentId = Dept, RoundId = id, UserId = Member, Lane = ShiftBidRules.AllLane, Position = 1, CreatedOn = Start.AddMinutes(i) });
			}
			// Another department's round with a colliding id is never named.
			rows.Inner.All.Add(new WorkforceBidRound { Id = "round-00000", DepartmentId = Dept + 1, Name = "Not ours", CreatedOn = Start });

			var export = await Export(rows);

			((JArray)export["NotRead"]).Should().BeEmpty();
			var exported = (JArray)export["Rounds"];
			exported.Count.Should().Be(Rounds);
			exported.Should().OnlyContain(r => r["Round"].Type == JTokenType.String && r["Round"].Value<string>().StartsWith("Round ", StringComparison.Ordinal));
			exported.Single(r => r["RoundId"].Value<string>() == "round-00000")["Round"].Value<string>().Should().Be("Round 0");
			rows.GetManyCalls.Should().ContainSingle(c => c.Type == typeof(WorkforceBidRound) && c.Count == Rounds);
			rows.Pages.Should().NotContain(p => p.Type == typeof(WorkforceBidRound), "no generic IN-list read of the rounds");
		}
	}
}
