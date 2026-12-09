using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// SM6 ranking lists read SM8's seniority order through <see cref="SeniorityOrderCallbackSenioritySource"/>: SM8's order, positions and
	/// dates pass through unchanged, the rank position is the rank's place in the department's rank order (sort weight, lower first; equal
	/// weights share a place; a rank the department no longer has gets none), and rank first, the department and the member ids reach SM8.
	/// </summary>
	[TestFixture]
	public class SeniorityOrderCallbackSenioritySourceTests
	{
		private const int Dept = 7;

		private Mock<ISeniorityOrderSource> _order;
		private Mock<IRankWeightsRepository> _ranks;

		[SetUp]
		public void SetUp()
		{
			_order = new Mock<ISeniorityOrderSource>();
			_ranks = new Mock<IRankWeightsRepository>();
			_ranks.Setup(r => r.GetRanksAsync(Dept)).ReturnsAsync(new List<RankWeight>
			{
				new RankWeight { RankId = 1, Name = "Captain", SortWeight = 1 },
				new RankWeight { RankId = 2, Name = "Lieutenant", SortWeight = 5 },
				new RankWeight { RankId = 3, Name = "Engineer", SortWeight = 5 },
				new RankWeight { RankId = 4, Name = "Firefighter", SortWeight = 9 }
			});
		}

		private SeniorityOrderCallbackSenioritySource Source() => new SeniorityOrderCallbackSenioritySource(_order.Object, _ranks.Object);

		[Test]
		public async Task Sm8_order_passes_through_with_the_rank_place_in_the_department_rank_order()
		{
			var hired = new DateTime(2011, 3, 14);
			_order.Setup(o => o.GetSeniorityOrderAsync(Dept, It.IsAny<IReadOnlyCollection<string>>(), true, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<SeniorityStanding>
				{
					new SeniorityStanding { UserId = "A", Position = 1, SeniorityDate = hired, DateSource = SeniorityDateSources.Employment, RankId = 1, RankName = "Captain", RankOrder = 1 },
					new SeniorityStanding { UserId = "B", Position = 2, SeniorityDate = hired.AddYears(2), DateSource = SeniorityDateSources.Manual, RankId = 3, RankName = "Engineer", RankOrder = 5 },
					new SeniorityStanding { UserId = "C", Position = 3, SeniorityDate = hired.AddYears(1), DateSource = SeniorityDateSources.Employment, RankId = 4, RankName = "Firefighter", RankOrder = 9 },
					new SeniorityStanding { UserId = "D", Position = 4 }
				});

			var result = await Source().GetSeniorityOrderAsync(Dept, new[] { "D", "C", "B", "A" }, rankFirst: true);

			result.Select(s => s.UserId).Should().Equal("A", "B", "C", "D");
			result.Select(s => s.Position).Should().Equal(1, 2, 3, 4);
			result.Select(s => s.RankPosition).Should().Equal(1, 2, 3, null);
			result[0].SeniorityDate.Should().Be(hired);
			result[0].DateSource.Should().Be("Employment");
			result[1].DateSource.Should().Be("Manual");
			result[1].RankId.Should().Be(3);
			result[1].RankName.Should().Be("Engineer");
			result[3].SeniorityDate.Should().BeNull();
			result[3].DateSource.Should().BeNull();
			result[3].RankName.Should().BeNull();
		}

		[Test]
		public async Task Rank_first_the_department_and_the_member_ids_reach_sm8()
		{
			IReadOnlyCollection<string> asked = null;
			_order.Setup(o => o.GetSeniorityOrderAsync(Dept, It.IsAny<IReadOnlyCollection<string>>(), false, It.IsAny<CancellationToken>()))
				.Callback<int, IReadOnlyCollection<string>, bool, CancellationToken>((_, ids, _, _) => asked = ids)
				.ReturnsAsync(new List<SeniorityStanding> { new SeniorityStanding { UserId = "A", Position = 1 } });

			var result = await Source().GetSeniorityOrderAsync(Dept, new[] { "A", "B" });

			asked.Should().BeEquivalentTo(new[] { "A", "B" });
			result.Should().ContainSingle(s => s.UserId == "A" && s.RankPosition == null);
			_order.Verify(o => o.GetSeniorityOrderAsync(Dept, It.IsAny<IReadOnlyCollection<string>>(), true, It.IsAny<CancellationToken>()), Times.Never);
			_ranks.Verify(r => r.GetRanksAsync(It.IsAny<int>()), Times.Never, "no member has a rank, so the rank order is not read");
		}

		[Test]
		public async Task A_rank_the_department_no_longer_has_gets_no_place_and_empty_or_blank_answers_are_dropped()
		{
			_order.Setup(o => o.GetSeniorityOrderAsync(Dept, It.IsAny<IReadOnlyCollection<string>>(), true, It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<SeniorityStanding>
				{
					null,
					new SeniorityStanding { UserId = " ", Position = 1 },
					new SeniorityStanding { UserId = "A", Position = 2, RankId = 99, RankName = "Retired rank", RankOrder = 42 }
				});

			var result = await Source().GetSeniorityOrderAsync(Dept, new[] { "A" }, rankFirst: true);

			result.Should().ContainSingle();
			result[0].UserId.Should().Be("A");
			result[0].RankPosition.Should().BeNull();
			result[0].RankName.Should().Be("Retired rank");

			_order.Setup(o => o.GetSeniorityOrderAsync(8, It.IsAny<IReadOnlyCollection<string>>(), false, It.IsAny<CancellationToken>()))
				.ReturnsAsync((IReadOnlyList<SeniorityStanding>)null);
			(await Source().GetSeniorityOrderAsync(8, new[] { "A" })).Should().BeEmpty();
		}
	}
}
