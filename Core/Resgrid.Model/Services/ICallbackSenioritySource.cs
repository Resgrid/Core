using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Hiring;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// The seniority order Workforce Pro SM6 ranking lists read: the seed order of seniority-seeded lists, the order of Seniority-style lists
	/// (inverse-seniority forced hire included), new members placed by seniority, and the probation check (the seniority date). A system read
	/// with no actor and no add-on gate.
	/// <para>
	/// SM6 owns this interface; it does not own the seniority model. The registration is <c>SeniorityOrderCallbackSenioritySource</c>, an
	/// adapter over SM8's seniority order (<see cref="ISeniorityOrderSource"/>, bids and seniority, D11, SF-37). Lists re-seed on their next
	/// membership sync when the order changes.
	/// </para>
	/// </summary>
	public interface ICallbackSenioritySource
	{
		/// <summary>
		/// The members of <paramref name="userIds"/>, most senior first (<see cref="CallbackSeniorityStanding.Position"/> 1). With
		/// <paramref name="rankFirst"/> the order is by rank first (highest first), then the seniority date; otherwise by the seniority date with
		/// the source's own tie-breaks. Members with no seniority date come after everyone with one. Members not in <paramref name="userIds"/>
		/// are left out.
		/// </summary>
		Task<IReadOnlyList<CallbackSeniorityStanding>> GetSeniorityOrderAsync(int departmentId, IReadOnlyCollection<string> userIds, bool rankFirst = false,
			CancellationToken cancellationToken = default);
	}
}

namespace Resgrid.Model.Hiring
{
	/// <summary>One member's place in the seniority order (<see cref="Services.ICallbackSenioritySource"/>).</summary>
	public sealed class CallbackSeniorityStanding
	{
		public string UserId { get; set; }

		/// <summary>1 for the most senior.</summary>
		public int Position { get; set; }

		/// <summary>The date seniority counts from; null when the source has none.</summary>
		public DateTime? SeniorityDate { get; set; }

		/// <summary>Where <see cref="SeniorityDate"/> came from (for example "employment", "pay", "profile" or "entered"); null without a date.</summary>
		public string DateSource { get; set; }

		public int? RankId { get; set; }

		public string RankName { get; set; }

		/// <summary>The rank's place in the department's rank order (1: highest); null without a rank.</summary>
		public int? RankPosition { get; set; }
	}
}
