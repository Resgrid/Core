using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Twilio;
using Twilio.Base;
using Twilio.Exceptions;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Rest.Api.V2010.Account.AvailablePhoneNumberCountry;
using Twilio.Types;

namespace Resgrid.Providers.NumberProvider
{
	public class TwilioProvider : INumberProvider
	{
		public async Task<bool> ProvisionNumber(string country, string number)
		{
			TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);

			try
			{
				var incomingPhoneNumber = await IncomingPhoneNumberResource.CreateAsync(phoneNumber: new PhoneNumber(number),
																		     smsUrl: new Uri(Config.NumberProviderConfig.TwilioApiUrl),
																			 smsMethod: DedicatedNumberCarrierSettings.SmsMethod,
																			 voiceUrl: new Uri(Config.NumberProviderConfig.TwilioVoiceApiUrl),
																			 voiceMethod: "GET");
			}
			catch
			{
				return false;
			}

			return true;
		}

		public async Task<List<TextNumber>> GetAvailableNumbers(string country, string areaCode)
		{
			var availableNumbers = new List<TextNumber>();
			TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);
			ResourceSet<LocalResource> numbers;

			//if (country == "US" || country == "CA" || country == "GB")
			//{
			//	if (!string.IsNullOrWhiteSpace(areaCode))
			//		numbers = await LocalResource.ReadAsync(country, areaCode: int.Parse(areaCode), smsEnabled: true);
			//	else
			//		numbers = await LocalResource.ReadAsync(country, smsEnabled: true);

			//	if (numbers != null)
			//	{
			//		foreach (var number in numbers)
			//		{
			//			var textNumber = new TextNumber();
			//			textNumber.msisdn = number.PhoneNumber.ToString();
			//			textNumber.country = number.IsoCountry;
			//			textNumber.Number = number.FriendlyName.ToString();

			//			availableNumbers.Add(textNumber);
			//		}
			//	}
			//}
			//else
			//{
				ResourceSet<MobileResource> mobileNumbers;

				if (!string.IsNullOrWhiteSpace(areaCode))
					mobileNumbers = await MobileResource.ReadAsync(country, areaCode: int.Parse(areaCode), smsEnabled: true);
				else
					mobileNumbers = await MobileResource.ReadAsync(country, smsEnabled: true);

				if (mobileNumbers != null)
				{
					foreach (var number in mobileNumbers)
					{
						var textNumber = new TextNumber();
						textNumber.msisdn = number.PhoneNumber.ToString();
						textNumber.country = number.IsoCountry;
						textNumber.Number = number.FriendlyName.ToString();

						availableNumbers.Add(textNumber);
					}
				}
			//}

			if (availableNumbers.Count > 10)
				return availableNumbers.Take(10).ToList();

