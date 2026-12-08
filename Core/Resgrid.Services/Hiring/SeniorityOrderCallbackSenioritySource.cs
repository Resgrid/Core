using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;

namespace Resgrid.Services
{
	/// <summary>
	/// The seniority order Workforce Pro SM6 ranking lists read, from SM8's seniority model (D11, SF-37; <see cref="ISeniorityOrderSource"/>):
	/// SM8 decides the order (rank first when asked, the effective seniority date, the department's tie-breaks, then the user id) and this
	/// passes it through. The rank position is the rank's place in the department's rank order (sort weight, lower first; equal weights share
	/// a place), so seed keys stay put when members with other ranks join or leave.
	/// </summary>
	public class SeniorityOrderCallbackSenioritySource : ICallbackSenioritySource
	{
		private readonly ISeniorityOrderSource _order;
		private readonly IRankWeightsRepository _ranks;

		public SeniorityOrderCallbackSenioritySource(ISeniorityOrderSource order, IRankWeightsRepository ranks)
		{
			_order = order;
			_ranks = ranks;
		}

		public async Task<IReadOnlyList<CallbackSeniorityStanding>> GetSeniorityOrderAsync(int departmentId, IReadOnlyCollection<string> userIds,
			bool rankFirst = false, CancellationToken cancellationToken = default)
		{
			var order = await _order.GetSeniorityOrderAsync(departmentId, userIds, rankFirst, cancellationToken) ?? new List<SeniorityStanding>();
			var standings = order.Where(s => s != null && !string.IsNullOrWhiteSpace(s.UserId)).ToList();
			if (standings.Count == 0)
				return new List<CallbackSeniorityStanding>();

			var positions = new Dictionary<int, int>();
			if (standings.Any(s => s.RankOrder.HasValue))
			{
				var weights = (await _ranks.GetRanksAsync(departmentId) ?? new List<RankWeight>()).Where(r => r != null)
					.Select(r => r.SortWeight).Distinct().OrderBy(w => w).ToList();
				for (var i = 0; i < weights.Count; i++)
					positions[weights[i]] = i + 1;
			}

			return standings.Select(s => new CallbackSeniorityStanding
			{
				UserId = s.UserId,
				Position = s.Position,
				SeniorityDate = s.SeniorityDate,
				DateSource = s.SeniorityDate.HasValue && s.DateSource != SeniorityDateSources.None ? s.DateSource.ToString() : null,
				RankId = s.RankId,
				RankName = s.RankName,
				RankPosition = s.RankOrder.HasValue && positions.TryGetValue(s.RankOrder.Value, out var position) ? position : (int?)null
			}).ToList();
		}
	}
}
