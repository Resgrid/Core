using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public interface IHostedDispatchLanguageApprovalService
{
	/// <summary>Fresh department permission for provider entry points. Operator and reporter permission are independent.</summary>
	Task<HostedDispatchLanguageReceipt> GetCurrentGrantAsync(int departmentId, string numberId, CancellationToken cancellationToken);

	/// <summary>
	/// As <see cref="GetCurrentGrantAsync"/>, except that a storage outage (DbException, TimeoutException, or a cancellation that the
	/// caller did not request) propagates instead of reading as "no grant", so the caller can fail over to offline evidence. Any other
	/// verification failure still returns null.
	/// </summary>
	Task<HostedDispatchLanguageReceipt> GetCurrentGrantOrThrowOnOutageAsync(int departmentId, string numberId, CancellationToken cancellationToken);

	/// <summary>Returns true if any approval withdrawal occurred between <paramref name="sinceRevision"/> (exclusive) and <paramref name="upToRevision"/> (inclusive).</summary>
	Task<bool> HasWithdrawalSinceAsync(int departmentId, int sinceRevision, int upToRevision, CancellationToken cancellationToken) =>
		Task.FromResult(false);

	async Task<HostedDispatchLanguageApprovalError> AuthorizeOwnerAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken cancellationToken) =>
		(await HistoryAsync(actor, null, cancellationToken)).Error;

	Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalState>> GetAsync(HostedDispatchLanguageApprovalActor actor,
		string locale, CancellationToken cancellationToken);

	Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalPreview>> PreviewAsync(HostedDispatchLanguageApprovalActor actor,
		HostedDispatchLanguagePurposes purposes, string locale, CancellationToken cancellationToken);

	Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>> ApproveAsync(HostedDispatchLanguageApprovalActor actor,
		string challenge, IReadOnlyList<string> acknowledgedKeys, CancellationToken cancellationToken);

	Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>> WithdrawAsync(HostedDispatchLanguageApprovalActor actor,
		int expectedRevision, CancellationToken cancellationToken);

	Task<HostedDispatchLanguageApprovalResult<IReadOnlyList<HostedDispatchLanguageReceipt>>> HistoryAsync(HostedDispatchLanguageApprovalActor actor,
		int? beforeRevision, CancellationToken cancellationToken);

	Task<HostedDispatchLanguageApprovalResult<IReadOnlyList<HostedDispatchLanguageDelegateOption>>> DelegatesAsync(HostedDispatchLanguageApprovalActor actor,
		CancellationToken token);
	Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageDelegateOption>> ChangeDelegateAsync(HostedDispatchLanguageApprovalActor actor,
		string userId, int revision, bool active, CancellationToken token);
}
