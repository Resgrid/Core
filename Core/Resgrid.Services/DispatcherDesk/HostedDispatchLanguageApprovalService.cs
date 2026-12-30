using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using ApprovalError = Resgrid.Model.HostedDispatchLanguageApprovalError;
using Scope = Resgrid.Model.HostedDispatchLanguagePurposes;

namespace Resgrid.Services;

public sealed class HostedDispatchLanguageApprovalService(IDepartmentsService departments, IDepartmentPhoneNumbersService numbers,
	IDedicatedNumberAccessService numberAccess, IEnhancedAiAccessService enhancedAi, IDepartmentDataProtectionService dataProtection,
	IDispatcherDeskConfigService dispatcherDesk, IHostedDispatchLanguageApprovalsRepository repository, IEncryptionService encryption,
	TimeProvider clock, IHostedEvidenceLifecycleRepository lifecycle = null) : IHostedDispatchLanguageApprovalService
{
	private static readonly JsonSerializerOptions DeploymentJson = new() { PropertyNameCaseInsensitive = true };
	private const string EvidencePrefix = "resgrid-hosted-dispatch-language-receipt-v1|";
	private const int HistoryPageSize = 20;
	private const string DelegatedAdministrator = "DelegatedAdministrator";

	public Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalState>> GetAsync(HostedDispatchLanguageApprovalActor actor,
		string locale, CancellationToken cancellationToken) => ForActorAsync(actor, async (department, delegation) =>
	{
		var latest = await LatestAsync(actor.DepartmentId, cancellationToken);
		var deployment = await EligibleDeploymentAsync(actor.DepartmentId, cancellationToken);
		var current = IsCurrent(latest, department, deployment) && await ValidReceiptAuthorityAsync(latest, department, cancellationToken)
			? latest.Purposes : Scope.None;

		return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalState>.Ok(new(latest?.Revision ?? 0,
			deployment?.Number.PhoneNumber ?? latest?.Number, latest?.Purposes ?? Scope.None, current,
			HostedDispatchLanguageDisclosure.Choices(deployment?.Purposes ?? Scope.None, HostedDispatchLanguageDisclosure.Locale(locale)))
			{ CanManageDelegation = delegation == null });
	}, cancellationToken, allowDelegate: true);

	public Task<HostedDispatchLanguageReceipt> GetCurrentGrantAsync(int departmentId, string numberId, CancellationToken cancellationToken) =>
		ReadCurrentGrantAsync(departmentId, numberId, throwOnOutage: false, cancellationToken);

	public Task<HostedDispatchLanguageReceipt> GetCurrentGrantOrThrowOnOutageAsync(int departmentId, string numberId, CancellationToken cancellationToken) =>
		ReadCurrentGrantAsync(departmentId, numberId, throwOnOutage: true, cancellationToken);

	private async Task<HostedDispatchLanguageReceipt> ReadCurrentGrantAsync(int departmentId, string numberId, bool throwOnOutage,
		CancellationToken cancellationToken)
	{
		if (!HostedDispatchLanguageConfig.Enabled || departmentId <= 0 || string.IsNullOrWhiteSpace(numberId))
			return null;

		try
		{
			var latest = await LatestAsync(departmentId, cancellationToken);
			if (latest?.NumberId != numberId || latest.Purposes == Scope.None)
				return null;

			var department = await departments.GetDepartmentByIdAsync(departmentId, bypassCache: true);
			var deployment = await EligibleDeploymentAsync(departmentId, cancellationToken);
			if (department?.DepartmentId != departmentId || !IsCurrent(latest, department, deployment) ||
				!await ValidReceiptAuthorityAsync(latest, department, cancellationToken))
				return null;
			var current = await LatestAsync(departmentId, cancellationToken);
			return current?.Revision == latest.Revision && deployment.Qualification.ExpiresOnUtc > clock.GetUtcNow() ? latest : null;
		}
		catch (Exception ex) when ((ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) &&
			!(throwOnOutage && ex is DbException or TimeoutException or OperationCanceledException))
		{
			Framework.Logging.LogException(ex, "Hosted dispatch language grant could not be verified.");
			return null;
		}
	}

	public async Task<bool> HasWithdrawalSinceAsync(int departmentId, int sinceRevision, int upToRevision, CancellationToken cancellationToken)
	{
		if (departmentId <= 0 || upToRevision < sinceRevision)
			return true;
		if (lifecycle?.HasJournalWithdrawalOrClosure(departmentId, sinceRevision) == true)
			return true;
		if (upToRevision == sinceRevision)
			return false;
		try
		{
			int? cursor = upToRevision == int.MaxValue ? null : upToRevision + 1;
			var expected = upToRevision;
			while (expected > sinceRevision)
			{
				var rows = await repository.ReadAsync(departmentId, cursor, HistoryPageSize, cancellationToken);
				if (rows.Count == 0)
					return true;
				foreach (var row in rows)
				{
					if (row.Revision <= sinceRevision)
						return false;
					if (row.Revision != expected)
						return true;
					var receipt = Unseal(row, departmentId);
					if (receipt == null || receipt.Purposes == Scope.None)
						return true;
					expected--;
				}
				cursor = rows[^1].Revision;
			}
			return false;
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
		{
			Framework.Logging.LogException(ex, "Hosted dispatch language withdrawal history could not be verified.");
			return true;
		}
	}

	internal static HostedDispatchLanguageQualification FindQualifiedDeployment(int departmentId, string numberId, DateTimeOffset now)
	{
		if (!HostedDispatchLanguageConfig.Enabled || HostedDispatchLanguageConfig.EvidenceRestoreInProgress ||
			departmentId <= 0 || string.IsNullOrWhiteSpace(numberId) ||
			HostedDispatchLanguageConfig.ApprovedDeploymentsJson is not { Length: > 2 } deploymentJson)
			return null;
		try
		{
			var deployments = JsonSerializer.Deserialize<List<HostedDispatchLanguageQualification>>(deploymentJson, DeploymentJson);
			var qualified = deployments?.SingleOrDefault(candidate => candidate?.DepartmentId == departmentId);
			return IsQualified(qualified, now) && qualified.NumberId == numberId ? qualified : null;
		}
		catch (Exception)
		{
			return null;
		}
	}

	private static bool IsCurrent(HostedDispatchLanguageReceipt latest, Department department, EligibleDeployment deployment) =>
		latest is { Purposes: not Scope.None, Notice: not null } && deployment != null &&
		latest.NumberId == deployment.Number.DepartmentPhoneNumberId && latest.QualificationDigest == deployment.Digest &&
		(latest.Purposes & deployment.Purposes) == latest.Purposes && latest.Notice.Version == HostedDispatchLanguageDisclosure.Version &&
		latest.NoticeDigest == HostedDispatchLanguageApprovalChallenge.Digest(Notice(department, deployment, latest.Purposes, latest.Notice.Locale));

	private async Task<bool> ValidReceiptAuthorityAsync(HostedDispatchLanguageReceipt receipt, Department department, CancellationToken token)
	{
		if (receipt.ActorRole != DelegatedAdministrator)
			return true;
		var member = await departments.GetDepartmentMemberAsync(receipt.ActorUserId, department.DepartmentId, bypassCache: true);
		var delegation = await ActiveDelegationAsync(department, member, token);
		return delegation is not null && delegation.DepartmentMemberId == receipt.DelegatedMemberId && delegation.Revision == receipt.DelegationRevision;
	}

	private async Task<HostedDispatchLanguageDelegation> ActiveDelegationAsync(Department department, DepartmentMember member, CancellationToken token)
	{
		if (!DepartmentMemberStateHelper.IsCurrentMember(member, department.DepartmentId) || member.IsAdmin != true)
			return null;
		var delegation = await repository.ReadDelegationAsync(department.DepartmentId, member.DepartmentMemberId, token);
		return delegation?.Active == true && string.Equals(delegation.GrantedBy, department.ManagingUserId, StringComparison.OrdinalIgnoreCase)
			? delegation : null;
	}

	public Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalPreview>> PreviewAsync(HostedDispatchLanguageApprovalActor actor,
		Scope purposes, string locale, CancellationToken cancellationToken) => ForActorAsync(actor, async (department, delegation) =>
	{
		if (!HostedDispatchLanguageScope.IsValid(purposes))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalPreview>.Refused(ApprovalError.InvalidScope);

		var deployment = await EligibleDeploymentAsync(actor.DepartmentId, cancellationToken);
		if (deployment == null)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalPreview>.Refused(ApprovalError.Unavailable);
		if ((purposes & deployment.Purposes) != purposes)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalPreview>.Refused(ApprovalError.InvalidScope);

		var latest = await LatestAsync(actor.DepartmentId, cancellationToken);
		var notice = Notice(department, deployment, purposes, HostedDispatchLanguageDisclosure.Locale(locale));
		var now = clock.GetUtcNow();
		if (deployment.Qualification.ExpiresOnUtc <= now)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalPreview>.Refused(ApprovalError.Unavailable);
		var expires = now.AddMinutes(10);
		if (expires > deployment.Qualification.ExpiresOnUtc)
			expires = deployment.Qualification.ExpiresOnUtc;

		var challenge = new HostedDispatchLanguageApprovalChallenge(actor, latest?.Revision ?? 0, Guid.NewGuid().ToString("N"), purposes,
			deployment.Number.DepartmentPhoneNumberId, notice.Locale, HostedDispatchLanguageApprovalChallenge.Digest(notice), deployment.Digest, expires,
			DelegationRevision: delegation?.Revision);
		return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageApprovalPreview>.Ok(new(purposes, notice, challenge.Sign(), expires,
			challenge.Revision, latest is { Purposes: not Scope.None }));
	}, cancellationToken, allowDelegate: true);

	public Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>> ApproveAsync(HostedDispatchLanguageApprovalActor actor,
		string challenge, IReadOnlyList<string> acknowledgedKeys, CancellationToken cancellationToken) => ForActorAsync(actor, async (department, delegation) =>
	{
		var proof = HostedDispatchLanguageApprovalChallenge.Verify(challenge);
		var now = clock.GetUtcNow();
		if (proof == null || proof.Actor != actor || proof.DelegationRevision != delegation?.Revision || proof.ExpiresOnUtc <= now ||
			!HostedDispatchLanguageScope.IsValid(proof.Purposes))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.InvalidChallenge);

		var deployment = await EligibleDeploymentAsync(actor.DepartmentId, cancellationToken);
		if (deployment == null)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.Unavailable);
		if (proof.NumberId != deployment.Number.DepartmentPhoneNumberId || proof.QualificationDigest != deployment.Digest ||
			(proof.Purposes & deployment.Purposes) != proof.Purposes)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.Conflict);

		var notice = Notice(department, deployment, proof.Purposes, proof.Locale);
		if (proof.NoticeDigest != HostedDispatchLanguageApprovalChallenge.Digest(notice))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.Conflict);

		var keys = notice.Acknowledgments.Select(ack => ack.Key).ToArray();
		if (acknowledgedKeys == null || acknowledgedKeys.Count != keys.Length ||
			!keys.All(key => acknowledgedKeys.Contains(key, StringComparer.Ordinal)))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.AcknowledgmentRequired);

		var latest = await LatestAsync(actor.DepartmentId, cancellationToken);
		if (latest?.DecisionId == proof.DecisionId)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Ok(latest);
		if ((latest?.Revision ?? 0) != proof.Revision || proof.Revision == int.MaxValue)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.Conflict);
		if (clock.GetUtcNow() >= proof.ExpiresOnUtc)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.InvalidChallenge);

		var receipt = new HostedDispatchLanguageReceipt
		{
			DepartmentId = actor.DepartmentId,
			Revision = proof.Revision + 1,
			DecisionId = proof.DecisionId,
			ActorUserId = actor.UserId,
			ActorRole = delegation == null ? "ManagingMember" : DelegatedAdministrator,
			DelegatedMemberId = delegation?.DepartmentMemberId,
			DelegationRevision = delegation?.Revision,
			Surface = actor.Surface,
			PreviousPurposes = latest?.Purposes ?? Scope.None,
			Purposes = proof.Purposes,
			NumberId = proof.NumberId,
			Number = deployment.Number.PhoneNumber,
			Qualification = deployment.Qualification,
			QualificationDigest = proof.QualificationDigest,
			Notice = notice,
			NoticeDigest = proof.NoticeDigest,
			AcknowledgedKeys = keys,
			RecordedOnUtc = clock.GetUtcNow()
		};
		if (await AppendDecisionAsync(receipt, receipt.NumberId, delegation, cancellationToken))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Ok(receipt);

		// The same submission can reach two hosts. Only report it as current if it is still the latest decision.
		var committed = await LatestAsync(actor.DepartmentId, cancellationToken);
		return committed?.DecisionId == proof.DecisionId
			? HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Ok(committed)
			: HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.Conflict);
	}, cancellationToken, allowDelegate: true);

	public Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>> WithdrawAsync(HostedDispatchLanguageApprovalActor actor,
		int expectedRevision, CancellationToken cancellationToken) => ForActorAsync(actor, async (_, delegation) =>
	{
		if (expectedRevision < 0 || expectedRevision == int.MaxValue)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.Conflict);

		// Withdrawal has no dependency on eligibility, provider health, the rollout switch or the challenge key.
		var latest = await LatestAsync(actor.DepartmentId, cancellationToken);
		if (IsWithdrawalRetry(latest, actor, expectedRevision))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Ok(latest);
		if ((latest?.Revision ?? 0) != expectedRevision)
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.Conflict);

		// A withdrawal invalidates reviews already issued for this revision, even before the first approval.
		var receipt = new HostedDispatchLanguageReceipt
		{
			DepartmentId = actor.DepartmentId,
			Revision = expectedRevision + 1,
			DecisionId = Guid.NewGuid().ToString("N"),
			ActorUserId = actor.UserId,
			ActorRole = delegation == null ? "ManagingMember" : DelegatedAdministrator,
			DelegatedMemberId = delegation?.DepartmentMemberId,
			DelegationRevision = delegation?.Revision,
			Surface = actor.Surface,
			PreviousPurposes = latest?.Purposes ?? Scope.None,
			NumberId = latest?.NumberId,
			Number = latest?.Number,
			Qualification = latest?.Qualification,
			QualificationDigest = latest?.QualificationDigest,
			AcknowledgedKeys = [],
			RecordedOnUtc = clock.GetUtcNow()
		};
		if (await AppendDecisionAsync(receipt, null, delegation, cancellationToken))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Ok(receipt);

		var committed = await LatestAsync(actor.DepartmentId, cancellationToken);
		return IsWithdrawalRetry(committed, actor, expectedRevision)
			? HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Ok(committed)
			: HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>.Refused(ApprovalError.Conflict);
	}, cancellationToken, allowDelegate: true);

	private Task<bool> AppendDecisionAsync(HostedDispatchLanguageReceipt receipt, string approvedNumberId, HostedDispatchLanguageDelegation delegation,
		CancellationToken token) => delegation == null
		? repository.TryAppendAsync(Seal(receipt), receipt.ActorUserId, approvedNumberId, token)
		: repository.TryAppendAsDelegateAsync(Seal(receipt), receipt.ActorUserId, approvedNumberId, delegation, token);

	private static bool IsWithdrawalRetry(HostedDispatchLanguageReceipt receipt, HostedDispatchLanguageApprovalActor actor, int expectedRevision) =>
		receipt is { Purposes: Scope.None } && receipt.Revision == expectedRevision + 1 &&
		receipt.ActorUserId == actor.UserId && receipt.Surface == actor.Surface;

	public async Task<HostedDispatchLanguageApprovalError> AuthorizeOwnerAsync(HostedDispatchLanguageApprovalActor actor,
		CancellationToken cancellationToken) =>
		(await ForActorAsync(actor, (_, _) => Task.FromResult(HostedDispatchLanguageApprovalResult<bool>.Ok(true)), cancellationToken)).Error;

	public Task<HostedDispatchLanguageApprovalResult<IReadOnlyList<HostedDispatchLanguageReceipt>>> HistoryAsync(HostedDispatchLanguageApprovalActor actor,
		int? beforeRevision, CancellationToken cancellationToken) => ForActorAsync(actor, async (_, _) =>
	{
		if (beforeRevision is <= 0)
			return HostedDispatchLanguageApprovalResult<IReadOnlyList<HostedDispatchLanguageReceipt>>.Refused(ApprovalError.InvalidScope);

		var rows = await repository.ReadAsync(actor.DepartmentId, beforeRevision, HistoryPageSize, cancellationToken);
		var receipts = rows.Select(row => Unseal(row, actor.DepartmentId)).ToArray();
		Framework.Logging.LogInfo($"Hosted dispatch language receipt history read for department {actor.DepartmentId} by {actor.UserId}.");
		return HostedDispatchLanguageApprovalResult<IReadOnlyList<HostedDispatchLanguageReceipt>>.Ok(receipts);
	}, cancellationToken);

	public Task<HostedDispatchLanguageApprovalResult<IReadOnlyList<HostedDispatchLanguageDelegateOption>>> DelegatesAsync(
		HostedDispatchLanguageApprovalActor actor, CancellationToken token) => ForActorAsync(actor, async (department, _) =>
	{
		var result = new List<HostedDispatchLanguageDelegateOption>();
		var names = (await departments.GetSelectablePersonnelNamesAsync(actor.DepartmentId) ?? [])
			.ToDictionary(person => person.UserId, person => person.Name, StringComparer.OrdinalIgnoreCase);
		var delegations = (await repository.ReadLatestDelegationsAsync(actor.DepartmentId, token)).ToDictionary(row => row.DepartmentMemberId);
		foreach (var member in await departments.GetAllMembersForDepartmentIncludingDeletedAsync(actor.DepartmentId) ?? [])
		{
			if (member.DepartmentId != actor.DepartmentId || string.IsNullOrEmpty(member.UserId) ||
				string.Equals(member.UserId, department.ManagingUserId, StringComparison.OrdinalIgnoreCase))
				continue;
			var current = delegations.GetValueOrDefault(member.DepartmentMemberId);
			var active = current?.Active == true && string.Equals(current.GrantedBy, department.ManagingUserId, StringComparison.OrdinalIgnoreCase);
			if (!active && (!DepartmentMemberStateHelper.IsCurrentMember(member, actor.DepartmentId) || member.IsAdmin != true))
				continue;
			result.Add(new(member.UserId, names.GetValueOrDefault(member.UserId) ?? member.UserId, current?.Revision ?? 0, active));
		}
		return HostedDispatchLanguageApprovalResult<IReadOnlyList<HostedDispatchLanguageDelegateOption>>.Ok(result.OrderBy(row => row.Name).ToArray());
	}, token);

	public Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageDelegateOption>> ChangeDelegateAsync(HostedDispatchLanguageApprovalActor actor,
		string userId, int revision, bool active, CancellationToken token) => ForActorAsync(actor, async (department, _) =>
	{
		if (userId is not { Length: > 0 and <= 128 } || revision is < 0 or int.MaxValue ||
			string.Equals(userId, department.ManagingUserId, StringComparison.OrdinalIgnoreCase))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageDelegateOption>.Refused(ApprovalError.InvalidScope);
		var member = await departments.GetDepartmentMemberAsync(userId, actor.DepartmentId, bypassCache: true);
		if (member?.DepartmentId != actor.DepartmentId || active && (!DepartmentMemberStateHelper.IsCurrentMember(member, actor.DepartmentId) || member.IsAdmin != true))
			return HostedDispatchLanguageApprovalResult<HostedDispatchLanguageDelegateOption>.Refused(ApprovalError.InvalidScope);
		var change = new HostedDispatchLanguageDelegation(actor.DepartmentId, member.DepartmentMemberId, revision + 1, active, actor.UserId, clock.GetUtcNow().UtcDateTime);
		return await repository.TryChangeDelegationAsync(change, token)
			? HostedDispatchLanguageApprovalResult<HostedDispatchLanguageDelegateOption>.Ok(new(member.UserId, member.UserId, change.Revision, active))
			: HostedDispatchLanguageApprovalResult<HostedDispatchLanguageDelegateOption>.Refused(ApprovalError.Conflict);
	}, token);

	private async Task<HostedDispatchLanguageApprovalResult<T>> ForActorAsync<T>(HostedDispatchLanguageApprovalActor actor,
		Func<Department, HostedDispatchLanguageDelegation, Task<HostedDispatchLanguageApprovalResult<T>>> operation, CancellationToken cancellationToken,
		bool allowDelegate = false)
	{
		if (actor == null || actor.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor.UserId) || actor.UserId.Length > 128 ||
			!Enum.IsDefined(actor.Surface))
			return HostedDispatchLanguageApprovalResult<T>.Refused(ApprovalError.Forbidden);

		try
		{
			var department = await departments.GetDepartmentByIdAsync(actor.DepartmentId, bypassCache: true);
			if (department?.DepartmentId != actor.DepartmentId)
				return HostedDispatchLanguageApprovalResult<T>.Refused(ApprovalError.Forbidden);

			var membership = await departments.GetDepartmentMemberAsync(actor.UserId, actor.DepartmentId, bypassCache: true);
			if (!DepartmentMemberStateHelper.IsCurrentMember(membership, actor.DepartmentId) ||
				!string.Equals(membership.UserId, actor.UserId, StringComparison.OrdinalIgnoreCase))
				return HostedDispatchLanguageApprovalResult<T>.Refused(ApprovalError.Forbidden);

			var owner = string.Equals(department.ManagingUserId, actor.UserId, StringComparison.OrdinalIgnoreCase);
			var delegation = !owner && allowDelegate ? await ActiveDelegationAsync(department, membership, cancellationToken) : null;
			if (!owner && delegation == null)
				return HostedDispatchLanguageApprovalResult<T>.Refused(ApprovalError.Forbidden);
			cancellationToken.ThrowIfCancellationRequested();
			return await operation(department, delegation);
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
		{
			Framework.Logging.LogException(ex, "Hosted dispatch language approval state could not be verified.");
			return HostedDispatchLanguageApprovalResult<T>.Refused(ApprovalError.Unavailable);
		}
	}

	private async Task<EligibleDeployment> EligibleDeploymentAsync(int departmentId, CancellationToken token)
	{
		try
		{
			return await ReadEligibleDeploymentAsync(departmentId, token);
		}
		catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
		{
			// A failure to prove eligibility suspends the approval. The receipt and withdrawal remain accessible.
			Framework.Logging.LogException(ex, "Hosted dispatch language eligibility could not be verified.");
			return null;
		}
	}

	private async Task<EligibleDeployment> ReadEligibleDeploymentAsync(int departmentId, CancellationToken token)
	{
		token.ThrowIfCancellationRequested();
		if (!HostedDispatchLanguageConfig.Enabled || HostedDispatchLanguageConfig.EvidenceRestoreInProgress ||
			lifecycle != null && await lifecycle.IsDepartmentClosedAsync(departmentId, token) ||
			!HostedDispatchLanguageApprovalChallenge.Available ||
			HostedDispatchLanguageConfig.ApprovedDeploymentsJson is not { Length: > 2 } deploymentJson)
			return null;

		var deployments = JsonSerializer.Deserialize<List<HostedDispatchLanguageQualification>>(deploymentJson, DeploymentJson);
		var qualified = deployments?.SingleOrDefault(candidate => candidate?.DepartmentId == departmentId);
		if (!IsQualified(qualified, clock.GetUtcNow()))
			return null;

		var policy = await dataProtection.GetPolicyByDepartmentIdAsync(departmentId, bypassCache: true);
		token.ThrowIfCancellationRequested();
		if (policy != null && policy.State != (int)DepartmentDataProtectionState.Disabled)
			return null;
		if (!await numberAccess.HasActiveAddonAsync(departmentId))
			return null;
		token.ThrowIfCancellationRequested();
		if (!await enhancedAi.IsEnabledAsync(departmentId))
			return null;
		token.ThrowIfCancellationRequested();
		if (!await enhancedAi.HasActiveAddonAsync(departmentId))
			return null;

		token.ThrowIfCancellationRequested();
		var number = await numbers.GetForDepartmentAsync(departmentId, qualified.NumberId);
		token.ThrowIfCancellationRequested();
		if (number?.DepartmentId != departmentId || number.Status != (int)DepartmentPhoneNumberStatuses.Active ||
			number.DepartmentPhoneNumberId != qualified.NumberId || string.IsNullOrWhiteSpace(number.PhoneNumber))
			return null;

		var available = qualified.Purposes;
		if (!number.SmsCapable || !number.SmsIntakeEnabled)
			available &= ~Scope.WrittenTranslation;
		if (HostedDispatchLanguageConfig.GetAzureTranslatorHost(qualified.AzureTranslatorRegion) == null)
			available &= ~(Scope.WrittenTranslation | Scope.GuidedVoice | Scope.LiveCaptions | Scope.SpokenReplies);

		if ((available & HostedDispatchLanguageScope.Voice) != 0)
		{
			var config = await dispatcherDesk.GetConfigAsync(departmentId, bypassCache: true);
			if (!number.VoiceCapable || !IntakeConfig.PrivateDeskVoiceEnabled || config?.RoutePrivateNumberVoice != true ||
				!config.Routes(DispatcherQueueItemKinds.Voice) || config.GetPrivateNumberVoiceFallback() != qualified.StaffedFallbackNumber)
				available &= ~HostedDispatchLanguageScope.Voice;
		}

		token.ThrowIfCancellationRequested();
		return available == Scope.None || qualified.ExpiresOnUtc <= clock.GetUtcNow() ? null : new EligibleDeployment(number, qualified, available,
			HostedDispatchLanguageApprovalChallenge.Digest(new { Qualified = qualified, ProtectionEpoch = policy?.PolicyEpoch ?? 0 }));
	}

	private static bool IsQualified(HostedDispatchLanguageQualification value, DateTimeOffset now)
	{
		if (value == null || value.PolicyVersion != HostedDispatchLanguageDisclosure.Version || value.ExpiresOnUtc <= now ||
			!HostedDispatchLanguageScope.IsValid(value.Purposes) || !ValidText(value.NumberId) || !ValidText(value.SiteName) ||
			!ValidText(value.AzureTranslatorRegion) || !ValidText(value.TwilioRegion) || !ValidText(value.ProviderReviewReference) ||
			!ValidText(value.RetentionPolicyReference) || !ValidText(value.FallbackDrillReference) || !ValidText(value.PublishedProfileReference))
			return false;

		if ((value.Purposes & (Scope.GuidedVoice | Scope.LiveCaptions)) != 0 && !ValidText(value.DeepgramRegion))
			return false;
		if (value.Purposes.HasFlag(Scope.SpokenReplies) && !ValidText(value.AzureSpeechRegion))
			return false;

		return (value.Purposes & HostedDispatchLanguageScope.Voice) == 0 || ValidText(value.StaffedFallbackNumber);
	}

	private static bool ValidText(string value) => value is { Length: > 0 and <= 160 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

	private static HostedDispatchLanguageApprovalNotice Notice(Department department, EligibleDeployment deployment, Scope purposes, string locale) =>
		HostedDispatchLanguageDisclosure.Build(locale, department.Name, deployment.Number.PhoneNumber, purposes, deployment.Qualification);

	private async Task<HostedDispatchLanguageReceipt> LatestAsync(int departmentId, CancellationToken cancellationToken)
	{
		var rows = await repository.ReadAsync(departmentId, beforeRevision: null, limit: 1, cancellationToken);
		return rows.Count == 0 ? null : Unseal(rows[0], departmentId);
	}

	private HostedDispatchLanguageApprovalRow Seal(HostedDispatchLanguageReceipt receipt)
	{
		var envelope = encryption.Encrypt(EvidencePrefix + JsonSerializer.Serialize(receipt));
		if (envelope?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Hosted dispatch language approval could not be protected.");
		return new(receipt.DepartmentId, receipt.Revision, receipt.DecisionId, envelope);
	}

	private HostedDispatchLanguageReceipt Unseal(HostedDispatchLanguageApprovalRow row, int departmentId)
	{
		if (row.DepartmentId != departmentId || row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Hosted dispatch language approval has an invalid envelope.");

		string plaintext;
		try
		{
			plaintext = encryption.Decrypt(row.Evidence);
		}
		catch (CryptographicException) when (!string.IsNullOrEmpty(HostedDispatchLanguageConfig.PreviousApprovalEncryptionKey) &&
			!string.IsNullOrEmpty(HostedDispatchLanguageConfig.PreviousApprovalEncryptionSalt))
		{
			plaintext = EncryptionService.DecryptAesGcm(row.Evidence, HostedDispatchLanguageConfig.PreviousApprovalEncryptionKey,
				HostedDispatchLanguageConfig.PreviousApprovalEncryptionSalt);
		}
		if (plaintext?.StartsWith(EvidencePrefix, StringComparison.Ordinal) != true)
			throw new CryptographicException("Hosted dispatch language approval has an invalid purpose.");

		var receipt = JsonSerializer.Deserialize<HostedDispatchLanguageReceipt>(plaintext[EvidencePrefix.Length..]);
		if (receipt?.DepartmentId != row.DepartmentId || receipt.Revision != row.Revision || receipt.DecisionId != row.DecisionId)
			throw new CryptographicException("Hosted dispatch language approval does not match its record.");
		return receipt;
	}

	private sealed record EligibleDeployment(DepartmentPhoneNumber Number, HostedDispatchLanguageQualification Qualification, Scope Purposes, string Digest);
}
