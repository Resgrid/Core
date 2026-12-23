using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Fixed-window counters over the shared cache, one per department (or destination) and cap. The use whose count first
	/// passes a cap is logged as an error, once per window, so Sentry shows the department that hit it. Any cache failure lets
	/// the use through: these caps contain abuse, and a cache outage must not stop a department reaching its members.
	/// </summary>
	public class DepartmentAbuseLimiter : IDepartmentAbuseLimiter
	{
		private const string CachePrefix = "security:dept-abuse:";
		private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
		private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
		private static readonly TimeSpan Day = TimeSpan.FromDays(1);
		private readonly ICacheProvider _cacheProvider;
		private readonly Lazy<ISubscriptionsService> _subscriptionsService;

		public DepartmentAbuseLimiter(ICacheProvider cacheProvider, Lazy<ISubscriptionsService> subscriptionsService = null)
		{
			_cacheProvider = cacheProvider;
			_subscriptionsService = subscriptionsService;
		}

		public async Task<bool> TryAcquireMessageSendAsync(Department department, CancellationToken cancellationToken = default)
		{
			if (department == null || department.DepartmentId <= 0)
				return true;

			// Every window is counted even when an earlier one already refuses, so each keeps a true count of the attempts.
			var allowed = await AcquireNewDepartmentMessageAsync(department);
			allowed &= await AcquireAsync("msg-day", department.DepartmentId.ToString(), AbuseProtectionConfig.DepartmentMessagesPerDay, Day);

			return allowed;
		}

		public Task<bool> TryAcquireEmergencyRecallAsync(int departmentId, CancellationToken cancellationToken = default)
			=> departmentId <= 0 ? Task.FromResult(true)
				: AcquireAsync("recall-emergency-day", departmentId.ToString(), AbuseProtectionConfig.DepartmentEmergencyRecallsPerDay, Day);

		public Task<bool> TryAcquireInteractiveLookupAsync(int departmentId, bool isFreePlan, CancellationToken cancellationToken = default)
			=> departmentId <= 0 ? Task.FromResult(true)
				: AcquireAsync("lookup-day", departmentId.ToString(),
					isFreePlan ? AbuseProtectionConfig.FreePlanInteractiveLookupsPerDay : AbuseProtectionConfig.DepartmentInteractiveLookupsPerDay, Day);

		public Task<bool> TryAcquireStaticMapAsync(int departmentId, CancellationToken cancellationToken = default)
			=> departmentId <= 0 ? Task.FromResult(true)
				: AcquireAsync("static-map-day", departmentId.ToString(), AbuseProtectionConfig.DepartmentStaticMapsPerDay, Day);

		public async Task<bool> TryAcquireInboundMessageAsync(Department department, CancellationToken cancellationToken = default)
		{
			if (department == null || department.DepartmentId <= 0)
				return true;

			var allowed = await AcquireNewDepartmentMessageAsync(department);
			allowed &= await AcquireAsync("inbound-day", department.DepartmentId.ToString(), AbuseProtectionConfig.DepartmentInboundMessagesPerDay, Day);

			return allowed;
		}

		public async Task<bool> TryAcquireExternalEmailAsync(Department department, int recipients = 1, CancellationToken cancellationToken = default)
			=> await AcquireBatchAsync(department, recipients, "ext-email-new-day", AbuseProtectionConfig.NewDepartmentExternalEmailsPerDay,
				"ext-email-day", AbuseProtectionConfig.DepartmentExternalEmailsPerDay, await IsKnownUnpaidAsync(department));

		/// <summary>
		/// True only when billing says the department is on the free plan: waiting out the new-department age costs nothing, so age alone
		/// does not raise the outside-mail cap. The answer is kept in memory for minutes; self-hosted installs and an unreachable billing
		/// service are not "unpaid".
		/// </summary>
		private async Task<bool> IsKnownUnpaidAsync(Department department)
		{
			if (_subscriptionsService == null || department == null || department.DepartmentId <= 0)
				return false;

			try
			{
				return await _subscriptionsService.Value.GetTextAndVoiceAccessAsync(department.DepartmentId) == TextAndVoiceAccess.NotIncluded;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Department {department.DepartmentId}: the plan could not be read for the outside-mail cap.");
				return false;
			}
		}

		public Task<bool> TryAcquireExternalTextAsync(Department department, int recipients = 1, CancellationToken cancellationToken = default)
			=> AcquireBatchAsync(department, recipients, "ext-text-new-day", AbuseProtectionConfig.NewDepartmentExternalTextsPerDay,
				"ext-text-day", AbuseProtectionConfig.DepartmentExternalTextsPerDay);

		public async Task<bool> TryAcquireVerificationSendAsync(Department department, string destination, CancellationToken cancellationToken = default)
		{
			var allowed = true;

			if (department != null && department.DepartmentId > 0)
			{
				var id = department.DepartmentId.ToString();
				if (IsNewDepartment(department, DateTime.UtcNow))
					allowed &= await AcquireAsync("verify-new-day", id, AbuseProtectionConfig.NewDepartmentVerificationSendsPerDay, Day);
				allowed &= await AcquireAsync("verify-day", id, AbuseProtectionConfig.DepartmentVerificationSendsPerDay, Day);
			}

			// Keyed by a hash so the cache never holds the address or number itself.
			var key = DestinationKey(destination);
			if (key != null)
				allowed &= await AcquireAsync("verify-dest-day", key, AbuseProtectionConfig.VerificationSendsPerDestinationPerDay, Day);

			return allowed;
		}

		public async Task<bool> TryAcquireLearnerAccountEmailAsync(Department department, string destination, CancellationToken cancellationToken = default)
		{
			// The address first: requests refused for one bombed address do not use up the department's cap.
			var key = DestinationKey(destination);
			if (key != null && !await AcquireAsync("learner-dest-day", key, AbuseProtectionConfig.LearnerAccountEmailsPerDestinationPerDay, Day))
				return false;

			return department == null || department.DepartmentId <= 0
				|| await AcquireAsync("learner-day", department.DepartmentId.ToString(), AbuseProtectionConfig.DepartmentLearnerAccountEmailsPerDay, Day);
		}

		public Task<bool> TryAcquireIntakeAcknowledgementAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0)
				return Task.FromResult(true);

			return AcquireAsync("intake-ack-day", departmentId.ToString(), AbuseProtectionConfig.DepartmentIntakeAcknowledgementsPerDay, Day);
		}

		public Task<bool> TryAcquireEmailChangeAsync(int departmentId, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0)
				return Task.FromResult(true);

			return AcquireAsync("email-change-day", departmentId.ToString(), AbuseProtectionConfig.DepartmentEmailChangesPerDay, Day);
		}

		public async Task<FreePlanWorkflowCapResult> AcquireFreePlanWorkflowRunsAsync(int departmentId, int runs, CancellationToken cancellationToken = default)
		{
			if (departmentId <= 0 || runs <= 0)
				return FreePlanWorkflowCapResult.Allowed;

			var id = departmentId.ToString();
			var withinMinute = await AcquireAsync("wf-free-event-min", id, WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute, Minute);

			var counted = new List<string>();
			var withinDay = await AcquireAsync("wf-free-run-day", id, WorkflowConfig.FreePlanDailyRunLimit, Day, runs, counted);

			if (withinMinute && withinDay)
				return FreePlanWorkflowCapResult.Allowed;

			// Refused runs are taken back out of the daily count, so the runs left today can still be used by a smaller event.
			foreach (var key in counted)
			{
				try
				{
					await _cacheProvider.IncrementByAsync(key, -runs, Day);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Department {id}: {runs} refused workflow runs could not be taken back out of {key}.");
				}
			}

			// The per-minute cap is named when both refuse: the order WorkflowEventProvider checks its own per-process counters in.
			return withinMinute ? FreePlanWorkflowCapResult.DailyCap : FreePlanWorkflowCapResult.PerMinuteCap;
		}

		public async Task<int> AcquireGeocodeLookupsAsync(int departmentId, bool isFreePlan, int requested, CancellationToken cancellationToken = default)
		{
			if (requested <= 0)
				return 0;

			var cap = isFreePlan ? AbuseProtectionConfig.FreePlanGeocodeLookupsPerDay : AbuseProtectionConfig.DepartmentGeocodeLookupsPerDay;
			if (departmentId <= 0 || cap <= 0)
				return requested;

			var key = $"{CachePrefix}geocode-day:{departmentId}";
			long count;
			try
			{
				count = await _cacheProvider.IncrementByAsync(key, requested, Day);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Department {departmentId}: the geocode-day abuse cap could not be counted; the lookups continue.");
				return requested;
			}

			// The increment returns 0 when the cache is unavailable.
			if (count <= 0 || count <= cap)
				return requested;

			// Grant what was left before this batch; the rest is taken back out so it stays available later in the window.
			var granted = (int)Math.Clamp(cap - (count - requested), 0, requested);
			try
			{
				await _cacheProvider.IncrementByAsync(key, -(requested - granted), Day);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Department {departmentId}: {requested - granted} refused lookups could not be taken back out of {key}.");
			}

			// Logged once per window: by the batch that crossed the cap.
			if (count - requested <= cap)
				Logging.LogError($"Department {departmentId} reached the geocode-day abuse cap ({cap} per day); further address lookups wait for the window to end.");

			return granted;
		}

		/// <summary>True while the department is younger than <see cref="AbuseProtectionConfig.NewDepartmentAgeDays"/>; a department with no creation date is established.</summary>
		public static bool IsNewDepartment(Department department, DateTime nowUtc)
		{
			if (AbuseProtectionConfig.NewDepartmentAgeDays <= 0 || department?.CreatedOn == null)
				return false;

			return nowUtc - department.CreatedOn.Value < TimeSpan.FromDays(AbuseProtectionConfig.NewDepartmentAgeDays);
		}

		/// <summary>
		/// The cache key part for a verification destination: a SHA-256 of the address or number, lower-cased, with spaces, dashes,
		/// dots and brackets taken out of a phone number so "+1 (555) 010-0000" and "+15550100000" count together. Null for blank.
		/// </summary>
		public static string DestinationKey(string destination)
		{
			if (string.IsNullOrWhiteSpace(destination))
				return null;

			var value = destination.Trim().ToLowerInvariant();
			if (!value.Contains('@'))
			{
				var digits = new StringBuilder(value.Length);
				foreach (var c in value)
					if (char.IsDigit(c) || c == '+')
						digits.Append(c);
				value = digits.ToString().TrimStart('+');
			}
			else if (System.Net.Mail.MailAddress.TryCreate(value, out var parsed))
				value = parsed.Address; // "x <a@b.com>" goes to a@b.com, so it counts with it

			if (value.Length == 0)
				return null;

			return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
		}

		private async Task<bool> AcquireNewDepartmentMessageAsync(Department department)
		{
			if (!IsNewDepartment(department, DateTime.UtcNow))
				return true;

			var id = department.DepartmentId.ToString();
			var allowed = await AcquireAsync("msg-new-hour", id, AbuseProtectionConfig.NewDepartmentMessagesPerHour, Hour);
			allowed &= await AcquireAsync("msg-new-day", id, AbuseProtectionConfig.NewDepartmentMessagesPerDay, Day);
			return allowed;
		}

		/// <summary>
		/// Counts a batch against the new-department and all-department daily caps. A refused batch is taken back out of every
		/// window it was added to, so an administrator who asks for more than is left can still send a smaller batch; a single
		/// send that is refused stays counted, like the other caps, so repeated attempts keep a true count.
		/// </summary>
		private async Task<bool> AcquireBatchAsync(Department department, int recipients, string newLimit, int newCap, string allLimit, int allCap, bool asNew = false)
		{
			if (department == null || department.DepartmentId <= 0 || recipients <= 0)
				return true;

			var id = department.DepartmentId.ToString();
			var counted = new List<string>();
			var allowed = true;

			if (asNew || IsNewDepartment(department, DateTime.UtcNow))
				allowed &= await AcquireAsync(newLimit, id, newCap, Day, recipients, counted);
			allowed &= await AcquireAsync(allLimit, id, allCap, Day, recipients, counted);

			if (!allowed && recipients > 1)
			{
				foreach (var key in counted)
				{
					try
					{
						await _cacheProvider.IncrementByAsync(key, -recipients, Day);
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Department {id}: a refused batch of {recipients} could not be taken back out of {key}.");
					}
				}
			}

			return allowed;
		}

		private async Task<bool> AcquireAsync(string limit, string subject, int cap, TimeSpan window, int amount = 1, List<string> counted = null)
		{
			if (cap <= 0)
				return true;

			var key = $"{CachePrefix}{limit}:{subject}";
			long count;
			try
			{
				count = amount == 1
					? await _cacheProvider.IncrementAsync(key, window)
					: await _cacheProvider.IncrementByAsync(key, amount, window);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"{Describe(limit, subject)}: the {limit} abuse cap could not be counted; the action continues.");
				return true;
			}

			// The increment methods return 0 when the cache is unavailable.
			if (count <= 0)
				return true;

			counted?.Add(key);

			if (count <= cap)
				return true;

			// Logged once per window: by the use that first passes the cap (a batch may jump past it).
			if (count - amount < cap + 1)
				Logging.LogError($"{Describe(limit, subject)} passed the {limit} abuse cap ({cap} per {WindowLabel(window)}); further uses are refused until the window ends.");

			return false;
		}

		/// <summary>"24 h", or "1 min" for a window under an hour (the free plan's per-minute workflow cap would read "0 h").</summary>
		public static string WindowLabel(TimeSpan window)
			=> window.TotalHours >= 1 ? $"{window.TotalHours:0} h" : $"{Math.Max(1, window.TotalMinutes):0} min";

		private static string Describe(string limit, string subject)
			=> limit.StartsWith("verify-dest", StringComparison.Ordinal) ? "A verification destination"
				: limit.StartsWith("learner-dest", StringComparison.Ordinal) ? "A learner portal address" : $"Department {subject}";
	}
}
