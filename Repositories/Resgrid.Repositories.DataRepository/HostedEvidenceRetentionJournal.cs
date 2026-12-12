using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Repositories.DataRepository;

internal sealed record HostedEvidenceCarrierReference(int DepartmentId, string AccountSid, string CallSid,
	string SessionId, int? CallId, DateTime StartedOnUtc, string RecordingSid, DateTime? CarrierDeletedOnUtc,
	int? HostedConsentRevision = null, int? HostedApprovalRevision = null, string HostedNumberId = null);

internal sealed record HostedEvidenceParticipantWithdrawal(int DepartmentId, string SubjectKey, DateTime WithdrawnOnUtc);

internal sealed record HostedEvidenceJournalSnapshot(int DepartmentId, HostedDispatchEvidenceCaseControl[] Controls,
	HostedEvidenceMerge[] Merges, DateTime? ClosedOnUtc, HostedEvidenceCarrierReference[] Carrier = null,
	HostedDispatchLanguageApprovalRow[] WithdrawnApprovals = null, HostedDispatchLanguageDelegation[] RevokedDelegations = null,
	HostedEvidenceParticipantWithdrawal[] ParticipantWithdrawals = null)
{
	internal HostedEvidenceJournalSnapshot WithControl(HostedDispatchEvidenceCaseControl control)
	{
		var match = Controls.FirstOrDefault(row => row.CallId == control.CallId && row.Revision == control.Revision);
		if (match != null && match != control)
			throw new InvalidOperationException("The recording retention journal has a conflicting case decision. Replay it before updating evidence.");
		return match == null ? this with { Controls = [.. Controls, control] } : this;
	}

	internal HostedEvidenceJournalSnapshot WithMerge(HostedEvidenceMerge merge)
	{
		var match = Merges.FirstOrDefault(row => row.SourceCallId == merge.SourceCallId);
		if (match != null && match.TargetCallId != merge.TargetCallId)
			throw new InvalidOperationException("The recording retention journal has a conflicting case merge. Replay it before updating evidence.");
		return match == null ? this with { Merges = [.. Merges, merge] } : this;
	}
	internal HostedEvidenceJournalSnapshot WithApprovalWithdrawal(HostedDispatchLanguageApprovalRow row)
	{
		var rows = WithdrawnApprovals ?? [];
		var known = rows.FirstOrDefault(item => item.Revision == row.Revision);
		if (known != null && known != row)
			throw new InvalidOperationException("Conflicting approval withdrawal revision.");
		return known == null ? this with { WithdrawnApprovals = [.. rows, row] } : this;
	}

	internal HostedEvidenceJournalSnapshot WithDelegationRevocation(HostedDispatchLanguageDelegation row)
	{
		var rows = RevokedDelegations ?? [];
		var known = rows.FirstOrDefault(item => item.DepartmentMemberId == row.DepartmentMemberId && item.Revision == row.Revision);
		if (known != null && known.GrantedBy != row.GrantedBy)
			throw new InvalidOperationException("Conflicting delegation revocation revision.");
		return known == null ? this with { RevokedDelegations = [.. rows, row] } : this;
	}

	internal HostedEvidenceJournalSnapshot WithParticipantWithdrawal(HostedEvidenceParticipantWithdrawal row)
	{
		var rows = ParticipantWithdrawals ?? [];
		return rows.Any(item => item.SubjectKey == row.SubjectKey) ? this : this with { ParticipantWithdrawals = [.. rows, row] };
	}

	internal HostedEvidenceJournalSnapshot WithCarrier(HostedEvidenceCarrierReference reference)
	{
		var rows = Carrier ?? [];
		var index = Array.FindIndex(rows, row => row.AccountSid == reference.AccountSid &&
			row.CallSid == reference.CallSid && row.RecordingSid == reference.RecordingSid);
		if (index < 0)
			return this with { Carrier = [.. rows, reference] };
		var known = rows[index];
		if (known.SessionId != reference.SessionId ||
			known.CallId.HasValue && reference.CallId.HasValue && known.CallId != reference.CallId)
			throw new InvalidOperationException("The recording retention journal has a conflicting carrier identity.");
		var current = known with
		{
			CallId = known.CallId ?? reference.CallId, CarrierDeletedOnUtc = known.CarrierDeletedOnUtc ?? reference.CarrierDeletedOnUtc,
			HostedConsentRevision = known.HostedConsentRevision ?? reference.HostedConsentRevision,
			HostedApprovalRevision = known.HostedApprovalRevision ?? reference.HostedApprovalRevision,
			HostedNumberId = known.HostedNumberId ?? reference.HostedNumberId
		};
		if (known == current)
			return this;
		var updated = rows.ToArray();
		updated[index] = current;
		return this with { Carrier = updated };
	}

}

/// <summary>Authenticated retention metadata on a deployment-owned durable share independent of the Core backup.</summary>
internal static class HostedEvidenceRetentionJournal
{
	private const int MaximumBytes = 32 * 1024 * 1024;
	private const string FilePrefix = "resgrid-hosted-evidence-v1-";

