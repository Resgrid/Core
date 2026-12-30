using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models.Departments;
using Resgrid.Web.Areas.User.Models.Subscription;
using Resgrid.Web.Helpers;

namespace Resgrid.Web.Areas.User.Controllers
{
	/// <summary>
	/// Department → Dedicated Number (call-intake-and-ai-destinations-plan.md D1/D5): the department's own Twilio numbers, as many as its
	/// Dedicated Number add-on pays for, each with the text and phone intake channel it feeds. Department admins search and provision
	/// them, switch SMS / voice intake, release them, and bring a lapsed number back. The managing member buys the add-on here or on its
	/// billing page, changes how many numbers it pays for here, and cancels it there. Replaces the hidden legacy
	/// provisioning on Text Messaging Settings, which no longer buys numbers.
	/// </summary>
	[Area("User")]
	[Authorize]
	public class DedicatedNumberController : SecureBaseController
	{
		/// <summary>TempData keys of the page's outcome messages (DedicatedNumberBillingController.ChangeQuantity comes back here too).</summary>
		public const string MessageKey = "DedicatedNumberMessage";
		public const string ErrorKey = "DedicatedNumberError";

		private readonly IDepartmentPhoneNumbersService _numbers;
		private readonly IDedicatedNumberAccessService _access;
		private readonly IEnhancedAiAccessService _enhancedAi;
		private readonly Model.Services.IAuthorizationService _authorization;
		private readonly IDepartmentsService _departments;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Department.DedicatedNumber> _localizer;
		private readonly IDedicatedNumberBillingService _billing;
		private readonly IIntakeChannelsService _channels;

		public DedicatedNumberController(IDepartmentPhoneNumbersService numbers, IDedicatedNumberAccessService access, IEnhancedAiAccessService enhancedAi,
			Model.Services.IAuthorizationService authorization, IDepartmentsService departments,
			IStringLocalizer<Resgrid.Localization.Areas.User.Department.DedicatedNumber> localizer, IDedicatedNumberBillingService billing,
			IIntakeChannelsService channels)
		{
			_numbers = numbers;
			_access = access;
			_enhancedAi = enhancedAi;
			_authorization = authorization;
			_departments = departments;
			_localizer = localizer;
			_billing = billing;
			_channels = channels;
		}

		/// <summary>
		/// The page, and the number search (plan §8 D13) when a country is given: state / province, city, postal code, area code, digits or
		/// near the department's address. A held number whose department stopped paying shows its intake stop and release dates (D10/D12).
		/// A department that may buy the add-on buys it here too (the managing member only, through DedicatedNumberBilling/Checkout);
		/// the provider returns with <paramref name="result"/> and the page refreshes itself until the payment activates the add-on.
		/// </summary>
		[HttpGet]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Index(string country = null, string areaCode = null, string contains = null, string region = null, string city = null,
			string postalCode = null, bool near = false, int? distance = null, string result = null, int attempt = 0, CancellationToken cancellationToken = default)
		{
			var access = await _access.GetAccessAsync(DepartmentId);
			var checkout = await GetCheckoutAsync(access);
			var rows = await _numbers.GetAllForDepartmentAsync(DepartmentId);
			var held = rows.Where(n => n.IsHeld).OrderBy(n => n.Status == (int)DepartmentPhoneNumberStatuses.Active ? 0 : 1).ThenBy(n => n.CreatedOn).ToList();
			// A failed purchase shows until something newer happens; next to numbers that work it stops showing after a day.
			var failure = rows.OrderByDescending(n => n.CreatedOn).FirstOrDefault();
			if (failure?.Status != (int)DepartmentPhoneNumberStatuses.Failed || held.Count > 0 && failure.CreatedOn < DateTime.UtcNow.AddDays(-1))
				failure = null;

			var message = TempData[MessageKey] as string;
			var error = TempData[ErrorKey] as string;

			var searched = false;
			var results = Array.Empty<AvailablePhoneNumber>();
			if (!string.IsNullOrWhiteSpace(country) && access.HasActiveAddon && held.Count < access.PaidNumbers)
			{
				searched = true;
				try
				{
					results = (await _numbers.SearchAvailableAsync(DepartmentId, new DedicatedNumberSearch
					{
						CountryCode = country, AreaCode = areaCode, Contains = contains, Region = region, Locality = city, PostalCode = postalCode,
						NearDepartment = near, DistanceMiles = distance
					}, cancellationToken)).ToArray();
				}
				catch (DedicatedNumberException ex)
				{
					error = ErrorText(ex.Error);
				}
			}

			var voiceIntake = held.Any(n => n.Status == (int)DepartmentPhoneNumberStatuses.Active) && await _enhancedAi.CanUseAsync(DepartmentId, FeatureFlagKeys.AiVoiceIntake);

			// Dates on the page are the department's local dates.
			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);

