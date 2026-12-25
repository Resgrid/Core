using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// What <see cref="IDepartmentAbuseLimiter.AcquireFreePlanWorkflowRunsAsync"/> decided, so a refused event is recorded with the
	/// cap that refused it (WorkflowRunSkipReasons.RateLimit or DailyLimit) rather than one reason for both.
	/// </summary>
	public enum FreePlanWorkflowCapResult
	{
		/// <summary>Under both caps: the runs may be queued.</summary>
		Allowed = 0,

		/// <summary>Past the per-minute event cap (WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute).</summary>
		PerMinuteCap = 1,

		/// <summary>Past the daily run cap (WorkflowConfig.FreePlanDailyRunLimit).</summary>
		DailyCap = 2
	}

	/// <summary>
	/// Per-department caps (<see cref="Resgrid.Config.AbuseProtectionConfig"/>) on actions that make Resgrid send mail, texts or
	/// calls on a department's behalf. Each call counts its uses; it returns false once a window's cap is passed, and the caller
	/// then skips the send. A cache failure lets the use through.
	/// </summary>
	public interface IDepartmentAbuseLimiter
	{
		/// <summary>Counts one member broadcast (compose, chatbot send or poll, communication test run) and says whether it may be sent.</summary>
		Task<bool> TryAcquireMessageSendAsync(Department department, CancellationToken cancellationToken = default);

		/// <summary>
		/// Counts one emergency recall against its own daily cap and says whether it may start. Apart from the message caps, so ordinary
		/// message use never blocks a real emergency.
		/// </summary>
		Task<bool> TryAcquireEmergencyRecallAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Counts one address or what3words lookup asked for by a member or app (not an import) and says whether it may be made.</summary>
		Task<bool> TryAcquireInteractiveLookupAsync(int departmentId, bool isFreePlan, CancellationToken cancellationToken = default);

		/// <summary>Counts one static map image rendered for the department and says whether it may be rendered.</summary>
		Task<bool> TryAcquireStaticMapAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Counts one inbound email passed on to members (group message address, distribution list) and says whether it may be.</summary>
		Task<bool> TryAcquireInboundMessageAsync(Department department, CancellationToken cancellationToken = default);

		/// <summary>
		/// Counts <paramref name="recipients"/> emails to addresses the department typed (not its members' verified addresses)
		/// and says whether they may be sent. All or nothing: a refused batch sends none.
		/// </summary>
		Task<bool> TryAcquireExternalEmailAsync(Department department, int recipients = 1, CancellationToken cancellationToken = default);

		/// <summary>Counts <paramref name="recipients"/> texts or voice calls to numbers the department typed and says whether they may be sent.</summary>
		Task<bool> TryAcquireExternalTextAsync(Department department, int recipients = 1, CancellationToken cancellationToken = default);

		/// <summary>
		/// Counts one verification code sent for a member of the department to <paramref name="destination"/> (an email address or
		/// phone number, compared case-insensitively) and says whether it may be sent.
		/// </summary>
		Task<bool> TryAcquireVerificationSendAsync(Department department, string destination, CancellationToken cancellationToken = default);

		/// <summary>
		/// Counts one learner portal account email (address confirmation, password reset, sign-in reminder), which anyone can ask for from
		/// the public portal, against the department and the address, and says whether it may be sent.
		/// </summary>
		Task<bool> TryAcquireLearnerAccountEmailAsync(Department department, string destination, CancellationToken cancellationToken = default);

		/// <summary>Counts one automatic intake acknowledgement and says whether it may be sent.</summary>
		Task<bool> TryAcquireIntakeAcknowledgementAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>Counts one account email change made in the department and says whether it may be made.</summary>
		Task<bool> TryAcquireEmailChangeAsync(int departmentId, CancellationToken cancellationToken = default);

		/// <summary>
		/// Counts one workflow trigger event of a free-plan department, starting <paramref name="runs"/> workflow runs, across every
		/// process (the per-minute event cap and the daily run cap of WorkflowConfig), and says whether the runs may be queued and,
		/// when not, which cap refused them (the per-minute one when both do).
		/// </summary>
		Task<FreePlanWorkflowCapResult> AcquireFreePlanWorkflowRunsAsync(int departmentId, int runs, CancellationToken cancellationToken = default);

		/// <summary>
		/// Takes up to <paramref name="requested"/> address lookups from the department's daily geocoding budget (AbuseProtectionConfig,
		/// smaller on the free plan) and returns how many it may make now: all of them, some (the rest of the budget) or none. Lookups
		/// not granted are not counted.
		/// </summary>
		Task<int> AcquireGeocodeLookupsAsync(int departmentId, bool isFreePlan, int requested, CancellationToken cancellationToken = default);
	}
}