	internal static bool Configured => !string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory) ||
		!string.IsNullOrWhiteSpace(HostedDispatchLanguageConfig.EvidenceRetentionJournalKey);

	internal static int[] GetDepartments()
	{
		var (file, _) = OpenSettings(1);
		return Directory.EnumerateFiles(Path.GetDirectoryName(file), FilePrefix + "*.bin")
			.Select(Path.GetFileNameWithoutExtension)
			.Select(name => int.TryParse(name[FilePrefix.Length..], out var id) && id > 0 ? id :
				throw new InvalidDataException("Invalid retention journal file name."))
			.Order().ToArray();
	}

	internal static HostedEvidenceJournalSnapshot Read(int departmentId)
	{
		if (!Configured)
			return null;
		var (file, key) = OpenSettings(departmentId);
		byte[] bytes;
		try
		{
			using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096);
			if (stream.Length is <= SHA256.HashSizeInBytes or > MaximumBytes)
				throw new InvalidDataException("Invalid recording retention journal size.");
			bytes = new byte[(int)stream.Length];
			stream.ReadExactly(bytes);
		}
		catch (FileNotFoundException) { return null; }

		return Deserialize(bytes, key, departmentId);
	}

	internal static async Task<HostedEvidenceJournalSnapshot> ReadAsync(int departmentId, CancellationToken token)
	{
		if (!Configured)
			return null;
		var (file, key) = OpenSettings(departmentId);
		return await ReadAsync(file, key, departmentId, token);
	}

	internal static async Task UpdateAsync(int departmentId, Func<HostedEvidenceJournalSnapshot, HostedEvidenceJournalSnapshot> update,
		CancellationToken token)
	{
		if (!Configured)
			return;
		var (file, key) = OpenSettings(departmentId);
		await using var lease = await LockAsync(file + ".lock", token);
		var prior = await ReadAsync(file, key, departmentId, token) ?? new(departmentId, [], [], null);
		var next = update(prior);
		if (ReferenceEquals(prior, next) && File.Exists(file))
			return;

		var body = JsonSerializer.SerializeToUtf8Bytes(next);
		var blob = new byte[SHA256.HashSizeInBytes + body.Length];
		HMACSHA256.HashData(key, body).CopyTo(blob, 0);
		body.CopyTo(blob, SHA256.HashSizeInBytes);
		if (blob.Length > MaximumBytes)
			throw new InvalidOperationException("The recording retention journal exceeded its supported size.");

		var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
				4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
			{
				await stream.WriteAsync(blob, token);
				stream.Flush(flushToDisk: true);
			}
			File.Move(temporary, file, overwrite: true);
		}
		finally
		{
			if (File.Exists(temporary))
				File.Delete(temporary);
		}
	}

	private static async Task<HostedEvidenceJournalSnapshot> ReadAsync(string path, byte[] key, int departmentId, CancellationToken token)
	{
		byte[] bytes;
		try
		{
			await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
			if (file.Length is <= SHA256.HashSizeInBytes or > MaximumBytes)
				throw new InvalidDataException("Invalid recording retention journal size.");
			bytes = new byte[(int)file.Length];
			await file.ReadExactlyAsync(bytes, token);
		}
		catch (FileNotFoundException) { return null; }

		return Deserialize(bytes, key, departmentId);
	}

	private static HostedEvidenceJournalSnapshot Deserialize(byte[] bytes, byte[] key, int departmentId)
	{
		var mac = bytes.AsSpan(0, SHA256.HashSizeInBytes);
		var value = bytes.AsSpan(SHA256.HashSizeInBytes);
		if (!CryptographicOperations.FixedTimeEquals(mac, HMACSHA256.HashData(key, value)))
			throw new CryptographicException("The recording retention journal signature could not be verified.");
		var snapshot = JsonSerializer.Deserialize<HostedEvidenceJournalSnapshot>(value);
		if (snapshot?.DepartmentId != departmentId || snapshot.Controls == null || snapshot.Merges == null ||
			snapshot.Controls.Any(row => row.DepartmentId != departmentId) || snapshot.Merges.Any(row => row.DepartmentId != departmentId) ||
			snapshot.Carrier?.Any(row => row.DepartmentId != departmentId) == true ||
			snapshot.WithdrawnApprovals?.Any(row => row.DepartmentId != departmentId) == true ||
			snapshot.RevokedDelegations?.Any(row => row.DepartmentId != departmentId || row.Active) == true ||
			snapshot.ParticipantWithdrawals?.Any(row => row.DepartmentId != departmentId) == true)
			throw new InvalidDataException("Invalid recording retention journal scope.");
		return snapshot;
	}

	private static (string FileName, byte[] Key) OpenSettings(int departmentId)
	{
		var directory = HostedDispatchLanguageConfig.EvidenceRetentionJournalDirectory;
		var encoded = HostedDispatchLanguageConfig.EvidenceRetentionJournalKey;
		if (departmentId <= 0 || string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory) ||
			string.IsNullOrWhiteSpace(encoded))
			throw new InvalidOperationException("The recording retention journal must use an existing deployment-owned directory and signing key.");
		var key = Convert.FromBase64String(encoded);
		if (key.Length != 32)
			throw new InvalidOperationException("The recording retention journal needs a 32-byte signing key.");
		return (Path.Combine(directory, FilePrefix + departmentId + ".bin"), key);
	}

	private static async Task<FileStream> LockAsync(string path, CancellationToken token)
	{
		for (var attempt = 0; ; attempt++)
		{
			token.ThrowIfCancellationRequested();
			try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
			catch (IOException) when (attempt < 20) { await Task.Delay(100, token); }
		}
	}
}
