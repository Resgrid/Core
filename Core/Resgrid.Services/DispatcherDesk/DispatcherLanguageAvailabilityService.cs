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
			var sameMatch = previous != null && previous with { ObservedOnUtc = observedOnUtc, NotificationSent = false, DeliveryId = null } == observation;
			observation = observation with
			{
				NotificationSent = sameMatch && previous.NotificationSent == true,
				DeliveryId = availableMemberId == null ? null : (sameMatch ? previous.DeliveryId : null) ?? Guid.NewGuid().ToString("N")
			};

			var revision = prior?.Revision ?? 0;
			if (previous != observation && !await AppendAsync(item.DepartmentId, key, ++revision, observation, token))
				continue;

			if (observation.DeliveryId == null || observation.NotificationSent == true)
				return;

			current = await items.GetItemAsync(item.DispatcherQueueItemId);
			if (current?.Version == item.Version && current.State == item.State &&
				(await evidence.LatestAsync(item.DepartmentId, key, token))?.Revision == revision &&
				await notifier.NotifyLanguageMatchAsync(current, item.AssignedUserId, observation.DeliveryId, token))
				await MarkSentAsync(item.DepartmentId, key, observation.DeliveryId, token);
			return;
		}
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
	private sealed record Observation(string OwnerId, DateTime? AcceptedOn, string Language, string CandidateId, DateTime ObservedOnUtc, bool? NotificationSent = false, string DeliveryId = null);
}
