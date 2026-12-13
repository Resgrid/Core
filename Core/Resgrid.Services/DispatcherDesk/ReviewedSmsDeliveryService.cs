using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class ReviewedSmsDeliveryService(IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption, TimeProvider clock,
	IEventAggregator events = null)
	: IReviewedSmsDeliveryService
{
	private const string Prefix = "resgrid-reviewed-sms-delivery-v1|";
	public const string CallbackRoute = "ReviewedSmsDelivery";

	public async Task<string> PrepareAsync(int departmentId, string recipient, int? callId, CancellationToken token)
	{
		if (!CanTrack(departmentId, recipient))
			return null;
		var id = Guid.NewGuid().ToString("N");
		return await SaveAttemptAsync(departmentId, recipient, callId, null, id, token) ? id : null;
	}

	public async Task<Uri> PrepareMessageAsync(int departmentId, string recipient, int? callId, string conversationId, string messageId, CancellationToken token)
	{
		if (!Guid.TryParse(messageId, out var parsed) || !CanTrack(departmentId, recipient))
			return null;
		var id = parsed.ToString("N");
		if (!await SaveAttemptAsync(departmentId, recipient, callId, conversationId, id, token))
			throw new InvalidOperationException("This SMS delivery attempt is already recorded or could not be reserved.");
		return CallbackUrl(departmentId, id);
	}

	private static bool CanTrack(int departmentId, string recipient) =>
		departmentId > 0 && !string.IsNullOrWhiteSpace(recipient) && IntakeChannelAddresses.PhoneNumber(recipient) == recipient &&
		Uri.TryCreate(DispatcherVoiceRoutes.BaseUrl, UriKind.Absolute, out var origin) && origin.Scheme == Uri.UriSchemeHttps &&
		string.IsNullOrEmpty(origin.UserInfo) && string.IsNullOrEmpty(origin.Query) && string.IsNullOrEmpty(origin.Fragment) &&
		HostedDispatchVoiceIntakeService.Sid(NumberProviderConfig.TwilioAccountSid, "AC") &&
		!string.IsNullOrWhiteSpace(NumberProviderConfig.TwilioResgridNumber);

	private Task<bool> SaveAttemptAsync(int departmentId, string recipient, int? callId, string conversationId, string id, CancellationToken token)
	{
		var entry = new Delivery(NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber, recipient, 1,
			ReviewedSmsDeliveryState.Pending, clock.GetUtcNow(), CallId: callId, ConversationId: conversationId);
		return SaveAsync(departmentId, id, entry, token);
	}

	public async Task RecordSubmissionAsync(int departmentId, string messageId, IntakeSmsSendResult result, CancellationToken token)
	{
		if (!Guid.TryParse(messageId, out var parsed) || result == null)
			return;
		var id = parsed.ToString("N");
		var entry = await ReadEntryAsync(departmentId, id, token);
		if (entry == null)
			return;
		var incoming = result.SubmissionUnconfirmed || result.Success && !IsCarrierId(result.ProviderMessageId)
			? ReviewedSmsDeliveryState.Unconfirmed
			: result.Success ? ReviewedSmsDeliveryState.CarrierAccepted : ReviewedSmsDeliveryState.Failed;
		await ApplyAsync(departmentId, id, entry.Account, entry.From, entry.To, IsCarrierId(result.ProviderMessageId) ? result.ProviderMessageId : null,
			incoming, submission: true, token);
	}

	public async Task<IReadOnlyDictionary<string, ReviewedSmsDeliveryState>> ReadMessagesAsync(int departmentId, IEnumerable<string> messageIds,
		CancellationToken token)
	{
		var keys = (messageIds ?? [])
			.Select(value => Guid.TryParse(value, out var parsed) ? Key(parsed.ToString("N")) : null)
			.Where(key => key != null)
			.Distinct(StringComparer.Ordinal)
			.ToArray();
		var statuses = new Dictionary<string, ReviewedSmsDeliveryState>();
		if (keys.Length == 0)
			return statuses;
		foreach (var row in await ledger.LatestForSubjectsAsync(departmentId, keys, token) ?? [])
		{
			var id = row.SubjectKey["smsDelivery/".Length..];
			var entry = ReadEntry(row, departmentId, id);
			statuses[Guid.ParseExact(id, "N").ToString("D")] = entry.State == ReviewedSmsDeliveryState.Pending &&
				clock.GetUtcNow() - entry.CreatedOnUtc > TimeSpan.FromMinutes(5) ? ReviewedSmsDeliveryState.Unconfirmed : entry.State;
		}
		return statuses;
	}

	public async Task<ReviewedSmsDeliveryState> ReadAsync(int departmentId, string id, string carrierId, CancellationToken token)
	{
		var entry = await ReadEntryAsync(departmentId, id, token);
		if (entry == null)
			return ReviewedSmsDeliveryState.Pending;
		if (!string.IsNullOrEmpty(carrierId) && !string.IsNullOrEmpty(entry.CarrierId) && carrierId != entry.CarrierId)
			return ReviewedSmsDeliveryState.Unconfirmed;
		return entry.State;
	}

	public async Task ObserveAsync(int departmentId, string id, string account, string from, string to, string carrierId, string status, CancellationToken token)
	{
		var incoming = status?.Trim().ToLowerInvariant() switch
		{
			"accepted" or "queued" or "sending" or "sent" => ReviewedSmsDeliveryState.CarrierAccepted,
			"delivered" => ReviewedSmsDeliveryState.Delivered,
			"failed" or "undelivered" or "canceled" => ReviewedSmsDeliveryState.Failed,
			_ => ReviewedSmsDeliveryState.Pending
		};
		if (incoming == ReviewedSmsDeliveryState.Pending || !IsCarrierId(carrierId))
			return;
		await ApplyAsync(departmentId, id, account, from, to, carrierId, incoming, submission: false, token);
	}

	private async Task ApplyAsync(int departmentId, string id, string account, string from, string to, string carrierId,
		ReviewedSmsDeliveryState incoming, bool submission, CancellationToken token)
	{
		for (var attempt = 0; attempt < 4; attempt++)
		{
			var current = await ReadEntryAsync(departmentId, id, token);
			if (current == null || current.Account != account || current.From != from || current.To != to)
				return;
			var conflictingId = carrierId != null && current.CarrierId != null && current.CarrierId != carrierId;
			if (conflictingId && !submission)
				return;
			var state = conflictingId ? ReviewedSmsDeliveryState.Unconfirmed : current.State switch
			{
				_ when submission && current.State != ReviewedSmsDeliveryState.Pending && carrierId == null => current.State,
				ReviewedSmsDeliveryState.Unconfirmed when current.CarrierId == null && carrierId != null => incoming,
				ReviewedSmsDeliveryState.Unconfirmed => current.State,
				ReviewedSmsDeliveryState.Delivered when incoming == ReviewedSmsDeliveryState.Failed => ReviewedSmsDeliveryState.Unconfirmed,
				ReviewedSmsDeliveryState.Failed when incoming == ReviewedSmsDeliveryState.Delivered => ReviewedSmsDeliveryState.Unconfirmed,
				_ => (ReviewedSmsDeliveryState)Math.Max((int)incoming, (int)current.State)
			};
			if (state == current.State && (carrierId == null || current.CarrierId == carrierId))
				return;
			if (await SaveAsync(departmentId, id, current with { Revision = checked(current.Revision + 1), State = state, CarrierId = carrierId ?? current.CarrierId }, token))
			{
				if (!submission && state != current.State && events != null && current.CallId.HasValue && current.ConversationId != null)
				{
					try
					{
						await events.SendMessageAsync(new IntakeConversationUpdatedEvent { DepartmentId = departmentId, CallId = current.CallId.Value,
							Payload = JsonSerializer.Serialize(new { conversationId = current.ConversationId }) });
					}
					catch (Exception ex)
					{
						Framework.Logging.LogWarning($"SMS delivery refresh could not be published ({ex.GetType().Name}).");
					}
				}
				return;
			}
		}
		throw new InvalidOperationException("The reviewed SMS callback could not be recorded.");
	}

	public async Task<bool> IsBoundCarrierMessageAsync(int departmentId, string id, string account, string from, string to, string carrierId,
		CancellationToken token)
	{
		var entry = await ReadEntryAsync(departmentId, id, token);
		return HostedDispatchVoiceIntakeService.Sid(carrierId, "SM") && entry != null && entry.CarrierId == carrierId &&
			entry.Account == account && entry.From == from && entry.To == to;
	}

	public static Uri CallbackUrl(int departmentId, string id) => Guid.TryParseExact(id, "N", out _)
		? new Uri($"{DispatcherVoiceRoutes.BaseUrl}/api/Twilio/{CallbackRoute}?department={departmentId}&id={id}#rp=5xx,ct,rt") : null;

	private async Task<Delivery> ReadEntryAsync(int departmentId, string id, CancellationToken token)
	{
		if (departmentId <= 0 || !Guid.TryParseExact(id, "N", out _))
			return null;
		var row = await ledger.LatestAsync(departmentId, Key(id), token);
		return row == null ? null : ReadEntry(row, departmentId, id);
	}

	private Delivery ReadEntry(HostedDispatchLanguageEvidenceRow row, int departmentId, string id)
	{
		var clear = row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		var context = Context(departmentId, id, row.Revision);
		return clear?.StartsWith(context, StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<Delivery>(clear[context.Length..]) :
			throw new CryptographicException("Invalid reviewed SMS delivery evidence.");
	}

	private Task<bool> SaveAsync(int departmentId, string id, Delivery entry, CancellationToken token)
	{
		var sealedEntry = encryption.Encrypt(Context(departmentId, id, entry.Revision) + JsonSerializer.Serialize(entry));
		if (sealedEntry?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Reviewed SMS delivery evidence could not be sealed.");
		return ledger.TryAppendAsync(new(departmentId, Key(id), entry.Revision, sealedEntry)
		{
			CallId = entry.CallId, RecordedOnUtc = entry.CallId.HasValue ? clock.GetUtcNow().UtcDateTime : null
		}, null, token);
	}

	private static string Key(string id) => "smsDelivery/" + id;
	private static bool IsCarrierId(string value) => HostedDispatchVoiceIntakeService.Sid(value, "SM") || HostedDispatchVoiceIntakeService.Sid(value, "MM");
	private static string Context(int departmentId, string id, int revision) => $"{Prefix}{departmentId}|{id}|{revision}|";
	private sealed record Delivery(string Account, string From, string To, int Revision, ReviewedSmsDeliveryState State, DateTimeOffset CreatedOnUtc,
		string CarrierId = null, int? CallId = null, string ConversationId = null);
}
