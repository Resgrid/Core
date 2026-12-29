using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public partial class DepartmentSettingsService : IDepartmentSettingsService
	{
		private static string DisableAutoAvailableCacheKey = "DSetAutoAvailable_{0}";
		private static string StripeCustomerCacheKey = "DSetStripeCus_{0}";
		private static string PaddleCustomerCacheKey = "DSetPaddleCus_{0}";
		private static string BigBoardCenterGps = "DSetBBCenterGps_{0}";
		private static string StaffingSupressInfo = "DSetStaffingSupress_{0}";
		private static string ModuleSettingsCacheKey = "DSetModuleSettings_{0}";
		private static string TtsLanguageCacheKey = "DSetTtsLanguage_{0}";
		private static string PersonnelOnUnitSetUnitStatusCacheKey = "DSetPersonnelOnUnitSetUnitStatus_{0}";
		private static string StatusHoldToConfirmCacheKey = "DSetStatusHoldToConfirm_{0}";
		private static string CloseCallWhenUnitsClearCacheKey = "DSetCloseCallWhenUnitsClear_{0}";
		private static string TransportDestinationChecksCacheKey = "DSetTransportDestinationChecks_{0}";
		private static string PageExternalResourcesCacheKey = "DSetPageExternalResources_{0}";
		private static string DestinationSuggestionsCacheKey = "DSetDestinationSuggestions_{0}";
		private static string EmailCallUpdatesCacheKey = "DSetEmailCallUpdates_{0}";
		private static string EmailLabeledFieldsCacheKey = "DSetEmailLabeledFields_{0}";
		private static string EmailCallUnitDispatchCacheKey = "DSetEmailCallUnitDispatch_{0}";
		private static string ShiftStaffingAutomationCacheKey = "DSetShiftStaffingAutomation_{0}";
		private static string ShiftRosterPolicyCacheKey = "DSetShiftRosterPolicy_{0}";
		private static string VacancyDeliveryPolicyCacheKey = "DSetVacancyDeliveryPolicy_{0}";
		private static string ShiftNotificationPolicyCacheKey = "DSetShiftNotificationPolicy_{0}";
		private static string TrainingRecordSettingsCacheKey = "DSetTrainingRecords_{0}";
		private static string RequirePasswordResetViaEmailCacheKey = "DSetRequirePasswordResetViaEmail_{0}";
		private static string Require2FAForAdminsCacheKey = "DSetRequire2FAForAdmins_{0}";
		private static string ForceChatbotSecurityPinCacheKey = "DSetForceChatbotSecurityPin_{0}";
		private static string HardwareTrackingStaleAfterSecondsCacheKey = "DSetHardwareTrackingStale_{0}";
		private static string HardwareTrackingMobileFallbackCacheKey = "DSetHardwareTrackingFallback_{0}";
		private static string HardwareTrackingRetentionDaysCacheKey = "DSetHardwareTrackingRetention_{0}";
		private static string DispatchRecommendationModeCacheKey = "DSetDispatchRecMode_{0}";
		private static string DispatchRecommendationAutoDispatchCacheKey = "DSetDispatchRecAuto_{0}";
		private static string DispatchRecommendationConfigCacheKey = "DSetDispatchRecConfig_{0}";
		private static string GroupDispatchScopeConfigCacheKey = "DSetGroupDispatchScope_{0}";
		private static string NewCallFieldPolicyCacheKey = "DSetNewCallFieldPolicy_{0}";
		private static string UnitStatusThresholdsCacheKey = "DSetUnitStatusThresholds_{0}";
		private static string MapStyleCacheKey = "DSetMapStyle_{0}";
		private static string MapStyleNightCacheKey = "DSetMapStyleNight_{0}";
		private static string CallNumberingConfigCacheKey = "DSetCallNumbering_{0}";
		private static string DocumentNumberingConfigCacheKey = "DSetDocumentNumbering_{0}";
		private static string MappingNavigationConfigCacheKey = "DSetMappingNavigation_{0}";
		private static string OfflineMapPacksConfigCacheKey = "DSetOfflineMapPacks_{0}";
		private static string CallMapLayersCacheKey = "DSetCallMapLayers_{0}";
		private static string DepartmentTerminologyCacheKey = "DSetTerminology_{0}";
		private static string DispatchResponseCodesCacheKey = "DSetDispatchResponseCodes_{0}";
		private static string DispatchRenotifyConfigCacheKey = "DSetDispatchRenotifyConfig_{0}";
		private static string ProtocolLibrarySettingsCacheKey = "DSetProtocolLibrarySettings_{0}";
		private static string MappingProviderOverridesCacheKey = "DSetMappingProviderOverrides_{0}";
		private static string DepartmentImportConfigCacheKey = "DSetDepartmentImport_{0}";
		private static TimeSpan LongCacheLength = TimeSpan.FromDays(14);
		// Security-relevant settings ride the standard department-data window instead, so a missed
		// invalidation cannot keep an old policy in force for two weeks.
		private static TimeSpan SecuritySettingCacheLength = TimeSpan.FromDays(1);
		// The roster policy decides who counts as on duty for dispatch. A cache fill that read the old row before an administrator's save can
		// land after the save's invalidation (RetrieveAsync has no generation check), so the cached copy is kept short: a lost race
		// corrects itself within a minute instead of standing for two weeks.
		private static TimeSpan ShiftRosterPolicyCacheLength = TimeSpan.FromMinutes(1);
		// Read on every authenticated page of the web application. Kept short for the same lost race, which here would leave
		// two-factor enrollment unenforced.
		private static TimeSpan Require2FAForAdminsCacheLength = TimeSpan.FromMinutes(1);
		private static TimeSpan ThatsNotLongThisIsLongCacheLength = TimeSpan.FromDays(365);
		private static TimeSpan TwoYearCacheLength = TimeSpan.FromDays(730);

		private readonly IDepartmentSettingsRepository _departmentSettingsRepository;
		private readonly IAddressService _addressService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly ICacheProvider _cacheProvider;
		private readonly Resgrid.Model.AdminAssist.IAdminAssistRepository _operatingProfileRepository;
		private readonly Lazy<IRecordsAuthorizationService> _operatingProfileAuthorization;
		private readonly IDepartmentPhoneNumbersRepository _departmentPhoneNumbers;

		public DepartmentSettingsService(IDepartmentSettingsRepository departmentSettingsRepository, IAddressService addressService,
			IGeoLocationProvider geoLocationProvider, ICacheProvider cacheProvider,
			Resgrid.Model.Repositories.Queries.IUnitOfWork moduleUnit = null, IFeatureFlagMutationObserver moduleObserver = null, Lazy<IFeatureToggleService> moduleFlags = null,
			Resgrid.Model.AdminAssist.IAdminAssistRepository operatingProfileRepository = null, Lazy<IRecordsAuthorizationService> operatingProfileAuthorization = null,
			IDepartmentPhoneNumbersRepository departmentPhoneNumbers = null)
		{
			_departmentSettingsRepository = departmentSettingsRepository;
			_addressService = addressService;
			_geoLocationProvider = geoLocationProvider;
			_cacheProvider = cacheProvider;
			_departmentPhoneNumbers = departmentPhoneNumbers;
			_moduleUnit = moduleUnit; _moduleObserver = moduleObserver; _moduleFlags = moduleFlags;
			_operatingProfileRepository = operatingProfileRepository; _operatingProfileAuthorization = operatingProfileAuthorization;
		}

		public async Task<DepartmentSetting> SaveOrUpdateSettingAsync(int departmentId, string setting, DepartmentSettingTypes type, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (type == DepartmentSettingTypes.ModuleSettings && _moduleObserver != null)
				return await MutateModuleAsync(departmentId, async () =>
				{
					var row = await _departmentSettingsRepository.GetDepartmentSettingByIdTypeAsync(departmentId, type)
						?? new DepartmentSetting { DepartmentId = departmentId, SettingType = (int)type };
					row.Setting = setting;
					return await _departmentSettingsRepository.SaveOrUpdateAsync(row, cancellationToken);
				}, cancellationToken);
			var savedSetting = await GetSettingByDepartmentIdType(departmentId, type);

			DepartmentSetting result;

			if (savedSetting == null)
			{
				DepartmentSetting newSetting = new DepartmentSetting();
				newSetting.DepartmentId = departmentId;
				newSetting.Setting = setting;
				newSetting.SettingType = (int)type;

				result = await _departmentSettingsRepository.SaveOrUpdateAsync(newSetting, cancellationToken);
			}
			else
			{
				savedSetting.Setting = setting;
				result = await _departmentSettingsRepository.SaveOrUpdateAsync(savedSetting, cancellationToken);
			}

			// Invalidate after the write commits, never before: dropping the key first lets a
			// concurrent reader miss, re-read the pre-write value from the database and store
			// it again, where it then survives for the full cache TTL. A throwing write skips
			// this and leaves the still-correct cached value in place. Mirrors DeleteSettingAsync.
			await InvalidateSettingCacheAsync(departmentId, type);

			return result;
		}

		public async Task<bool> DeleteSettingAsync(int departmentId, DepartmentSettingTypes type, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (type == DepartmentSettingTypes.ModuleSettings && _moduleObserver != null)
				return await MutateModuleAsync(departmentId, async () =>
				{
					var row = await _departmentSettingsRepository.GetDepartmentSettingByIdTypeAsync(departmentId, type);
					return row != null && await _departmentSettingsRepository.DeleteAsync(row, cancellationToken);
				}, cancellationToken);
			var savedSetting = await GetSettingByDepartmentIdType(departmentId, type);

			if (savedSetting != null)
			{
				var deleted = await _departmentSettingsRepository.DeleteAsync(savedSetting, cancellationToken);
				if (deleted)
					await InvalidateSettingCacheAsync(departmentId, type);

				return deleted;
			}

			return false;
		}

		public async Task<int?> GetBigBoardMapZoomLevelForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.BigBoardMapZoomLevel);

			if (settingValue != null)
				return int.Parse(settingValue.Setting);

			return null;
		}

		public async Task<int?> GetBigBoardRefreshTimeForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.BigBoardPageRefresh);

			if (settingValue != null)
				return int.Parse(settingValue.Setting);

			return null;
		}

		public async Task<Address> GetBigBoardCenterAddressDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.BigBoardMapCenterAddress);

			if (settingValue != null)
				return await _addressService.GetAddressByIdAsync(int.Parse(settingValue.Setting));

			return null;
		}

		public async Task<string> GetBigBoardCenterGpsCoordinatesDepartmentAsync(int departmentId)
		{
			string location;

			async Task<string> getLocation()
			{
				var center = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.BigBoardMapCenterGpsCoordinates);

				if (center != null)
				{
					var newLocation = String.Empty;
					var points = center.Setting.Split(char.Parse(","));

					try
					{
						if (points.Length == 2)
						{
							if (!String.IsNullOrWhiteSpace(points[0]))
							{
								if (Framework.LocationHelpers.IsDMSLocation(points[0]))
								{
									newLocation = Framework.LocationHelpers.ConvertDegreeAngleToDouble(points[0]).ToString() + ",";
								}
								else
								{
									newLocation = LocationHelpers.StripNonDecimalCharacters(points[0]) + ",";
								}
							}

							if (!String.IsNullOrWhiteSpace(points[1]))
							{
								if (Framework.LocationHelpers.IsDMSLocation(points[1]))
								{
									newLocation = newLocation + Framework.LocationHelpers.ConvertDegreeAngleToDouble(points[1]).ToString();
								}
								else
								{
									newLocation = newLocation + LocationHelpers.StripNonDecimalCharacters(points[1]);
								}
							}

						}
						else
						{
							newLocation = center.Setting;
						}
					}
					catch (Exception ex)
					{
						newLocation = "0,0";
					}

					return newLocation;
				}

				return null;
			}

			if (Config.SystemBehaviorConfig.CacheEnabled)
			{
				return await _cacheProvider.RetrieveAsync<string>(string.Format(BigBoardCenterGps, departmentId),
					getLocation, TwoYearCacheLength);
			}
			else
			{
				return await getLocation();
			}
		}

		public async Task<bool?> GetBigBoardHideUnavailableDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.BigBoardHideUnavailable);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return null;
		}

		public async Task<string> GetRssKeyForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.RssFeedKeyForActiveCalls);

			if (settingValue != null)
				return settingValue.Setting;

			return null;
		}

		public async Task<int?> GetDepartmentIdForRssKeyAsync(string key)
		{
			var department = await GetSettingBySettingTypeAsync(key, DepartmentSettingTypes.RssFeedKeyForActiveCalls);

			if (department != null)
				return department.DepartmentId;

			return null;
		}

		public async Task<string> GetStripeCustomerIdForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.StripeCustomerId);

			if (settingValue != null)
				return settingValue.Setting;

			return String.Empty;
		}

		public async Task<int?> GetDepartmentIdForStripeCustomerIdAsync(string stripeCustomerId, bool bypassCache = false)
		{
			DepartmentSetting key;

			async Task<DepartmentSetting> getSetting()
			{
				return await _departmentSettingsRepository.GetDepartmentSettingBySettingTypeAsync(stripeCustomerId, DepartmentSettingTypes.StripeCustomerId);
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				key = await _cacheProvider.RetrieveAsync<DepartmentSetting>(string.Format(StripeCustomerCacheKey, stripeCustomerId),
					getSetting, TwoYearCacheLength);
			}
			else
			{
				key = await getSetting();
			}

			if (key != null)
				return key.DepartmentId;

			return null;
		}

		public async Task<string> GetBrainTreeCustomerIdForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.BrainTreeCustomerId);

			if (settingValue != null)
				return settingValue.Setting;

			return null;
		}

		public async Task<int?> GetDepartmentIdForBrainTreeCustomerIdAsync(string stripeCustomerId)
		{
			var key = await _departmentSettingsRepository.GetDepartmentSettingBySettingTypeAsync(stripeCustomerId, DepartmentSettingTypes.BrainTreeCustomerId);

			if (key != null)
				return key.DepartmentId;

			return null;
		}

		public async Task<bool> IsTestingEnabledForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.TestEnabled);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<Coordinates> SaveMapCenterCoordinatesAsync(int departmentId, string latitude, string longitude, Address address,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			// Operator-supplied coordinates are authoritative. Someone who dropped a pin on the exact
			// spot they want their boards centred on must never have it moved by a geocoder.
			if (!String.IsNullOrWhiteSpace(latitude) && !String.IsNullOrWhiteSpace(longitude))
			{
				var sanitizedLatitude = StringHelpers.SanitizeCoordinatesString(latitude);
				var sanitizedLongitude = StringHelpers.SanitizeCoordinatesString(longitude);

				await SaveOrUpdateSettingAsync(departmentId, $"{sanitizedLatitude},{sanitizedLongitude}",
					DepartmentSettingTypes.BigBoardMapCenterGpsCoordinates, cancellationToken);

				if (double.TryParse(sanitizedLatitude, NumberStyles.Any, CultureInfo.InvariantCulture, out var storedLatitude) &&
					double.TryParse(sanitizedLongitude, NumberStyles.Any, CultureInfo.InvariantCulture, out var storedLongitude))
					return new Coordinates { Latitude = storedLatitude, Longitude = storedLongitude };

				return null;
			}

			// Only one of the two filled in is an operator mid-edit, not an instruction to geocode.
			// Leaving the stored value alone is the safe reading.
			if (!String.IsNullOrWhiteSpace(latitude) || !String.IsNullOrWhiteSpace(longitude))
				return null;

			if (address == null || String.IsNullOrWhiteSpace(address.Address1))
				return null;

			var geocoded = await GeocodeAddressAsync(address);

			if (geocoded == null)
				return null;

			await SaveOrUpdateSettingAsync(departmentId,
				$"{geocoded.Latitude.Value.ToString(CultureInfo.InvariantCulture)},{geocoded.Longitude.Value.ToString(CultureInfo.InvariantCulture)}",
				DepartmentSettingTypes.BigBoardMapCenterGpsCoordinates, cancellationToken);

			return geocoded;
		}

		/// <summary>
		/// Geocodes an address into coordinates, or null when the provider could not resolve it.
		/// Failures are not fatal anywhere this is used -- the caller falls back to its own default.
		/// </summary>
		private async Task<Coordinates> GeocodeAddressAsync(Address address)
		{
			try
			{
				var result = await _geoLocationProvider.GetLatLonFromAddress(
					$"{address.Address1} {address.City} {address.State} {address.PostalCode}");

				if (String.IsNullOrWhiteSpace(result))
					return null;

				var parts = result.Split(char.Parse(","));

				if (parts.Length != 2)
					return null;

				if (double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var latitude) &&
					double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var longitude))
					return new Coordinates { Latitude = latitude, Longitude = longitude };
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"{nameof(GeocodeAddressAsync)} failed resolving a department address.");
			}

			return null;
		}

		public async Task<Coordinates> GetMapCenterCoordinatesAsync(Department department)
		{
			if (department == null)
				return new Coordinates() { Latitude = 39.14086268299356, Longitude = -119.7583809782715 };

			var address = await GetBigBoardCenterAddressDepartmentAsync(department.DepartmentId);
			var gpsCoordinates = await GetBigBoardCenterGpsCoordinatesDepartmentAsync(department.DepartmentId);

			var coordinates = new Coordinates();

			if (!String.IsNullOrWhiteSpace(gpsCoordinates))
			{
				string[] gpscoords = gpsCoordinates.Split(char.Parse(","));

				if (gpscoords.Count() == 2)
				{
					double newLat;
					double newLon;
					if (double.TryParse(gpscoords[0], out newLat) && double.TryParse(gpscoords[1], out newLon))
					{
						coordinates.Latitude = newLat;
						coordinates.Longitude = newLon;
					}
				}
			}

			if (!coordinates.Latitude.HasValue && !coordinates.Longitude.HasValue && address != null)
			{
				string coords = await _geoLocationProvider.GetLatLonFromAddress(string.Format("{0} {1} {2} {3}", address.Address1,
																																address.City, address.State, address.PostalCode));

				if (!String.IsNullOrEmpty(coords))
				{
					double newLat;
					double newLon;
					var coordinatesArr = coords.Split(char.Parse(","));
					if (double.TryParse(coordinatesArr[0], out newLat) && double.TryParse(coordinatesArr[1], out newLon))
					{
						coordinates.Latitude = newLat;
						coordinates.Longitude = newLon;
					}
				}
			}

			if (!coordinates.Latitude.HasValue && !coordinates.Longitude.HasValue && department.Address != null)
			{
				string coords = await _geoLocationProvider.GetLatLonFromAddress(string.Format("{0} {1} {2} {3}", department.Address.Address1,
																																department.Address.City,
																																department.Address.State,
																																department.Address.PostalCode));

				if (!String.IsNullOrEmpty(coords))
				{
					double newLat;
					double newLon;
					var coordinatesArr = coords.Split(char.Parse(","));
					if (double.TryParse(coordinatesArr[0], out newLat) && double.TryParse(coordinatesArr[1], out newLon))
					{
						coordinates.Latitude = newLat;
						coordinates.Longitude = newLon;
					}
				}
			}

			if (!coordinates.Latitude.HasValue || !coordinates.Longitude.HasValue)
			{
				coordinates.Latitude = 39.14086268299356;
				coordinates.Longitude = -119.7583809782715;
			}

			return coordinates;
		}

		public async Task<bool> GetDisableAutoAvailableForDepartmentAsync(int departmentId, bool bypassCache = true)
		{
			async Task<string> getSetting()
			{
				var actualSetting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DisabledAutoAvailable);

				if (actualSetting != null)
					return actualSetting.Setting;
				else
					return "false";
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				var cachedValue = await _cacheProvider.RetrieveAsync<string>(string.Format(DisableAutoAvailableCacheKey, departmentId),
					getSetting, LongCacheLength);

				return bool.Parse(cachedValue);
			}

			return bool.Parse(await getSetting());
		}

		public async Task<bool> GetDisableAutoAvailableForDepartmentByUserIdAsync(string userId)
		{
			var settingValue = await GetSettingBySettingTypeAsync(userId, DepartmentSettingTypes.DisabledAutoAvailable);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<string> GetTextToCallNumberForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.TextToCallNumber);

			if (settingValue != null)
				return settingValue.Setting;

			return null;
		}

		public async Task<int?> GetTextToCallImportFormatForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.TextToCallImportFormat);

			if (settingValue != null)
				return int.Parse(settingValue.Setting);

			return null;
		}

		public async Task<string> GetTextToCallSourceNumbersForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.TextToCallSourceNumbers);

			if (settingValue != null)
				return settingValue.Setting;

			return null;
		}

		public async Task<int?> GetDepartmentIdByTextToCallNumberAsync(string phoneNumber)
		{
			var settingValue = await GetSettingBySettingTypeAsync(phoneNumber, DepartmentSettingTypes.TextToCallNumber);

			if (settingValue != null)
				return settingValue.DepartmentId;

			// The setting names one number; a department's other private inbound dispatch numbers (M0515) identify it just as well.
			var number = IntakeChannelAddresses.PhoneNumber(phoneNumber);
			if (number == null || _departmentPhoneNumbers == null)
				return null;

			return (await _departmentPhoneNumbers.GetByNumberAsync(number, new[] { (int)DepartmentPhoneNumberStatuses.Active }))?.FirstOrDefault()?.DepartmentId;
		}

		public async Task<bool> GetDepartmentIsTextCallImportEnabledAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.EnableTextToCall);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<bool> GetDepartmentIsTextCommandEnabledAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.EnableTextCommand);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<int?> GetDepartmentIdForDispatchEmailAsync(string emailAddress)
		{
			var settingValue = await GetSettingBySettingTypeAsync(emailAddress, DepartmentSettingTypes.InternalDispatchEmail);

			if (settingValue != null)
				return settingValue.DepartmentId;

			return null;
		}

		public async Task<string> GetDispatchEmailForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.InternalDispatchEmail);

			if (settingValue != null)
				return settingValue.Setting;

			return null;
		}

		public async Task<string> GetTtsLanguageForDepartmentAsync(int departmentId)
		{
			async Task<string> getSetting()
			{
				var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.TtsLanguage);

				if (settingValue != null && EspeakVoiceCatalog.TryNormalizeIdentifier(settingValue.Setting, out var normalizedSetting))
					return normalizedSetting;

				return GetDefaultTtsLanguage();
			}

			if (Config.SystemBehaviorConfig.CacheEnabled)
			{
				return await _cacheProvider.RetrieveAsync(string.Format(TtsLanguageCacheKey, departmentId),
					getSetting, LongCacheLength);
			}

			return await getSetting();
		}

		public async Task<DateTime> GetDepartmentUpdateTimestampAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UpdateTimestamp);

			if (settingValue != null)
				return DateTime.Parse(settingValue.Setting);

			return DateTime.MinValue;
		}

		public async Task<PersonnelSortOrders> GetDepartmentPersonnelSortOrderAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.PersonnelSortOrder);

			if (settingValue != null)
				return (PersonnelSortOrders)int.Parse(settingValue.Setting);

			return PersonnelSortOrders.Default;
		}

		public async Task<UnitSortOrders> GetDepartmentUnitsSortOrderAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitsSortOrder);

			if (settingValue != null)
				return (UnitSortOrders)int.Parse(settingValue.Setting);

			return UnitSortOrders.Default;
		}

		public async Task<CallSortOrders> GetDepartmentCallSortOrderAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.CallsSortOrder);

			if (settingValue != null)
				return (CallSortOrders)int.Parse(settingValue.Setting);

			return CallSortOrders.Default;
		}

		public async Task<List<DepartmentManagerInfo>> GetAllDepartmentManagerInfoAsync()
		{
			return await _departmentSettingsRepository.GetAllDepartmentManagerInfoAsync();
		}

		public async Task<DepartmentManagerInfo> GetDepartmentManagerInfoByEmailAsync(string emailAddress)
		{
			return await _departmentSettingsRepository.GetDepartmentManagerInfoByEmailAsync(emailAddress);
		}

		public async Task<List<PersonnelListStatusOrder>> GetDepartmentPersonnelListStatusSortOrderAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.PersonnelListStatusSortOrder);

			if (settingValue != null)
			{
				var setting = ObjectSerialization.Deserialize<PersonnelListStatusOrderSetting>(settingValue.Setting);

				if (setting != null)
					return setting.Orders;
			}
			return null;
		}

		public async Task<DepartmentSetting> SetDepartmentPersonnelListStatusSortOrderAsync(int departmentId, List<PersonnelListStatusOrder> orders, CancellationToken cancellationToken = default(CancellationToken))
		{
			var setting = new PersonnelListStatusOrderSetting();
			setting.Orders = orders;

			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(setting),
				DepartmentSettingTypes.PersonnelListStatusSortOrder, cancellationToken);
		}

		#region Shift Group Dispatch Settings
		public async Task<bool> GetDispatchShiftInsteadOfGroupAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DispatchShiftInsteadOfGroup);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<bool> GetAutoSetStatusForShiftDispatchPersonnelAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.AutoSetStatusForShiftDispatchPersonnel);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<int> GetShiftCallDispatchPersonnelStatusToSetAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ShiftCallDispatchPersonnelStatusToSet);

			if (settingValue != null)
				return int.Parse(settingValue.Setting);

			return -1;
		}

		public async Task<int> GetShiftCallReleasePersonnelStatusToSetAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ShiftCallReleasePersonnelStatusToSet);

			if (settingValue != null)
				return int.Parse(settingValue.Setting);

			return -1;
		}

		public async Task<bool> GetAllowSignupsForMultipleShiftGroupsAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.AllowSignupsForMultipleShiftGroups);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<bool> GetAllowShiftOverSignupAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.AllowShiftOverSignup);

			return settingValue != null && bool.TryParse(settingValue.Setting, out var allow) && allow;
		}

		public async Task<ShiftTradeApproverSettings> GetShiftTradeApproverSettingsAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ShiftTradeApprovers);

			if (settingValue != null && !String.IsNullOrWhiteSpace(settingValue.Setting))
			{
				try
				{
					var setting = ObjectSerialization.Deserialize<ShiftTradeApproverSettings>(settingValue.Setting);

					if (setting != null)
					{
						setting.RoleIds = setting.RoleIds ?? new List<int>();
						return setting;
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"DepartmentId:{departmentId}");
				}
			}

			return ShiftTradeApproverSettings.Default();
		}

		public async Task<DepartmentSetting> SaveShiftTradeApproverSettingsAsync(int departmentId, ShiftTradeApproverSettings settings, CancellationToken cancellationToken = default(CancellationToken))
		{
			var value = settings ?? ShiftTradeApproverSettings.Default();
			value.RoleIds = (value.RoleIds ?? new List<int>()).Where(x => x > 0).Distinct().ToList();

			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(value), DepartmentSettingTypes.ShiftTradeApprovers, cancellationToken);
		}
		#endregion Shift Group Dispatch Settings

		#region Department Mapping Settings
		public async Task<int> GetMappingPersonnelLocationTTLAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingPersonnelLocationTTL);

			if (settingValue != null)
				return int.Parse(settingValue.Setting);

			return 0;
		}

		public async Task<int> GetMappingUnitLocationTTLAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingUnitLocationTTL);

			if (settingValue != null)
				return int.Parse(settingValue.Setting);

			return 0;
		}

		public async Task<bool> GetMappingPersonnelAllowStatusWithNoLocationToOverwriteAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingPersonnelAllowStatusWithNoLocationToOverwrite);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<bool> GetMappingUnitAllowStatusWithNoLocationToOverwriteAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingUnitAllowStatusWithNoLocationToOverwrite);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<bool> GetMappingUseMapboxOverrideAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingUseMapboxOverride);

			if (settingValue != null && bool.TryParse(settingValue.Setting, out bool enabled))
				return enabled;

			return false;
		}

		public async Task<string> GetMappingMapboxStyleUrlAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingMapboxStyleUrl);

			return settingValue?.Setting;
		}

		public async Task<string> GetMappingMapboxAccessTokenAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingMapboxAccessToken);

			return settingValue?.Setting;
		}

		public async Task<MapStyleTypes> GetMappingMapStyleAsync(int departmentId, bool bypassCache = false)
		{
			return await GetMapStyleSettingAsync(departmentId, DepartmentSettingTypes.MappingMapStyle, MapStyleCacheKey, bypassCache);
		}

		public async Task<MapStyleTypes> GetMappingMapStyleNightAsync(int departmentId, bool bypassCache = false)
		{
			return await GetMapStyleSettingAsync(departmentId, DepartmentSettingTypes.MappingMapStyleNight, MapStyleNightCacheKey, bypassCache);
		}

		public async Task SaveMappingMapStylesAsync(int departmentId, MapStyleTypes dayStyle, MapStyleTypes nightStyle, CancellationToken cancellationToken = default(CancellationToken))
		{
			await SaveMapStyleSettingAsync(departmentId, DepartmentSettingTypes.MappingMapStyle, dayStyle, cancellationToken);
			await SaveMapStyleSettingAsync(departmentId, DepartmentSettingTypes.MappingMapStyleNight, nightStyle, cancellationToken);
		}

		private async Task<MapStyleTypes> GetMapStyleSettingAsync(int departmentId, DepartmentSettingTypes type, string cacheKeyFormat, bool bypassCache)
		{
			if (departmentId <= 0)
				return MapStyleTypes.Automatic;

			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, type);
				return s?.Setting ?? ((int)MapStyleTypes.Automatic).ToString();
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(cacheKeyFormat, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			return MapStylePresets.Parse(value);
		}

		private async Task SaveMapStyleSettingAsync(int departmentId, DepartmentSettingTypes type, MapStyleTypes style, CancellationToken cancellationToken)
		{
			var normalized = MapStylePresets.Normalize(style);

			if (normalized == MapStyleTypes.Automatic)
				await DeleteSettingAsync(departmentId, type, cancellationToken);
			else
				await SaveOrUpdateSettingAsync(departmentId, ((int)normalized).ToString(), type, cancellationToken);
		}

		public async Task<ResolvedMapConfig> GetMapConfigForDepartmentAsync(int departmentId, string key = null)
		{
			if (departmentId > 0 && await GetMappingUseMapboxOverrideAsync(departmentId))
			{
				var styleUrl = await GetMappingMapboxStyleUrlAsync(departmentId);
				var accessToken = await GetMappingMapboxAccessTokenAsync(departmentId);

				if (MappingConfig.TryCreateMapboxConfig(styleUrl, accessToken, true, out var mapConfig))
					return mapConfig;
			}

			// Automatic leaves the surface on the system default, so a department that never touches the
			// setting keeps exactly the tiles (and the tile bill) it had before.
			var dayStyle = await GetMappingMapStyleAsync(departmentId);

			if (dayStyle != MapStyleTypes.Automatic &&
				MappingConfig.TryCreateSystemMapboxConfig(key, MapStylePresets.GetStyleUrl(dayStyle), out var departmentStyleConfig))
				return departmentStyleConfig;

			return MappingConfig.GetMapConfig(key);
		}

		public async Task<ResolvedAppMapConfig> GetAppMapConfigForDepartmentAsync(int departmentId, string key)
		{
			var result = new ResolvedAppMapConfig
			{
				DayStyleUrl = MapStylePresets.GetStyleUrl(MapStyleTypes.Automatic),
				NightStyleUrl = MapStylePresets.GetStyleUrl(MapStylePresets.ResolveNightStyle(MapStyleTypes.Automatic, MapStyleTypes.Automatic))
			};

			// Tokens go to signed-in department members only; an anonymous caller keeps the app's built-in token.
			if (departmentId <= 0)
				return result;

			if (await GetMappingUseMapboxOverrideAsync(departmentId))
			{
				var overrideToken = (await GetMappingMapboxAccessTokenAsync(departmentId))?.Trim();
				var overrideStyleUrl = MappingConfig.GetNormalizedMapboxStyleUrl(await GetMappingMapboxStyleUrlAsync(departmentId));

				// Both halves or neither: a custom style only loads with its owner's token, and a department
				// token on its own would just move the tile bill without changing the map.
				if (MappingConfig.IsPublicMapboxAccessToken(overrideToken) && !string.IsNullOrWhiteSpace(overrideStyleUrl))
				{
					result.AccessToken = overrideToken;
					result.DayStyleUrl = overrideStyleUrl;
					result.NightStyleUrl = overrideStyleUrl;
					result.IsDepartmentOverride = true;

					return result;
				}
			}

			var dayStyle = await GetMappingMapStyleAsync(departmentId);
			var nightStyle = await GetMappingMapStyleNightAsync(departmentId);

			result.AccessToken = MappingConfig.GetAppMapboxPublicAccessToken(key);
			result.DayStyleUrl = MapStylePresets.GetStyleUrl(MapStylePresets.ResolveDayStyle(dayStyle));
			result.NightStyleUrl = MapStylePresets.GetStyleUrl(MapStylePresets.ResolveNightStyle(dayStyle, nightStyle));

			return result;
		}
		#endregion Department Mapping Settings

		private async Task<DepartmentSetting> GetSettingByDepartmentIdType(int departmentId, DepartmentSettingTypes settingType)
		{
			return await _departmentSettingsRepository.GetDepartmentSettingByIdTypeAsync(departmentId, settingType);
		}

		private async Task<DepartmentSetting> GetSettingBySettingTypeAsync(string setting, DepartmentSettingTypes settingType)
		{
			return await _departmentSettingsRepository.GetDepartmentSettingBySettingTypeAsync(setting, settingType);
		}

		public async Task<DepartmentSuppressStaffingInfo> GetDepartmentStaffingSuppressInfoAsync(int departmentId, bool bypassCache = false)
		{
			async Task<DepartmentSuppressStaffingInfo> getSetting()
			{
				var actualSetting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.StaffingSuppressStaffingLevels);

				if (actualSetting != null)
				{
					var setting = ObjectSerialization.Deserialize<DepartmentSuppressStaffingInfo>(actualSetting.Setting);

					if (setting != null)
						return setting;
					else
						return new DepartmentSuppressStaffingInfo();
				}

				return new DepartmentSuppressStaffingInfo();
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				var cachedValue = await _cacheProvider.RetrieveAsync<DepartmentSuppressStaffingInfo>(string.Format(StaffingSupressInfo, departmentId),
					getSetting, ThatsNotLongThisIsLongCacheLength);

				return cachedValue;
			}

			return await getSetting();
		}

		public async Task<DepartmentModuleSettings> GetDepartmentModuleSettingsAsync(int departmentId, bool bypassCache = false)
		{
			async Task<DepartmentModuleSettings> getSetting()
			{
				var actualSetting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ModuleSettings);

				if (actualSetting != null)
				{
					var setting = ObjectSerialization.Deserialize<DepartmentModuleSettings>(actualSetting.Setting);

					if (setting != null)
						return setting;
					else
						return new DepartmentModuleSettings();
				}

				return new DepartmentModuleSettings();
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				var cachedValue = await _cacheProvider.RetrieveAsync<DepartmentModuleSettings>(string.Format(ModuleSettingsCacheKey, departmentId),
					getSetting, ThatsNotLongThisIsLongCacheLength);

				return cachedValue;
			}

			return await getSetting();
		}

		public async Task<bool> GetUnitDispatchAlsoDispatchToAssignedPersonnelAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitDispatchAlsoDispatchToAssignedPersonnel);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<bool> GetUnitDispatchAlsoDispatchToGroupAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitDispatchAlsoDispatchToGroup);

			if (settingValue != null)
				return bool.Parse(settingValue.Setting);

			return false;
		}

		public async Task<int> GetUnitCallDispatchStatusToSetAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitCallDispatchStatusToSet);

			if (settingValue != null && int.TryParse(settingValue.Setting, out var stateToSet) &&
				Enum.IsDefined(typeof(UnitStateTypes), stateToSet))
				return stateToSet;

			return -1;
		}

		public async Task<int> GetUnitCallReleaseStatusToSetAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitCallReleaseStatusToSet);

			if (settingValue != null && int.TryParse(settingValue.Setting, out var stateToSet) &&
				Enum.IsDefined(typeof(UnitStateTypes), stateToSet))
				return stateToSet;

			return -1;
		}

		public async Task<StatusTarget> GetUnitCallDispatchStatusTargetAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitCallDispatchStatusToSet);

			return StatusTarget.FromStoredValue(settingValue?.Setting);
		}

		public async Task<StatusTarget> GetUnitCallReleaseStatusTargetAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitCallReleaseStatusToSet);

			return StatusTarget.FromStoredValue(settingValue?.Setting);
		}

		public async Task<List<UnitTypeCallStatusOverride>> GetUnitCallStatusOverridesByUnitTypeAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitCallStatusOverridesByUnitType);

			if (settingValue != null && !String.IsNullOrWhiteSpace(settingValue.Setting))
			{
				var setting = ObjectSerialization.Deserialize<UnitTypeCallStatusOverrideSetting>(settingValue.Setting);

				if (setting?.Overrides != null)
					return setting.Overrides
						.Where(x => x != null && x.UnitTypeId > 0)
						.GroupBy(x => x.UnitTypeId)
						.Select(x => x.Last())
						.ToList();
			}

			return new List<UnitTypeCallStatusOverride>();
		}

		public async Task<DepartmentSetting> SetUnitCallStatusOverridesByUnitTypeAsync(int departmentId,
			List<UnitTypeCallStatusOverride> overrides, CancellationToken cancellationToken = default(CancellationToken))
		{
			var setting = new UnitTypeCallStatusOverrideSetting
			{
				Overrides = overrides?
					.Where(x => x != null && x.UnitTypeId > 0)
					.GroupBy(x => x.UnitTypeId)
					.Select(x => x.Last())
					.ToList() ?? new List<UnitTypeCallStatusOverride>()
			};

			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(setting),
				DepartmentSettingTypes.UnitCallStatusOverridesByUnitType, cancellationToken);
		}

		public async Task<DispatchRecommendationModes> GetDispatchRecommendationModeAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DispatchRecommendationMode);
				return s?.Setting ?? ((int)DispatchRecommendationModes.Off).ToString();
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(DispatchRecommendationModeCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (int.TryParse(value, out var mode) && Enum.IsDefined(typeof(DispatchRecommendationModes), mode))
				return (DispatchRecommendationModes)mode;

			return DispatchRecommendationModes.Off;
		}

		public async Task<DepartmentSetting> SetDispatchRecommendationModeAsync(int departmentId, DispatchRecommendationModes mode, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await SaveOrUpdateSettingAsync(departmentId, ((int)mode).ToString(), DepartmentSettingTypes.DispatchRecommendationMode, cancellationToken);
		}

		public async Task<bool> GetDispatchRecommendationAutoDispatchAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DispatchRecommendationAutoDispatch);
				return s?.Setting ?? "false";
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(DispatchRecommendationAutoDispatchCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			return bool.TryParse(value, out var enabled) && enabled;
		}

		public async Task<DepartmentSetting> SetDispatchRecommendationAutoDispatchAsync(int departmentId, bool enabled, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await SaveOrUpdateSettingAsync(departmentId, enabled.ToString(), DepartmentSettingTypes.DispatchRecommendationAutoDispatch, cancellationToken);
		}

		public async Task<UnitStatusThresholds> GetUnitStatusThresholdsAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.UnitStatusThresholds);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(UnitStatusThresholdsCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var thresholds = ObjectSerialization.Deserialize<UnitStatusThresholds>(value);

					if (thresholds != null)
						return thresholds.Normalize();
				}
				catch (Exception)
				{
					// A corrupt blob falls back to "no highlighting", which is the pre-feature behaviour
					// and can never make the board misleading.
				}
			}

			return new UnitStatusThresholds();
		}

		public async Task<UnitStatusThresholds> SaveUnitStatusThresholdsAsync(int departmentId, UnitStatusThresholds thresholds,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var normalized = (thresholds ?? new UnitStatusThresholds()).Normalize();

			if (normalized.IsEmpty)
				await DeleteSettingAsync(departmentId, DepartmentSettingTypes.UnitStatusThresholds, cancellationToken);
			else
				await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(normalized),
					DepartmentSettingTypes.UnitStatusThresholds, cancellationToken);

			return normalized;
		}

		public async Task<NewCallFieldPolicy> GetNewCallFieldPolicyAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.NewCallFieldPolicy);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(NewCallFieldPolicyCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var policy = ObjectSerialization.Deserialize<NewCallFieldPolicy>(value);

					if (policy != null)
						return policy.Normalize();
				}
				catch (Exception)
				{
					// A corrupt blob must never stop a department creating calls; fall back to stock
					// behaviour (everything visible, nothing required).
				}
			}

			return new NewCallFieldPolicy();
		}

		public async Task<NewCallFieldPolicy> SaveNewCallFieldPolicyAsync(int departmentId, NewCallFieldPolicy policy,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var normalized = (policy ?? new NewCallFieldPolicy()).Normalize();

			// Nothing worth storing means stock behaviour; drop the setting rather than persisting an
			// empty blob that later readers have to interpret.
			if (normalized.IsEmpty)
				await DeleteSettingAsync(departmentId, DepartmentSettingTypes.NewCallFieldPolicy, cancellationToken);
			else
				await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(normalized),
					DepartmentSettingTypes.NewCallFieldPolicy, cancellationToken);

			return normalized;
		}

		public async Task<CallNumberingConfig> GetCallNumberingConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.CallNumberingConfig);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache && _moduleUnit?.Transaction == null)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(CallNumberingConfigCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<CallNumberingConfig>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// A corrupt blob must never stop a department creating calls; the legacy numbers carry on.
				}
			}

			return new CallNumberingConfig();
		}

		public async Task<DepartmentSetting> SetCallNumberingConfigAsync(int departmentId, CallNumberingConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			// SaveOrUpdateSettingAsync invalidates the cached value (see the CallNumberingConfig case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config ?? new CallNumberingConfig()),
				DepartmentSettingTypes.CallNumberingConfig, cancellationToken);
		}

		public async Task<OfflineMapPacksConfig> GetOfflineMapPacksConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.OfflineMapPacksConfig);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(OfflineMapPacksConfigCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<OfflineMapPacksConfig>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// A corrupt blob falls back to the defaults and the fallback response area.
				}
			}

			return new OfflineMapPacksConfig();
		}

		public async Task<DepartmentSetting> SetOfflineMapPacksConfigAsync(int departmentId, OfflineMapPacksConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config ?? new OfflineMapPacksConfig()),
				DepartmentSettingTypes.OfflineMapPacksConfig, cancellationToken);
		}

		public async Task<CallMapLayersConfig> GetCallMapLayersAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.CallMapLayers);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(CallMapLayersCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<CallMapLayersConfig>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// A corrupt blob shows the layers as on the other maps; calls can still be entered.
				}
			}

			return new CallMapLayersConfig();
		}

		public async Task SaveCallMapLayersAsync(int departmentId, CallMapLayersConfig config, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (config == null || config.IsEmpty)
				await DeleteSettingAsync(departmentId, DepartmentSettingTypes.CallMapLayers, cancellationToken);
			else
				await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config), DepartmentSettingTypes.CallMapLayers, cancellationToken);
		}

		public async Task<MappingNavigationConfig> GetMappingNavigationConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingNavigationConfig);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(MappingNavigationConfigCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<MappingNavigationConfig>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// A corrupt blob falls back to the defaults; navigation and check-ins carry on.
				}
			}

			return new MappingNavigationConfig();
		}

		public async Task<MappingProviderOverrides> GetMappingProviderOverridesAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.MappingProviderOverrides);
				return setting?.Setting ?? string.Empty;
			}

			// Provider accounts carry credentials, so they ride the security-setting window: a cache fill racing a save, or a
			// missed invalidation, cannot keep a removed or replaced account in use for two weeks.
			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(MappingProviderOverridesCacheKey, departmentId), getSetting, SecuritySettingCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<MappingProviderOverrides>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// A corrupt blob falls back to the system providers; routing and maps carry on.
				}
			}

			return new MappingProviderOverrides();
		}

		public async Task<DepartmentSetting> SetMappingProviderOverridesAsync(int departmentId, MappingProviderOverrides config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			if (config == null || config.IsEmpty)
			{
				await DeleteSettingAsync(departmentId, DepartmentSettingTypes.MappingProviderOverrides, cancellationToken);
				return null;
			}

			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config),
				DepartmentSettingTypes.MappingProviderOverrides, cancellationToken);
		}

		public async Task<DepartmentSetting> SetMappingNavigationConfigAsync(int departmentId, MappingNavigationConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config ?? new MappingNavigationConfig()),
				DepartmentSettingTypes.MappingNavigationConfig, cancellationToken);
		}

		public async Task<DocumentNumberingConfig> GetDocumentNumberingConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DocumentNumberingConfig);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache && _moduleUnit?.Transaction == null)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(DocumentNumberingConfigCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<DocumentNumberingConfig>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// A corrupt blob must never stop a department creating work orders or invoices; the built-in numbers carry on.
				}
			}

			return new DocumentNumberingConfig();
		}

		public async Task<DepartmentSetting> SetDocumentNumberingConfigAsync(int departmentId, DocumentNumberingConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			// SaveOrUpdateSettingAsync invalidates the cached value (see the DocumentNumberingConfig case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config ?? new DocumentNumberingConfig()),
				DepartmentSettingTypes.DocumentNumberingConfig, cancellationToken);
		}

		public async Task<DepartmentTerminologyConfig> GetDepartmentTerminologyAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DepartmentTerminology);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(DepartmentTerminologyCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<DepartmentTerminologyConfig>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// Every page header and the navigation read this; a corrupt blob falls back to the shipped names.
				}
			}

			return new DepartmentTerminologyConfig();
		}

		public async Task<DepartmentSetting> SetDepartmentTerminologyAsync(int departmentId, DepartmentTerminologyConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			// SaveOrUpdateSettingAsync invalidates the cached value (see the DepartmentTerminology case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config ?? new DepartmentTerminologyConfig()),
				DepartmentSettingTypes.DepartmentTerminology, cancellationToken);
		}

		public async Task<DispatchResponseCodesConfig> GetDispatchResponseCodesAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DispatchResponseCodes);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(DispatchResponseCodesCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<DispatchResponseCodesConfig>(value);

					if (config != null)
					{
						config.Codes = config.Codes ?? new List<DispatchResponseCode>();
						return config;
					}
				}
				catch (Exception)
				{
					// Run card proposals read this on every recommendation; a corrupt blob means no codes, never a failed dispatch.
				}
			}

			return new DispatchResponseCodesConfig();
		}

		public async Task<ProtocolLibrarySettings> GetProtocolLibrarySettingsAsync(int departmentId, bool bypassCache = false)
		{
			if (departmentId <= 0)
				return new ProtocolLibrarySettings();

			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ProtocolLibrarySettings);
				return setting?.Setting ?? string.Empty;
			}

			try
			{
				string value;
				if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
					value = await _cacheProvider.RetrieveAsync<string>(string.Format(ProtocolLibrarySettingsCacheKey, departmentId), getSetting, LongCacheLength);
				else
					value = await getSetting();

				if (!String.IsNullOrWhiteSpace(value))
					return (ObjectSerialization.Deserialize<ProtocolLibrarySettings>(value) ?? new ProtocolLibrarySettings()).Normalize();
			}
			catch (Exception ex)
			{
				// A dispatch never fails over a settings read: the defaults (everything off) apply.
				Logging.LogException(ex, $"Protocol library settings for department {departmentId} could not be read.");
			}

			return new ProtocolLibrarySettings();
		}

		public async Task<DepartmentSetting> SetDispatchResponseCodesAsync(int departmentId, DispatchResponseCodesConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			// SaveOrUpdateSettingAsync invalidates the cached value (see the DispatchResponseCodes case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config ?? new DispatchResponseCodesConfig()),
				DepartmentSettingTypes.DispatchResponseCodes, cancellationToken);
		}

		public async Task<DispatchRenotifyConfig> GetDispatchRenotifyConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DispatchRenotifyConfig);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(DispatchRenotifyConfigCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<DispatchRenotifyConfig>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// Read on every call broadcast; a corrupt blob means re-notification is off, never a failed dispatch.
				}
			}

			return new DispatchRenotifyConfig();
		}

		public async Task<DepartmentSetting> SetDispatchRenotifyConfigAsync(int departmentId, DispatchRenotifyConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			// Whatever the caller sends, a locked option is stored at its default: the interval and retry count while the timing is
			// locked, push only while the channels are locked (DispatchConfig). SaveOrUpdateSettingAsync invalidates the cached value
			// (see the DispatchRenotifyConfig case in its cache switch).
			var allowed = (config ?? new DispatchRenotifyConfig()).ApplyLocks(Config.DispatchConfig.RenotifyTimingLocked, Config.DispatchConfig.RenotifyChannelsLocked);

			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(allowed),
				DepartmentSettingTypes.DispatchRenotifyConfig, cancellationToken);
		}

		public async Task<Model.Onboarding.DepartmentImportConfig> GetDepartmentImportConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DepartmentImportConfig);
				return setting?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(DepartmentImportConfigCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<Model.Onboarding.DepartmentImportConfig>(value);

					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// A corrupt blob falls back to the plan defaults (create-only, default retention, no second approver).
				}
			}

			return new Model.Onboarding.DepartmentImportConfig();
		}

		public async Task<DepartmentSetting> SetDepartmentImportConfigAsync(int departmentId, Model.Onboarding.DepartmentImportConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			// SaveOrUpdateSettingAsync invalidates the cached value (see the DepartmentImportConfig case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config ?? new Model.Onboarding.DepartmentImportConfig()),
				DepartmentSettingTypes.DepartmentImportConfig, cancellationToken);
		}

		public async Task<DispatchRecommendationConfig> GetDispatchRecommendationConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DispatchRecommendationConfig);
				return s?.Setting ?? string.Empty;
			}

			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(DispatchRecommendationConfigCacheKey, departmentId), getSetting, LongCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<DispatchRecommendationConfig>(value);

					if (config != null)
						return ClampDispatchRecommendationConfig(config);
				}
				catch (Exception)
				{
					// A corrupt setting blob falls back to defaults rather than breaking dispatch.
				}
			}

			return new DispatchRecommendationConfig();
		}

		/// <summary>
		/// Bounds the tuning values on the way out, the way retention days are bounded in
		/// GetHardwareTrackingLocationRetentionDaysAsync. Clamping on read rather than on
		/// save also covers values already stored and any writer other than the settings
		/// page. Zero keeps its "no limit" meaning for the age and radius knobs.
		/// </summary>
		private static DispatchRecommendationConfig ClampDispatchRecommendationConfig(DispatchRecommendationConfig config)
		{
			config.MaxLocationAgeSeconds = ClampToRange(config.MaxLocationAgeSeconds, DispatchRecommendationConfig.MaximumLocationAgeSeconds);
			config.PersonnelMaxLocationAgeSeconds = ClampToRange(config.PersonnelMaxLocationAgeSeconds, DispatchRecommendationConfig.MaximumLocationAgeSeconds);
			config.MaxRadiusMeters = ClampToRange(config.MaxRadiusMeters, DispatchRecommendationConfig.MaximumRadiusMeters);
			config.RestPeriodMinutes = ClampToRange(config.RestPeriodMinutes, DispatchRecommendationConfig.MaximumRestPeriodMinutes);
			config.InQuartersTurnoutSeconds = ClampToRange(config.InQuartersTurnoutSeconds, DispatchRecommendationConfig.MaximumTurnoutSeconds);
			config.MobileTurnoutSeconds = ClampToRange(config.MobileTurnoutSeconds, DispatchRecommendationConfig.MaximumTurnoutSeconds);
			config.PersonnelTurnoutSeconds = ClampToRange(config.PersonnelTurnoutSeconds, DispatchRecommendationConfig.MaximumTurnoutSeconds);
			config.WaitingCallMaxResponseSeconds = ClampToRange(config.WaitingCallMaxResponseSeconds, DispatchRecommendationConfig.MaximumWaitingCallResponseSeconds);

			config.EtaShortlistSize = config.EtaShortlistSize > 0
				? Math.Min(config.EtaShortlistSize, DispatchRecommendationConfig.MaximumEtaShortlistSize)
				: DispatchRecommendationConfig.DefaultEtaShortlistSize;

			if (config.UnitMinimumStaffingLevel < 0)
				config.UnitMinimumStaffingLevel = 0;

			if (!Enum.IsDefined(typeof(ClosestUnitRankingModes), config.ClosestUnitRanking))
				config.ClosestUnitRanking = ClosestUnitRankingModes.FastestResponse;

			return config;
		}

		private static int ClampToRange(int value, int maximum)
		{
			if (value <= 0)
				return 0;

			return Math.Min(value, maximum);
		}

		public async Task<DepartmentSetting> SetDispatchRecommendationConfigAsync(int departmentId, DispatchRecommendationConfig config, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (config == null)
				config = new DispatchRecommendationConfig();

			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config),
				DepartmentSettingTypes.DispatchRecommendationConfig, cancellationToken);
		}

		public async Task<GroupDispatchScopeConfig> GetGroupDispatchScopeConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.GroupDispatchScopeConfig);
				return s?.Setting ?? string.Empty;
			}

			// This setting decides who can see which calls, so it rides the shorter security window.
			string value;
			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				value = await _cacheProvider.RetrieveAsync<string>(string.Format(GroupDispatchScopeConfigCacheKey, departmentId), getSetting, SecuritySettingCacheLength);
			else
				value = await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<GroupDispatchScopeConfig>(value);

					if (config != null)
					{
						// ProtoBuf leaves an empty repeated field null.
						config.DepartmentWideRoleIds = config.DepartmentWideRoleIds ?? new List<int>();
						return config;
					}
				}
				catch (Exception)
				{
					// A corrupt blob falls back to the default (scoping off) -- today's department-wide view.
				}
			}

			return new GroupDispatchScopeConfig();
		}

		public async Task<DepartmentSetting> SetGroupDispatchScopeConfigAsync(int departmentId, GroupDispatchScopeConfig config, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (config == null)
				config = new GroupDispatchScopeConfig();

			config.DepartmentWideRoleIds = (config.DepartmentWideRoleIds ?? new List<int>()).Where(x => x > 0).Distinct().ToList();

			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(config),
				DepartmentSettingTypes.GroupDispatchScopeConfig, cancellationToken);
		}

		public async Task<bool> GetPersonnelOnUnitSetUnitStatusAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.PersonnelOnUnitSetUnitStatus);
				return s?.Setting ?? "false";
			}

			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
			{
				var cachedValue = await _cacheProvider.RetrieveAsync<string>(string.Format(PersonnelOnUnitSetUnitStatusCacheKey, departmentId), getSetting, LongCacheLength);
				return bool.Parse(cachedValue);
			}

			return bool.Parse(await getSetting());
		}

		public async Task<bool> GetStatusHoldToConfirmAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.StatusHoldToConfirm);
				return s?.Setting ?? "false";
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(StatusHoldToConfirmCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			// A blank cached entry (see the Redis blank-entity note) or a hand-edited row must read as the default.
			return bool.TryParse(value, out var enabled) && enabled;
		}

		public async Task<bool> GetCloseCallWhenUnitsClearAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.CloseCallWhenUnitsClear);
				return s?.Setting ?? "false";
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(CloseCallWhenUnitsClearCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			return bool.TryParse(value, out var enabled) && enabled;
		}

		public async Task<bool> GetTransportDestinationChecksAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.TransportDestinationChecks);
				return s?.Setting ?? "false";
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(TransportDestinationChecksCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			// A blank cached entry or a hand-edited row reads as the default.
			return bool.TryParse(value, out var enabled) && enabled;
		}

		public async Task<bool> GetPageExternalResourcesAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.PageExternalResources);
				return s?.Setting ?? "false";
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(PageExternalResourcesCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			// A blank cached entry or a hand-edited row reads as the default.
			return bool.TryParse(value, out var enabled) && enabled;
		}

		public async Task<DestinationSuggestionConfig> GetDestinationSuggestionConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.DestinationSuggestions);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(DestinationSuggestionsCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<DestinationSuggestionConfig>(value);
					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// Read on every call form and status list; a corrupt blob means suggestions are off, never a failed page.
				}
			}

			return new DestinationSuggestionConfig();
		}

		public async Task<DepartmentSetting> SetDestinationSuggestionConfigAsync(int departmentId, DestinationSuggestionConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = new DestinationSuggestionConfig
			{
				Mode = (int)(config ?? new DestinationSuggestionConfig()).GetMode(),
				PreferredWithinMinutes = (config ?? new DestinationSuggestionConfig()).GetPreferredWithinMinutes()
			};

			// SaveOrUpdateSettingAsync invalidates the cached value (see the DestinationSuggestions case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.DestinationSuggestions, cancellationToken);
		}

		public async Task<EmailCallUpdateConfig> GetEmailCallUpdateConfigAsync(int departmentId, int? formatType, bool bypassCache = false)
		{
			var stored = await GetStoredEmailCallUpdateConfigAsync(departmentId, bypassCache);
			if (stored != null)
				return stored;

			// No saved row: the formats that matched follow-up emails before this setting existed keep that behaviour (plan D1).
			return (formatType.HasValue ? EmailCallUpdatePresets.ForFormat(formatType.Value) : null) ?? new EmailCallUpdateConfig();
		}

		public async Task<EmailCallUpdateConfig> GetStoredEmailCallUpdateConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.EmailCallUpdates);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(EmailCallUpdatesCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			if (String.IsNullOrWhiteSpace(value))
				return null;

			try
			{
				return ObjectSerialization.Deserialize<EmailCallUpdateConfig>(value)?.Normalized();
			}
			catch (Exception ex)
			{
				// Read on every inbound dispatch email; a corrupt blob means CAD updates are off, never a lost dispatch.
				Logging.LogException(ex, $"Unreadable CAD email update setting for department {departmentId}");
				return new EmailCallUpdateConfig();
			}
		}

		public async Task<DepartmentSetting> SetEmailCallUpdateConfigAsync(int departmentId, EmailCallUpdateConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = (config ?? new EmailCallUpdateConfig()).Normalized();
			stored.IsBuiltInPreset = false;

			// SaveOrUpdateSettingAsync invalidates the cached value (see the EmailCallUpdates case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.EmailCallUpdates, cancellationToken);
		}

		public async Task<EmailLabeledFieldsConfig> GetEmailLabeledFieldsConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.EmailLabeledFields);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(EmailLabeledFieldsCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<EmailLabeledFieldsConfig>(value);
					if (config != null)
						return config;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Unreadable labeled email fields setting for department {departmentId}");
				}
			}

			return new EmailLabeledFieldsConfig();
		}

		public async Task<DepartmentSetting> SetEmailLabeledFieldsConfigAsync(int departmentId, EmailLabeledFieldsConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = (config ?? new EmailLabeledFieldsConfig()).Normalized();
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.EmailLabeledFields, cancellationToken);
		}

		public async Task<EmailCallUnitDispatchConfig> GetEmailCallUnitDispatchConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.EmailCallUnitDispatch);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(EmailCallUnitDispatchCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<EmailCallUnitDispatchConfig>(value);
					if (config != null)
						return config.Normalized();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Unreadable email call unit dispatch setting for department {departmentId}");
				}
			}

			return new EmailCallUnitDispatchConfig();
		}

		public async Task<DepartmentSetting> SetEmailCallUnitDispatchConfigAsync(int departmentId, EmailCallUnitDispatchConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = (config ?? new EmailCallUnitDispatchConfig()).Normalized();

			// SaveOrUpdateSettingAsync invalidates the cached value (the EmailCallUnitDispatch case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.EmailCallUnitDispatch, cancellationToken);
		}

		public async Task<ShiftStaffingAutomationConfig> GetShiftStaffingAutomationConfigAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ShiftStaffingAutomation);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(ShiftStaffingAutomationCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			return ReadShiftStaffingAutomationConfig(departmentId, value);
		}

		public async Task<(ShiftStaffingAutomationConfig Config, string Revision)> GetShiftStaffingAutomationConfigWithRevisionAsync(int departmentId)
		{
			var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ShiftStaffingAutomation);
			return (ReadShiftStaffingAutomationConfig(departmentId, setting?.Setting), ShiftStaffingAutomationConfig.RevisionOf(setting?.Setting));
		}

		public async Task<DepartmentSetting> SetShiftStaffingAutomationConfigAsync(int departmentId, ShiftStaffingAutomationConfig config,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = (config ?? new ShiftStaffingAutomationConfig()).Normalized();

			// SaveOrUpdateSettingAsync invalidates the cached value (the ShiftStaffingAutomation case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.ShiftStaffingAutomation, cancellationToken);
		}

		public async Task<ShiftStaffingAutomationConfig> UpdateShiftStaffingAutomationConfigAsync(int departmentId,
			Func<ShiftStaffingAutomationConfig, string, ShiftStaffingAutomationConfig> change, CancellationToken cancellationToken = default(CancellationToken))
		{
			ShiftStaffingAutomationConfig result = null;
			var written = false;

			await _departmentSettingsRepository.UpdateSettingLockedAsync(departmentId, DepartmentSettingTypes.ShiftStaffingAutomation, stored =>
			{
				var current = ReadShiftStaffingAutomationConfig(departmentId, stored);
				var next = change?.Invoke(current, ShiftStaffingAutomationConfig.RevisionOf(stored));
				if (next == null)
				{
					result = current;
					return null;
				}

				result = next.Normalized();
				written = true;
				return ObjectSerialization.Serialize(result);
			}, cancellationToken);

			// After the write commits, never before (see SaveOrUpdateSettingAsync).
			if (written)
				await InvalidateSettingCacheAsync(departmentId, DepartmentSettingTypes.ShiftStaffingAutomation);

			return result;
		}

		public async Task<Resgrid.Model.Roster.ShiftRosterPolicy> GetShiftRosterPolicyAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ShiftRosterPolicy);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(ShiftRosterPolicyCacheKey, departmentId), getSetting, ShiftRosterPolicyCacheLength)
				: await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var policy = ObjectSerialization.Deserialize<Resgrid.Model.Roster.ShiftRosterPolicy>(value);
					if (policy != null)
						return policy.Normalized();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Unreadable shift roster policy for department {departmentId}");
				}
			}

			return new Resgrid.Model.Roster.ShiftRosterPolicy();
		}

		public async Task<DepartmentSetting> SetShiftRosterPolicyAsync(int departmentId, Resgrid.Model.Roster.ShiftRosterPolicy policy,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = (policy ?? new Resgrid.Model.Roster.ShiftRosterPolicy()).Normalized();

			// SaveOrUpdateSettingAsync invalidates the cached value (the ShiftRosterPolicy case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.ShiftRosterPolicy, cancellationToken);
		}

		public async Task<VacancyDeliveryPolicy> GetVacancyDeliveryPolicyAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.VacancyDeliveryPolicy);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(VacancyDeliveryPolicyCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var policy = ObjectSerialization.Deserialize<VacancyDeliveryPolicy>(value);
					if (policy != null)
						return policy.Normalized();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Unreadable vacancy delivery policy for department {departmentId}");
				}
			}

			return new VacancyDeliveryPolicy().Normalized();
		}

		public async Task<DepartmentSetting> SetVacancyDeliveryPolicyAsync(int departmentId, VacancyDeliveryPolicy policy,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = (policy ?? new VacancyDeliveryPolicy()).Normalized();

			// SaveOrUpdateSettingAsync invalidates the cached value (the VacancyDeliveryPolicy case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.VacancyDeliveryPolicy, cancellationToken);
		}

		public async Task<Resgrid.Model.ShiftNotifications.ShiftNotificationPolicy> GetShiftNotificationPolicyAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ShiftNotificationPolicy);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(ShiftNotificationPolicyCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var policy = ObjectSerialization.Deserialize<Resgrid.Model.ShiftNotifications.ShiftNotificationPolicy>(value);
					if (policy != null)
						return policy.Normalized();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Unreadable shift notification policy for department {departmentId}");
				}
			}

			return new Resgrid.Model.ShiftNotifications.ShiftNotificationPolicy().Normalized();
		}

		public async Task<DepartmentSetting> SetShiftNotificationPolicyAsync(int departmentId, Resgrid.Model.ShiftNotifications.ShiftNotificationPolicy policy,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = (policy ?? new Resgrid.Model.ShiftNotifications.ShiftNotificationPolicy()).Normalized();

			// SaveOrUpdateSettingAsync invalidates the cached value (the ShiftNotificationPolicy case in its cache switch).
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.ShiftNotificationPolicy, cancellationToken);
		}

		private static ShiftStaffingAutomationConfig ReadShiftStaffingAutomationConfig(int departmentId, string value)
		{
			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<ShiftStaffingAutomationConfig>(value);
					if (config != null)
						return config.Normalized();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Unreadable shift staffing automation setting for department {departmentId}");
				}
			}

			return new ShiftStaffingAutomationConfig();
		}

		public async Task<TrainingRecordSettings> GetTrainingRecordSettingsAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.TrainingRecordSettings);
				return setting?.Setting ?? string.Empty;
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync<string>(string.Format(TrainingRecordSettingsCacheKey, departmentId), getSetting, LongCacheLength)
				: await getSetting();

			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var settings = ObjectSerialization.Deserialize<TrainingRecordSettings>(value);
					if (settings != null)
						return settings.Normalized();
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Unreadable training record settings for department {departmentId}");
				}
			}

			return new TrainingRecordSettings();
		}

		public async Task<DepartmentSetting> SetTrainingRecordSettingsAsync(int departmentId, TrainingRecordSettings settings,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			var stored = (settings ?? new TrainingRecordSettings()).Normalized();
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(stored), DepartmentSettingTypes.TrainingRecordSettings, cancellationToken);
		}

		public async Task<DepartmentSetting> SetDepartmentModuleSettingsAsync(int departmentId, DepartmentModuleSettings settings, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await SaveOrUpdateSettingAsync(departmentId, ObjectSerialization.Serialize(settings),
				DepartmentSettingTypes.ModuleSettings, cancellationToken);
		}

		public async Task<int> GetRequire2FAForAdminsAsync(int departmentId)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.Require2FAForAdmins);
				return s?.Setting ?? "0";
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled
				? await _cacheProvider.RetrieveAsync<string>(string.Format(Require2FAForAdminsCacheKey, departmentId), getSetting, Require2FAForAdminsCacheLength)
				: await getSetting();

			if (int.TryParse(value, out var scope))
				return scope;

			return 0; // Disabled by default
		}

		public async Task<string> GetPaddleCustomerIdForDepartmentAsync(int departmentId)
		{
			var settingValue = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.PaddleCustomerId);

			if (settingValue != null)
				return settingValue.Setting;

			return String.Empty;
		}

		public async Task<int?> GetDepartmentIdForPaddleCustomerIdAsync(string paddleCustomerId, bool bypassCache = false)
		{
			DepartmentSetting key;

			async Task<DepartmentSetting> getSetting()
			{
				return await _departmentSettingsRepository.GetDepartmentSettingBySettingTypeAsync(paddleCustomerId, DepartmentSettingTypes.PaddleCustomerId);
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				key = await _cacheProvider.RetrieveAsync<DepartmentSetting>(string.Format(PaddleCustomerCacheKey, paddleCustomerId),
					getSetting, TwoYearCacheLength);
			}
			else
			{
				key = await getSetting();
			}

			if (key != null)
				return key.DepartmentId;

			return null;
		}

		public async Task<bool> GetCheckInTimersAutoEnableForNewCallsAsync(int departmentId)
		{
			var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.CheckInTimersAutoEnableForNewCalls);

			if (s != null && bool.TryParse(s.Setting, out bool result))
				return result;

			return false;
		}

		public async Task<DepartmentSetting> GetSettingByTypeAsync(int departmentId, DepartmentSettingTypes type)
		{
			return await GetSettingByDepartmentIdType(departmentId, type);
		}

		public async Task<bool> GetRequirePasswordResetViaEmailAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(
					departmentId, DepartmentSettingTypes.RequirePasswordResetViaEmail);
				return setting?.Setting ?? "false";
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync(
					string.Format(RequirePasswordResetViaEmailCacheKey, departmentId),
					getSetting,
					SecuritySettingCacheLength)
				: await getSetting();

			return bool.TryParse(value, out var enabled) && enabled;
		}

		public async Task<bool> GetForceChatbotSecurityPinAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, DepartmentSettingTypes.ForceChatbotSecurityPin);
				return s?.Setting ?? "false";
			}

			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
			{
				var cachedValue = await _cacheProvider.RetrieveAsync<string>(string.Format(ForceChatbotSecurityPinCacheKey, departmentId), getSetting, LongCacheLength);
				return bool.Parse(cachedValue);
			}

			return bool.Parse(await getSetting());
		}

		public async Task<int> GetHardwareTrackingStaleAfterSecondsAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(
					departmentId,
					DepartmentSettingTypes.HardwareTrackingStaleAfterSeconds);
				return setting?.Setting ?? "180";
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync(
					string.Format(HardwareTrackingStaleAfterSecondsCacheKey, departmentId),
					getSetting,
					LongCacheLength)
				: await getSetting();

			return int.TryParse(value, out var seconds) ? Math.Max(1, seconds) : 180;
		}

		public async Task<bool> GetHardwareTrackingMobileFallbackEnabledAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(
					departmentId,
					DepartmentSettingTypes.HardwareTrackingMobileFallbackEnabled);
				return setting?.Setting ?? "true";
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync(
					string.Format(HardwareTrackingMobileFallbackCacheKey, departmentId),
					getSetting,
					LongCacheLength)
				: await getSetting();

			return !bool.TryParse(value, out var enabled) || enabled;
		}

		public async Task<int> GetHardwareTrackingLocationRetentionDaysAsync(int departmentId, bool bypassCache = false)
		{
			async Task<string> getSetting()
			{
				var setting = await GetSettingByDepartmentIdType(
					departmentId,
					DepartmentSettingTypes.HardwareTrackingLocationRetentionDays);
				return setting?.Setting ?? UnitTrackingConfig.DefaultLocationRetentionDays.ToString();
			}

			var value = Config.SystemBehaviorConfig.CacheEnabled && !bypassCache
				? await _cacheProvider.RetrieveAsync(
					string.Format(HardwareTrackingRetentionDaysCacheKey, departmentId),
					getSetting,
					LongCacheLength)
				: await getSetting();

			var retentionDays = int.TryParse(value, out var parsed)
				? parsed
				: UnitTrackingConfig.DefaultLocationRetentionDays;

			return Math.Min(
				UnitTrackingConfig.MaximumLocationRetentionDays,
				Math.Max(UnitTrackingConfig.MinimumLocationRetentionDays, retentionDays));
		}

		private async Task InvalidateSettingCacheAsync(int departmentId, DepartmentSettingTypes type)
		{
			string cacheKey = null;

			switch (type)
			{
				case DepartmentSettingTypes.BigBoardMapCenterGpsCoordinates:
					cacheKey = string.Format(BigBoardCenterGps, departmentId);
					break;
				case DepartmentSettingTypes.DisabledAutoAvailable:
					cacheKey = string.Format(DisableAutoAvailableCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.StaffingSuppressStaffingLevels:
					cacheKey = string.Format(StaffingSupressInfo, departmentId);
					break;
				case DepartmentSettingTypes.ModuleSettings:
					cacheKey = string.Format(ModuleSettingsCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.TtsLanguage:
					cacheKey = string.Format(TtsLanguageCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.PersonnelOnUnitSetUnitStatus:
					cacheKey = string.Format(PersonnelOnUnitSetUnitStatusCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.StatusHoldToConfirm:
					cacheKey = string.Format(StatusHoldToConfirmCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.CloseCallWhenUnitsClear:
					cacheKey = string.Format(CloseCallWhenUnitsClearCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.TransportDestinationChecks:
					cacheKey = string.Format(TransportDestinationChecksCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.PageExternalResources:
					cacheKey = string.Format(PageExternalResourcesCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DestinationSuggestions:
					cacheKey = string.Format(DestinationSuggestionsCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.EmailCallUpdates:
					cacheKey = string.Format(EmailCallUpdatesCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.EmailLabeledFields:
					cacheKey = string.Format(EmailLabeledFieldsCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.EmailCallUnitDispatch:
					cacheKey = string.Format(EmailCallUnitDispatchCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.ShiftStaffingAutomation:
					cacheKey = string.Format(ShiftStaffingAutomationCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.ShiftRosterPolicy:
					cacheKey = string.Format(ShiftRosterPolicyCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.VacancyDeliveryPolicy:
					cacheKey = string.Format(VacancyDeliveryPolicyCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.ShiftNotificationPolicy:
					cacheKey = string.Format(ShiftNotificationPolicyCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.TrainingRecordSettings:
					cacheKey = string.Format(TrainingRecordSettingsCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.RequirePasswordResetViaEmail:
					cacheKey = string.Format(RequirePasswordResetViaEmailCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.Require2FAForAdmins:
					cacheKey = string.Format(Require2FAForAdminsCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.ForceChatbotSecurityPin:
					cacheKey = string.Format(ForceChatbotSecurityPinCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.HardwareTrackingStaleAfterSeconds:
					cacheKey = string.Format(HardwareTrackingStaleAfterSecondsCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.HardwareTrackingMobileFallbackEnabled:
					cacheKey = string.Format(HardwareTrackingMobileFallbackCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.HardwareTrackingLocationRetentionDays:
					cacheKey = string.Format(HardwareTrackingRetentionDaysCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DispatchRecommendationMode:
					cacheKey = string.Format(DispatchRecommendationModeCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DispatchRecommendationAutoDispatch:
					cacheKey = string.Format(DispatchRecommendationAutoDispatchCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DispatchRecommendationConfig:
					cacheKey = string.Format(DispatchRecommendationConfigCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.GroupDispatchScopeConfig:
					cacheKey = string.Format(GroupDispatchScopeConfigCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.NewCallFieldPolicy:
					cacheKey = string.Format(NewCallFieldPolicyCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.UnitStatusThresholds:
					cacheKey = string.Format(UnitStatusThresholdsCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.MappingMapStyle:
					cacheKey = string.Format(MapStyleCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.MappingMapStyleNight:
					cacheKey = string.Format(MapStyleNightCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.CallNumberingConfig:
					cacheKey = string.Format(CallNumberingConfigCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DocumentNumberingConfig:
					cacheKey = string.Format(DocumentNumberingConfigCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.MappingNavigationConfig:
					cacheKey = string.Format(MappingNavigationConfigCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.MappingProviderOverrides:
					cacheKey = string.Format(MappingProviderOverridesCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.OfflineMapPacksConfig:
					cacheKey = string.Format(OfflineMapPacksConfigCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.CallMapLayers:
					cacheKey = string.Format(CallMapLayersCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DepartmentTerminology:
					cacheKey = string.Format(DepartmentTerminologyCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DispatchResponseCodes:
					cacheKey = string.Format(DispatchResponseCodesCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.ProtocolLibrarySettings:
					cacheKey = string.Format(ProtocolLibrarySettingsCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DispatchRenotifyConfig:
					cacheKey = string.Format(DispatchRenotifyConfigCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.DepartmentImportConfig:
					cacheKey = string.Format(DepartmentImportConfigCacheKey, departmentId);
					break;
				case DepartmentSettingTypes.RecordsDefaultLifecyclePreset:
				case DepartmentSettingTypes.RecordsReviewDueHours:
				case DepartmentSettingTypes.RecordsNumberingConfig:
				case DepartmentSettingTypes.RecordsSearchConfig:
				case DepartmentSettingTypes.RecordsRetentionPolicy:
				case DepartmentSettingTypes.RecordsGroupVisibilityMode:
				case DepartmentSettingTypes.RecordsGroupScopeConfig:
				case DepartmentSettingTypes.RecordsDisclosureConfig:
				case DepartmentSettingTypes.RecordsNerisWorkflowsEnabled:
					cacheKey = string.Format(RecordsSettingCacheKey, (int)type, departmentId);
					break;
			}

			if (string.IsNullOrWhiteSpace(cacheKey))
				return;

			if ((type is DepartmentSettingTypes.CallNumberingConfig or DepartmentSettingTypes.DocumentNumberingConfig or DepartmentSettingTypes.RecordsNumberingConfig)
				&& _moduleUnit != null && await _moduleUnit.TryDeferUntilCommitAsync(() => _cacheProvider.Remove(cacheKey)))
				return;

			await _cacheProvider.RemoveAsync(cacheKey);
		}

		private static string GetDefaultTtsLanguage()
		{
			if (EspeakVoiceCatalog.TryNormalizeIdentifier(TtsConfig.DefaultVoice, out var normalizedVoice))
				return normalizedVoice;

			if (!string.IsNullOrWhiteSpace(TtsConfig.DefaultVoice))
				return TtsConfig.DefaultVoice.Trim();

			return EspeakVoiceCatalog.DefaultIdentifier;
		}

		#region Records (RMS) department settings 70-77 - RMS plan section 4.9

		private const string RecordsSettingCacheKey = "DSetRecords_{0}_{1}";
		public const int DefaultRecordsReviewDueHours = 72;

		private async Task<string> GetRecordsSettingStringAsync(int departmentId, DepartmentSettingTypes type, bool bypassCache)
		{
			async Task<string> getSetting()
			{
				var s = await GetSettingByDepartmentIdType(departmentId, type);
				return s?.Setting ?? string.Empty;
			}

			if (Config.SystemBehaviorConfig.CacheEnabled && !bypassCache)
				return await _cacheProvider.RetrieveAsync<string>(string.Format(RecordsSettingCacheKey, (int)type, departmentId), getSetting, LongCacheLength);

			return await getSetting();
		}

		private async Task<T> GetRecordsSettingObjectAsync<T>(int departmentId, DepartmentSettingTypes type, bool bypassCache) where T : class, new()
		{
			var value = await GetRecordsSettingStringAsync(departmentId, type, bypassCache);
			if (!String.IsNullOrWhiteSpace(value))
			{
				try
				{
					var config = ObjectSerialization.Deserialize<T>(value);
					if (config != null)
						return config;
				}
				catch (Exception)
				{
					// A corrupt setting blob falls back to defaults rather than breaking Records.
				}
			}

			return new T();
		}

		private async Task<DepartmentSetting> SetRecordsSettingAsync(int departmentId, DepartmentSettingTypes type, string value, CancellationToken cancellationToken)
		{
			var result = await SaveOrUpdateSettingAsync(departmentId, value, type, cancellationToken);
			_cacheProvider.Remove(string.Format(RecordsSettingCacheKey, (int)type, departmentId));
			return result;
		}

		public async Task<RmsLifecyclePreset> GetRecordsDefaultLifecyclePresetAsync(int departmentId, bool bypassCache = false)
		{
			var value = await GetRecordsSettingStringAsync(departmentId, DepartmentSettingTypes.RecordsDefaultLifecyclePreset, bypassCache);
			return int.TryParse(value, out var preset) && Enum.IsDefined(typeof(RmsLifecyclePreset), preset) ? (RmsLifecyclePreset)preset : RmsLifecyclePreset.QuickEntry;
		}

		public Task<DepartmentSetting> SetRecordsDefaultLifecyclePresetAsync(int departmentId, RmsLifecyclePreset preset, CancellationToken cancellationToken = default(CancellationToken))
		{
			return SetRecordsSettingAsync(departmentId, DepartmentSettingTypes.RecordsDefaultLifecyclePreset, ((int)preset).ToString(), cancellationToken);
		}

		public async Task<int> GetRecordsReviewDueHoursAsync(int departmentId, bool bypassCache = false)
		{
			var value = await GetRecordsSettingStringAsync(departmentId, DepartmentSettingTypes.RecordsReviewDueHours, bypassCache);
			return int.TryParse(value, out var hours) && hours > 0 ? Math.Min(hours, 24 * 365) : DefaultRecordsReviewDueHours;
		}

		public Task<DepartmentSetting> SetRecordsReviewDueHoursAsync(int departmentId, int hours, CancellationToken cancellationToken = default(CancellationToken))
		{
			return SetRecordsSettingAsync(departmentId, DepartmentSettingTypes.RecordsReviewDueHours, Math.Max(1, hours).ToString(), cancellationToken);
		}

		public Task<RecordsNumberingConfig> GetRecordsNumberingConfigAsync(int departmentId, bool bypassCache = false)
		{
			return GetRecordsSettingObjectAsync<RecordsNumberingConfig>(departmentId, DepartmentSettingTypes.RecordsNumberingConfig, bypassCache);
		}

		public Task<DepartmentSetting> SetRecordsNumberingConfigAsync(int departmentId, RecordsNumberingConfig config, CancellationToken cancellationToken = default(CancellationToken))
		{
			return SetRecordsSettingAsync(departmentId, DepartmentSettingTypes.RecordsNumberingConfig, ObjectSerialization.Serialize(config ?? new RecordsNumberingConfig()), cancellationToken);
		}

		public Task<RecordsSearchConfig> GetRecordsSearchConfigAsync(int departmentId, bool bypassCache = false)
		{
			return GetRecordsSettingObjectAsync<RecordsSearchConfig>(departmentId, DepartmentSettingTypes.RecordsSearchConfig, bypassCache);
		}

		public Task<DepartmentSetting> SetRecordsSearchConfigAsync(int departmentId, RecordsSearchConfig config, CancellationToken cancellationToken = default(CancellationToken))
		{
			return SetRecordsSettingAsync(departmentId, DepartmentSettingTypes.RecordsSearchConfig, ObjectSerialization.Serialize(config ?? new RecordsSearchConfig()), cancellationToken);
		}

		public async Task<RecordsRetentionPolicy> GetRecordsRetentionPolicyAsync(int departmentId, bool bypassCache = false)
		{
			var value = await GetRecordsSettingStringAsync(departmentId, DepartmentSettingTypes.RecordsRetentionPolicy, bypassCache);
			if (string.IsNullOrWhiteSpace(value)) return new RecordsRetentionPolicy();
			return ObjectSerialization.Deserialize<RecordsRetentionPolicy>(value) ?? throw new InvalidOperationException("The retention policy cannot be read. Automatic purge is suspended.");
		}

		public async Task<DepartmentSetting> SetRecordsRetentionPolicyAsync(int departmentId, RecordsRetentionPolicy policy, CancellationToken cancellationToken = default(CancellationToken))
		{
			var result = await _departmentSettingsRepository.SaveRecordsRetentionPolicyAsync(departmentId, policy ?? new RecordsRetentionPolicy(), cancellationToken);
			_cacheProvider.Remove(string.Format(RecordsSettingCacheKey, (int)DepartmentSettingTypes.RecordsRetentionPolicy, departmentId));
			return result;
		}

		public async Task<RecordsGroupVisibilityMode> GetRecordsGroupVisibilityModeAsync(int departmentId, bool bypassCache = false)
		{
			var value = await GetRecordsSettingStringAsync(departmentId, DepartmentSettingTypes.RecordsGroupVisibilityMode, bypassCache);
			return int.TryParse(value, out var mode) && mode == (int)RecordsGroupVisibilityMode.GroupScoped ? RecordsGroupVisibilityMode.GroupScoped : RecordsGroupVisibilityMode.DepartmentWide;
		}

		public Task<DepartmentSetting> SetRecordsGroupVisibilityModeAsync(int departmentId, RecordsGroupVisibilityMode mode, CancellationToken cancellationToken = default(CancellationToken))
		{
			return SetRecordsSettingAsync(departmentId, DepartmentSettingTypes.RecordsGroupVisibilityMode, ((int)mode).ToString(), cancellationToken);
		}

		public Task<RecordsDisclosureConfig> GetRecordsDisclosureConfigAsync(int departmentId, bool bypassCache = false)
		{
			return GetRecordsSettingObjectAsync<RecordsDisclosureConfig>(departmentId, DepartmentSettingTypes.RecordsDisclosureConfig, bypassCache);
		}

		public Task<DepartmentSetting> SetRecordsDisclosureConfigAsync(int departmentId, RecordsDisclosureConfig config, CancellationToken cancellationToken = default(CancellationToken))
		{
			return SetRecordsSettingAsync(departmentId, DepartmentSettingTypes.RecordsDisclosureConfig, ObjectSerialization.Serialize(config ?? new RecordsDisclosureConfig()), cancellationToken);
		}

		public async Task<bool> GetRecordsNerisWorkflowsEnabledAsync(int departmentId, bool bypassCache = false)
		{
			// Only an explicit "false" turns NERIS off, so departments that never saved the setting keep today's behavior.
			var value = await GetRecordsSettingStringAsync(departmentId, DepartmentSettingTypes.RecordsNerisWorkflowsEnabled, bypassCache);
			return !(bool.TryParse(value, out var enabled) && !enabled);
		}

		public Task<DepartmentSetting> SetRecordsNerisWorkflowsEnabledAsync(int departmentId, bool enabled, CancellationToken cancellationToken = default(CancellationToken))
		{
			return SetRecordsSettingAsync(departmentId, DepartmentSettingTypes.RecordsNerisWorkflowsEnabled, enabled.ToString(), cancellationToken);
		}

		#endregion Records (RMS) department settings
	}
}
