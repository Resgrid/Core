using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services;

public sealed class ReporterLocationService(IDispatchAccessService dispatch, IDispatcherQueueItemsRepository items,
	IDepartmentPhoneNumbersService numbers, IIntakeConversationsRepository threads, IIntakeBlockedSendersRepository blocked,
	Lazy<ICallsService> calls, IIntakeSmsProvider sms, IHostedDispatchLanguageEvidenceRepository ledger, IEncryptionService encryption,
	TimeProvider clock, IReviewedSmsDeliveryService delivery, IDispatcherDeskNotifier notifier, IAuthorizationService authorization,
	Lazy<IIntakeService> intake, Lazy<IDispatcherRoutingService> routing, IEventAggregator events, IReporterSiteDirectoryService siteDirectory,
	IDepartmentDataProtectionService dataProtection, Lazy<ICallLocationHistoryService> locationHistory) : IReporterLocationService
{
	private const string Prefix = HostedDispatchEvidenceFormats.ReporterLocation;
	private const int TextLimit = 320;

	public async Task<ReporterLocationState> StatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token)
	{
		var route = await ResolveAsync(actor, itemId, token, allowUnlinkedVoice: true);
		if (route == null)
			return null;
		var request = await ReadAsync<Request>(route.Item.DepartmentId, Key(route.Item.DispatcherQueueItemId), token);
		var current = State(request, route.Item.CallId);
		if (current.Status == ReporterLocationStatus.Reviewed)
			return current with { CanApplyIncidentPoint = await MayApplyPointAsync(actor, request) };
		if (current.Status is not (ReporterLocationStatus.Sending or ReporterLocationStatus.CarrierAccepted or ReporterLocationStatus.DeliveryUnconfirmed))
			return current;
		var outcome = await delivery.ReadAsync(route.Item.DepartmentId, request.DeliveryId, request.ProviderId, token);
		return current with { Status = outcome switch
		{
			ReviewedSmsDeliveryState.Delivered => ReporterLocationStatus.Delivered,
			ReviewedSmsDeliveryState.Failed => ReporterLocationStatus.DeliveryFailed,
			ReviewedSmsDeliveryState.CarrierAccepted => ReporterLocationStatus.CarrierAccepted,
			ReviewedSmsDeliveryState.Unconfirmed => ReporterLocationStatus.DeliveryUnconfirmed,
			_ => current.Status
		} };
	}

	public async Task<ReporterLocationState> RequestAsync(HostedDispatchLanguageApprovalActor actor, string itemId, int revision,
		bool permission, string language, CancellationToken token)
	{
		if (!permission || language is not ("en" or "es") ||
			!Uri.TryCreate(SystemBehaviorConfig.ResgridBaseUrl, UriKind.Absolute, out var origin) ||
			origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0)
			return null;

		var route = await ResolveAsync(actor, itemId, token, forSend: true, allowUnlinkedVoice: true);
		if (route == null)
			return null;
		itemId = route.Item.DispatcherQueueItemId;
		var department = route.Item.DepartmentId;
		var key = Key(itemId);
		var previous = await ReadAsync<Request>(department, key, token);
		if ((previous?.Revision ?? 0) != revision || previous?.Status == ReporterLocationStatus.Submitted ||
			previous?.CreatedOnUtc.AddSeconds(30) > clock.GetUtcNow())
			return null;

		var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
		var capability = $"{department.ToString(CultureInfo.InvariantCulture)}.{secret}";
		var hash = Digest(capability);
		var builder = new UriBuilder(origin) { Path = origin.AbsolutePath.TrimEnd('/') + "/ReporterLocation", Query = "language=" + language, Fragment = capability };
		var text = language == "es"
			? $"Resgrid: El operador solicita su ubicación. Puede compartirla en 15 min: {builder.Uri.AbsoluteUri}\nTambién puede indicar un punto de referencia al operador. Responda STOP para dejar de recibir SMS."
			: $"Resgrid: Your dispatcher requested your location. You can share it within 15 min: {builder.Uri.AbsoluteUri}\nYou can also tell the dispatcher a landmark. Reply STOP to stop texts.";
		if (route.ReferenceReply)
			text += "\n" + IntakeSmsThreadReference.Instructions(route.ThreadId).TrimEnd();
		var domains = (SystemBehaviorConfig.SmsAllowedUrlDomains ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
		if (SmsContentHelper.PrepareForSms(text, TextLimit, domains) != text)
			return null;

		if (!route.Item.CallId.HasValue)
		{
			if (revision != 0 || !await LinkVoiceReportAsync(actor, route, token))
				return null;
			route = await ResolveAsync(actor, itemId, token, forSend: true);
			if (route == null)
				return null;
		}

		var deliveryId = await delivery.PrepareAsync(department, route.Recipient, route.Item.CallId, token);
		if (deliveryId == null)
			return null;

		var now = clock.GetUtcNow();
		var request = new Request(itemId, route.Item.CallId.Value, route.Item.TargetAddress, route.Recipient, route.ThreadId,
			hash, revision + 1, actor.UserId, now, now.AddMinutes(15), ReporterLocationStatus.Sending, DeliveryId: deliveryId);
		if (!await AppendAsync(department, "locToken/" + hash, 1, new Link(itemId, request.CallId), token) ||
			!await AppendAsync(department, "locSms/" + hash, 1, new Payload(request.CallId, text, Digest(text), language, actor.UserId, now), token) ||
			!await AppendAsync(department, key, request.Revision, request, token))
			return null;

		var confirm = await ResolveAsync(actor, itemId, CancellationToken.None, forSend: true);
		var latest = await ReadAsync<Request>(department, key, CancellationToken.None);
		if (confirm?.Item.CallId != request.CallId || confirm.Recipient != request.Recipient || confirm.ThreadId != request.ThreadId || latest?.Revision != request.Revision)
			return await UpdateSentAsync(department, request, ReporterLocationStatus.Revoked, null);

		var sent = await sms.SendReviewedAsync(request.Recipient, text, department, TextLimit,
			ReviewedSmsDeliveryService.CallbackUrl(department, deliveryId), CancellationToken.None);
		return await UpdateSentAsync(department, request,
			sent?.Success == true && !string.IsNullOrWhiteSpace(sent.ProviderMessageId)
				? ReporterLocationStatus.CarrierAccepted : ReporterLocationStatus.DeliveryUnconfirmed, sent?.ProviderMessageId);
	}

	public async Task<ReporterLocationState> RevokeAsync(HostedDispatchLanguageApprovalActor actor, string itemId, int revision, CancellationToken token)
	{
		var route = await ResolveAsync(actor, itemId, token);
		if (route == null)
			return null;
		itemId = route.Item.DispatcherQueueItemId;
		var previous = await ReadAsync<Request>(actor.DepartmentId, Key(itemId), token);
		if (previous?.Revision != revision || previous.CallId != route.Item.CallId ||
			previous.Status is not (ReporterLocationStatus.Sending or ReporterLocationStatus.CarrierAccepted or ReporterLocationStatus.DeliveryUnconfirmed))
			return null;
		var next = previous with { Revision = revision + 1, Status = ReporterLocationStatus.Revoked, Reviewer = actor.UserId };
		return await AppendAsync(actor.DepartmentId, Key(itemId), next.Revision, next, token) ? State(next, route.Item.CallId) : null;
	}

	public async Task<ReporterLocationState> ReviewAsync(HostedDispatchLanguageApprovalActor actor, string itemId, int revision, bool accept, string reason, CancellationToken token)
	{
		if (string.IsNullOrWhiteSpace(reason) || reason.Length > 300 || ProtectedOutboundGuard.MightContainEnvelope(reason))
			return null;
		var route = await ResolveAsync(actor, itemId, token);
		if (route == null)
			return null;
		itemId = route.Item.DispatcherQueueItemId;
		var previous = await ReadAsync<Request>(actor.DepartmentId, Key(itemId), token);
		if (previous?.Revision != revision || previous.CallId != route.Item.CallId || previous.Status != ReporterLocationStatus.Submitted)
			return null;
		var next = previous with { Revision = revision + 1, Status = accept ? ReporterLocationStatus.Reviewed : ReporterLocationStatus.Dismissed,
			Reviewer = actor.UserId, ReviewNote = reason };
		if (!await AppendAsync(actor.DepartmentId, Key(itemId), next.Revision, next, token))
			return null;

		if (accept)
			await RecordCallObservationAsync(next, actor.UserId);
		return State(next, route.Item.CallId) with { CanApplyIncidentPoint = accept && await MayApplyPointAsync(actor, next) };
	}

	public async Task<ReporterLocationState> ApplyIncidentPointAsync(HostedDispatchLanguageApprovalActor actor, string itemId, int revision, CancellationToken token)
	{
		var route = await ResolveAsync(actor, itemId, token);
		if (route == null)
			return null;
		var item = route.Item;
		itemId = item.DispatcherQueueItemId;
		var key = Key(itemId);
		var previous = await ReadAsync<Request>(actor.DepartmentId, key, token);
		if (previous?.Revision != revision || previous.CallId != item.CallId || previous.Status != ReporterLocationStatus.Reviewed ||
			!await MayApplyPointAsync(actor, previous))
			return null;

		var next = previous with { Revision = revision + 1, Status = ReporterLocationStatus.Applied, Reviewer = actor.UserId };
		var point = IncidentPoint(next);
		var row = new HostedDispatchLanguageEvidenceRow(actor.DepartmentId, key, next.Revision, Seal(actor.DepartmentId, key, next.Revision, next))
		{
			CallId = next.CallId, RecordedOnUtc = clock.GetUtcNow().UtcDateTime
		};
		var coordinates = FormattableString.Invariant($"{point.Latitude},{point.Longitude}");
		if (!await ledger.TryApplyIncidentPointAsync(row, itemId, item.Version, actor.UserId, coordinates, token))
			return null;

		var call = await calls.Value.GetCallByIdAsync(next.CallId, bypassCache: true);
		if (call?.DepartmentId == actor.DepartmentId)
		{
			await locationHistory.Value.IndexCallAsync(call, CancellationToken.None);
			events.SendMessage(new Resgrid.Model.Events.CallUpdatedEvent { DepartmentId = actor.DepartmentId, Call = call });
		}
		return State(next, item.CallId);
	}

	private async Task<bool> MayApplyPointAsync(HostedDispatchLanguageApprovalActor actor, Request request)
	{
		if (request == null || !IncidentPoint(request).Latitude.HasValue ||
			!await authorization.CanUserEditCallAsync(actor.UserId, request.CallId))
			return false;
		var policy = await dataProtection.GetPolicyByDepartmentIdAsync(actor.DepartmentId, bypassCache: true);
		if (policy != null && policy.State != (int)DepartmentDataProtectionState.Disabled)
			return false;
		var call = await calls.Value.GetCallByIdAsync(request.CallId, bypassCache: true);
		return call is { IsDeleted: false } && call.DepartmentId == actor.DepartmentId && string.IsNullOrWhiteSpace(call.GeoLocationData) &&
			string.IsNullOrWhiteSpace(call.Address) && call.LocationPoiId == null && string.IsNullOrWhiteSpace(call.IndoorMapZoneId) &&
			string.IsNullOrWhiteSpace(call.IndoorMapFloorId);
	}

	private static (decimal? Latitude, decimal? Longitude) IncidentPoint(Request request)
	{
		var observation = request.Observation;
		if (observation?.SuggestedIncidentLatitude != null)
			return (observation.SuggestedIncidentLatitude, observation.SuggestedIncidentLongitude);
		if (observation?.Relevance == ReporterLocationRelevance.AtIncident && observation.Latitude.HasValue)
			return (observation.Latitude, observation.Longitude);
		var site = request.SiteMatch?.Site.Incident;
		return (site?.Latitude, site?.Longitude);
	}

	private async Task RecordCallObservationAsync(Request request, string userId)
	{
		try
		{
			await calls.Value.SaveCallNoteAsync(new CallNote
			{
				CallId = request.CallId, UserId = userId, Source = (int)CallNoteSources.System, Timestamp = clock.GetUtcNow().UtcDateTime,
				Note = "Dispatcher accepted the reporter's location as an observation.",
				Latitude = request.Observation.Latitude, Longitude = request.Observation.Longitude
			}, CancellationToken.None);
		}
		catch (Exception ex)
		{
			Logging.LogException(ex, $"Reporter location observation could not be copied to call {request.CallId}.");
		}
	}

	public async Task<bool> SubmitAsync(string capability, ReporterLocationObservation observation, CancellationToken token)
	{
		if (!IntakeConfig.ReporterLocationEnabled || capability is not { Length: >= 50 and <= 59 } || !Valid(observation))
			return false;
		var parts = capability.Split('.', 2);
		if (parts.Length != 2 || parts[1].Length != 48 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var department) || department <= 0)
			return false;

		var hash = Digest(capability);
		var link = await ReadAsync<Link>(department, "locToken/" + hash, token);
		if (link == null)
			return false;

		var key = Key(link.ItemId);
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var current = await ReadAsync<Request>(department, key, token);
			if (current?.Hash != hash || current.CallId != link.CallId || current.ExpiresOnUtc <= clock.GetUtcNow())
				return false;
			if (current.Status is ReporterLocationStatus.Submitted or ReporterLocationStatus.Declined or ReporterLocationStatus.Reviewed or
				ReporterLocationStatus.Dismissed or ReporterLocationStatus.Applied)
				return current.Observation == observation;
			if (current.Status is not (ReporterLocationStatus.Sending or ReporterLocationStatus.CarrierAccepted or ReporterLocationStatus.DeliveryUnconfirmed) ||
				!await CanRedeemAsync(department, current, token))
				return false;

			ReporterSiteMatch site = null;
			if (observation.SiteCode != null)
			{
				try { site = await siteDirectory.ResolveAsync(department, observation.SiteCode, token); }
				catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
				{
					Logging.LogException(ex, "Reporter site-code lookup could not be completed. Preserve the original observation.");
				}
			}
			var next = current with { Revision = current.Revision + 1, Status = observation.Declined ? ReporterLocationStatus.Declined : ReporterLocationStatus.Submitted,
				Observation = observation, SiteMatch = site, SubmittedOnUtc = clock.GetUtcNow() };
			if (next.SubmittedOnUtc < current.ExpiresOnUtc && await AppendAsync(department, key, next.Revision, next, token, current.ExpiresOnUtc))
			{
				if (!observation.Declined)
					await NotifyAsync(department, next);
				return true;
			}
		}
		return false;
	}

	private async Task NotifyAsync(int department, Request request)
	{
		try
		{
			var item = await items.GetItemAsync(request.ItemId);
			if (item?.DepartmentId == department && item.CallId == request.CallId && item.State == (int)DispatcherQueueItemStates.Accepted &&
				!string.IsNullOrWhiteSpace(item.AssignedUserId) && await dispatch.CanUseDispatchAsync(department, item.AssignedUserId))
				await notifier.NotifyMessageAsync(item, item.AssignedUserId, "A reporter location is ready for review.", CancellationToken.None);
		}
		catch (Exception ex)
		{
			Logging.LogException(ex, $"Reporter location notification failed for desk item {request.ItemId}.");
		}
	}

	private async Task<bool> CanRedeemAsync(int department, Request request, CancellationToken token)
	{
		var item = await items.GetItemAsync(request.ItemId);
		if (item?.DepartmentId != department || item.CallId != request.CallId || !item.IsOpen() ||
			item.TargetAddress != request.Number || !await ActiveAsync(department, request.Number, request.Recipient, request.CallId))
			return false;
		var route = await ParticipantAsync(item, token);
		return route?.Recipient == request.Recipient && route.ThreadId == request.ThreadId;
	}

	private async Task<bool> LinkVoiceReportAsync(HostedDispatchLanguageApprovalActor actor, Route route, CancellationToken token)
	{
		var item = route.Item;
		if (!item.IsPrivateVoice || !HostedDispatchVoiceIntakeService.Sid(item.ExternalReference, "CA") ||
			!await authorization.CanUserCreateCallAsync(actor.UserId, actor.DepartmentId))
			return false;

		var report = await intake.Value.ReceiveAsync(new IntakeEnvelope
		{
			ChannelType = IntakeChannelTypes.Voice, HostedVoiceDepartmentId = item.DepartmentId, ChannelAddress = item.TargetAddress,
			Sender = route.Recipient,
			ProviderMessageId = item.PrivateVoiceSiteRouting == null ? item.ExternalReference : PrivateDispatchSiteRoute.ReportReference(item.ExternalReference),
			Subject = "Private voice report",
			Body = "Dispatcher requested a location during private voice intake.", ReceivedOnUtc = clock.GetUtcNow().UtcDateTime
		}, token);
		return report?.DepartmentId == item.DepartmentId && report.CallId is > 0 &&
			(await routing.Value.LinkCallAsync(item.DepartmentId, item.DispatcherQueueItemId, actor.UserId, report.CallId.Value, token)).Success;
	}

	private async Task<Route> ResolveAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token, bool forSend = false, bool allowUnlinkedVoice = false)
	{
		if (!IntakeConfig.ReporterLocationEnabled || actor?.DepartmentId <= 0 || string.IsNullOrWhiteSpace(actor?.UserId) || !Guid.TryParse(itemId, out _) ||
			!await dispatch.CanUseDispatchAsync(actor.DepartmentId, actor.UserId))
			return null;
		var item = await items.GetItemAsync(itemId);
		if (item?.DepartmentId != actor.DepartmentId || item.AssignedUserId != actor.UserId ||
			item.State != (int)DispatcherQueueItemStates.Accepted)
			return null;
		var route = await ParticipantAsync(item, token);
		if (route == null || !await ActiveAsync(item.DepartmentId, item.TargetAddress, route.Recipient, item.CallId, forSend))
			return null;
		if (item.CallId.HasValue)
			return await authorization.CanUserViewCallAsync(actor.UserId, item.CallId.Value) ? route : null;
		return allowUnlinkedVoice && IntakeConfig.Enabled && item.IsPrivateVoice && HostedDispatchVoiceIntakeService.Sid(item.ExternalReference, "CA") &&
			await authorization.CanUserCreateCallAsync(actor.UserId, actor.DepartmentId) ? route : null;
	}

	private async Task<Route> ParticipantAsync(DispatcherQueueItem item, CancellationToken token)
	{
		if (item.Kind == (int)DispatcherQueueItemKinds.Text)
		{
			var threadId = DispatcherRoutingPolicy.IntakeConversationIdOf(item);
			if (!Guid.TryParse(threadId, out _))
				return null;
			var thread = await threads.GetByIdAsync(threadId);
			if (thread?.DepartmentId != item.DepartmentId || thread.CallId != item.CallId || thread.DeskItemId != item.DispatcherQueueItemId ||
				thread.ChannelType != (int)IntakeChannelTypes.Sms || thread.InboundAddress != item.TargetAddress || thread.OptedOut ||
				!thread.IsOpen || thread.ReplyFromAddress != NumberProviderConfig.TwilioResgridNumber ||
				!thread.ExplicitSmsReply && !await threads.HasUniqueSmsReplyRouteAsync(thread,
					clock.GetUtcNow().UtcDateTime.AddHours(-Math.Max(1, IntakeConfig.ConversationReplyWindowHours)), token))
				return null;
			return new(item, thread.ParticipantAddress, threadId, thread.ExplicitSmsReply);
		}
		return item.IsPrivateVoice ? new(item, item.SourceAddress, null) : null;
	}

	private async Task<bool> ActiveAsync(int department, string numberAddress, string recipient, int? callId, bool forSend = true)
	{
		if (string.IsNullOrWhiteSpace(recipient) || IntakeChannelAddresses.PhoneNumber(recipient) != recipient ||
			string.IsNullOrWhiteSpace(numberAddress) ||
			forSend && (string.IsNullOrWhiteSpace(NumberProviderConfig.TwilioResgridNumber) ||
				await blocked.GetInForceAsync(department, recipient, clock.GetUtcNow().UtcDateTime) != null))
			return false;
		var number = await numbers.GetByNumberAsync(numberAddress);
		if (number?.DepartmentId != department || number.Status != (int)DepartmentPhoneNumberStatuses.Active)
			return false;
		if (!callId.HasValue)
			return true;
		var call = await calls.Value.GetCallByIdAsync(callId.Value, bypassCache: true);
		return call?.DepartmentId == department && !call.IsDeleted && call.State is (int)CallStates.Pending or (int)CallStates.Active;
	}

	private async Task<ReporterLocationState> UpdateSentAsync(int department, Request request, ReporterLocationStatus status, string providerId)
	{
		var key = Key(request.ItemId);
		var changed = request with { Revision = request.Revision + 1, Status = status, ProviderId = providerId };
		return await AppendAsync(department, key, changed.Revision, changed, CancellationToken.None)
			? State(changed, request.CallId) : State(await ReadAsync<Request>(department, key, CancellationToken.None), request.CallId);
	}

	private ReporterLocationState State(Request value, int? callId)
	{
		if (value == null || value.CallId != callId)
			return new(ReporterLocationStatus.Ready, null, null, null, null, value?.Revision ?? 0);
		var status = value.Status;
		if (status is ReporterLocationStatus.Sending or ReporterLocationStatus.CarrierAccepted or ReporterLocationStatus.DeliveryUnconfirmed)
		{
			if (value.ExpiresOnUtc <= clock.GetUtcNow())
				status = ReporterLocationStatus.Expired;
			else if (status == ReporterLocationStatus.Sending && value.CreatedOnUtc.AddMinutes(1) <= clock.GetUtcNow())
				status = ReporterLocationStatus.DeliveryUnconfirmed;
		}
		return new(status, value.ExpiresOnUtc, value.Observation, value.SubmittedOnUtc, value.ReviewNote, value.Revision, SiteMatch: value.SiteMatch);
	}

	private static bool Valid(ReporterLocationObservation value) => value != null &&
		Enum.IsDefined(value.Relevance) && (value.SiteCode == null || ReporterSiteDirectoryService.ValidCode(value.SiteCode)) && (value.Landmark == null || value.Landmark.Length <= 400 && !ProtectedOutboundGuard.MightContainEnvelope(value.Landmark)) &&
		(value.Latitude.HasValue == value.Longitude.HasValue) && (value.SuggestedIncidentLatitude.HasValue == value.SuggestedIncidentLongitude.HasValue) &&
		value.Latitude is null or (>= -90 and <= 90) && value.Longitude is null or (>= -180 and <= 180) &&
		value.SuggestedIncidentLatitude is null or (>= -90 and <= 90) && value.SuggestedIncidentLongitude is null or (>= -180 and <= 180) &&
		value.AccuracyMeters is null or (>= 0 and <= 100000) && (value.Latitude.HasValue || (!value.AccuracyMeters.HasValue && !value.DeviceTime.HasValue)) &&
		(value.Declined ? !value.Latitude.HasValue && !value.SuggestedIncidentLatitude.HasValue && string.IsNullOrEmpty(value.Landmark) && value.SiteCode == null
			: value.Latitude.HasValue || value.SuggestedIncidentLatitude.HasValue || !string.IsNullOrWhiteSpace(value.Landmark) || value.SiteCode != null);

	private async Task<T> ReadAsync<T>(int department, string key, CancellationToken token) where T : class
	{
		var row = await ledger.LatestAsync(department, key, token);
		if (row == null)
			return null;
		var plain = row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		var context = Context(department, key, row.Revision);
		return plain?.StartsWith(context, StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<T>(plain[context.Length..]) :
			throw new CryptographicException("Invalid reporter location evidence.");
	}

	private Task<bool> AppendAsync<T>(int department, string key, int revision, T value, CancellationToken token, DateTimeOffset? deadline = null)
	{
		var secured = Seal(department, key, revision, value);
		int? callId = value switch
		{
			Request request => request.CallId,
			Link link => link.CallId,
			Payload payload => payload.CallId,
			_ => null
		};
		var row = new HostedDispatchLanguageEvidenceRow(department, key, revision, secured)
		{
			CallId = callId, RecordedOnUtc = callId.HasValue ? clock.GetUtcNow().UtcDateTime : null
		};
		return deadline.HasValue ? ledger.TryAppendBeforeAsync(row, null, deadline.Value.UtcDateTime, token) : ledger.TryAppendAsync(row, null, token);
	}

	private string Seal<T>(int department, string key, int revision, T value)
	{
		var secured = encryption.Encrypt(Context(department, key, revision) + JsonSerializer.Serialize(value));
		if (secured?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Reporter location evidence could not be sealed.");
		return secured;
	}

	private static string Key(string itemId) => "location/" + itemId;
	private static string Context(int department, string key, int revision) => $"{Prefix}{department}|{key}|{revision}|";
	private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
	private sealed record Route(DispatcherQueueItem Item, string Recipient, string ThreadId, bool ReferenceReply = false);
	private sealed record Link(string ItemId, int CallId);
	private sealed record Payload(int CallId, string Text, string Digest, string Language, string Operator, DateTimeOffset RecordedOnUtc);
	private sealed record Request(string ItemId, int CallId, string Number, string Recipient, string ThreadId, string Hash, int Revision, string RequestedBy,
		DateTimeOffset CreatedOnUtc, DateTimeOffset ExpiresOnUtc, ReporterLocationStatus Status, string ProviderId = null,
		ReporterLocationObservation Observation = null, DateTimeOffset? SubmittedOnUtc = null, string Reviewer = null, string ReviewNote = null, string DeliveryId = null, ReporterSiteMatch SiteMatch = null);
}
