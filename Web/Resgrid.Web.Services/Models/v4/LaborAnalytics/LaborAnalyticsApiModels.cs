using System;

namespace Resgrid.Web.Services.Models.v4.LaborAnalytics
{
	/// <summary>The Workforce Pro labor analytics v4 envelope: the standard response fields plus the payload and the contract version clients check.</summary>
	public sealed class LaborAnalyticsApiResult<T> : StandardApiResponseV4Base
	{
		public T Data { get; set; }
		public int ContractVersion { get; set; } = 1;
	}

	/// <summary>Adds (Id empty) or changes a funding source: a grant, a deployment or a reimbursement claim (names and references, no money).</summary>
	public sealed class LaborFundingSourceApiInput
	{
		public string Id { get; set; }
		public string Name { get; set; }
		/// <summary>FundingSourceKinds: 1 grant, 2 deployment, 3 mutual-aid or reimbursement claim, 4 other.</summary>
		public int Kind { get; set; }
		public string Reference { get; set; }
		public string DeploymentId { get; set; }
		public DateTime? StartDate { get; set; }
		public DateTime? EndDate { get; set; }
		public bool IsArchived { get; set; }
		/// <summary>The Revision the caller read: 0 for a new source; required on a change (400 InvalidInput without it, 409 Conflict when stale).</summary>
		public int Revision { get; set; }
	}
}
