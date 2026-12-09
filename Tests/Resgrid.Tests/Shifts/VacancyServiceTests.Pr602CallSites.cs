using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Hiring;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review (CR005): the ranked-campaign preview ranks through <c>RankForVacancyAsync</c> with <c>preview: true</c>, so a member who
	/// joined the list's roles since it was saved shows in the preview without a placement row; the start writes the placement.
	/// </summary>
	public partial class VacancyServiceTests
	{
		[Test]
		public async Task A_ranked_preview_shows_a_joiner_without_writing_their_placement_and_the_start_writes_it()
		{
			Ranked("r1", 2001);
			Ranked("r2", 2005);
			var list = await ListAsync(Rotation());
			Ranked("r3", 2003);
			var vacancy = Vacancy();
			var written = _ledger.All.Count;

			var preview = await _service.PreviewRankedCampaignAsync(Request(vacancy), Admin);

			preview.Error.Should().Be(HiringErrors.None);
			preview.Value.Candidates.Select(c => c.UserId).Should().Contain("r3", "the joiner is ranked in memory");
			_ledger.All.Should().HaveCount(written, "a preview writes no placements");

			await StartRankedAsync(Request(vacancy));

			_ledger.All.Where(r => r.CallbackListId == list.CallbackListId && r.Kind == (int)CallbackChargeKinds.Placed).Select(r => r.UserId)
				.Should().Contain("r3", "the start appends the placement the preview folded in memory");
		}
	}
}