			var channels = held.Count == 0 ? new List<IntakeChannel>() : await _channels.GetChannelsForDepartmentAsync(DepartmentId) ?? new List<IntakeChannel>();
			IntakeChannel ChannelOf(DepartmentPhoneNumber number, IntakeChannelTypes type) => channels.FirstOrDefault(c => c.ChannelType == (int)type && c.Address == number.PhoneNumber);

			return View(new DedicatedNumberView
			{
				Access = access,
				Department = department?.DepartmentId == DepartmentId ? department : null,
				Numbers = held.Select(n => new DedicatedNumberRow
				{
					Number = n,
					Schedule = DedicatedNumberReleaseSchedule.For(n),
					TextChannel = ChannelOf(n, IntakeChannelTypes.Sms),
					PhoneChannel = ChannelOf(n, IntakeChannelTypes.Voice)
				}).ToList(),
				LastFailure = failure,
				VoiceIntakeAvailable = voiceIntake,
				Searched = searched,
				Country = (country ?? access.AllowedCountries?.FirstOrDefault() ?? "").Trim().ToUpperInvariant(),
				AreaCode = areaCode,
				Contains = contains,
				Region = region,
				City = city,
				PostalCode = postalCode,
				Near = near,
				Distance = distance is > 0 ? Math.Min(distance.Value, DedicatedNumberSearch.MaxDistanceMiles) : DedicatedNumberSearch.DefaultDistanceMiles,
				Results = results,
				Message = message,
				Error = error,
				IsOwner = checkout.IsOwner,
				Billing = checkout.Billing,
				CheckoutResult = result is AddonBillingResults.Complete or AddonBillingResults.Cancelled ? result : null,
				CheckoutAttempt = Math.Clamp(attempt, 0, 100)
			});
		}

