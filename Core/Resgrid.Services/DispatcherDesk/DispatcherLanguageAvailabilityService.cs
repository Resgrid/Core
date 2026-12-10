using System;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
			if (previous != null && previous with { ObservedOnUtc = observedOnUtc } == observation)
				return;

			var revision = (prior?.Revision ?? 0) + 1;
			var sealedObservation = encryption.Encrypt(Context(item.DepartmentId, key, revision) + JsonSerializer.Serialize(observation));
			if (sealedObservation?.StartsWith("enc2:", StringComparison.Ordinal) != true)
				throw new CryptographicException("Desk language availability could not be sealed.");
			if (!await evidence.TryAppendAsync(new(item.DepartmentId, key, revision, sealedObservation), null, token))
				continue;

			if (availableMemberId != null)
			{
				current = await items.GetItemAsync(item.DispatcherQueueItemId);
				if (current?.Version == item.Version && current.State == item.State)
					await notifier.NotifyLanguageMatchAsync(current, item.AssignedUserId, token);
			}
			return;
		}
	}

	private Observation Read(HostedDispatchLanguageEvidenceRow row)
	{
		if (row == null)
			return null;
		var context = Context(row.DepartmentId, row.SubjectKey, row.Revision);
		var text = row.Evidence?.StartsWith("enc2:", StringComparison.Ordinal) == true ? encryption.Decrypt(row.Evidence) : null;
		if (text?.StartsWith(context, StringComparison.Ordinal) != true)
			throw new CryptographicException("Invalid desk language availability evidence.");
		return JsonSerializer.Deserialize<Observation>(text[context.Length..]);
	}

	private static string Context(int department, string key, int revision) => $"{Prefix}{department}|{key}|{revision}|";
	private sealed record Observation(string OwnerId, DateTime? AcceptedOn, string Language, string CandidateId, DateTime ObservedOnUtc);
}
