using System;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// The Documenso token departments sign with (plan §22.3 as amended 2026-12-05): one instance and one shared team per
	/// installation, whose token is ESignConfig.PlatformApiToken. Departments no longer get their own team. Requests created while
	/// they could stay pinned to that department's <see cref="ESignProviderAccount"/> (its token encrypted with the department key)
	/// until they close, so those envelopes can still be reconciled.
	/// </summary>
	public class ESignAccountService : IESignAccountService
	{
		private readonly IESignProviderAccountsRepository _accounts;
		private readonly IEncryptionService _encryption;
		private readonly IDepartmentsService _departments;
		private readonly IESignProvider _provider;

		public ESignAccountService(IESignProviderAccountsRepository accounts, IEncryptionService encryption, IDepartmentsService departments, IESignProvider provider)
		{
			_accounts = accounts;
			_encryption = encryption;
			_departments = departments;
			_provider = provider;
		}

		public bool IsPlatformConfigured() => _provider != null && _provider.IsAvailable;

		public bool HasPlatformToken() => !string.IsNullOrWhiteSpace(ESignConfig.PlatformApiToken);

		private static string PlatformToken => string.IsNullOrWhiteSpace(ESignConfig.PlatformApiToken) ? null : ESignConfig.PlatformApiToken.Trim();

		public Task<ESignCredentialSources> GetSourceAsync(int departmentId) =>
			Task.FromResult(departmentId > 0 && IsPlatformConfigured() && HasPlatformToken() ? ESignCredentialSources.Platform : ESignCredentialSources.None);

		public Task<string> ResolveForNewRequestAsync(int departmentId) => Task.FromResult(departmentId > 0 ? PlatformToken : null);

		public async Task<string> GetApiTokenForRequestAsync(SignatureRequestRecord request)
		{
			if (request == null || request.DepartmentId <= 0)
				return null;
			if (!request.ESignProviderAccountId.HasValue)
				return PlatformToken;

			// A request from before the shared team: its pinned account, active or not. Another department's row is never used.
			var account = await _accounts.GetByIdAsync(request.ESignProviderAccountId.Value);
			if (account == null || account.DepartmentId != request.DepartmentId || string.IsNullOrWhiteSpace(account.ApiTokenEncrypted))
			{
				Logging.LogError($"E-sign request {request.SignatureRequestId} (department {request.DepartmentId}) is pinned to e-sign account {request.ESignProviderAccountId.Value}, which no longer has a token; its envelope cannot be reconciled until the request expires.");
				return null;
			}
			return await DecryptAsync(account);
		}

		public async Task<bool?> CheckPlatformTokenAsync(CancellationToken cancellationToken = default)
		{
			var platform = PlatformToken;
			if (platform == null || !IsPlatformConfigured())
				return null;

			bool? accepted;
			try
			{
				accepted = await _provider.CheckTokenAsync(platform, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "The e-sign platform token check could not reach the platform.");
				return null;
			}

			if (accepted == false)
				Logging.LogError("The e-sign platform refused the shared API token (ESignConfig.PlatformApiToken): signing by link is down for every department. Create a new token on the shared Documenso team, update RESGRID__ESignConfig__PlatformApiToken and roll the pods.");
			return accepted;
		}

		private async Task<string> DecryptAsync(ESignProviderAccount account)
		{
			try
			{
				var department = await _departments.GetDepartmentByIdAsync(account.DepartmentId, false);
				return _encryption.DecryptForDepartment(account.ApiTokenEncrypted, account.DepartmentId, department?.Code);
			}
			catch (Exception ex)
			{
				// An unreadable token is "not configured" (remote signing refuses), never an exception at the signer.
				Logging.LogException(ex, "The department's e-sign API token could not be decrypted.");
				return null;
			}
		}
	}

	/// <summary>
	/// Webhook hints from the e-sign platform (Resgrid.Web.Eventing). Idempotent by the provider's event id; the hint keeps only
	/// the envelope id, and worker 90 re-fetches the envelope before anything changes.
	/// </summary>
	public class ESignWebhookService : IESignWebhookService
	{
		private readonly IESignWebhookEventsRepository _events;

		public ESignWebhookService(IESignWebhookEventsRepository events)
		{
			_events = events;
		}

		public async Task<bool> RecordHintAsync(ESignProviderKinds provider, string providerEventId, string eventType, string envelopeId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(providerEventId) || string.IsNullOrWhiteSpace(envelopeId))
				return false;

			var id = ESignWebhookPolicy.IdFor(provider, providerEventId);
			return await _events.TryInsertAsync(new ESignWebhookEvent
			{
				ESignWebhookEventId = id,
				ProviderKind = (int)provider,
				ProviderEventId = id.Substring(id.IndexOf(':') + 1),
				EventType = Clip(eventType, 64),
				EnvelopeId = Clip(envelopeId, 128),
				State = (int)ESignWebhookEventStates.Pending,
				ReceivedOn = DateTime.UtcNow,
				Attempts = 0
			}, cancellationToken);
		}

		public Task<int> PurgeExpiredAsync(DateTime utcNow, CancellationToken cancellationToken = default) =>
			_events.PurgeReceivedBeforeAsync(utcNow - ESignWebhookPolicy.Retention, cancellationToken);

		private static string Clip(string value, int max) => string.IsNullOrWhiteSpace(value) ? null : (value.Trim().Length > max ? value.Trim().Substring(0, max) : value.Trim());
	}
}
