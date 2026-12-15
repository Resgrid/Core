using System;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class HostedDispatchEvidenceRetentionService(IHostedDispatchLanguageApprovalService approvals, Lazy<ICallsService> calls,
	IHostedDispatchLanguageEvidenceRepository evidence, IEncryptionService encryption, TimeProvider clock) : IHostedDispatchEvidenceRetentionService
{
	private const string Prefix = "resgrid-hosted-dispatch-retention-control-v1|";

	public async Task<HostedDispatchEvidenceCaseStatus> ReadAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		if (!await MayReviewAsync(actor, callId, token))
			return null;
		var row = await evidence.ReadCaseControlAsync(actor.DepartmentId, callId, token);
		if (row == null)
			return new(0, HostedDispatchEvidenceCaseState.Released, null, null);
		if (row.Revision == 0 && row.State == HostedDispatchEvidenceCaseState.Expired)
			return null; // Closure and restore barriers have no case audit payload.

		var context = Context(row.DepartmentId, row.CallId, row.Revision, row.State);
		var plaintext = row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		if (plaintext?.StartsWith(context, StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid hosted dispatch retention control.");
		var audit = JsonSerializer.Deserialize<Audit>(plaintext[context.Length..]);
		return new(row.Revision, row.State, audit.Reason, audit.RecordedOnUtc);
	}

	public async Task<bool> SetHoldAsync(HostedDispatchLanguageApprovalActor actor, int callId, int expectedRevision, bool hold, string reason,
		CancellationToken token)
	{
		if (expectedRevision is < 0 or int.MaxValue || string.IsNullOrWhiteSpace(reason) || reason.Length > 300 ||
			ProtectedOutboundGuard.MightContainEnvelope(reason) || !await MayReviewAsync(actor, callId, token))
			return false;

		var state = hold ? HostedDispatchEvidenceCaseState.Held : HostedDispatchEvidenceCaseState.Released;
		var record = Seal(actor.DepartmentId, callId, expectedRevision + 1, state, new(actor.UserId, reason.Trim(), clock.GetUtcNow()));
		return await evidence.TrySetCaseHoldAsync(record, token);
	}

	public async Task<int> PurgeDueAsync(DateTime nowUtc, CancellationToken token)
	{
		var days = HostedDispatchLanguageConfig.ClosedCallEvidenceRetentionDays;
		if (days <= 0 || nowUtc.Kind != DateTimeKind.Utc)
			return 0;

		var cutoff = nowUtc.AddDays(-days);
		var candidates = await evidence.ListDueCasesAsync(cutoff, 50, token);
		var removed = 0;
		foreach (var candidate in candidates)
		{
			var current = await evidence.ReadCaseControlAsync(candidate.DepartmentId, candidate.CallId, token);
			if (current != null && current.State != HostedDispatchEvidenceCaseState.Released)
				continue;
			var marker = Seal(candidate.DepartmentId, candidate.CallId, (current?.Revision ?? 0) + 1, HostedDispatchEvidenceCaseState.Expired,
				new(null, null, new DateTimeOffset(nowUtc)));
			removed += await evidence.TryPurgeCaseAsync(marker, cutoff, token);
		}
		return removed;
	}

	private async Task<bool> MayReviewAsync(HostedDispatchLanguageApprovalActor actor, int callId, CancellationToken token)
	{
		if (actor?.DepartmentId <= 0 || callId <= 0 ||
			(await approvals.HistoryAsync(actor, null, token)).Error != HostedDispatchLanguageApprovalError.None)
			return false;
		var call = await calls.Value.GetCallByIdAsync(callId, bypassCache: true);
		return call?.DepartmentId == actor.DepartmentId;
	}

	private HostedDispatchEvidenceCaseControl Seal(int departmentId, int callId, int revision, HostedDispatchEvidenceCaseState state, Audit audit)
	{
		var sealedAudit = encryption.Encrypt(Context(departmentId, callId, revision, state) + JsonSerializer.Serialize(audit));
		if (sealedAudit?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Hosted dispatch retention control could not be sealed.");
		return new(departmentId, callId, revision, state, sealedAudit);
	}

	private static string Context(int department, int call, int revision, HostedDispatchEvidenceCaseState state) =>
		$"{Prefix}{department}|{call}|{revision}|{state}|";
	private sealed record Audit(string ActorId, string Reason, DateTimeOffset RecordedOnUtc);
}
