using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Helpers;

namespace Resgrid.Web.Areas.User.Models.Departments
{
	/// <summary>One held number and the intake channels that listen on it (at most one for texts and one for calls).</summary>
	public sealed class DedicatedNumberRow
	{
		public DepartmentPhoneNumber Number { get; init; }

		/// <summary>When intake stops and the number is released, once it is no longer paid for (plan §8 D10); null while it is.</summary>
		public DedicatedNumberReleaseSchedule Schedule { get; init; }

		public IntakeChannel TextChannel { get; init; }

		public IntakeChannel PhoneChannel { get; init; }

		public DepartmentPhoneNumberStatuses Status => (DepartmentPhoneNumberStatuses)Number.Status;
	}

	/// <summary>Department → Dedicated Number: the add-on state, the department's numbers with their intake channels, and a carrier search.</summary>
	public sealed class DedicatedNumberView
	{
		/// <summary>Radius choices for a search near the department's address, in miles.</summary>
		public static readonly IReadOnlyList<int> DistanceOptions = new[] { 10, 25, 50, 100, 250 };

		public DedicatedNumberAccess Access { get; init; } = new DedicatedNumberAccess { AllowedCountries = Array.Empty<string>() };

		/// <summary>The department, for its time zone; null shows UTC dates.</summary>
		public Department Department { get; init; }

		/// <summary>Every number the department holds: in service first, then on hold or being bought; longest held first.</summary>
		public IReadOnlyList<DedicatedNumberRow> Numbers { get; init; } = Array.Empty<DedicatedNumberRow>();

		/// <summary>The latest failed purchase when nothing newer happened since (at most a day old while the department holds numbers).</summary>
		public DepartmentPhoneNumber LastFailure { get; init; }

		/// <summary>The Enhanced AI add-on and Ai.VoiceIntake are both on, so the voice intake switch has an effect.</summary>
		public bool VoiceIntakeAvailable { get; init; }

		public bool Searched { get; init; }

		public string Country { get; init; }

		public string AreaCode { get; init; }

		public string Contains { get; init; }

		/// <summary>State or province code (United States / Canada).</summary>
		public string Region { get; init; }

		public string City { get; init; }

		public string PostalCode { get; init; }

		/// <summary>Search near the department's map center or address.</summary>
		public bool Near { get; init; }

		/// <summary>Radius in miles for <see cref="Near"/>.</summary>
		public int Distance { get; init; } = DedicatedNumberSearch.DefaultDistanceMiles;

		public IReadOnlyList<AvailablePhoneNumber> Results { get; init; } = Array.Empty<AvailablePhoneNumber>();

		/// <summary>Localized outcome of the last action (success), or null.</summary>
		public string Message { get; init; }

		/// <summary>Localized refusal of the last action, or null.</summary>
		public string Error { get; init; }

		/// <summary>The member is the department's managing member, the only one who may buy the add-on or change its quantity.</summary>
		public bool IsOwner { get; init; }

		/// <summary>The Billing API's offer for the managing member (provider, price, whether checkout is open); null when not asked or unavailable.</summary>
		public DedicatedNumberBillingStatus Billing { get; init; }

		/// <summary>"complete" or "cancelled" when a checkout started on this page came back here; otherwise null.</summary>
		public string CheckoutResult { get; init; }

		/// <summary>How many times the page has refreshed itself waiting for the payment to activate the add-on.</summary>
		public int CheckoutAttempt { get; init; }

		/// <summary>A checkout came back paid but the provider's webhook has not activated the add-on yet.</summary>
		public bool AwaitingActivation => CheckoutResult == "complete" && !Access.HasActiveAddon;

		/// <summary>The managing member can start a checkout right here.</summary>
		public bool CanBuyHere => IsOwner && Billing != null && Billing.CheckoutAvailable && !Billing.Active && !Access.HasActiveAddon && !AwaitingActivation;

		/// <summary>The department holds fewer numbers than its add-on pays for, so it may search for one.</summary>
		public bool CanSearch => Access.HasActiveAddon && Numbers.Count < Access.PaidNumbers;

		/// <summary>The managing member can change how many numbers the add-on pays for.</summary>
		public bool CanChangeQuantity => IsOwner && Access.HasActiveAddon && Billing is { Active: true, CanChangeQuantity: true, MaximumQuantity: > 0 };

		/// <summary>The number of numbers sold can be chosen at checkout (an older Billing API sells one).</summary>
		public bool CanChooseQuantity => CanBuyHere && Billing.MaximumQuantity > 1;

		/// <summary>The add-on is still paid, so the stop came from the plan (it is no longer an active paid entity plan).</summary>
		public bool PlanStopped => Access.HasActiveAddon && !Access.HasBillingRelationship;

		/// <summary>The add-on and the plan are both paid, so a stopped number is one more than the add-on pays for.</summary>
		public bool OverQuantity => Access.HasActiveAddon && Access.HasBillingRelationship;

		/// <summary>The allowed countries that take the US/Canada filters (state / province, postal code, area code, near).</summary>
		public IReadOnlyList<string> NanpCountries => (Access.AllowedCountries ?? Array.Empty<string>()).Where(DedicatedNumberSearch.IsNanp).ToList();

		/// <summary>The configured days-before-release warning stages, largest first, with their flags.</summary>
		public IReadOnlyList<(DedicatedNumberReleaseWarnings Stage, int Days)> WarningStages =>
			DedicatedNumberReleaseSchedule.DayStages(DedicatedNumberAddonConfig.ReleaseWarningDays);

		/// <summary>A date in the department's time zone, in the viewer's language.</summary>
		public string LocalDate(DateTime utc) => (Department == null ? utc : utc.TimeConverter(Department)).ToString("D", CultureInfo.CurrentUICulture);

		/// <summary>A date and time in the department's time zone, in the viewer's language.</summary>
		public string LocalDateTime(DateTime utc) => (Department == null ? utc : utc.TimeConverter(Department)).ToString("f", CultureInfo.CurrentCulture);

		/// <summary>The country's name in the viewer's language, else the code.</summary>
		public static string CountryName(string code)
		{
			if (string.IsNullOrWhiteSpace(code))
				return "";
			try
			{
				return new RegionInfo(code).DisplayName;
			}
			catch (ArgumentException)
			{
				return code;
			}
		}
	}
}
