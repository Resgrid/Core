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

public sealed class DispatcherLanguageAvailabilityService(IHostedDispatchLanguageEvidenceRepository evidence, IEncryptionService encryption,
	IDispatcherQueueItemsRepository items, IDispatcherDeskNotifier notifier) : IDispatcherLanguageAvailabilityService
{
	private const string Prefix = "resgrid-private-dispatch-language-availability-v1|";

	public async Task ObserveAsync(DispatcherQueueItem item, string availableMemberId, DateTime observedOnUtc, CancellationToken token)
	{
		if (item?.State != (int)DispatcherQueueItemStates.Accepted || string.IsNullOrWhiteSpace(item.AssignedUserId))
			return;

		var key = "languageAvailability/" + item.DispatcherQueueItemId;
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var prior = await evidence.LatestAsync(item.DepartmentId, key, token);
			var previous = Read(prior);
			if (previous == null && availableMemberId == null || previous?.ObservedOnUtc > observedOnUtc)
				return;

			var current = await items.GetItemAsync(item.DispatcherQueueItemId);
			if (current?.Version != item.Version || current.State != item.State)
				return;

			var observation = new Observation(item.AssignedUserId, item.AcceptedOn, item.ReporterLanguage, availableMemberId, observedOnUtc);
			var sameMatch = previous != null && previous with { ObservedOnUtc = observedOnUtc, NotificationSent = false, DeliveryId = null, Dismissed = false } == observation;
			var candidateWithdrawn = previous != null && !string.IsNullOrWhiteSpace(previous.CandidateId) && string.IsNullOrWhiteSpace(availableMemberId);
			observation = observation with
			{
				NotificationSent = sameMatch && previous.NotificationSent == true,
				DeliveryId = availableMemberId == null ? null : (sameMatch ? previous.DeliveryId : null) ?? Guid.NewGuid().ToString("N"),
				Dismissed = sameMatch && previous.Dismissed == true
			};

			var revision = prior?.Revision ?? 0;
			if (previous != observation && !await AppendAsync(item.DepartmentId, key, ++revision, observation, token))
				continue;

			if (candidateWithdrawn)
			{
				await notifier.PublishDeskChangedAsync(item.DepartmentId, item.AssignedUserId);
				return;
			}

			if (observation.DeliveryId == null || observation.NotificationSent == true || observation.Dismissed == true)
				return;

			current = await items.GetItemAsync(item.DispatcherQueueItemId);
			if (current?.Version == item.Version && current.State == item.State &&
				(await evidence.LatestAsync(item.DepartmentId, key, token))?.Revision == revision &&
				await notifier.NotifyLanguageMatchAsync(current, item.AssignedUserId, observation.DeliveryId, token))
				await MarkSentAsync(item.DepartmentId, key, observation.DeliveryId, token);
			return;
		}
	}

	public async Task<bool> DismissAsync(DispatcherQueueItem item, string userId, DateTime dismissedOnUtc, CancellationToken token)
	{
		if (item?.State != (int)DispatcherQueueItemStates.Accepted || string.IsNullOrWhiteSpace(userId) ||
			!string.Equals(item.AssignedUserId, userId, StringComparison.OrdinalIgnoreCase))
			return false;

		var key = "languageAvailability/" + item.DispatcherQueueItemId;
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var prior = await evidence.LatestAsync(item.DepartmentId, key, token);
			var previous = Read(prior);
			if (previous != null && previous.Dismissed == true &&
				string.Equals(previous.OwnerId, item.AssignedUserId, StringComparison.OrdinalIgnoreCase) &&
				previous.AcceptedOn == item.AcceptedOn &&
				string.Equals(previous.Language, item.ReporterLanguage, StringComparison.OrdinalIgnoreCase))
				return true;

			var next = previous != null &&
				string.Equals(previous.OwnerId, item.AssignedUserId, StringComparison.OrdinalIgnoreCase) &&
				previous.AcceptedOn == item.AcceptedOn &&
				string.Equals(previous.Language, item.ReporterLanguage, StringComparison.OrdinalIgnoreCase)
				? previous with { ObservedOnUtc = dismissedOnUtc, Dismissed = true }
				: new Observation(item.AssignedUserId, item.AcceptedOn, item.ReporterLanguage, previous?.CandidateId, dismissedOnUtc,
					NotificationSent: true, DeliveryId: previous?.DeliveryId, Dismissed: true);

			var revision = (prior?.Revision ?? 0) + 1;
			if (await AppendAsync(item.DepartmentId, key, revision, next, token))
			{
				await notifier.PublishDeskChangedAsync(item.DepartmentId, item.AssignedUserId);
				return true;
			}
		}

		return false;
	}

	public async Task<bool> IsDismissedAsync(DispatcherQueueItem item, string candidateUserId, CancellationToken token)
	{
		if (item?.State != (int)DispatcherQueueItemStates.Accepted || string.IsNullOrWhiteSpace(item.AssignedUserId))
			return false;

		var prior = await evidence.LatestAsync(item.DepartmentId, "languageAvailability/" + item.DispatcherQueueItemId, token);
		var previous = Read(prior);
		if (previous?.Dismissed != true)
			return false;

		if (!string.Equals(previous.OwnerId, item.AssignedUserId, StringComparison.OrdinalIgnoreCase) ||
			previous.AcceptedOn != item.AcceptedOn ||
			!string.Equals(previous.Language, item.ReporterLanguage, StringComparison.OrdinalIgnoreCase))
			return false;

		// If the dismissal was for a specific candidate and a different candidate is now top match, resurface it.
		return string.IsNullOrWhiteSpace(previous.CandidateId) ||
			string.Equals(previous.CandidateId, candidateUserId, StringComparison.OrdinalIgnoreCase);
	}

	private async Task MarkSentAsync(int departmentId, string key, string deliveryId, CancellationToken token)
	{
		for (var attempt = 0; attempt < 3; attempt++)
		{
			var row = await evidence.LatestAsync(departmentId, key, token);
			var current = Read(row);
			if (current?.DeliveryId != deliveryId || current.NotificationSent == true ||
				await AppendAsync(departmentId, key, row.Revision + 1, current with { NotificationSent = true }, token))
				return;
		}
	}

	private async Task<bool> AppendAsync(int departmentId, string key, int revision, Observation observation, CancellationToken token)
	{
		try
		{
			var sealedObservation = encryption.Encrypt(Context(departmentId, key, revision) + JsonSerializer.Serialize(observation));
			if (sealedObservation?.StartsWith("enc2:", StringComparison.Ordinal) != true)
				throw new CryptographicException("Desk language availability could not be sealed.");
			return await evidence.TryAppendAsync(new(departmentId, key, revision, sealedObservation), null, token);
		}
		catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
		{
			Logging.LogStructuredError(error, "{Operation} failed for department {DepartmentId}, subject {SubjectKey}, revision {Revision}.",
				nameof(AppendAsync), departmentId, key, revision);
			throw;
		}
	}

	private Observation Read(HostedDispatchLanguageEvidenceRow row)
	{
		if (row == null)
			return null;
		var context = Context(row.DepartmentId, row.SubjectKey, row.Revision);
		if (row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid desk language availability envelope.");
		string text;
		try
		{
			text = encryption.Decrypt(row.Evidence);
		}
		catch (CryptographicException) when (!string.IsNullOrEmpty(HostedDispatchLanguageConfig.PreviousApprovalEncryptionKey) &&
			!string.IsNullOrEmpty(HostedDispatchLanguageConfig.PreviousApprovalEncryptionSalt))
		{
			text = EncryptionService.DecryptAesGcm(row.Evidence, HostedDispatchLanguageConfig.PreviousApprovalEncryptionKey,
				HostedDispatchLanguageConfig.PreviousApprovalEncryptionSalt);
		}
		if (text?.StartsWith(context, StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid desk language availability evidence.");
		return JsonSerializer.Deserialize<Observation>(text[context.Length..]);
	}

	private static string Context(int department, string key, int revision) => $"{Prefix}{department}|{key}|{revision}|";
	private sealed record Observation(string OwnerId, DateTime? AcceptedOn, string Language, string CandidateId, DateTime ObservedOnUtc, bool? NotificationSent = false, string DeliveryId = null, bool? Dismissed = false);
}
