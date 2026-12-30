using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Dedicated department phone numbers (M0323, PlanAddonTypes.DedicatedNumber). Implemented by workstream D; intake (C) reads
	/// <see cref="GetByNumberAsync"/> to route inbound SMS and voice.
	/// </summary>
	public interface IDepartmentPhoneNumbersService
	{
		/// <summary>
		/// The department's main number: its longest-held Active one, else null. A department may hold several (one per site, say); anything
		/// about a particular number reads it with <see cref="GetForDepartmentAsync"/> or <see cref="GetByNumberAsync"/>.
		/// </summary>
		Task<DepartmentPhoneNumber> GetActiveForDepartmentAsync(int departmentId);

		/// <summary>The department's number by id, of any status; null when the department has no such number.</summary>
		Task<DepartmentPhoneNumber> GetForDepartmentAsync(int departmentId, string departmentPhoneNumberId);

		/// <summary>
		/// Checks (and with <paramref name="repair"/> restores) the carrier-side voice fallback on every Active voice number of the
		/// department. Verified only when all of them are; otherwise the first number's problem.
		/// </summary>
		Task<Providers.PrivateVoiceFallbackStatus> VerifyPrivateVoiceFallbackAsync(int departmentId, bool repair, CancellationToken token);

		/// <summary>The department's numbers of any status, newest first.</summary>
		Task<List<DepartmentPhoneNumber>> GetAllForDepartmentAsync(int departmentId);

		/// <summary>The number (any department) that is Active or Lapsed with this E.164 value, else null.</summary>
		Task<DepartmentPhoneNumber> GetByNumberAsync(string phoneNumber);

		/// <summary>Numbers the carrier offers in the country (must be allowed for the department), optionally near an area code or containing digits.</summary>
		Task<List<AvailablePhoneNumber>> SearchAvailableAsync(int departmentId, string countryCode, string areaCode, string contains,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Plan §8 D13: numbers the carrier offers in an allowed country, by state / province, city, postal code, area code, digits or near
		/// the department's map center / address (US/CA filters are dropped elsewhere). Refuses with <see cref="DedicatedNumberException"/>
		/// (AddonRequired, CountryNotAllowed, InvalidNumber for bad input, DepartmentLocationUnknown, CarrierUnavailable).
		/// </summary>
		Task<List<AvailablePhoneNumber>> SearchAvailableAsync(int departmentId, DedicatedNumberSearch search, CancellationToken cancellationToken = default);

		/// <summary>
		/// Plan §8 D12: tells the department's active admins, right away, that a cancellation made in Resgrid will stop it paying for its
		/// dedicated number: when the add-on (or plan) ends, when texts and calls stop and when the number is released. Only when the
		/// department holds an Active or Lapsed number; an end within the hour is left to the lifecycle's "payment stopped" warning.
		/// True when at least one admin was reached. Never throws for a delivery failure.
		/// </summary>
		Task<bool> NotifyCancellationScheduledAsync(int departmentId, DedicatedNumberCancellations cancelled, DateTime? endsOnUtc,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Buys the number for the department (requires the add-on, and fewer numbers held than it pays for), points its SMS and voice
		/// webhooks at Resgrid, ensures the number's own SMS + Voice intake channels and, for the first number, mirrors it into
		/// TextToCallNumber.
		/// </summary>
		Task<DepartmentPhoneNumber> ProvisionAsync(int departmentId, string phoneNumber, DedicatedNumberActor actor, CancellationToken cancellationToken = default);

		/// <summary>
		/// Turns SMS / voice intake, and the recording of voice intake calls (M0332; the caller must accept it at the gate), on one of the
		/// department's Active numbers on or off.
		/// </summary>
		Task<DepartmentPhoneNumber> UpdateIntakeOptionsAsync(int departmentId, string departmentPhoneNumberId, bool smsIntakeEnabled, bool voiceIntakeEnabled,
			bool voiceRecordingEnabled, DedicatedNumberActor actor, CancellationToken cancellationToken = default);

		/// <summary>Marks the department's Active numbers Lapsed (add-on ended) with a release date; intake stops.</summary>
		Task MarkLapsedAsync(int departmentId, DateTime releaseAfterUtc, CancellationToken cancellationToken = default);

		/// <summary>Returns the number to the carrier and marks it Released (department deletion, cancellation after grace).</summary>
		Task<bool> ReleaseAsync(string departmentPhoneNumberId, DedicatedNumberActor actor, CancellationToken cancellationToken = default);

		/// <summary>
		/// Worker 80 (plan §8 D10/D12): for each department holding a number, records T0 when it is first seen to have stopped paying,
		/// warns its admins (stopped, then before release), lapses the number at T0 + LapseDelayHours, releases it at T0 + ReleaseGraceDays,
		/// and restores it when payment resumes before release. While the add-on pays for fewer numbers than the department has in service, the
		/// newest ones over the paid quantity go the same way. Unknown billing changes nothing. Returns numbers whose status changed.
		/// </summary>
		Task<int> ProcessLifecycleAsync(DateTime nowUtc, CancellationToken cancellationToken = default);

		/// <summary>
		/// Puts the department's Lapsed number back in service once the add-on pays for it again (before it was released): Active, release
		/// date cleared and intake channels re-enabled. Null when the number is not the department's Lapsed (or already Active) one.
		/// </summary>
		Task<DepartmentPhoneNumber> ReactivateAsync(int departmentId, string departmentPhoneNumberId, DedicatedNumberActor actor, CancellationToken cancellationToken = default);

		/// <summary>
		/// Department deletion: returns numbers read before the department's rows were purged to the carrier (best effort, logged).
		/// Only held numbers with a carrier id are released. Returns how many the carrier released.
		/// </summary>
		Task<int> ReleaseAtCarrierAsync(IReadOnlyCollection<DepartmentPhoneNumber> numbers, CancellationToken cancellationToken = default);
	}

	/// <summary>Who may buy / holds the Dedicated Number add-on (workstream D).</summary>
	public interface IDedicatedNumberAccessService
	{
		/// <summary>The department's access: billing relationship (active paid entity plan), offer, active add-on, provider, countries.</summary>
		Task<DedicatedNumberAccess> GetAccessAsync(int departmentId);

		/// <summary>True when the department holds an active Dedicated Number add-on period (uncached Billing API read).</summary>
		Task<bool> HasActiveAddonAsync(int departmentId);

		/// <summary>
		/// The add-on state for the number lifecycle: true active, false known inactive, null unknown (billing not configured, the catalog
		/// row missing or the Billing API unreachable). The lifecycle never lapses or releases a number on null.
		/// </summary>
		Task<bool?> GetActiveAddonStateAsync(int departmentId);

		/// <summary>
		/// Plan §8 D10, for the number lifecycle: the add-on state and, only while the add-on is active, whether the plan is an active paid
		/// entity plan. A plan that cannot be read is unknown, never "stopped".
		/// </summary>
		Task<DedicatedNumberPaymentState> GetPaymentStateAsync(int departmentId);
	}
}