			return availableNumbers;
		}

		public Task<List<AvailablePhoneNumber>> SearchDedicatedNumbersAsync(string countryCode, string areaCode, string contains, int limit,
			CancellationToken cancellationToken = default) =>
			SearchDedicatedNumbersAsync(new DedicatedNumberSearch { CountryCode = countryCode, AreaCode = areaCode, Contains = contains, Limit = limit },
				cancellationToken);

		public async Task<List<AvailablePhoneNumber>> SearchDedicatedNumbersAsync(DedicatedNumberSearch search, CancellationToken cancellationToken = default)
		{
			if (search == null)
				throw new ArgumentNullException(nameof(search));

			var take = Math.Clamp(search.Limit, 1, 50);
			var localOptions = LocalSearchOptions(search, take);
			var mobileOptions = MobileSearchOptions(search, take);

			TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);

			var results = new List<AvailablePhoneNumber>();
			Exception failure = null;

			// Local numbers first (the only kind in the US); mobile numbers where the country sells them. A number type the country does
			// not offer answers 404, which simply means none.
			try
			{
				var local = await LocalResource.ReadAsync(localOptions);
				results.AddRange(local.Select(n => Map(n.PhoneNumber, n.FriendlyName, n.Locality, n.Region, n.PostalCode, n.IsoCountry, n.Capabilities,
					DedicatedNumberTypes.Local)));
			}
			catch (ApiException ex) when (ex.Status == 404) { }
			catch (Exception ex) { failure = ex; }

			cancellationToken.ThrowIfCancellationRequested();

			if (results.Count < take)
			{
				try
				{
					var mobile = await MobileResource.ReadAsync(mobileOptions);
					results.AddRange(mobile.Select(n => Map(n.PhoneNumber, n.FriendlyName, n.Locality, n.Region, n.PostalCode, n.IsoCountry, n.Capabilities,
						DedicatedNumberTypes.Mobile)));
				}
				catch (ApiException ex) when (ex.Status == 404) { }
				catch (Exception ex) { failure ??= ex; }
			}

			return CompleteSearch(results, failure, take);
		}

		/// <summary>
		/// The usable numbers (SMS and voice, each once). A failed query with nothing usable to show is a carrier failure, never "no numbers":
		/// a 404 from the other number type must not hide it. Partial results from one query still count when the other failed.
		/// </summary>
		public static List<AvailablePhoneNumber> CompleteSearch(IEnumerable<AvailablePhoneNumber> results, Exception failure, int take)
		{
			var usable = (results ?? Enumerable.Empty<AvailablePhoneNumber>())
				.Where(n => n != null && !string.IsNullOrWhiteSpace(n.PhoneNumber) && n.SmsCapable && n.VoiceCapable)
				.GroupBy(n => n.PhoneNumber).Select(g => g.First()).Take(take).ToList();

			if (usable.Count == 0 && failure != null)
				throw new InvalidOperationException("The carrier number search failed.", failure);

			return usable;
		}

		/// <summary>The Twilio AvailablePhoneNumbers/Local query for a dedicated number search (built without calling Twilio).</summary>
		public static ReadLocalOptions LocalSearchOptions(DedicatedNumberSearch search, int limit)
		{
			var f = SearchFilters.From(search);
			return new ReadLocalOptions(f.Country)
			{
				AreaCode = f.AreaCode, Contains = f.Contains, SmsEnabled = true, VoiceEnabled = true, InRegion = f.Region, InLocality = f.Locality,
				InPostalCode = f.PostalCode, NearLatLong = f.NearLatLong, Distance = f.Distance, Limit = limit, PageSize = limit
			};
		}

		/// <summary>The Twilio AvailablePhoneNumbers/Mobile query for a dedicated number search (built without calling Twilio).</summary>
		public static ReadMobileOptions MobileSearchOptions(DedicatedNumberSearch search, int limit)
		{
			var f = SearchFilters.From(search);
			return new ReadMobileOptions(f.Country)
			{
				AreaCode = f.AreaCode, Contains = f.Contains, SmsEnabled = true, VoiceEnabled = true, InRegion = f.Region, InLocality = f.Locality,
				InPostalCode = f.PostalCode, NearLatLong = f.NearLatLong, Distance = f.Distance, Limit = limit, PageSize = limit
			};
		}

		/// <summary>
		/// A search as Twilio filters. Area code, region, postal code and near-point filters apply only to the United States and Canada
		/// (Twilio ignores or rejects them elsewhere), so outside NANP they are dropped and an area code narrows the digit pattern instead.
		/// </summary>
		private readonly record struct SearchFilters(string Country, int? AreaCode, string Contains, string Region, string Locality, string PostalCode,
			string NearLatLong, int? Distance)
		{
			public static SearchFilters From(DedicatedNumberSearch search)
			{
				var country = (search?.CountryCode ?? "").Trim().ToUpperInvariant();
				var nanp = DedicatedNumberSearch.IsNanp(country);
				var areaCode = (search?.AreaCode ?? "").Trim();
				int? area = nanp && int.TryParse(areaCode, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedArea) ? parsedArea : null;
				var contains = !string.IsNullOrWhiteSpace(search?.Contains) ? search.Contains.Trim() : !nanp && areaCode.Length > 0 ? areaCode : null;

				string near = null;
				int? distance = null;
				if (nanp && search?.HasNearPoint == true)
				{
					near = search.NearLatitude.Value.ToString("0.######", CultureInfo.InvariantCulture) + "," +
						search.NearLongitude.Value.ToString("0.######", CultureInfo.InvariantCulture);
					distance = Math.Clamp(search.DistanceMiles ?? DedicatedNumberSearch.DefaultDistanceMiles, 1, DedicatedNumberSearch.MaxDistanceMiles);
				}

				return new SearchFilters(country, area, contains,
					nanp ? Blank(search?.Region)?.ToUpperInvariant() : null,
					Blank(search?.Locality),
					nanp ? Blank(search?.PostalCode)?.ToUpperInvariant() : null,
					near, distance);
			}

			private static string Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
		}

		public async Task<PrivateVoiceFallbackStatus> VerifyPrivateVoiceFallbackAsync(string providerNumberId, string phoneNumber, bool repair,
			CancellationToken token)
		{
			var target = DedicatedNumberCarrierSettings.VoiceFallbackUrl();
			var primary = DedicatedNumberCarrierSettings.VoiceUrl();
			var account = Config.NumberProviderConfig.TwilioAccountSid;
			if (target == null || primary == null || string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(Config.NumberProviderConfig.TwilioAuthToken))
				return PrivateVoiceFallbackStatus.NotConfigured;
			if (providerNumberId is not { Length: 34 } || !providerNumberId.StartsWith("PN", StringComparison.Ordinal) ||
				!providerNumberId.Skip(2).All(char.IsAsciiHexDigit))
				return PrivateVoiceFallbackStatus.NumberUnavailable;

			try
			{
				var client = new Twilio.Clients.TwilioRestClient(account, Config.NumberProviderConfig.TwilioAuthToken);
				var carrier = await IncomingPhoneNumberResource.FetchAsync(pathSid: providerNumberId, pathAccountSid: account, client: client)
					.WaitAsync(TimeSpan.FromSeconds(3), token);
				if (carrier?.Sid != providerNumberId || carrier.AccountSid != account || carrier.PhoneNumber?.ToString() != phoneNumber)
					return PrivateVoiceFallbackStatus.NumberUnavailable;
				if (carrier.VoiceUrl != primary || !string.Equals(carrier.VoiceMethod?.ToString(), DedicatedNumberCarrierSettings.VoiceMethod, StringComparison.OrdinalIgnoreCase) ||
					!string.IsNullOrWhiteSpace(carrier.VoiceApplicationSid) || !string.IsNullOrWhiteSpace(carrier.TrunkSid))
					return PrivateVoiceFallbackStatus.CustomCarrierRouting;
				if (carrier.VoiceFallbackUrl == target && string.Equals(carrier.VoiceFallbackMethod?.ToString(), "POST", StringComparison.OrdinalIgnoreCase))
					return PrivateVoiceFallbackStatus.Verified;
				if (carrier.VoiceFallbackUrl != null && carrier.VoiceFallbackUrl != target &&
					carrier.VoiceFallbackUrl.AbsolutePath != target.AbsolutePath)
					return PrivateVoiceFallbackStatus.CustomCarrierRouting;
				if (!repair)
					return PrivateVoiceFallbackStatus.NeedsRepair;

				var updated = await IncomingPhoneNumberResource.UpdateAsync(pathSid: providerNumberId, pathAccountSid: account, client: client,
					voiceFallbackUrl: target, voiceFallbackMethod: DedicatedNumberCarrierSettings.VoiceFallbackMethod).WaitAsync(TimeSpan.FromSeconds(3), token);
				return updated?.Sid == providerNumberId && updated.VoiceFallbackUrl == target &&
					string.Equals(updated.VoiceFallbackMethod?.ToString(), "POST", StringComparison.OrdinalIgnoreCase)
					? PrivateVoiceFallbackStatus.Verified : PrivateVoiceFallbackStatus.Unconfirmed;
			}
			catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
			{
				Resgrid.Framework.Logging.LogWarning($"Private voice carrier configuration could not be confirmed ({ex.GetType().Name}).");
				return PrivateVoiceFallbackStatus.Unconfirmed;
			}
		}

		public async Task<CarrierNumberPurchase> PurchaseDedicatedNumberAsync(string phoneNumber, string countryCode, string friendlyName,
			CancellationToken cancellationToken = default)
		{
			var result = new CarrierNumberPurchase { Provider = DedicatedNumberCarrierSettings.Provider };
			var smsUrl = DedicatedNumberCarrierSettings.SmsUrl();
			var voiceUrl = DedicatedNumberCarrierSettings.VoiceUrl();
			var fallbackUrl = DedicatedNumberCarrierSettings.VoiceFallbackUrl();
			if (smsUrl == null || voiceUrl == null)
			{
				result.Error = "SystemBehaviorConfig.ResgridApiBaseUrl is not an absolute https URL.";
				return result;
			}
			if (!string.IsNullOrWhiteSpace(Config.NumberProviderConfig.TwilioPrivateVoiceFallbackOrigin) && fallbackUrl == null)
			{
				result.Error = "The private voice fallback must use an independent HTTPS origin.";
				return result;
			}

			TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);

			try
			{
				var created = await IncomingPhoneNumberResource.CreateAsync(PurchaseOptions(phoneNumber, countryCode, friendlyName, smsUrl, voiceUrl, fallbackUrl));

				if (created == null || string.IsNullOrWhiteSpace(created.Sid))
				{
					result.Error = "The carrier returned no number.";
					return result;
				}

				result.Success = true;
				result.ProviderNumberId = created.Sid;
				result.PhoneNumber = created.PhoneNumber?.ToString() ?? phoneNumber;
				result.SmsCapable = created.Capabilities?.Sms != false;
				result.VoiceCapable = created.Capabilities?.Voice != false;
				return result;
			}
			catch (ApiException ex)
			{
				// The carrier's own code and message (number taken, bundle required, …); never the request or credentials.
				result.Error = $"Twilio {ex.Code} (HTTP {ex.Status}): {ex.Message}";
				return result;
			}
			catch (Exception ex)
			{
				// No carrier answer (a timeout, a dropped connection, an unreadable response): Twilio may have sold the number anyway. Ask the
				// account before calling it a failure, so a bought number is never left unrecorded and unmanaged.
				return await ReconcilePurchaseAsync(phoneNumber, ex, result);
			}
		}

		/// <summary>The purchase request: the webhooks and the friendly name the number is listed under in the Twilio console.</summary>
		public static CreateIncomingPhoneNumberOptions PurchaseOptions(string phoneNumber, string countryCode, string friendlyName, Uri smsUrl, Uri voiceUrl,
			Uri fallbackUrl)
		{
			var name = string.IsNullOrWhiteSpace(friendlyName) ? null : friendlyName.Trim();
			if (name != null && name.Length > 64)
				name = name.Substring(0, 64);

			var options = new CreateIncomingPhoneNumberOptions
			{
				PhoneNumber = new PhoneNumber(phoneNumber),
				FriendlyName = name,
				SmsUrl = smsUrl,
				SmsMethod = DedicatedNumberCarrierSettings.SmsMethod,
				VoiceUrl = voiceUrl,
				VoiceMethod = DedicatedNumberCarrierSettings.VoiceMethod,
				BundleSid = DedicatedNumberCarrierSettings.BundleSidFor(countryCode)
			};

			// Set only with a fallback: Twilio's HttpMethod converts implicitly from string and throws a NullReferenceException on a null one.
			if (fallbackUrl != null)
			{
				options.VoiceFallbackUrl = fallbackUrl;
				options.VoiceFallbackMethod = DedicatedNumberCarrierSettings.VoiceFallbackMethod;
			}

			return options;
		}

		private async Task<CarrierNumberPurchase> ReconcilePurchaseAsync(string phoneNumber, Exception purchaseFailure, CarrierNumberPurchase result)
		{
			try
			{
				var held = await FindDedicatedNumberAsync(phoneNumber);
				if (held != null)
					return held;

				Framework.Logging.LogException(purchaseFailure, $"Twilio purchase of dedicated number {phoneNumber} failed; the account does not hold the number.");
				result.Error = "The carrier purchase failed: " + purchaseFailure.GetType().Name;
				return result;
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Twilio purchase of dedicated number {phoneNumber} could not be confirmed either way.");
				result.Uncertain = true;
				result.Error = "The carrier did not confirm the purchase (" + purchaseFailure.GetType().Name + "); the carrier account is checked again.";
				return result;
			}
		}

		public async Task<CarrierNumberPurchase> FindDedicatedNumberAsync(string phoneNumber, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(phoneNumber))
				return null;

			TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);

			var held = await IncomingPhoneNumberResource.ReadAsync(phoneNumber: new PhoneNumber(phoneNumber), limit: 1);
			var number = held?.FirstOrDefault(n => n != null && !string.IsNullOrWhiteSpace(n.Sid));
			if (number == null)
				return null;

			return new CarrierNumberPurchase
			{
				Success = true,
				Provider = DedicatedNumberCarrierSettings.Provider,
				ProviderNumberId = number.Sid,
				PhoneNumber = number.PhoneNumber?.ToString() ?? phoneNumber,
				SmsCapable = number.Capabilities?.Sms != false,
				VoiceCapable = number.Capabilities?.Voice != false
			};
		}

		public async Task<bool> ReleaseDedicatedNumberAsync(string providerNumberId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(providerNumberId))
				return false;

			TwilioClient.Init(Config.NumberProviderConfig.TwilioAccountSid, Config.NumberProviderConfig.TwilioAuthToken);

			try
			{
				return await IncomingPhoneNumberResource.DeleteAsync(pathSid: providerNumberId);
			}
			catch (ApiException ex) when (ex.Status == 404)
			{
				// Already gone from the account (released by hand or by an earlier attempt).
				return true;
			}
			catch (ApiException ex)
			{
				// Twilio answered and kept the number.
				Framework.Logging.LogException(ex, $"Twilio refused to release dedicated number {providerNumberId}.");
				return false;
			}
			// Anything else (no answer) is an unknown outcome and propagates: the caller keeps the number marked as being released.
		}

		private static AvailablePhoneNumber Map(PhoneNumber number, PhoneNumber friendlyName, string locality, string region, string postalCode,
			string isoCountry, PhoneNumberCapabilities capabilities, DedicatedNumberTypes type) => new AvailablePhoneNumber
			{
				PhoneNumber = number?.ToString(),
				FriendlyName = friendlyName?.ToString(),
				Locality = locality,
				Region = region,
				PostalCode = postalCode,
				CountryCode = isoCountry,
				NumberType = type,
				SmsCapable = capabilities?.Sms != false,
				VoiceCapable = capabilities?.Voice != false
			};

		public string ConvertCountryToCode(string country)
		{
			switch (country)
			{
				case "United States":
					return "US";
				case "United Kingdom":
					return "GB";
				case "Australia":
					return "AU";
				case "Canada":
					return "CA";

				default:
					throw new Exception("Not supported country code for Twilio numbers.");

			}
		}
	}
}
