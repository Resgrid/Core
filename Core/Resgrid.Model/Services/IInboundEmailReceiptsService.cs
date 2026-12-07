using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Makes inbound email processing idempotent per provider message id (M0271). Fails open: when the receipt store cannot be
	/// read or written the email is processed as before, because blocking a dispatch is worse than paging twice. The writes after
	/// the claim take no cancellation token on purpose: the provider dropping the connection cancels the request, and the receipt
	/// must still record what was saved so the redelivery that follows finishes it instead of starting over.
	/// </summary>
	public interface IInboundEmailReceiptsService
	{
		/// <summary>Claims a delivery: decides whether to process it, resume it, acknowledge it or ask for it later.</summary>
		Task<InboundEmailReceiptClaim> ClaimAsync(string providerMessageId, InboundEmailKinds kind, CancellationToken cancellationToken = default);

		/// <summary>
		/// Claims a v4 request carrying an <c>Idempotency-Key</c> header. The key is scoped to the department (one department's
		/// key never finds another's call) and hashed when it would not fit the column. A blank key is untracked.
		/// </summary>
		Task<InboundEmailReceiptClaim> ClaimApiRequestAsync(InboundEmailKinds kind, int departmentId, string idempotencyKey, CancellationToken cancellationToken = default);

		/// <summary>
		/// The receipt of an earlier request with this <c>Idempotency-Key</c> that saved its call or message, read without claiming
		/// anything: <see cref="InboundEmailReceiptStates.Completed"/> (finished) or <see cref="InboundEmailReceiptStates.Saved"/> (saved,
		/// then stopped part way), always with its <c>EntityId</c>. Lets a retry be told apart before it is checked against settings that
		/// may have changed since the save: a finished one is answered with its entity, a saved one is resumed rather than refused. Null
		/// when no key is sent, no such receipt exists, or the receipt store cannot be read (logged); the claim decides then.
		/// </summary>
		Task<InboundEmailReceipt> FindSavedApiRequestAsync(InboundEmailKinds kind, int departmentId, string idempotencyKey, CancellationToken cancellationToken = default);

		/// <summary>
		/// Records the call or message the delivery saved and the steps it still owes, before those steps run. True when the receipt
		/// now records it (a retry resumes the saved entity); false when the write failed (logged) or the delivery is untracked.
		/// </summary>
		Task<bool> MarkSavedAsync(InboundEmailReceiptClaim claim, int entityId, InboundEmailPendingSteps pendingSteps);

		/// <summary>
		/// Records that a pending step finished, so a retry does not repeat it. True when the receipt now records it; false when the
		/// write failed (logged) or the delivery is untracked, so a caller about to ask for a redelivery knows the step would run again.
		/// </summary>
		Task<bool> CompleteStepAsync(InboundEmailReceiptClaim claim, InboundEmailPendingSteps step);

		/// <summary>
		/// Marks the receipt Completed and gives back the claim. Pass the saved call or message as <paramref name="entityId"/> where there is
		/// one: it is recorded if the receipt has none yet (its MarkSaved write failed), so a retry is answered with it instead of a 409.
		/// </summary>
		Task MarkCompletedAsync(InboundEmailReceiptClaim claim, int? entityId = null);

		/// <summary>Gives back the claim after a failure, so the provider's next delivery is handled at once.</summary>
		Task ReleaseAsync(InboundEmailReceiptClaim claim);

		/// <summary>Deletes receipts older than the retention window. Returns how many went.</summary>
		Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default);
	}
}
