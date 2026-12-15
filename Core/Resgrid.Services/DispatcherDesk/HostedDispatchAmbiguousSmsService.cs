using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class HostedDispatchAmbiguousSmsService(IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption,
	IIntakeService intake, TimeProvider clock)
	: IHostedDispatchAmbiguousSmsService
{
	private const int UnassignedInbox = 0;
	private const string Prefix = "resgrid-unassigned-sms-v1|";
	private const string CommandPrefix = "RGR-";
	private const string AuditPrefix = "smsRecoveryAccess/";

	public async Task<HostedDispatchSmsStagingResult> StageAsync(string accountSid, string messageSid, string sender, string destination, string body, CancellationToken token)
	{
		if (!HostedDispatchVoiceIntakeService.Sid(accountSid, "AC") || accountSid != NumberProviderConfig.TwilioAccountSid ||
			!HostedDispatchVoiceIntakeService.Sid(messageSid, "SM") && !HostedDispatchVoiceIntakeService.Sid(messageSid, "MM") ||
			string.IsNullOrWhiteSpace(sender) || IntakeChannelAddresses.PhoneNumber(sender) != sender ||
			string.IsNullOrWhiteSpace(destination) || destination != IntakeChannelAddresses.PhoneNumber(NumberProviderConfig.TwilioResgridNumber) ||
			body is not { Length: > 0 and <= 4096 })
			return HostedDispatchSmsStagingResult.Failed;

		var existing = await ReadStagingAsync(accountSid, messageSid, destination, token);
		if (existing.HasValue)
			return existing.Value;
		var key = Subject(Hash(accountSid, destination, messageSid)[..32]);

		var now = clock.GetUtcNow().UtcDateTime;
		var encrypted = encryption.Encrypt(Prefix + key + "|" + JsonSerializer.Serialize(new UnassignedReply(accountSid, destination, sender, messageSid, body, now)));
		if (encrypted?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			return HostedDispatchSmsStagingResult.Failed;

		var staged = new HostedDispatchLanguageEvidenceRow(UnassignedInbox, key, 1, encrypted)
		{
			RecordedOnUtc = now, ExpiresOnUtc = now.AddHours(24),
			InteractionKey = SenderKey(accountSid, destination, sender)
		};
		if (await ledger.TryAppendAsync(staged, null, token))
			return HostedDispatchSmsStagingResult.Staged;
		return await ReadStagingAsync(accountSid, messageSid, destination, token) ?? HostedDispatchSmsStagingResult.Failed;
	}

	public async Task<HostedDispatchSmsStagingResult?> ReadStagingAsync(string accountSid, string messageSid, string destination, CancellationToken token)
	{
		if (accountSid != NumberProviderConfig.TwilioAccountSid || !HostedDispatchVoiceIntakeService.Sid(accountSid, "AC") ||
			(!HostedDispatchVoiceIntakeService.Sid(messageSid, "SM") && !HostedDispatchVoiceIntakeService.Sid(messageSid, "MM")))
			return null;
		var hash = Hash(accountSid, destination, messageSid);
		var row = await ledger.LatestAsync(UnassignedInbox, Subject(hash[..32]), token);
		if (row == null)
			return await ledger.LatestAsync(UnassignedInbox, Subject(hash), token) == null ? null : HostedDispatchSmsStagingResult.Duplicate;
		return row.Revision == 1 && row.ExpiresOnUtc > clock.GetUtcNow().UtcDateTime && row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true
			? HostedDispatchSmsStagingResult.PendingRecovery : HostedDispatchSmsStagingResult.Duplicate;
	}

	public static string RecoveryCommand(string account, string destination, string sid) => CommandPrefix + Hash(account, destination, sid)[..32];

	public static string ReadReference(string body)
	{
		var text = body?.Trim();
		return text?.Length == CommandPrefix.Length + 32 && text.StartsWith(CommandPrefix, StringComparison.OrdinalIgnoreCase) &&
			text.Skip(CommandPrefix.Length).All(char.IsAsciiHexDigit) ? text[CommandPrefix.Length..].ToUpperInvariant() : null;
	}

	public static bool RequestsSeparateReport(string original)
	{
		var text = original?.TrimStart();
		return text?.StartsWith("NEW:", StringComparison.OrdinalIgnoreCase) == true && !string.IsNullOrWhiteSpace(text[4..]) ||
			text?.StartsWith("NUEVO:", StringComparison.OrdinalIgnoreCase) == true && !string.IsNullOrWhiteSpace(text[6..]);
	}

	public Task<HostedDispatchSmsRecoveryResult> SubmitSeparateReportAsync(DepartmentPhoneNumber number, string accountSid, string sender,
		string messageSid, string original, CancellationToken token) =>
		(IntakeConfig.SeparateSmsThreadsEnabled || IntakeConfig.AmbiguousSmsRecoveryEnabled) &&
		IsPrivateSender(number, accountSid, sender) && IsMessageSid(messageSid) &&
		original is { Length: <= 4096 } && RequestsSeparateReport(original)
			? SubmitAsync(number, sender, messageSid, original, clock.GetUtcNow().UtcDateTime, token,
				openThread: IntakeConfig.SeparateSmsThreadsEnabled)
			: Task.FromResult(HostedDispatchSmsRecoveryResult.Rejected);

	public Task<HostedDispatchSmsRecoveryResult> SubmitUnthreadedReportAsync(DepartmentPhoneNumber number, string accountSid, string sender,
		string messageSid, string original, CancellationToken token) =>
		IsPrivateSender(number, accountSid, sender) && IsMessageSid(messageSid) && original is { Length: > 0 and <= 4096 }
			? SubmitAsync(number, sender, messageSid, original, clock.GetUtcNow().UtcDateTime, token, directDelivery: true)
			: Task.FromResult(HostedDispatchSmsRecoveryResult.Rejected);

	public async Task<HostedDispatchSmsRecoveryResult> RecoverAsync(DepartmentPhoneNumber number, string accountSid, string sender,
		string reference, CancellationToken token)
	{
		if (!Eligible(number, accountSid, sender) || reference is not { Length: 32 } || !reference.All(char.IsAsciiHexDigit))
			return HostedDispatchSmsRecoveryResult.Rejected;
		var key = Subject(reference);
		var rows = await ledger.ReadAsync(UnassignedInbox, key, 3, token);
		var original = Decode<UnassignedReply>(rows.SingleOrDefault(row => row.Revision == 1), Prefix + key + "|");
		var now = clock.GetUtcNow();
		if (original?.AccountSid != accountSid || original.Sender != sender ||
			original.Destination != IntakeChannelAddresses.PhoneNumber(NumberProviderConfig.TwilioResgridNumber) ||
			original.ReceivedOnUtc.AddHours(24) <= now.UtcDateTime)
			return HostedDispatchSmsRecoveryResult.Rejected;

		var binding = new RecoveryBinding(number.DepartmentId, number.DepartmentPhoneNumberId, number.PhoneNumber);
		var claimed = Decode<RecoveryBinding>(rows.SingleOrDefault(row => row.Revision == 2), Prefix + key + "|confirmed|");
		if (claimed != null && claimed != binding)
			return HostedDispatchSmsRecoveryResult.Rejected;
		if (claimed == null && !await AppendAsync(UnassignedInbox, key, 2, Prefix + key + "|confirmed|", binding, now, token))
			return HostedDispatchSmsRecoveryResult.Retry;
		if (rows.Any(row => row.Revision == 3))
			return HostedDispatchSmsRecoveryResult.Received;

		return await SubmitAsync(number, original.Sender, original.MessageSid, original.ExactBody, original.ReceivedOnUtc, token, key);
	}

	private static bool IsMessageSid(string messageSid) =>
		HostedDispatchVoiceIntakeService.Sid(messageSid, "SM") || HostedDispatchVoiceIntakeService.Sid(messageSid, "MM");

	private static bool Eligible(DepartmentPhoneNumber number, string accountSid, string sender) =>
		IntakeConfig.AmbiguousSmsRecoveryEnabled && IsPrivateSender(number, accountSid, sender);

	private static bool IsPrivateSender(DepartmentPhoneNumber number, string accountSid, string sender) =>
		number is { Status: (int)DepartmentPhoneNumberStatuses.Active, SmsIntakeEnabled: true, SmsCapable: true } &&
		HostedDispatchVoiceIntakeService.Sid(accountSid, "AC") && accountSid == NumberProviderConfig.TwilioAccountSid &&
		!string.IsNullOrEmpty(sender) && IntakeChannelAddresses.PhoneNumber(sender) == sender;

	private async Task<HostedDispatchSmsRecoveryResult> SubmitAsync(DepartmentPhoneNumber number, string sender, string messageSid,
		string original, DateTime receivedOnUtc, CancellationToken token, string stagingKey = null, bool openThread = false, bool directDelivery = false)
	{
		var result = await intake.ReceiveAsync(new IntakeEnvelope
		{
			ChannelType = IntakeChannelTypes.Sms, ChannelAddress = number.PhoneNumber, RecoveredSmsDepartmentId = number.DepartmentId,
			ProviderMessageId = directDelivery ? messageSid : "RGR:" + messageSid, Sender = sender, Body = original, ReceivedOnUtc = receivedOnUtc,
			OpensSeparateSmsThread = openThread,
			PrivateSmsLanguage = openThread
				? DispatcherLanguageRules.PrivateSmsPreference(original[(original.IndexOf(':') + 1)..]) ??
					(original.TrimStart().StartsWith("NUEVO:", StringComparison.OrdinalIgnoreCase) ? "es" : null)
				: null
		}, token);
		if (result is { State: IntakeMessageStates.Duplicate, Reason: IntakeResultReasons.DuplicateInProgress })
			return HostedDispatchSmsRecoveryResult.Retry;
		if (result?.DepartmentId != number.DepartmentId || result.CallId is not > 0)
			return result?.State is IntakeMessageStates.Refused or IntakeMessageStates.SenderBlocked or IntakeMessageStates.SenderNotAllowed or IntakeMessageStates.Duplicate
				? HostedDispatchSmsRecoveryResult.Rejected : HostedDispatchSmsRecoveryResult.Retry;

		var caseKey = CaseKey(result.CallId.Value);
		var saved = new HostedDispatchRecoveredSms(original, messageSid, new DateTimeOffset(DateTime.SpecifyKind(receivedOnUtc, DateTimeKind.Utc)));
		var now = clock.GetUtcNow();
		var context = Prefix + number.DepartmentId + "|" + caseKey + "|";
		if (!await AppendAsync(number.DepartmentId, caseKey, 1, context, saved, now, token, result.CallId))
		{
			var existing = Decode<HostedDispatchRecoveredSms>(await ledger.LatestAsync(number.DepartmentId, caseKey, token), context);
			if (existing?.ProviderMessageId != saved.ProviderMessageId || existing.Original != saved.Original)
				return HostedDispatchSmsRecoveryResult.Retry;
		}

		if (stagingKey != null)
			await AppendAsync(UnassignedInbox, stagingKey, 3, Prefix + stagingKey + "|received|", new { result.CallId }, now, token);
		return HostedDispatchSmsRecoveryResult.Received;
	}

	public async Task<IReadOnlyList<HostedDispatchRecoveredSms>> ReadRecoveredCallAsync(int departmentId, int callId, CancellationToken token)
	{
		var key = CaseKey(callId);
		var value = Decode<HostedDispatchRecoveredSms>(await ledger.LatestAsync(departmentId, key, token), Prefix + departmentId + "|" + key + "|");
		return value == null ? [] : [value];
	}

	public Task<int> ExpireAsync(DateTime nowUtc, CancellationToken token) => ledger.ExpireUnassignedSmsAsync(nowUtc, 100, token);

	public bool CanReviewRegionalRecovery(string userId) =>
		IntakeConfig.AmbiguousSmsRecoveryEnabled && userId is { Length: > 0 and <= 128 } &&
		(IntakeConfig.RegionalSmsRecoveryReviewers ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Contains(userId, StringComparer.OrdinalIgnoreCase) && LookupKey() != null;

	public async Task<IReadOnlyList<HostedDispatchSmsRecoveryCode>> FindRecoveryCodesAsync(string userId, string sender, CancellationToken token)
	{
		var account = NumberProviderConfig.TwilioAccountSid;
		var master = IntakeChannelAddresses.PhoneNumber(NumberProviderConfig.TwilioResgridNumber);
		var phone = IntakeChannelAddresses.PhoneNumber(sender);
		if (!CanReviewRegionalRecovery(userId) || phone == null || master == null || !HostedDispatchVoiceIntakeService.Sid(account, "AC"))
			return null;

		var lookup = SenderKey(account, master, phone);
		if (lookup == null)
			return null;
		var now = clock.GetUtcNow().UtcDateTime;
		var rows = await ledger.FindUnassignedSmsAsync(lookup, now, token);
		var auditKey = AuditPrefix + Guid.NewGuid().ToString("N");
		var audit = encryption.Encrypt(Prefix + auditKey + "|" + JsonSerializer.Serialize(new { Actor = userId, ResultCount = rows.Count, When = now }));
		if (audit?.StartsWith("enc2:", StringComparison.Ordinal) != true ||
			!await ledger.TryAppendAsync(new(UnassignedInbox, auditKey, 1, audit)
			{
				RecordedOnUtc = now, ExpiresOnUtc = now.AddDays(Math.Clamp(IntakeConfig.MessageRetentionDays, 1, 3650))
			}, null, token))
			return null;

		return rows.Where(row => row.RecordedOnUtc.HasValue && row.ExpiresOnUtc > clock.GetUtcNow().UtcDateTime &&
			row.SubjectKey.StartsWith("unassignedSms/", StringComparison.Ordinal) && row.SubjectKey.Length == "unassignedSms/".Length + 32)
			.Select(row => new HostedDispatchSmsRecoveryCode(CommandPrefix + row.SubjectKey["unassignedSms/".Length..],
				row.RecordedOnUtc.Value, row.ExpiresOnUtc.Value)).ToArray();
	}

	private static string SenderKey(string account, string destination, string sender) => LookupKey() is { } key
		? Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{account}|{destination}|{sender}"))) : null;

	private static byte[] LookupKey()
	{
		Span<byte> key = stackalloc byte[32];
		return Convert.TryFromBase64String(IntakeConfig.RegionalSmsRecoveryLookupKey ?? "", key, out var written) && written == key.Length
			? key.ToArray() : null;
	}

	private Task<bool> AppendAsync<T>(int departmentId, string key, int revision, string context, T record,
		DateTimeOffset recordedOn, CancellationToken token, int? callId = null)
	{
		var encrypted = encryption.Encrypt(context + JsonSerializer.Serialize(record));
		return encrypted?.StartsWith("enc2:", StringComparison.Ordinal) != true ? Task.FromResult(false) :
			ledger.TryAppendAsync(new(departmentId, key, revision, encrypted) { RecordedOnUtc = recordedOn.UtcDateTime, CallId = callId }, null, token);
	}

	private T Decode<T>(HostedDispatchLanguageEvidenceRow row, string context) where T : class
	{
		var clear = row?.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		return clear?.StartsWith(context, StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<T>(clear[context.Length..]) : null;
	}

	private static string Subject(string reference) => "unassignedSms/" + reference;
	private static string CaseKey(int callId) => "smsRecovery/" + callId;
	private static string Hash(string account, string destination, string sid) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + "|" + destination + "|" + sid)));

	private sealed record UnassignedReply(string AccountSid, string Destination, string Sender, string MessageSid, string ExactBody, DateTime ReceivedOnUtc);
	private sealed record RecoveryBinding(int DepartmentId, string NumberId, string Destination);
}
