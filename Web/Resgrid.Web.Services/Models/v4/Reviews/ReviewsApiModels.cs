using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Reviews
{
	/// <summary>The Workforce Pro supervisor review v4 envelope: the standard response fields plus the payload and the contract version Omni checks.</summary>
	public sealed class ReviewsApiResult<T> : StandardApiResponseV4Base
	{
		public T Data { get; set; }
		public int ContractVersion { get; set; } = 1;
	}

	/// <summary>Acknowledge, approve or return one review. Revision is the review's (409 Conflict when it moved); Note is the reviewer's comment
	/// (required to return; stored protected). SignatureId: the signature record made for this review when its policy asks for one (approve).</summary>
	public sealed class ReviewDecisionInput
	{
		public string ReviewId { get; set; }
		public int Revision { get; set; }
		public string Note { get; set; }
		/// <summary>A signature record made by the shared signing layer for this review (optional; without it Approve signs in the call).</summary>
		public string SignatureId { get; set; }
		/// <summary>The approval statement the reviewer signs (optional; the localized default otherwise).</summary>
		public string Statement { get; set; }
	}

	/// <summary>Acknowledge several clean runs at once (runs with a failed item are skipped).</summary>
	public sealed class ReviewBatchInput
	{
		public List<string> ReviewIds { get; set; } = new List<string>();
	}

	/// <summary>The submitter of a returned run starts (or reopens) its correction run.</summary>
	public sealed class ReviewCorrectionInput
	{
		public string ReviewId { get; set; }
	}

	/// <summary>The correction run to open.</summary>
	public sealed class ReviewCorrectionResult
	{
		public string CompletionId { get; set; }
	}

	/// <summary>The number of runs a batch acknowledged.</summary>
	public sealed class ReviewBatchResult
	{
		public int Acknowledged { get; set; }
	}

	/// <summary>Save a checklist's review policy. Policy: None 0, FailedOnly 1, All 2. ReviewerKind: Role 1, GroupAdmins 2, Person 3. Revision 0 creates.</summary>
	public sealed class ReviewPolicySaveInput
	{
		public string DefinitionId { get; set; }
		public int Policy { get; set; }
		public int ReviewerKind { get; set; } = 1;
		public string ReviewerId { get; set; }
		public int DueMinutes { get; set; }
		public bool AllowSubmitterReview { get; set; }
		public int? ApprovalSignatureLevel { get; set; }
		public int Revision { get; set; }
	}
}
