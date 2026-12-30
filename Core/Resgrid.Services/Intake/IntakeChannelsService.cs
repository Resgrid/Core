using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Intake
{
	/// <summary>
	/// A department's intake channels (M0323). Addresses are normalized per transport (IntakeChannelAddresses) and unique per
	/// transport + address across every department (one live channel may listen on an address); the partial unique index
	/// UX_IntakeChannels_Address backs the check. Webhook channels get a generated token as their address and a signing secret
	/// encrypted with the system key (IEncryptionService): the API host verifies it, and ASP.NET data protection keys are only
	/// persisted by the web host (Startup AddDataProtection), so a data-protection payload could not be read there.
	/// <para>
	/// Email, SMS and voice channels listen only on addresses Resgrid receives for: a name at the dispatch email domain, or the
	/// department's own Active private inbound dispatch numbers (DepartmentPhoneNumbers). Nothing sent anywhere else ever reaches intake.
	/// A number takes one SMS and one voice channel, an email name one channel. A department's channel names are unique too, so the name
	/// on a pending call says which channel it came from.
	/// </para>
	/// <para>
	/// Changes the number lifecycle makes (<see cref="EnsureChannelAsync"/>, <see cref="DisableChannelsForAddressAsync"/>) are audited
	/// here; an administrator's are audited by the page, which knows the request behind them.
	/// </para>
	/// </summary>
	public class IntakeChannelsService : IIntakeChannelsService
	{
		private const string SecretPrefix = "enc1:";

		private readonly IIntakeChannelsRepository _channels;
		private readonly IDepartmentSettingsService _departmentSettings;
		private readonly IEncryptionService _encryption;
		private readonly TimeProvider _clock;
		private readonly IDepartmentPhoneNumbersRepository _phoneNumbers;
		private readonly IEventAggregator _events;

		public IntakeChannelsService(IIntakeChannelsRepository channels, IDepartmentSettingsService departmentSettings, IEncryptionService encryption, TimeProvider clock,
			IDepartmentPhoneNumbersRepository phoneNumbers, IEventAggregator events)
		{
			_channels = channels;
			_departmentSettings = departmentSettings;
			_encryption = encryption;
			_clock = clock;
			// The repository, not IDepartmentPhoneNumbersService: that service depends on this one.
			_phoneNumbers = phoneNumbers;
			_events = events;
		}

		public async Task<List<IntakeChannel>> GetChannelsForDepartmentAsync(int departmentId)
		{
			var channels = await _channels.GetLiveForDepartmentAsync(departmentId) ?? new List<IntakeChannel>();
			return channels.Where(c => c.DepartmentId == departmentId && !c.IsDeleted)
				.OrderBy(c => c.Name ?? string.Empty, StringComparer.CurrentCultureIgnoreCase).ToList();
		}

		public async Task<IntakeChannel> GetChannelByIdAsync(int departmentId, string intakeChannelId)
		{
			if (string.IsNullOrWhiteSpace(intakeChannelId))
				return null;

			var channel = await _channels.GetByIdAsync(intakeChannelId);
			return channel != null && channel.DepartmentId == departmentId && !channel.IsDeleted ? channel : null;
		}

		public async Task<IntakeChannel> ResolveChannelAsync(IntakeChannelTypes channelType, string address)
		{
			var channel = await FindChannelAsync(channelType, address);
			return channel != null && channel.IsEnabled ? channel : null;
		}

		public async Task<IntakeChannel> FindChannelAsync(IntakeChannelTypes channelType, string address)
		{
			var normalized = NormalizeAddress(channelType, address);
			if (normalized == null)
				return null;

			var channel = await _channels.GetLiveByAddressAsync((int)channelType, normalized);
			return channel != null && !channel.IsDeleted ? channel : null;
		}

		public async Task<List<string>> GetProvisionedNumbersAsync(int departmentId, IntakeChannelTypes channelType)
		{
			if (departmentId <= 0 || !IsPhoneLine(channelType))
				return new List<string>();

			// ReleasedOn is set as soon as a release begins, before the status changes.
			var rows = await _phoneNumbers.GetAllByDepartmentIdAsync(departmentId) ?? Enumerable.Empty<DepartmentPhoneNumber>();
			return rows.Where(n => n != null && n.DepartmentId == departmentId && n.Status == (int)DepartmentPhoneNumberStatuses.Active && !n.ReleasedOn.HasValue &&
					(channelType == IntakeChannelTypes.Sms ? n.SmsCapable : n.VoiceCapable))
				.Select(n => IntakeChannelAddresses.PhoneNumber(n.PhoneNumber)).Where(n => n != null).Distinct(StringComparer.Ordinal).ToList();
		}

		public async Task<IntakeChannel> SaveChannelAsync(IntakeChannel channel, string userId, CancellationToken cancellationToken = default)
		{
			if (channel == null)
				throw new ArgumentNullException(nameof(channel));

			var now = _clock.GetUtcNow().UtcDateTime;
			if (channel.DepartmentId <= 0)
				throw new IntakeChannelValidationException("NotFound");
			if (!Enum.IsDefined(typeof(IntakeChannelTypes), channel.ChannelType))
				throw new IntakeChannelValidationException("InvalidType");
			if (!Enum.IsDefined(typeof(IntakeProcessingModes), channel.ProcessingMode))
				throw new IntakeChannelValidationException("InvalidMode");
			if (channel.TemplateFormat.HasValue && !Enum.IsDefined(typeof(CallEmailTypes), channel.TemplateFormat.Value))
				throw new IntakeChannelValidationException("InvalidTemplate");

			var name = (channel.Name ?? string.Empty).Trim();
			if (name.Length == 0)
				throw new IntakeChannelValidationException("NameRequired");
			if (name.Length > IntakeChannel.MaxNameLength)
				name = name.Substring(0, IntakeChannel.MaxNameLength).TrimEnd();

			var description = channel.Description?.Trim();
			if (description?.Length > IntakeChannel.MaxDescriptionLength)
				description = description.Substring(0, IntakeChannel.MaxDescriptionLength).TrimEnd();

			IntakeChannel target;
			if (string.IsNullOrWhiteSpace(channel.IntakeChannelId))
			{
				target = new IntakeChannel
				{
					DepartmentId = channel.DepartmentId,
					ChannelType = channel.ChannelType,
					CreatedByUserId = userId,
					CreatedOn = now,
					IsEnabled = channel.IsEnabled
				};

				// The webhook URL token is generated, never typed; the secret is set by RotateWebhookSecretAsync and shown once.
				target.Address = channel.ChannelType == (int)IntakeChannelTypes.Webhook
					? IntakeChannelAddresses.NewWebhookToken()
					: await ValidAddressAsync((IntakeChannelTypes)channel.ChannelType, channel.Address, channel.DepartmentId, null);
			}
			else
			{
				target = await GetChannelByIdAsync(channel.DepartmentId, channel.IntakeChannelId);
				if (target == null)
					throw new IntakeChannelValidationException("NotFound");
				if (target.ChannelType != channel.ChannelType)
					throw new IntakeChannelValidationException("InvalidType");

				if (target.ChannelType != (int)IntakeChannelTypes.Webhook)
				{
					// A channel left behind by a lapsed or released number can still be edited while it stays off, but never turned on.
					var staysOff = !channel.IsEnabled && NormalizeAddress((IntakeChannelTypes)target.ChannelType, channel.Address) == target.Address;
					target.Address = await ValidAddressAsync((IntakeChannelTypes)target.ChannelType, channel.Address, target.DepartmentId, target.IntakeChannelId, !staysOff);
				}

				target.IsEnabled = channel.IsEnabled;
				target.UpdatedByUserId = userId;
				target.UpdatedOn = now;
			}

			// A channel that shared its name before names had to be unique can still be saved under it.
			if (!SameName(target.Name, name) && (await NamesInUseAsync(target.DepartmentId, target.IntakeChannelId)).Contains(name))
				throw new IntakeChannelValidationException("NameInUse");

			target.Name = name;
			target.Description = string.IsNullOrEmpty(description) ? null : description;
			target.ProcessingMode = channel.ProcessingMode;
			target.TemplateFormat = channel.TemplateFormat;
			target.AllowedSenders = NormalizeSenders(channel.AllowedSenders);
			target.DefaultPriority = channel.DefaultPriority;
			target.DefaultCallTypeId = channel.DefaultCallTypeId;
			target.SendAcknowledgement = channel.SendAcknowledgement;
			// CAD updates (cad-email-call-updates-plan.md D8) are an email channel's option only.
			target.CadUpdates = channel.CadUpdates && target.ChannelType == (int)IntakeChannelTypes.Email;

			return await _channels.SaveOrUpdateAsync(target, cancellationToken);
		}

		public async Task<bool> DeleteChannelAsync(int departmentId, string intakeChannelId, string userId, CancellationToken cancellationToken = default)
		{
			var channel = await GetChannelByIdAsync(departmentId, intakeChannelId);
			if (channel == null)
				return false;

			channel.IsDeleted = true;
			channel.IsEnabled = false;
			// A deleted webhook channel's URL must stop verifying even if the row is ever restored by hand.
			channel.WebhookSecretProtected = null;
			channel.UpdatedByUserId = userId;
			channel.UpdatedOn = _clock.GetUtcNow().UtcDateTime;
			await _channels.SaveOrUpdateAsync(channel, cancellationToken);
			return true;
		}

		public async Task<IntakeChannel> EnsureChannelAsync(int departmentId, IntakeChannelTypes channelType, string address, string name, string userId,
			CancellationToken cancellationToken = default)
		{
			var normalized = NormalizeAddress(channelType, address);
			if (normalized == null || channelType == IntakeChannelTypes.Webhook)
				throw new IntakeChannelValidationException("InvalidAddress");

			var now = _clock.GetUtcNow().UtcDateTime;
			var existing = await _channels.GetLiveByAddressAsync((int)channelType, normalized);
			if (existing != null)
			{
				if (existing.DepartmentId != departmentId)
					throw new IntakeChannelValidationException("AddressInUse");
				if (existing.IsEnabled)
					return existing;

				var before = IntakeChannelAudit.Snapshot(existing);
				existing.IsEnabled = true;
				existing.UpdatedByUserId = userId;
				existing.UpdatedOn = now;
				var enabled = await _channels.SaveOrUpdateAsync(existing, cancellationToken);
				Audit(departmentId, userId, before, IntakeChannelAudit.Snapshot(existing));
				return enabled;
			}

			var channelName = FreeName(string.IsNullOrWhiteSpace(name) ? channelType + " " + normalized : name.Trim(), await NamesInUseAsync(departmentId, null));
			var created = await _channels.SaveOrUpdateAsync(new IntakeChannel
			{
				DepartmentId = departmentId,
				ChannelType = (int)channelType,
				Address = normalized,
				Name = channelName,
				ProcessingMode = (int)IntakeProcessingModes.Template,
				IsEnabled = true,
				CreatedByUserId = userId,
				CreatedOn = now
			}, cancellationToken);
			Audit(departmentId, userId, null, IntakeChannelAudit.Snapshot(created));
			return created;
		}

		public async Task DisableChannelsForAddressAsync(int departmentId, IntakeChannelTypes channelType, string address, string userId,
			CancellationToken cancellationToken = default)
		{
			var normalized = NormalizeAddress(channelType, address);
			if (normalized == null)
				return;

			var existing = await _channels.GetLiveByAddressAsync((int)channelType, normalized);
			if (existing == null || existing.DepartmentId != departmentId || !existing.IsEnabled)
				return;

			var before = IntakeChannelAudit.Snapshot(existing);
			existing.IsEnabled = false;
			existing.UpdatedByUserId = userId;
			existing.UpdatedOn = _clock.GetUtcNow().UtcDateTime;
			await _channels.SaveOrUpdateAsync(existing, cancellationToken);
			Audit(departmentId, userId, before, IntakeChannelAudit.Snapshot(existing));
		}

		private static bool SameName(string first, string second) => string.Equals(first?.Trim(), second?.Trim(), StringComparison.OrdinalIgnoreCase);

		/// <summary>The names of the department's live channels, one channel left out.</summary>
		private async Task<HashSet<string>> NamesInUseAsync(int departmentId, string exceptChannelId) =>
			(await GetChannelsForDepartmentAsync(departmentId))
				.Where(c => !string.Equals(c.IntakeChannelId, exceptChannelId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.Name))
				.Select(c => c.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

		/// <summary>The name, or "name (2)", "name (3)" … when the department already uses it.</summary>
		private static string FreeName(string name, HashSet<string> used)
		{
			for (var i = 1; ; i++)
			{
				var suffix = i == 1 ? string.Empty : $" ({i})";
				var length = Math.Min(name.Length, IntakeChannel.MaxNameLength - suffix.Length);
				var candidate = name.Substring(0, length).TrimEnd() + suffix;
				if (!used.Contains(candidate))
					return candidate;
			}
		}

		/// <summary>An audit that cannot be queued never undoes a saved change.</summary>
		private void Audit(int departmentId, string userId, string before, string after)
		{
			try
			{
				_events.SendMessage(IntakeChannelAudit.Event(departmentId, userId, before, after));
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"An intake channel change of DepartmentId {departmentId} could not be audited.");
			}
		}

		public string NormalizeAddress(IntakeChannelTypes channelType, string address) => IntakeChannelAddresses.Normalize(channelType, address);

		public async Task<IntakeChannel> SetEnabledAsync(int departmentId, string intakeChannelId, bool enabled, string userId, CancellationToken cancellationToken = default)
		{
			var channel = await GetChannelByIdAsync(departmentId, intakeChannelId);
			if (channel == null)
				return null;
			if (channel.IsEnabled == enabled)
				return channel;

			// Re-enabling takes the address back, so it must still be free (another department may have claimed it meanwhile).
			if (enabled)
			{
				var holder = await _channels.GetLiveByAddressAsync(channel.ChannelType, channel.Address);
				if (holder != null && !string.Equals(holder.IntakeChannelId, channel.IntakeChannelId, StringComparison.OrdinalIgnoreCase))
					throw new IntakeChannelValidationException("AddressInUse");

				await RequireProvisionedNumberAsync((IntakeChannelTypes)channel.ChannelType, channel.Address, departmentId);
			}

			channel.IsEnabled = enabled;
			channel.UpdatedByUserId = userId;
			channel.UpdatedOn = _clock.GetUtcNow().UtcDateTime;
			return await _channels.SaveOrUpdateAsync(channel, cancellationToken);
		}

		public async Task<string> RotateWebhookSecretAsync(int departmentId, string intakeChannelId, string userId, CancellationToken cancellationToken = default)
		{
			var channel = await GetChannelByIdAsync(departmentId, intakeChannelId);
			if (channel == null || channel.ChannelType != (int)IntakeChannelTypes.Webhook)
				return null;

			var secret = IntakeChannelAddresses.NewWebhookSecret();
			channel.WebhookSecretProtected = SecretPrefix + _encryption.Encrypt(secret);
			channel.UpdatedByUserId = userId;
			channel.UpdatedOn = _clock.GetUtcNow().UtcDateTime;
			await _channels.SaveOrUpdateAsync(channel, cancellationToken);
			return secret;
		}

		public string GetWebhookSecret(IntakeChannel channel)
		{
			var stored = channel?.WebhookSecretProtected;
			if (string.IsNullOrWhiteSpace(stored) || !stored.StartsWith(SecretPrefix, StringComparison.Ordinal))
				return null;

			try
			{
				var secret = _encryption.Decrypt(stored.Substring(SecretPrefix.Length));
				return string.IsNullOrWhiteSpace(secret) ? null : secret;
			}
			catch (Exception ex)
			{
				// A rotated system key or a hand-edited row: the webhook fails closed (401) until the admin rotates the secret.
				Framework.Logging.LogException(ex, $"Intake webhook secret for channel {channel.IntakeChannelId} could not be read.");
				return null;
			}
		}

		private async Task<string> ValidAddressAsync(IntakeChannelTypes channelType, string address, int departmentId, string intakeChannelId,
			bool requireProvisioned = true)
		{
			// Checked on what was typed: normalizing keeps only the name, so "calls@example.com" would silently become a dispatch name.
			if (channelType == IntakeChannelTypes.Email && !IsResgridEmail(address))
				throw new IntakeChannelValidationException("EmailDomainNotResgrid");

			var normalized = NormalizeAddress(channelType, address);
			if (normalized == null)
				throw new IntakeChannelValidationException("InvalidAddress");

			// Before the in-use check, so the answer never tells whether a number outside the department has a channel.
			if (requireProvisioned)
				await RequireProvisionedNumberAsync(channelType, normalized, departmentId);

			var holder = await _channels.GetLiveByAddressAsync((int)channelType, normalized);
			if (holder != null && !string.Equals(holder.IntakeChannelId, intakeChannelId, StringComparison.OrdinalIgnoreCase))
				throw new IntakeChannelValidationException("AddressInUse");

			// An email intake address shares the dispatch domain with departments' dispatch addresses (setting 15): one local
			// part can only mean one thing, so an address some department dispatches from cannot also be an intake address.
			if (channelType == IntakeChannelTypes.Email && (await _departmentSettings.GetDepartmentIdForDispatchEmailAsync(normalized)).HasValue)
				throw new IntakeChannelValidationException("AddressInUse");

			return normalized;
		}

		private static bool IsPhoneLine(IntakeChannelTypes channelType) => channelType == IntakeChannelTypes.Sms || channelType == IntakeChannelTypes.Voice;

		private async Task RequireProvisionedNumberAsync(IntakeChannelTypes channelType, string normalized, int departmentId)
		{
			if (IsPhoneLine(channelType) && !(await GetProvisionedNumbersAsync(departmentId, channelType)).Contains(normalized, StringComparer.Ordinal))
				throw new IntakeChannelValidationException("NumberNotProvisioned");
		}

		/// <summary>A bare name, or an address at one of the dispatch domains the inbound email webhook reads (EmailController).</summary>
		private static bool IsResgridEmail(string address)
		{
			var at = address?.IndexOf('@') ?? -1;
			if (at < 0)
				return true;

			var domain = address.Substring(at + 1).Trim();
			return domain.Length > 0 && (string.Equals(domain, Config.InboundEmailConfig.DispatchDomain, StringComparison.OrdinalIgnoreCase) ||
				string.Equals(domain, Config.InboundEmailConfig.DispatchTestDomain, StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>Longest allowed-sender pattern (the sender column's width: a longer one could never match).</summary>
		public const int MaxSenderPatternLength = 256;

		/// <summary>Most distinct allowed-sender entries a channel keeps.</summary>
		public const int MaxSenderPatterns = 200;

		private static readonly char[] SenderSeparators = { ',', ';', '\n', '\r' };

		/// <summary>
		/// The entries of an allowed-sender list, split and trimmed the one way both saving (<see cref="NormalizeSenders"/>) and intake
		/// (IntakeService's sender check) read it, so a saved list always means at intake what it meant when it was saved.
		/// </summary>
		public static List<string> SenderEntries(string senders) =>
			string.IsNullOrWhiteSpace(senders)
				? new List<string>()
				: senders.Split(SenderSeparators, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

		/// <summary>
		/// One pattern per entry, trimmed, blank and duplicate entries dropped; null only for a blank list (anyone). Every way of losing
		/// an entry is refused ("InvalidSenders") rather than dropped, because dropping the only entries would turn a restricted channel
		/// into one anyone can use: an entry longer than <see cref="MaxSenderPatternLength"/>, more than <see cref="MaxSenderPatterns"/>
		/// distinct entries, or a list of nothing but separators.
		/// </summary>
		public static string NormalizeSenders(string senders)
		{
			if (string.IsNullOrWhiteSpace(senders))
				return null;

			var entries = SenderEntries(senders);
			if (entries.Count == 0 || entries.Any(s => s.Length > MaxSenderPatternLength))
				throw new IntakeChannelValidationException("InvalidSenders");

			var patterns = entries.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
			if (patterns.Count > MaxSenderPatterns)
				throw new IntakeChannelValidationException("InvalidSenders");

			return string.Join(",", patterns);
		}
	}
}