		/// <summary>
		/// Whether this member may buy the add-on (or more numbers) on the page, and the Billing API's offer and quantity. Only asked while
		/// the add-on is held or the department may buy it (an active paid entity plan, the add-on offered) and only for the managing
		/// member, who alone may; a billing failure leaves the page with a link to the add-on billing page instead.
		/// </summary>
		private async Task<(bool IsOwner, DedicatedNumberBillingStatus Billing)> GetCheckoutAsync(DedicatedNumberAccess access)
		{
			if (!access.HasActiveAddon && (!access.HasBillingRelationship || !access.IsOffered))
				return (false, null);

			var department = await _departments.GetDepartmentByIdAsync(DepartmentId, false);
			if (department?.DepartmentId != DepartmentId || department.ManagingUserId != UserId)
				return (false, null);

			try
			{
				return (true, await _billing.GetAsync(DepartmentId));
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Dedicated Number billing status failed for DepartmentId: {DepartmentId}");
				return (true, null);
			}
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Provision(string phoneNumber, CancellationToken cancellationToken)
		{
			if (!await _authorization.CanUserModifyDepartmentAsync(UserId, DepartmentId))
				return Unauthorized();

			return await RunAsync(async () =>
			{
				var number = await _numbers.ProvisionAsync(DepartmentId, phoneNumber, Actor(), cancellationToken);
				if (number.Status == (int)DepartmentPhoneNumberStatuses.Active)
					TempData[MessageKey] = string.Format(_localizer["Provisioned"].Value, number.PhoneNumber);
				else
					TempData[ErrorKey] = _localizer["ProvisionFailed"].Value;
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> UpdateIntake(string departmentPhoneNumberId, bool smsIntakeEnabled, bool voiceIntakeEnabled, bool voiceRecordingEnabled,
			CancellationToken cancellationToken)
		{
			if (!await _authorization.CanUserModifyDepartmentAsync(UserId, DepartmentId))
				return Unauthorized();

			return await RunAsync(async () =>
			{
				await _numbers.UpdateIntakeOptionsAsync(DepartmentId, departmentPhoneNumberId, smsIntakeEnabled, voiceIntakeEnabled, voiceRecordingEnabled, Actor(), cancellationToken);
				TempData[MessageKey] = _localizer["IntakeSaved"].Value;
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Release(string departmentPhoneNumberId, bool confirmRelease, CancellationToken cancellationToken)
		{
			if (!await _authorization.CanUserModifyDepartmentAsync(UserId, DepartmentId))
				return Unauthorized();

			if (!confirmRelease)
			{
				TempData[ErrorKey] = _localizer["ReleaseConfirmRequired"].Value;
				return RedirectToAction(nameof(Index));
			}

			// Only a number this department holds; another department's id is simply not found.
			var number = (await _numbers.GetAllForDepartmentAsync(DepartmentId))
				.FirstOrDefault(n => n.DepartmentPhoneNumberId == departmentPhoneNumberId && n.IsHeld && n.Status != (int)DepartmentPhoneNumberStatuses.Provisioning);
			if (number == null)
				return NotFound();

			return await RunAsync(async () =>
			{
				var released = await _numbers.ReleaseAsync(number.DepartmentPhoneNumberId, Actor(), cancellationToken);
				if (released)
					TempData[MessageKey] = _localizer["Released"].Value;
				else
					TempData[ErrorKey] = _localizer["ReleaseFailed"].Value;
			});
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Department_Update)]
		public async Task<IActionResult> Reactivate(string departmentPhoneNumberId, CancellationToken cancellationToken)
		{
			if (!await _authorization.CanUserModifyDepartmentAsync(UserId, DepartmentId))
				return Unauthorized();

			return await RunAsync(async () =>
			{
				var number = await _numbers.ReactivateAsync(DepartmentId, departmentPhoneNumberId, Actor(), cancellationToken);
				if (number == null)
					TempData[ErrorKey] = ErrorText(DedicatedNumberErrors.NoActiveNumber);
				else
					TempData[MessageKey] = _localizer["Reactivated"].Value;
			});
		}

		/// <summary>This request's member, for the audit log.</summary>
		private DedicatedNumberActor Actor() => new DedicatedNumberActor(UserId, IpAddressHelper.GetRequestIP(Request, true),
			$"{Request.Headers["User-Agent"]} {Request.Headers["Accept-Language"]}");

		/// <summary>Runs an action and lands back on the page with its outcome; a refusal is shown to the admin, never logged as a fault.</summary>
		private async Task<IActionResult> RunAsync(Func<Task> action)
		{
			try
			{
				await action();
			}
			catch (DedicatedNumberException ex)
			{
				TempData[ErrorKey] = ErrorText(ex.Error);
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Logging.LogException(ex, $"Dedicated number request failed for DepartmentId: {DepartmentId}");
				TempData[ErrorKey] = ErrorText(DedicatedNumberErrors.CarrierUnavailable);
			}

			return RedirectToAction(nameof(Index));
		}

		private string ErrorText(DedicatedNumberErrors error) => _localizer["Error." + error].Value;
	}
}
