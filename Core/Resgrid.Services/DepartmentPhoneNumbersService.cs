using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Dedicated department numbers (Dedicated Number add-on, PlanAddonTypes 7; call-intake-and-ai-destinations-plan.md D1/D5, §8 D10–D13).
	/// A department with the add-on searches (country, state / province, city, postal code, area code, digits or near its address) and
	/// buys Twilio numbers, as many as the add-on's quantity pays for (M0515; one per site, say). Each routes its inbound SMS to intake
	/// (inbound only) and its inbound voice to the member IVR and Enhanced AI voice intake through its own text and phone channel. One of
	/// them, the main number, is mirrored into the legacy TextToCallNumber setting (DepartmentSettingTypes 10).
	/// <para>
	/// Stopped paying (D10) = no paid add-on interval, or the plan known not to be an active paid entity plan; unknown billing changes
	/// nothing. T0 (<see cref="DepartmentPhoneNumber.AddonInactiveSince"/>) is when worker 80 first sees it. Intake stops at
	/// T0 + <see cref="DedicatedNumberAddonConfig.LapseDelayHours"/> (Lapsed), the number is released at T0 +
	/// <see cref="DedicatedNumberAddonConfig.ReleaseGraceDays"/>, and paying again before release restores it. The department's active
	/// admins are warned at T0 and <see cref="DedicatedNumberAddonConfig.ReleaseWarningDays"/> before release (D12). An add-on that pays for
	/// fewer numbers than are in service covers the longest-held ones; the newer ones go through the same stop, warnings and release.
	/// </para>
	/// <para>Every purchase, change, hold, restore and release is audited here, the worker's as well as an admin's.</para>
	/// </summary>
	public sealed class DepartmentPhoneNumbersService : IDepartmentPhoneNumbersService
	{
		private static readonly int[] HeldStatuses =
		{
			(int)DepartmentPhoneNumberStatuses.Provisioning, (int)DepartmentPhoneNumberStatuses.Active, (int)DepartmentPhoneNumberStatuses.Lapsed
		};

		private static readonly int[] RoutingStatuses = { (int)DepartmentPhoneNumberStatuses.Active, (int)DepartmentPhoneNumberStatuses.Lapsed };

		private const int SearchLimit = 20;

		/// <summary>
		/// A stop seen only through the plan (the add-on still paid) must hold this long before the "payment stopped" warning goes out: the
		/// Billing API answers a plan read it could not resolve with the free plan, so one odd read must never alarm a paying department.
		/// Any paying sweep in between clears T0.
		/// </summary>
		public static readonly TimeSpan PlanStopConfirmation = TimeSpan.FromHours(1);

		private static readonly Regex UsPostalCode = new Regex(@"^(\d{5})(-\d{4})?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
		private static readonly Regex CanadaPostalCode = new Regex(@"^([A-Z]\d[A-Z])(?: ?(\d[A-Z]\d))?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

		private readonly IDepartmentPhoneNumbersRepository _repository;
		private readonly IDedicatedNumberAccessService _access;
		private readonly INumberProvider _carrier;
		private readonly IPhoneNumberProcesserProvider _phoneNumbers;
		private readonly IIntakeChannelsService _intakeChannels;
		private readonly IDepartmentSettingsService _settings;
		private readonly IDepartmentsService _departments;
		private readonly ICommunicationService _communication;
		private readonly IGeoLocationProvider _geo;
		private readonly IAddressService _addresses;
		private readonly IEventAggregator _events;

		public DepartmentPhoneNumbersService(IDepartmentPhoneNumbersRepository repository, IDedicatedNumberAccessService access, INumberProvider carrier,
			IPhoneNumberProcesserProvider phoneNumbers, IIntakeChannelsService intakeChannels, IDepartmentSettingsService settings,
			IDepartmentsService departments, ICommunicationService communication, IGeoLocationProvider geo, IAddressService addresses,
			IEventAggregator events)
		{
			_repository = repository;
			_access = access;
			_carrier = carrier;
			_phoneNumbers = phoneNumbers;
			_intakeChannels = intakeChannels;
			_settings = settings;
			_departments = departments;
			_communication = communication;
			_geo = geo;
			_addresses = addresses;
			_events = events;
		}

		public async Task<DepartmentPhoneNumber> GetActiveForDepartmentAsync(int departmentId) =>
			InService(await GetAllForDepartmentAsync(departmentId)).FirstOrDefault();

		/// <summary>The Active numbers, longest held first (the main number leads); one being released comes after the rest.</summary>
		private static List<DepartmentPhoneNumber> InService(IEnumerable<DepartmentPhoneNumber> rows) =>
			LongestHeldFirst(rows.Where(n => n.Status == (int)DepartmentPhoneNumberStatuses.Active)).OrderBy(n => n.ReleasedOn.HasValue).ToList();

		/// <summary>How many Active numbers fill the paid quantity: one being released is leaving and is never restored, so it does not.</summary>
		private static int StayingInService(IEnumerable<DepartmentPhoneNumber> rows) => InService(rows).Count(n => !n.ReleasedOn.HasValue);

		private static IOrderedEnumerable<DepartmentPhoneNumber> LongestHeldFirst(IEnumerable<DepartmentPhoneNumber> rows) =>
			rows.OrderBy(n => n.CreatedOn).ThenBy(n => n.DepartmentPhoneNumberId, StringComparer.Ordinal);

		public async Task<DepartmentPhoneNumber> GetForDepartmentAsync(int departmentId, string departmentPhoneNumberId) =>
			string.IsNullOrWhiteSpace(departmentPhoneNumberId) ? null
				: (await GetAllForDepartmentAsync(departmentId)).FirstOrDefault(n => string.Equals(n.DepartmentPhoneNumberId, departmentPhoneNumberId, StringComparison.OrdinalIgnoreCase));

		public async Task<PrivateVoiceFallbackStatus> VerifyPrivateVoiceFallbackAsync(int departmentId, bool repair, CancellationToken token)
		{
			var numbers = InService(await GetAllForDepartmentAsync(departmentId)).Where(n => n.VoiceCapable).ToList();
			if (numbers.Count == 0)
				return PrivateVoiceFallbackStatus.NumberUnavailable;

			var result = PrivateVoiceFallbackStatus.Verified;
			foreach (var number in numbers)
			{
				// Every number is checked (and repaired) even after one has failed.
				var status = number.Provider == "Twilio" && !string.IsNullOrWhiteSpace(number.ProviderNumberId) &&
					IntakeChannelAddresses.PhoneNumber(number.PhoneNumber) == number.PhoneNumber
						? await _carrier.VerifyPrivateVoiceFallbackAsync(number.ProviderNumberId, number.PhoneNumber, repair, token)
						: PrivateVoiceFallbackStatus.NumberUnavailable;
				if (result == PrivateVoiceFallbackStatus.Verified)
					result = status;
			}

			return result;
		}

		public async Task<List<DepartmentPhoneNumber>> GetAllForDepartmentAsync(int departmentId)
		{
			if (departmentId <= 0)
				return new List<DepartmentPhoneNumber>();

			var rows = await _repository.GetAllByDepartmentIdAsync(departmentId);
			return (rows ?? Enumerable.Empty<DepartmentPhoneNumber>()).Where(r => r != null && r.DepartmentId == departmentId)
				.OrderByDescending(r => r.CreatedOn).ToList();
		}

		public async Task<DepartmentPhoneNumber> GetByNumberAsync(string phoneNumber)
		{
			var e164 = NormalizeE164(phoneNumber);
			if (e164 == null)
				return null;

			var rows = await _repository.GetByNumberAsync(e164, RoutingStatuses);
			return rows?.Where(r => r != null).OrderBy(r => r.Status == (int)DepartmentPhoneNumberStatuses.Active ? 0 : 1).FirstOrDefault();
		}

		public Task<List<AvailablePhoneNumber>> SearchAvailableAsync(int departmentId, string countryCode, string areaCode, string contains,
			CancellationToken cancellationToken = default) =>
			SearchAvailableAsync(departmentId, new DedicatedNumberSearch { CountryCode = countryCode, AreaCode = areaCode, Contains = contains },
				cancellationToken);

		public async Task<List<AvailablePhoneNumber>> SearchAvailableAsync(int departmentId, DedicatedNumberSearch search, CancellationToken cancellationToken = default)
		{
			search ??= new DedicatedNumberSearch();

			var access = await _access.GetAccessAsync(departmentId);
			if (!access.HasActiveAddon)
				throw new DedicatedNumberException(DedicatedNumberErrors.AddonRequired);

			var country = (search.CountryCode ?? "").Trim().ToUpperInvariant();
			if (access.AllowedCountries == null || !access.AllowedCountries.Contains(country))
				throw new DedicatedNumberException(DedicatedNumberErrors.CountryNotAllowed);

			var query = await BuildCarrierSearchAsync(departmentId, country, search, cancellationToken);

			List<AvailablePhoneNumber> numbers;
			try
			{
				numbers = await _carrier.SearchDedicatedNumbersAsync(query, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number search failed for DepartmentId: {departmentId}, country {country}");
				throw new DedicatedNumberException(DedicatedNumberErrors.CarrierUnavailable);
			}

			return (numbers ?? new List<AvailablePhoneNumber>())
				.Where(n => n != null && NormalizeE164(n.PhoneNumber) != null &&
					(string.IsNullOrWhiteSpace(n.CountryCode) || string.Equals(n.CountryCode, country, StringComparison.OrdinalIgnoreCase)))
				.Take(SearchLimit).ToList();
		}

		/// <summary>
		/// The admin's filters, validated and normalized for the carrier. Region, postal code, area code and near-the-department are US/CA
		/// filters and are dropped elsewhere (an area code there narrows the digit pattern, as before). Bad input is InvalidNumber.
		/// </summary>
		private async Task<DedicatedNumberSearch> BuildCarrierSearchAsync(int departmentId, string country, DedicatedNumberSearch search,
			CancellationToken cancellationToken)
		{
			var nanp = DedicatedNumberSearch.IsNanp(country);

			var area = (search.AreaCode ?? "").Trim();
			var pattern = (search.Contains ?? "").Trim();
			if (area.Length > 6 || !area.All(IsAsciiDigit) || pattern.Length == 1 || pattern.Length > 10 || !pattern.All(c => IsAsciiDigit(c) || c == '*'))
				throw new DedicatedNumberException(DedicatedNumberErrors.InvalidNumber);

			var locality = Regex.Replace((search.Locality ?? "").Trim(), @"\s+", " ");
			if (locality.Length > DedicatedNumberSearch.MaxLocalityLength || !locality.All(c => char.IsLetter(c) || c == ' ' || c == '-' || c == '\'' || c == '.'))
				throw new DedicatedNumberException(DedicatedNumberErrors.InvalidNumber);

			string region = null, postalCode = null;
			double? latitude = null, longitude = null;
			int? distance = null;
			if (nanp)
			{
				if (!string.IsNullOrWhiteSpace(search.Region))
					region = DedicatedNumberSearch.NormalizeRegion(country, search.Region) ?? throw new DedicatedNumberException(DedicatedNumberErrors.InvalidNumber);

				if (!string.IsNullOrWhiteSpace(search.PostalCode))
					postalCode = NormalizePostalCode(country, search.PostalCode) ?? throw new DedicatedNumberException(DedicatedNumberErrors.InvalidNumber);

				if (search.NearDepartment)
				{
					var point = await DepartmentLocationAsync(departmentId, cancellationToken) ??
						throw new DedicatedNumberException(DedicatedNumberErrors.DepartmentLocationUnknown);
					latitude = point.Latitude;
					longitude = point.Longitude;
					distance = Math.Clamp(search.DistanceMiles ?? DedicatedNumberSearch.DefaultDistanceMiles, 1, DedicatedNumberSearch.MaxDistanceMiles);
				}
			}

			return new DedicatedNumberSearch
			{
				CountryCode = country,
				Region = region,
				Locality = locality.Length == 0 ? null : locality,
				PostalCode = postalCode,
				AreaCode = area.Length == 0 ? null : area,
				Contains = pattern.Length == 0 ? null : pattern,
				NearDepartment = latitude.HasValue,
				NearLatitude = latitude,
				NearLongitude = longitude,
				DistanceMiles = distance,
				Limit = SearchLimit
			};
		}

		/// <summary>"89501-1234" → "89501"; "k1a0b1" → "K1A 0B1"; "K1A" (a Canadian forward sortation area) stays. Null when it is not one.</summary>
		public static string NormalizePostalCode(string countryCode, string postalCode)
		{
			var value = Regex.Replace((postalCode ?? "").Trim().ToUpperInvariant(), @"\s+", " ");
			switch ((countryCode ?? "").Trim().ToUpperInvariant())
			{
				case "US":
					var us = UsPostalCode.Match(value);
					return us.Success ? us.Groups[1].Value : null;
				case "CA":
					var ca = CanadaPostalCode.Match(value);
					return !ca.Success ? null : ca.Groups[2].Success ? ca.Groups[1].Value + " " + ca.Groups[2].Value : ca.Groups[1].Value;
				default:
					return null;
			}
		}

		/// <summary>
		/// Where "near the department" is: the department's map center (BigBoard center coordinates) when set, else its address geocoded.
		/// Null when neither is known.
		/// </summary>
		private async Task<(double Latitude, double Longitude)?> DepartmentLocationAsync(int departmentId, CancellationToken cancellationToken)
		{
			try
			{
				var center = await _settings.GetBigBoardCenterGpsCoordinatesDepartmentAsync(departmentId);
				var parts = (center ?? "").Split(',');
				if (parts.Length == 2 && double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) &&
					double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) && ValidPoint(lat, lon))
					return (lat, lon);

				var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
				if (department?.DepartmentId != departmentId)
					return null;

				var address = department.Address;
				if ((address == null || string.IsNullOrWhiteSpace(address.Address1)) && department.AddressId.HasValue)
					address = await _addresses.GetAddressByIdAsync(department.AddressId.Value);

				var text = address == null ? null : string.Join(" ", new[] { address.Address1, address.City, address.State, address.PostalCode, address.Country }
					.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()));
				if (string.IsNullOrWhiteSpace(text))
					return null;

				var geocoded = await _geo.GeocodeAddressAsync(text, cancellationToken);
				if (geocoded?.Outcome == GeocodeOutcome.Found && geocoded.Latitude.HasValue && geocoded.Longitude.HasValue &&
					ValidPoint(geocoded.Latitude.Value, geocoded.Longitude.Value))
					return (geocoded.Latitude.Value, geocoded.Longitude.Value);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number search: the location of DepartmentId {departmentId} could not be read.");
			}

			return null;
		}

		private static bool ValidPoint(double latitude, double longitude) =>
			!double.IsNaN(latitude) && !double.IsNaN(longitude) && latitude >= -90 && latitude <= 90 && longitude >= -180 && longitude <= 180 &&
			!(latitude == 0 && longitude == 0);

		private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

		public async Task<DepartmentPhoneNumber> ProvisionAsync(int departmentId, string phoneNumber, DedicatedNumberActor actor, CancellationToken cancellationToken = default)
		{
			var e164 = NormalizeE164(phoneNumber);
			if (departmentId <= 0 || e164 == null)
				throw new DedicatedNumberException(DedicatedNumberErrors.InvalidNumber);

			var access = await _access.GetAccessAsync(departmentId);
			if (!access.HasActiveAddon)
				throw new DedicatedNumberException(DedicatedNumberErrors.AddonRequired);

			// A new purchase also needs the active paid entity plan the add-on is sold with (an unreadable plan refuses too; the admin
			// retries): an add-on still inside its paid interval after the plan ended must not buy a number that D10 then releases.
			if (!access.HasBillingRelationship)
				throw new DedicatedNumberException(DedicatedNumberErrors.PlanRequired);

			var country = CountryOf(e164);
			if (country == null || access.AllowedCountries == null || !access.AllowedCountries.Contains(country))
				throw new DedicatedNumberException(DedicatedNumberErrors.CountryNotAllowed);

			// As many numbers as the add-on pays for. A Lapsed number counts: it comes back through ReactivateAsync instead of a new purchase.
			if ((await GetAllForDepartmentAsync(departmentId)).Count(n => n.IsHeld) >= access.PaidNumbers)
				throw new DedicatedNumberException(DedicatedNumberErrors.AlreadyHasNumber);
			if ((await _repository.GetByNumberAsync(e164, HeldStatuses, cancellationToken))?.Any() == true)
				throw new DedicatedNumberException(DedicatedNumberErrors.NumberUnavailable);

			var now = DateTime.UtcNow;
			var row = new DepartmentPhoneNumber
			{
				DepartmentPhoneNumberId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				PhoneNumber = e164,
				Provider = "Twilio",
				CountryCode = country,
				SmsCapable = true,
				VoiceCapable = true,
				Status = (int)DepartmentPhoneNumberStatuses.Provisioning,
				SmsIntakeEnabled = true,
				VoiceIntakeEnabled = false,
				ProvisionedByUserId = actor?.UserId,
				CreatedOn = now
			};

			// The Provisioning row claims the number before anything is bought (UX_DepartmentPhoneNumbers_Number), so a failed or crashed
			// purchase is visible and two departments can never buy the same number. The claim also counts what the department holds, one
			// claim at a time: admins buying different numbers at once cannot together hold more than the add-on pays for, whatever order
			// their checks above ran in.
			bool claimed;
			try
			{
				claimed = await _repository.TryClaimAsync(row, access.PaidNumbers, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception)
			{
				if ((await _repository.GetByNumberAsync(e164, HeldStatuses, CancellationToken.None))?.Any(r => r.DepartmentPhoneNumberId != row.DepartmentPhoneNumberId) == true)
					throw new DedicatedNumberException(DedicatedNumberErrors.NumberUnavailable);
				throw;
			}

			if (!claimed)
				throw new DedicatedNumberException(DedicatedNumberErrors.AlreadyHasNumber);

			CarrierNumberPurchase purchase;
			try
			{
				purchase = await _carrier.PurchaseDedicatedNumberAsync(e164, country, await FriendlyNameAsync(departmentId), cancellationToken);
			}
			catch (Exception ex)
			{
				// The provider answers refusals in its result, so a throw means no answer came back: the number may have been sold.
				purchase = new CarrierNumberPurchase { Uncertain = true, Error = "The carrier did not answer the purchase: " + ex.GetType().Name };
			}

			if (purchase?.Uncertain == true)
			{
				// Neither bought nor failed: a Failed row would drop out of the lifecycle and leave a possibly bought number unmanaged. The
				// claim stays Provisioning and worker 80 asks the carrier account once ProvisioningTimeoutMinutes have passed.
				Framework.Logging.LogError($"Dedicated number purchase for DepartmentId: {departmentId}, number {e164} is unconfirmed: {purchase.Error}");
				row.LastError = Truncate(purchase.Error ?? "The carrier did not confirm the purchase.", 1000);
				row.UpdatedOn = DateTime.UtcNow;
				await _repository.UpdateAsync(row, CancellationToken.None, true);
				return row;
			}

			if (purchase == null || !purchase.Success || string.IsNullOrWhiteSpace(purchase.ProviderNumberId))
			{
				var error = purchase?.Error ?? "The carrier returned no number.";
				Framework.Logging.LogError($"Dedicated number purchase failed for DepartmentId: {departmentId}, number {e164}: {error}");
				await FailAsync(row, error, CancellationToken.None);
				Audit(row, actor, AuditLogTypes.DedicatedNumberProvisioned, null, "PurchaseFailed", successful: false);
				return row;
			}

			Activate(row, purchase);

			try
			{
				// The number is bought: record it even if the request is being abandoned.
				await _repository.UpdateAsync(row, CancellationToken.None, true);
			}
			catch (Exception ex)
			{
				// Never keep paying for a number nothing records: give it back, and leave the Provisioning row to worker 80 (it fails the row
				// once the carrier account no longer holds the number, or adopts the number if the release did not go through).
				Framework.Logging.LogException(ex, $"Dedicated number {e164} ({purchase.ProviderNumberId}) was bought for DepartmentId: {departmentId} but could not be recorded; releasing it.");
				await ReleaseAtCarrierAsync(new[] { row }, CancellationToken.None);
				throw;
			}

			Audit(row, actor, AuditLogTypes.DedicatedNumberProvisioned, null);
			await StartRoutingAsync(row, actor?.UserId);
			return row;
		}

		public async Task<DepartmentPhoneNumber> UpdateIntakeOptionsAsync(int departmentId, string departmentPhoneNumberId, bool smsIntakeEnabled, bool voiceIntakeEnabled,
			bool voiceRecordingEnabled, DedicatedNumberActor actor, CancellationToken cancellationToken = default)
		{
			var row = await GetForDepartmentAsync(departmentId, departmentPhoneNumberId);
			if (row?.Status != (int)DepartmentPhoneNumberStatuses.Active)
				throw new DedicatedNumberException(DedicatedNumberErrors.NoActiveNumber);

			var before = Snapshot(row);
			row.SmsIntakeEnabled = smsIntakeEnabled;
			row.VoiceIntakeEnabled = voiceIntakeEnabled;
			// Kept as set even with voice intake off: it applies again when voice intake is turned back on.
			row.VoiceRecordingEnabled = voiceRecordingEnabled;
			row.UpdatedOn = DateTime.UtcNow;
			await _repository.UpdateAsync(row, cancellationToken, true);
			Audit(row, actor, AuditLogTypes.DedicatedNumberUpdated, before);

			// SMS intake is the SMS channel; the voice channel also carries the member IVR, so the voice switch is read from the row by intake.
			if (smsIntakeEnabled)
				await EnsureChannelAsync(row, IntakeChannelTypes.Sms, actor?.UserId);
			else
				await DisableChannelAsync(row, IntakeChannelTypes.Sms, actor?.UserId);

			return row;
		}

		public async Task MarkLapsedAsync(int departmentId, DateTime releaseAfterUtc, CancellationToken cancellationToken = default)
		{
			foreach (var row in (await GetAllForDepartmentAsync(departmentId)).Where(n => n.Status == (int)DepartmentPhoneNumberStatuses.Active))
				await LapseAsync(row, releaseAfterUtc, cancellationToken);
		}

		public async Task<bool> ReleaseAsync(string departmentPhoneNumberId, DedicatedNumberActor actor, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(departmentPhoneNumberId))
				return false;

			var row = await _repository.GetByIdAsync(departmentPhoneNumberId);
			if (row == null)
				return false;

			return await ReleaseRowAsync(row, DateTime.UtcNow, false, actor, cancellationToken);
		}

		public async Task<DepartmentPhoneNumber> ReactivateAsync(int departmentId, string departmentPhoneNumberId, DedicatedNumberActor actor,
			CancellationToken cancellationToken = default)
		{
			var row = await GetForDepartmentAsync(departmentId, departmentPhoneNumberId);
			if (row?.Status == (int)DepartmentPhoneNumberStatuses.Active)
				return row;
			if (row?.Status != (int)DepartmentPhoneNumberStatuses.Lapsed)
				return null;

			// D10: paying again means the add-on and the plan it needs. A plan known not to be one would only lapse the number again with a
			// fresh T0 (a later release date), so it is refused; an unreadable plan does not block the admin.
			var state = await _access.GetPaymentStateAsync(departmentId) ?? new DedicatedNumberPaymentState();
			if (state.AddonActive != true)
				throw new DedicatedNumberException(DedicatedNumberErrors.AddonRequired);
			if (state.PaidEntityPlan == false)
				throw new DedicatedNumberException(DedicatedNumberErrors.PlanRequired);
			// Over the paid quantity the lifecycle would only put it (or another number) back on hold.
			if (StayingInService(await GetAllForDepartmentAsync(departmentId)) >= state.PaidNumbers)
				throw new DedicatedNumberException(DedicatedNumberErrors.AlreadyHasNumber);

			// The row may have changed since it was read: worker 80 may have begun releasing it (then it is never restored) or restored it.
			if (await RestoreAsync(row, actor, cancellationToken))
				return row;

			var current = await GetForDepartmentAsync(departmentId, departmentPhoneNumberId);
			return current?.Status == (int)DepartmentPhoneNumberStatuses.Active ? current : null;
		}

		public async Task<int> ReleaseAtCarrierAsync(IReadOnlyCollection<DepartmentPhoneNumber> numbers, CancellationToken cancellationToken = default)
		{
			var released = 0;
			foreach (var number in (numbers ?? Array.Empty<DepartmentPhoneNumber>()).Where(n => n != null && n.IsHeld && !string.IsNullOrWhiteSpace(n.ProviderNumberId)))
			{
				try
				{
					if (await _carrier.ReleaseDedicatedNumberAsync(number.ProviderNumberId, cancellationToken))
					{
						released++;
						Framework.Logging.LogInfo($"Dedicated number {number.PhoneNumber} ({number.ProviderNumberId}) of DepartmentId {number.DepartmentId} released at the carrier.");
					}
					else
					{
						Framework.Logging.LogError($"Dedicated number {number.PhoneNumber} ({number.ProviderNumberId}) of DepartmentId {number.DepartmentId} could not be released at the carrier; release it by hand.");
					}
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex, $"Dedicated number {number.PhoneNumber} ({number.ProviderNumberId}) of DepartmentId {number.DepartmentId} could not be released at the carrier; release it by hand.");
				}
			}

			return released;
		}

		public async Task<int> ProcessLifecycleAsync(DateTime nowUtc, CancellationToken cancellationToken = default)
		{
			// Only departments that hold a number are ever asked about their add-on (never an all-department sweep).
			var held = await _repository.GetByStatusesAsync(HeldStatuses, cancellationToken) ?? new List<DepartmentPhoneNumber>();
			var changed = 0;

			foreach (var department in held.Where(n => n != null).GroupBy(n => n.DepartmentId))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					changed += await ProcessDepartmentAsync(department.Key, department.ToList(), nowUtc, cancellationToken);
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex, $"Dedicated number lifecycle failed for DepartmentId: {department.Key}");
				}
			}

			return changed;
		}

		private async Task<int> ProcessDepartmentAsync(int departmentId, List<DepartmentPhoneNumber> rows, DateTime nowUtc, CancellationToken cancellationToken)
		{
			var changed = 0;

			// A request that crashed between claiming the number and the carrier answering, or whose purchase got no answer. The carrier
			// may still have sold it: the account is asked, and a number it holds is adopted instead of being left bought and unmanaged.
			foreach (var stale in rows.Where(n => n.Status == (int)DepartmentPhoneNumberStatuses.Provisioning &&
				n.CreatedOn < nowUtc.AddMinutes(-Math.Max(1, DedicatedNumberAddonConfig.ProvisioningTimeoutMinutes))).ToList())
			{
				if (await ReconcileProvisioningAsync(stale, cancellationToken))
					changed++;
			}

			// A release that began (the carrier may already have the number back) is finished whatever billing says: such a row is never
			// restored, so leaving it would strand the number half released.
			foreach (var releasing in rows.Where(n => n.IsHeld && n.Status != (int)DepartmentPhoneNumberStatuses.Provisioning && n.ReleasedOn.HasValue).ToList())
			{
				if (await ReleaseRowAsync(releasing, nowUtc, false, DedicatedNumberActor.Automatic, cancellationToken))
					changed++;
			}

			// Routing set up after a purchase or restore that did not complete (a failed channel or setting write) is retried until it does.
			foreach (var pending in rows.Where(n => n.Status == (int)DepartmentPhoneNumberStatuses.Active && !n.ReleasedOn.HasValue && RoutingIncomplete(n)).ToList())
			{
				await StartRoutingAsync(pending, pending.ProvisionedByUserId);
				if (!RoutingIncomplete(pending))
					changed++;
			}

			var routing = rows.Where(n => (n.Status == (int)DepartmentPhoneNumberStatuses.Active || n.Status == (int)DepartmentPhoneNumberStatuses.Lapsed) &&
				!n.ReleasedOn.HasValue).ToList();
			if (routing.Count == 0)
				return changed;

			// One billing read per department. Unknown (billing unconfigured or unreachable, an unreadable plan) changes nothing at all:
			// no T0, no lapse, no release, no restore, no warning.
			var state = await _access.GetPaymentStateAsync(departmentId) ?? new DedicatedNumberPaymentState();
			if (state.IsUnknown)
				return changed;

			var active = LongestHeldFirst(routing.Where(n => n.Status == (int)DepartmentPhoneNumberStatuses.Active)).ToList();
			var lapsed = LongestHeldFirst(routing.Where(n => n.Status == (int)DepartmentPhoneNumberStatuses.Lapsed)).ToList();
			var reason = state.PlanStopped ? StopReasons.Plan : StopReasons.Addon;

			if (state.Paying)
			{
				// The add-on covers the longest-held numbers in service first, so the main number outlives a smaller quantity.
				var paid = state.PaidNumbers;
				foreach (var row in active.Take(paid).Where(HasStopMarkers))
				{
					ClearStopMarkers(row);
					row.UpdatedOn = nowUtc;
					await _repository.UpdateAsync(row, cancellationToken, true);
				}

				// Paying again before a number was released (even past its release date, while the carrier still holds it): as many come back
				// as the add-on pays for.
				var inService = Math.Min(active.Count, paid);
				var restorable = Math.Min(lapsed.Count, paid - inService);
				foreach (var row in lapsed.Take(restorable))
				{
					if (await RestoreAsync(row, DedicatedNumberActor.Automatic, cancellationToken))
						changed++;
				}

				// Whatever the add-on no longer covers stops, is warned about and is released like an unpaid number.
				active = active.Skip(paid).ToList();
				lapsed = lapsed.Skip(restorable).ToList();
				reason = StopReasons.Quantity;
				if (active.Count == 0 && lapsed.Count == 0)
					return changed;
			}

			// Stopped paying (D10). T0 is the first sweep that saw it; intake stops at T0 + LapseDelayHours, release at T0 + ReleaseGraceDays.
			foreach (var row in active)
			{
				if (!row.AddonInactiveSince.HasValue)
				{
					row.AddonInactiveSince = nowUtc;
					row.UpdatedOn = nowUtc;
					await _repository.UpdateAsync(row, cancellationToken, true);
					Framework.Logging.LogInfo($"DepartmentId {departmentId} stopped paying for dedicated number {row.PhoneNumber} " +
						$"({reason}); intake stops after {nowUtc + DedicatedNumberReleaseSchedule.LapseDelay:u}.");
				}

				if (nowUtc - row.AddonInactiveSince.Value >= DedicatedNumberReleaseSchedule.LapseDelay)
				{
					await LapseAsync(row, row.AddonInactiveSince.Value + DedicatedNumberReleaseSchedule.Grace, cancellationToken);
					changed++;
				}
			}

			foreach (var row in lapsed)
			{
				// A number lapsed before T0 was recorded: its stop is now, and an existing release date is kept.
				if (!row.AddonInactiveSince.HasValue || !row.ReleaseAfter.HasValue)
				{
					row.AddonInactiveSince ??= nowUtc;
					row.ReleaseAfter ??= row.AddonInactiveSince.Value + DedicatedNumberReleaseSchedule.Grace;
					row.UpdatedOn = nowUtc;
					await _repository.UpdateAsync(row, cancellationToken, true);
				}

				if (row.ReleaseAfter.Value <= nowUtc && await ReleaseRowAsync(row, nowUtc, true, DedicatedNumberActor.Automatic, cancellationToken))
					changed++;
			}

			// D12: the admins hear about every number still held (a released one needs no warning).
			foreach (var row in active.Concat(lapsed).Where(n => n.IsHeld))
				await WarnAsync(row, reason, nowUtc, cancellationToken);

			return changed;
		}

		/// <summary>Why a number stopped being paid for.</summary>
		private enum StopReasons
		{
			/// <summary>The add-on has no paid interval.</summary>
			Addon,

			/// <summary>The plan the add-on needs is no longer an active paid entity plan.</summary>
			Plan,

			/// <summary>The add-on is paid, for fewer numbers than the department has in service.</summary>
			Quantity
		}

		/// <summary>
		/// D12: sends the latest release warning that is due and not yet sent: "payment stopped" at T0 (a plan-only stop after
		/// <see cref="PlanStopConfirmation"/>), then each <see cref="DedicatedNumberAddonConfig.ReleaseWarningDays"/> stage before release.
		/// Earlier due stages are marked sent without sending (a late sweep sends one message). Flags are saved only after an admin was
		/// reached, so a failed send is retried by the next sweep and a sent stage never goes twice.
		/// </summary>
		private async Task WarnAsync(DepartmentPhoneNumber row, StopReasons reason, DateTime nowUtc, CancellationToken cancellationToken)
		{
			try
			{
				// Past its release date the number is only waiting for the carrier to take it back (a refused release is retried).
				var schedule = DedicatedNumberReleaseSchedule.For(row);
				if (schedule?.StoppedOn == null || schedule.ReleaseOn <= nowUtc)
					return;

				var sent = (DedicatedNumberReleaseWarnings)row.ReleaseWarningsSent;
				var stoppedDue = schedule.StoppedOn.Value + (reason == StopReasons.Plan ? PlanStopConfirmation : TimeSpan.Zero);
				var stages = new List<(DedicatedNumberReleaseWarnings Stage, int Days, DateTime DueOn, int Order)>
				{
					(DedicatedNumberReleaseWarnings.Stopped, 0, stoppedDue, 0)
				};
				var order = 1;
				foreach (var (stage, days) in DedicatedNumberReleaseSchedule.DayStages(DedicatedNumberAddonConfig.ReleaseWarningDays))
				{
					// A stage never goes before "payment stopped" (a short grace period puts some stages before T0).
					var due = schedule.ReleaseOn.AddDays(-days);
					stages.Add((stage, days, due < stoppedDue ? stoppedDue : due, order++));
				}

				var dueStages = stages.Where(s => s.DueOn <= nowUtc && (sent & s.Stage) == 0).ToList();
				if (dueStages.Count == 0)
					return;

				var latest = dueStages.OrderByDescending(s => s.DueOn).ThenBy(s => s.Order).First();

				var department = await _departments.GetDepartmentByIdAsync(row.DepartmentId, false);
				if (department?.DepartmentId != row.DepartmentId)
					return;

				var (title, text) = latest.Stage == DedicatedNumberReleaseWarnings.Stopped
					? StoppedWarning(department, row, schedule, reason, nowUtc)
					: ReleaseWarning(department, row, schedule, reason, nowUtc);

				if (!await NotifyAdminsAsync(department, title, text))
					return;

				foreach (var stage in dueStages)
					sent |= stage.Stage;
				row.ReleaseWarningsSent = (int)sent;
				row.LastReleaseWarningOn = nowUtc;
				row.UpdatedOn = nowUtc;
				await _repository.UpdateAsync(row, CancellationToken.None, true);
				Framework.Logging.LogInfo($"Dedicated number {row.PhoneNumber} of DepartmentId {row.DepartmentId}: release warning {latest.Stage} sent.");
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number release warning failed for DepartmentId: {row.DepartmentId}");
			}
		}

		public async Task<bool> NotifyCancellationScheduledAsync(int departmentId, DedicatedNumberCancellations cancelled, DateTime? endsOnUtc,
			CancellationToken cancellationToken = default)
		{
			try
			{
				var now = DateTime.UtcNow;
				// An end that is already here is the lifecycle's "payment stopped" warning, which follows within one sweep.
				if (endsOnUtc.HasValue && endsOnUtc.Value <= now.Add(PlanStopConfirmation))
					return false;

				var numbers = LongestHeldFirst((await GetAllForDepartmentAsync(departmentId)).Where(n =>
					n.Status == (int)DepartmentPhoneNumberStatuses.Active || n.Status == (int)DepartmentPhoneNumberStatuses.Lapsed)).ToList();
				if (numbers.Count == 0)
					return false;

				var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
				if (department?.DepartmentId != departmentId)
					return false;

				var (title, text) = CancellationNotice(department, numbers, cancelled, endsOnUtc);
				return await NotifyAdminsAsync(department, title, text);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number cancellation notice failed for DepartmentId: {departmentId}");
				return false;
			}
		}

		/// <summary>
		/// The department's active admins (deleted, disabled and hidden members excluded by the department service), each once. True when
		/// at least one was reached on some channel (an email, text, push or chat that went out), the only result that counts as sent.
		/// </summary>
		private async Task<bool> NotifyAdminsAsync(Department department, string title, string text)
		{
			var admins = await _departments.GetActiveAdminsForDepartmentAsync(department.DepartmentId) ?? new List<IdentityUser>();
			var delivered = false;
			foreach (var userId in admins.Where(a => a != null && !string.IsNullOrWhiteSpace(a.UserId)).Select(a => a.UserId).Distinct(StringComparer.OrdinalIgnoreCase))
			{
				try
				{
					// No department number: notices travel from the master Resgrid number (dedicated numbers are inbound only, D5).
					delivered |= await _communication.SendNotificationDeliveredAsync(userId, department.DepartmentId, text, null, department, title, null, false, null);
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex, $"Dedicated number notice to an admin of DepartmentId {department.DepartmentId} failed.");
				}
			}

			return delivered;
		}

		// Outbound notices are English by design (outbound-message localization gap); dates are in the department's time zone.

		private static (string Title, string Text) StoppedWarning(Department department, DepartmentPhoneNumber row, DedicatedNumberReleaseSchedule schedule,
			StopReasons reason, DateTime nowUtc)
		{
			var lapse = schedule.IntakeStopsOn ?? nowUtc;
			var intake = schedule.IntakeStopped || lapse <= nowUtc
				? $"Texts and calls to {row.PhoneNumber} stopped on {LocalDateTime(lapse, department)}"
				: $"Texts and calls to {row.PhoneNumber} stop on {LocalDateTime(lapse, department)}";

			if (reason == StopReasons.Quantity)
				return ("Private Inbound Dispatch Number: more numbers than the add-on pays for",
					$"{department.Name}: the department has more private inbound dispatch numbers than its add-on pays for. " +
					$"{intake} and the number is released on {LocalDate(schedule.ReleaseOn, department)}. " +
					"Add a number to the add-on, or release a number you no longer need, before then to keep it.");

			if (reason == StopReasons.Plan)
				return ("Private Inbound Dispatch Number: plan payment stopped",
					$"{department.Name}: the department's Resgrid plan is no longer an active paid plan, which the Private Inbound Dispatch Number add-on needs. " +
					$"{intake} and the number is released on {LocalDate(schedule.ReleaseOn, department)}. Renew your plan before then to keep it.");

			return ("Private Inbound Dispatch Number payment stopped",
				$"{department.Name}: payment for the Private Inbound Dispatch Number add-on has stopped (cancelled or unpaid). " +
				$"{intake} and the number is released on {LocalDate(schedule.ReleaseOn, department)}. Renew the add-on (and your plan) before then to keep it.");
		}

		private static (string Title, string Text) ReleaseWarning(Department department, DepartmentPhoneNumber row, DedicatedNumberReleaseSchedule schedule,
			StopReasons reason, DateTime nowUtc)
		{
			var days = Math.Max(1, (int)Math.Ceiling((schedule.ReleaseOn - nowUtc).TotalDays));
			var inDays = days == 1 ? "1 day" : $"{days} days";
			var why = reason switch
			{
				StopReasons.Plan => "the department's Resgrid plan is no longer an active paid plan, which the Private Inbound Dispatch Number add-on needs",
				StopReasons.Quantity => "the department has more private inbound dispatch numbers than its add-on pays for",
				_ => "payment for the Private Inbound Dispatch Number add-on has stopped"
			};
			var keep = reason == StopReasons.Quantity
				? "Add a number to the add-on, or release a number you no longer need,"
				: "Renew the add-on (and your plan)";
			var lapse = schedule.IntakeStopsOn;
			var intake = lapse == null ? "Texts and calls to it have stopped. "
				: schedule.IntakeStopped || lapse.Value <= nowUtc ? $"Texts and calls to it stopped on {LocalDateTime(lapse.Value, department)}. "
				: $"Texts and calls to it stop on {LocalDateTime(lapse.Value, department)}. ";

			return ($"Private Inbound Dispatch Number release in {inDays}",
				$"{department.Name}: the private inbound dispatch number {row.PhoneNumber} will be released on {LocalDate(schedule.ReleaseOn, department)}, in {inDays}, " +
				$"because {why}. {intake}{keep} before then to keep the number; once released it goes back to the carrier and may not be available again.");
		}

		private static (string Title, string Text) CancellationNotice(Department department, List<DepartmentPhoneNumber> rows, DedicatedNumberCancellations cancelled,
			DateTime? endsOnUtc)
		{
			var numbers = rows.Select(r => r.PhoneNumber).ToList();
			var listed = numbers.Count == 1 ? numbers[0] : string.Join(", ", numbers.Take(numbers.Count - 1)) + " and " + numbers[^1];
			var them = numbers.Count == 1 ? "the number" : "the numbers";
			var released = numbers.Count == 1 ? "the number is" : "the numbers are";
			var plan = cancelled == DedicatedNumberCancellations.Plan;
			var what = plan
				? $"{department.Name}: the department's Resgrid plan was cancelled. The Private Inbound Dispatch Number add-on needs an active paid plan, so "
				: $"{department.Name}: the Private Inbound Dispatch Number add-on renewal was cancelled. ";
			var renew = plan ? $"Renew the plan before then to keep {them}." : $"Renew the add-on before then to keep {them}.";
			var title = plan ? "Private Inbound Dispatch Number: plan cancelled" : "Private Inbound Dispatch Number add-on cancelled";

			if (endsOnUtc.HasValue)
			{
				var end = endsOnUtc.Value;
				var schedule = $"texts and calls to {listed} stop on {LocalDateTime(end + DedicatedNumberReleaseSchedule.LapseDelay, department)} " +
					$"and {released} released on {LocalDate(end + DedicatedNumberReleaseSchedule.Grace, department)}. ";
				return (title, plan
					? $"{what}when the plan ends on {LocalDate(end, department)}, {schedule}{renew}"
					: $"{what}The add-on ends on {LocalDate(end, department)}; {schedule}{renew}");
			}

			var hours = Math.Max(0, DedicatedNumberAddonConfig.LapseDelayHours);
			var grace = Math.Max(0, DedicatedNumberAddonConfig.ReleaseGraceDays);
			var unknown = $"texts and calls to {listed} stop {hours} hours after it ends and {released} released {grace} days after it ends. ";
			return (title, plan
				? $"{what}when the plan ends, {unknown}{renew}"
				: $"{what}When the paid period ends, {unknown}{renew}");
		}

		private static string LocalDate(DateTime utc, Department department) =>
			utc.TimeConverter(department).ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);

		private static string LocalDateTime(DateTime utc, Department department) =>
			utc.TimeConverter(department).ToString("MMMM d, yyyy, HH:mm", CultureInfo.InvariantCulture);

		private static bool HasStopMarkers(DepartmentPhoneNumber row) =>
			row.AddonInactiveSince.HasValue || row.ReleaseWarningsSent != 0 || row.LastReleaseWarningOn.HasValue || row.ReleaseAfter.HasValue;

		/// <summary>Paying again: T0, the release date and the warnings of that unpaid period all go.</summary>
		private static void ClearStopMarkers(DepartmentPhoneNumber row)
		{
			row.AddonInactiveSince = null;
			row.ReleaseAfter = null;
			row.ReleaseWarningsSent = 0;
			row.LastReleaseWarningOn = null;
		}

		private async Task LapseAsync(DepartmentPhoneNumber row, DateTime releaseAfterUtc, CancellationToken cancellationToken)
		{
			var before = Snapshot(row);
			row.Status = (int)DepartmentPhoneNumberStatuses.Lapsed;
			row.ReleaseAfter = releaseAfterUtc;
			row.AddonInactiveSince ??= DateTime.UtcNow;
			row.UpdatedOn = DateTime.UtcNow;
			await _repository.UpdateAsync(row, cancellationToken, true);
			Framework.Logging.LogInfo($"Dedicated number {row.PhoneNumber} of DepartmentId {row.DepartmentId} lapsed; release after {releaseAfterUtc:u}.");
			Audit(row, DedicatedNumberActor.Automatic, AuditLogTypes.DedicatedNumberUpdated, before, "OnHold");

			await StopRoutingAsync(row, DedicatedNumberActor.SystemUserId);
		}

		/// <summary>
		/// Lapsed → Active, as one conditional write: it loses to a release that already began (that number is never restored) and to a
		/// concurrent restore. False when the row was no longer a restorable Lapsed row.
		/// </summary>
		private async Task<bool> RestoreAsync(DepartmentPhoneNumber row, DedicatedNumberActor actor, CancellationToken cancellationToken)
		{
			var before = Snapshot(row);
			var now = DateTime.UtcNow;
			// The routing-pending marker goes in with the reactivation: lapsing turned the channels off and cleared TextToCallNumber, so a
			// restore interrupted before StartRoutingAsync finishes must still be retried by worker 80 (it clears the marker on success).
			if (!await _repository.TryReactivateAsync(row.DepartmentPhoneNumberId, now, RoutingIncompleteError, cancellationToken))
			{
				Framework.Logging.LogInfo($"Dedicated number {row.PhoneNumber} of DepartmentId {row.DepartmentId} was not reactivated: it changed meanwhile (being released or already restored).");
				return false;
			}

			row.Status = (int)DepartmentPhoneNumberStatuses.Active;
			ClearStopMarkers(row);
			row.LastError = RoutingIncompleteError;
			row.UpdatedOn = now;
			Framework.Logging.LogInfo($"Dedicated number {row.PhoneNumber} of DepartmentId {row.DepartmentId} reactivated.");
			Audit(row, actor, AuditLogTypes.DedicatedNumberUpdated, before, "BackInService");

			await StartRoutingAsync(row, actor?.UserId);
			return true;
		}

		/// <summary>
		/// Returns the number to the carrier. Decided on the stored row, never the caller's copy (worker 80 reads its rows before a slow
		/// billing call, and an admin may reactivate meanwhile). Before the carrier is called the row is claimed (ReleasedOn set while its
		/// status is unchanged), so a reactivation either wins first or can no longer happen; a carrier answer lost on the way, or a
		/// release whose final write failed, leaves the claim and the next sweep finishes it (a number already gone answers 404 = released).
		/// <paramref name="lifecycle"/>: worker 80's due release, which rechecks that the number is still Lapsed, due and unpaid (or still over the paid quantity).
		/// </summary>
		private async Task<bool> ReleaseRowAsync(DepartmentPhoneNumber row, DateTime nowUtc, bool lifecycle, DedicatedNumberActor actor,
			CancellationToken cancellationToken)
		{
			var current = await _repository.GetByIdAsync(row.DepartmentPhoneNumberId);
			if (current == null)
				return false;

			var before = Snapshot(current);
			try
			{
				if (current.Status == (int)DepartmentPhoneNumberStatuses.Released)
					return true;

				// A failed purchase holds nothing at the carrier.
				if (current.Status == (int)DepartmentPhoneNumberStatuses.Failed && string.IsNullOrWhiteSpace(current.ProviderNumberId))
					return true;

				if (!string.IsNullOrWhiteSpace(current.ProviderNumberId))
				{
					if (!current.ReleasedOn.HasValue)
					{
						if (lifecycle)
						{
							if (current.Status != (int)DepartmentPhoneNumberStatuses.Lapsed || !current.ReleaseAfter.HasValue || current.ReleaseAfter.Value > nowUtc)
								return false;

							// Paying again (the next sweep restores it) or unknown since the sweep's billing read: not released.
							var state = await _access.GetPaymentStateAsync(current.DepartmentId) ?? new DedicatedNumberPaymentState();
							if (!state.Stopped && !(state.Paying &&
								StayingInService(await GetAllForDepartmentAsync(current.DepartmentId)) >= state.PaidNumbers))
								return false;
						}

						var startedOn = DateTime.UtcNow;
						if (!await _repository.TryBeginReleaseAsync(current.DepartmentPhoneNumberId, current.Status, startedOn, CancellationToken.None))
							return false;

						current.ReleasedOn = startedOn;
						current.UpdatedOn = startedOn;
					}

					bool released;
					try
					{
						released = await _carrier.ReleaseDedicatedNumberAsync(current.ProviderNumberId, cancellationToken);
					}
					catch (Exception ex)
					{
						// No answer: the carrier may have taken the number back. The claim stays, so it is never reactivated, and the release is retried.
						if (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
							Framework.Logging.LogException(ex, $"Dedicated number {current.PhoneNumber} release was not confirmed for DepartmentId: {current.DepartmentId}; it will be retried.");
						current.LastError = "The carrier did not confirm the release; it will be retried.";
						current.UpdatedOn = DateTime.UtcNow;
						await _repository.UpdateAsync(current, CancellationToken.None, true);
						if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
							throw;
						return false;
					}

					if (!released)
					{
						// The carrier answered and kept the number: nothing else changes (it still routes, or stays held and may be reactivated)
						// and worker 80 retries a lapsed one.
						current.ReleasedOn = null;
						current.LastError = "The carrier did not release the number; it will be retried.";
						current.UpdatedOn = DateTime.UtcNow;
						await _repository.UpdateAsync(current, CancellationToken.None, true);
						return false;
					}
				}

				current.Status = (int)DepartmentPhoneNumberStatuses.Released;
				current.ReleasedOn = DateTime.UtcNow;
				current.ReleaseAfter = null;
				current.LastError = null;
				current.UpdatedOn = current.ReleasedOn;
				await _repository.UpdateAsync(current, CancellationToken.None, true);
				Framework.Logging.LogInfo($"Dedicated number {current.PhoneNumber} of DepartmentId {current.DepartmentId} released.");
				Audit(current, actor, AuditLogTypes.DedicatedNumberReleased, before);

				await StopRoutingAsync(current, actor?.UserId);
				return true;
			}
			finally
			{
				// The caller's copy follows the stored row (worker 80 warns only about numbers still held).
				row.Status = current.Status;
				row.ReleasedOn = current.ReleasedOn;
				row.ReleaseAfter = current.ReleaseAfter;
				row.LastError = current.LastError;
				row.UpdatedOn = current.UpdatedOn;
			}
		}

		/// <summary>
		/// A Provisioning claim past ProvisioningTimeoutMinutes: the carrier account is asked whether it holds the number. Held: adopted as
		/// the department's Active number (routing set up). Not held: Failed. The carrier cannot be asked: left for the next sweep.
		/// </summary>
		private async Task<bool> ReconcileProvisioningAsync(DepartmentPhoneNumber stale, CancellationToken cancellationToken)
		{
			CarrierNumberPurchase held;
			try
			{
				held = await _carrier.FindDedicatedNumberAsync(stale.PhoneNumber, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number {stale.PhoneNumber} for DepartmentId {stale.DepartmentId} never finished provisioning and the carrier account could not be checked; retried next sweep.");
				return false;
			}

			if (held?.Success == true && !string.IsNullOrWhiteSpace(held.ProviderNumberId))
			{
				Activate(stale, held);
				await _repository.UpdateAsync(stale, CancellationToken.None, true);
				Framework.Logging.LogInfo($"Dedicated number {stale.PhoneNumber} ({stale.ProviderNumberId}) of DepartmentId {stale.DepartmentId}: the unconfirmed purchase went through; now Active.");
				Audit(stale, stale.ProvisionedByUserId, AuditLogTypes.DedicatedNumberProvisioned, null, "PurchaseConfirmed");
				await StartRoutingAsync(stale, stale.ProvisionedByUserId);
				return true;
			}

			Framework.Logging.LogError($"Dedicated number {stale.PhoneNumber} for DepartmentId {stale.DepartmentId} never finished provisioning; the carrier account does not hold it.");
			await FailAsync(stale, "Provisioning did not complete and the carrier account does not hold the number; it can be bought again.", cancellationToken);
			Audit(stale, stale.ProvisionedByUserId, AuditLogTypes.DedicatedNumberProvisioned, null, "PurchaseFailed", successful: false);
			return true;
		}

		/// <summary>
		/// The bought number on its claim row: Active, with the carrier's id, number and capabilities. Its routing is not set up yet, so the
		/// row is saved with the routing-pending marker; StartRoutingAsync clears it once every step succeeds, and worker 80 retries a
		/// purchase or adoption interrupted before that.
		/// </summary>
		private static void Activate(DepartmentPhoneNumber row, CarrierNumberPurchase purchase)
		{
			row.Status = (int)DepartmentPhoneNumberStatuses.Active;
			row.ProviderNumberId = purchase.ProviderNumberId;
			row.Provider = string.IsNullOrWhiteSpace(purchase.Provider) ? row.Provider : purchase.Provider;
			row.PhoneNumber = NormalizeE164(purchase.PhoneNumber) ?? row.PhoneNumber;
			row.SmsCapable = purchase.SmsCapable;
			row.VoiceCapable = purchase.VoiceCapable;
			row.ProvisionedOn = DateTime.UtcNow;
			row.UpdatedOn = row.ProvisionedOn;
			row.LastError = RoutingIncompleteError;
		}

		private async Task FailAsync(DepartmentPhoneNumber row, string error, CancellationToken cancellationToken)
		{
			row.Status = (int)DepartmentPhoneNumberStatuses.Failed;
			row.LastError = Truncate(error, 1000);
			row.UpdatedOn = DateTime.UtcNow;
			await _repository.UpdateAsync(row, cancellationToken, true);
		}

		/// <summary>
		/// Shown to the admin and the marker worker 80 retries on: routing for an Active number did not finish setting up.
		/// </summary>
		public const string RoutingIncompleteError = "Intake routing for this number did not finish setting up; it is retried automatically.";

		private static bool RoutingIncomplete(DepartmentPhoneNumber row) => string.Equals(row.LastError, RoutingIncompleteError, StringComparison.Ordinal);

		/// <summary>
		/// The Active number gets its intake channels (SMS only while SMS intake is on; voice always, it carries the member IVR) and takes over
		/// TextToCallNumber unless that already names another of the department's Active numbers. Each step is best effort, the number is already bought, but an incomplete setup is recorded on the row
		/// (<see cref="RoutingIncompleteError"/>) and worker 80 repeats it until every step succeeds.
		/// </summary>
		private async Task StartRoutingAsync(DepartmentPhoneNumber row, string userId)
		{
			var complete = true;
			try
			{
				var current = await _settings.GetTextToCallNumberForDepartmentAsync(row.DepartmentId);
				var another = !string.IsNullOrWhiteSpace(current) && Digits(current) != Digits(row.PhoneNumber);
				if (!another || !InService(await GetAllForDepartmentAsync(row.DepartmentId)).Any(n => !n.ReleasedOn.HasValue && Digits(n.PhoneNumber) == Digits(current)))
				{
					if (another)
						Framework.Logging.LogInfo($"DepartmentId {row.DepartmentId} TextToCallNumber {current} is replaced by its dedicated number {row.PhoneNumber}.");

					// The legacy setting holds digits only (NumbersService.ProvisionNumberAsync); every existing reader expects that shape.
					await _settings.SaveOrUpdateSettingAsync(row.DepartmentId, Digits(row.PhoneNumber), DepartmentSettingTypes.TextToCallNumber);
				}
			}
			catch (Exception ex)
			{
				complete = false;
				Framework.Logging.LogException(ex, $"Dedicated number {row.PhoneNumber}: TextToCallNumber could not be set for DepartmentId: {row.DepartmentId}");
			}

			if (row.SmsIntakeEnabled)
				complete &= await EnsureChannelAsync(row, IntakeChannelTypes.Sms, userId);
			complete &= await EnsureChannelAsync(row, IntakeChannelTypes.Voice, userId);

			if (complete != RoutingIncomplete(row))
				return;

			var lastError = complete ? null : RoutingIncompleteError;
			var updatedOn = DateTime.UtcNow;
			try
			{
				// Only the routing state, and only while the number is still Active and unreleased: a full-row write here could put back
				// Status/ReleasedOn over a release that began during the settings and channel calls above.
				if (await _repository.TrySetRoutingStateAsync(row.DepartmentPhoneNumberId, lastError, updatedOn, CancellationToken.None))
				{
					row.LastError = lastError;
					row.UpdatedOn = updatedOn;
				}
				else
				{
					Framework.Logging.LogInfo($"Dedicated number {row.PhoneNumber} of DepartmentId {row.DepartmentId}: routing state not recorded, the number is no longer Active (a release began or it lapsed meanwhile).");
				}
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number {row.PhoneNumber}: the routing state could not be recorded for DepartmentId: {row.DepartmentId}");
			}
		}

		/// <summary>
		/// Intake stops: both channels off, and TextToCallNumber, while it still names this number, passed to the department's next number in
		/// service or cleared when there is none.
		/// </summary>
		private async Task StopRoutingAsync(DepartmentPhoneNumber row, string userId)
		{
			await DisableChannelAsync(row, IntakeChannelTypes.Sms, userId);
			await DisableChannelAsync(row, IntakeChannelTypes.Voice, userId);

			try
			{
				var current = await _settings.GetTextToCallNumberForDepartmentAsync(row.DepartmentId);
				if (string.IsNullOrWhiteSpace(current) || Digits(current) != Digits(row.PhoneNumber))
					return;

				var next = InService(await GetAllForDepartmentAsync(row.DepartmentId))
					.FirstOrDefault(n => !n.ReleasedOn.HasValue && n.DepartmentPhoneNumberId != row.DepartmentPhoneNumberId);
				if (next == null)
					await _settings.DeleteSettingAsync(row.DepartmentId, DepartmentSettingTypes.TextToCallNumber);
				else
					await _settings.SaveOrUpdateSettingAsync(row.DepartmentId, Digits(next.PhoneNumber), DepartmentSettingTypes.TextToCallNumber);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number {row.PhoneNumber}: TextToCallNumber could not be cleared for DepartmentId: {row.DepartmentId}");
			}
		}

		private async Task<bool> EnsureChannelAsync(DepartmentPhoneNumber row, IntakeChannelTypes type, string userId)
		{
			try
			{
				await _intakeChannels.EnsureChannelAsync(row.DepartmentId, type, row.PhoneNumber, ChannelName(type, row.PhoneNumber), userId);
				return true;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number {row.PhoneNumber}: the {type} intake channel could not be ensured for DepartmentId: {row.DepartmentId}");
				return false;
			}
		}

		private async Task DisableChannelAsync(DepartmentPhoneNumber row, IntakeChannelTypes type, string userId)
		{
			try
			{
				await _intakeChannels.DisableChannelsForAddressAsync(row.DepartmentId, type, row.PhoneNumber, userId);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number {row.PhoneNumber}: the {type} intake channel could not be disabled for DepartmentId: {row.DepartmentId}");
			}
		}

		/// <summary>The number as audited.</summary>
		private static object Snapshot(DepartmentPhoneNumber row, string change = null) => new
		{
			row.DepartmentPhoneNumberId,
			row.PhoneNumber,
			Status = ((DepartmentPhoneNumberStatuses)row.Status).ToString(),
			row.SmsIntakeEnabled,
			row.VoiceIntakeEnabled,
			row.VoiceRecordingEnabled,
			row.ReleaseAfter,
			Change = change
		};

		/// <summary>One audit row; an audit that cannot be queued never undoes what already happened at the carrier or in the database.</summary>
		private void Audit(DepartmentPhoneNumber row, DedicatedNumberActor actor, AuditLogTypes type, object before, string change = null, bool successful = true)
		{
			try
			{
				_events.SendMessage(new AuditEvent
				{
					DepartmentId = row.DepartmentId,
					UserId = string.IsNullOrWhiteSpace(actor?.UserId) ? DedicatedNumberActor.SystemUserId : actor.UserId,
					Type = type,
					Before = before == null ? null : JsonConvert.SerializeObject(before),
					After = JsonConvert.SerializeObject(Snapshot(row, change)),
					IpAddress = actor?.IpAddress,
					UserAgent = actor?.UserAgent,
					ServerName = Environment.MachineName,
					Successful = successful
				});
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number {row.PhoneNumber} of DepartmentId {row.DepartmentId}: {type} could not be audited.");
			}
		}

		private async Task<string> FriendlyNameAsync(int departmentId)
		{
			try
			{
				var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
				if (department?.DepartmentId == departmentId && !string.IsNullOrWhiteSpace(department.Name))
					return Truncate($"Resgrid {departmentId} {department.Name}", 64);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Dedicated number: department name unavailable for DepartmentId: {departmentId}");
			}

			return $"Resgrid {departmentId}";
		}

		/// <summary>The ISO country of an E.164 number, or null when it does not parse as a valid number.</summary>
		private string CountryOf(string e164)
		{
			try
			{
				var parsed = _phoneNumbers.Process(e164);
				return parsed != null && parsed.IsValid && !string.IsNullOrWhiteSpace(parsed.Region) ? parsed.Region.Trim().ToUpperInvariant() : null;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Dedicated number country could not be read.");
				return null;
			}
		}

		/// <summary>Intake channel names are stored data, read by department admins next to the channel's address.</summary>
		private static string ChannelName(IntakeChannelTypes type, string phoneNumber) =>
			type == IntakeChannelTypes.Voice ? "Dispatch number voice " + phoneNumber : "Dispatch number SMS " + phoneNumber;

		/// <summary>"+1 (775) 555-0100" → "+17755550100". Null unless it has 8 to 15 digits (E.164 allows at most 15).</summary>
		public static string NormalizeE164(string phoneNumber)
		{
			if (string.IsNullOrWhiteSpace(phoneNumber))
				return null;

			var digits = Digits(phoneNumber);
			return digits.Length >= 8 && digits.Length <= 15 && digits[0] != '0' ? "+" + digits : null;
		}

		private static string Digits(string value)
		{
			var builder = new StringBuilder(value?.Length ?? 0);
			foreach (var c in value ?? "")
				if (c >= '0' && c <= '9')
					builder.Append(c);
			return builder.ToString();
		}

		private static string Truncate(string value, int length) =>
			string.IsNullOrEmpty(value) || value.Length <= length ? value : value.Substring(0, length);
	}
}
