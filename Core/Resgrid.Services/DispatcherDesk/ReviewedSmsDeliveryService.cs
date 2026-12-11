using System;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class ReviewedSmsDeliveryService(IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption, TimeProvider clock)
	: IReviewedSmsDeliveryService
{
	private const string Prefix = "resgrid-reviewed-sms-delivery-v1|";
	public const string CallbackRoute = "ReviewedSmsDelivery";

	public async Task<string> PrepareAsync(int departmentId, string recipient, int? callId, CancellationToken token)
	{
		if (departmentId <= 0 || string.IsNullOrWhiteSpace(recipient) || IntakeChannelAddresses.PhoneNumber(recipient) != recipient ||
			!Uri.TryCreate(DispatcherVoiceRoutes.BaseUrl, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
			!string.IsNullOrEmpty(origin.UserInfo) || !string.IsNullOrEmpty(origin.Query) || !string.IsNullOrEmpty(origin.Fragment) ||
			!HostedDispatchVoiceIntakeService.Sid(NumberProviderConfig.TwilioAccountSid, "AC") ||
			string.IsNullOrWhiteSpace(NumberProviderConfig.TwilioResgridNumber))
			return null;

		var id = Guid.NewGuid().ToString("N");
		var entry = new Delivery(NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber, recipient, 1,
			ReviewedSmsDeliveryState.Pending, clock.GetUtcNow(), CallId: callId);
		return await SaveAsync(departmentId, id, entry, token) ? id : null;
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
		var incoming = status switch
		{
			"accepted" or "queued" or "sending" or "sent" => ReviewedSmsDeliveryState.CarrierAccepted,
			"delivered" => ReviewedSmsDeliveryState.Delivered,
			"failed" or "undelivered" or "canceled" => ReviewedSmsDeliveryState.Failed,
			_ => ReviewedSmsDeliveryState.Pending
		};
		if (incoming == ReviewedSmsDeliveryState.Pending || !HostedDispatchVoiceIntakeService.Sid(carrierId, "SM") && !HostedDispatchVoiceIntakeService.Sid(carrierId, "MM"))
			return;

		for (var attempt = 0; attempt < 4; attempt++)
		{
			var current = await ReadEntryAsync(departmentId, id, token);
			if (current == null || current.Account != account || current.From != from || current.To != to ||
				current.CarrierId != null && current.CarrierId != carrierId)
				return;
			var state = current.State switch
			{
				ReviewedSmsDeliveryState.Unconfirmed => current.State,
				ReviewedSmsDeliveryState.Delivered when incoming == ReviewedSmsDeliveryState.Failed => ReviewedSmsDeliveryState.Unconfirmed,
				ReviewedSmsDeliveryState.Failed when incoming == ReviewedSmsDeliveryState.Delivered => ReviewedSmsDeliveryState.Unconfirmed,
				_ => (ReviewedSmsDeliveryState)Math.Max((int)incoming, (int)current.State)
			};
			if (state == current.State)
				return;
			if (await SaveAsync(departmentId, id, current with { Revision = checked(current.Revision + 1), State = state, CarrierId = carrierId }, token))
				return;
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
		if (row == null)
			return null;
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
	private static string Context(int departmentId, string id, int revision) => $"{Prefix}{departmentId}|{id}|{revision}|";
	private sealed record Delivery(string Account, string From, string To, int Revision, ReviewedSmsDeliveryState State, DateTimeOffset CreatedOnUtc, string CarrierId = null, int? CallId = null);
}
