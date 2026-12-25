using System;
using System.Collections.Generic;
using static System.Net.WebRequestMethods;

namespace Resgrid.Config
{
	/// <summary>
	/// General system behavior configs like determining if to broadcast messages, if
	/// the cache is enabled, etc.
	/// </summary>
	public static class SystemBehaviorConfig
	{
		/// <summary>
		/// The Environment context Resgrid is running under
		/// </summary>
		public static SystemEnvironment Environment = SystemEnvironment.Dev;

		/// <summary>
		/// The base url to where the Resgrid web application lives
		/// </summary>
		public static string ResgridBaseUrl = "https://resgrid.local";

		/// <summary>
		/// The base url to where the Resgrid web api lives
		/// </summary>
		public static string ResgridApiBaseUrl = "https://resgridapi.local";

		/// <summary>
		/// The base url to where the Resgrid signalr lives
		/// </summary>
		public static string ResgridEventingBaseUrl = "https://resgridevents.local";

		/// <summary>
		/// Maximum length (characters) of an outbound SMS body before it is truncated. Default 459 = three concatenated
		/// GSM-7 SMS segments (153 chars each) - enough to convey a useful summary while keeping per-message cost low;
		/// the full content is always available in the Resgrid app. (Hard carrier limit is 1600 - Twilio error 21617.)
		/// </summary>
		public static int SmsMaxLength = 459;

		/// <summary>
		/// Comma-separated host allow-list for URLs in outbound SMS. Carriers (A2P 10DLC) filter messages containing
		/// public/unbranded links, so any URL whose host is not on this list is removed before the SMS is sent.
		/// Includes Resgrid's own domains, the common mapping/location services departments share, and bit.ly (Resgrid's
		/// default link shortener). Deployments using a self-hosted shortener (Polr/Kutt) should add their short domain.
		/// </summary>
		public static string SmsAllowedUrlDomains = "resgrid.com,resgrid.net,resgrid.io,google.com,maps.app.goo.gl,goo.gl,apple.com,bing.com,openstreetmap.org,osm.org,what3words.com,w3w.co,bit.ly";

		/// <summary>
		/// Resgrid internal Billing API Url. Do not set for Open-Source install.
		/// </summary>
		public static string BillingApiBaseUrl = "";

		/// <summary>
		/// Self-hosted add-on entitlement (industrial-ert-self-hosted-gap-plan.md G2, owner decision 2026-11-26): on a self-hosted
		/// server every add-on that does not rely on a system Resgrid pays for or manages is included for every department, with no
		/// licence and no billing. Readiness Pro, the LMS, Workforce Pro, Business Operations (not Stripe pay links), Incident Back
		/// Office and Enhanced AI on the operator's own model; never the dedicated number, managed migration, push relay or
		/// Resgrid's KMS. The feature flags setup switches and each department's module switches still apply.
		/// <para>
		/// Explicit on purpose: self-hosted mode is on only when this is true AND <see cref="BillingApiBaseUrl"/> is blank, so a
		/// hosted cluster with a missing billing setting never unlocks add-ons. Every host refuses to start when this is true while
		/// <see cref="BillingApiBaseUrl"/> is set (<see cref="SelfHostedMode.EnsureConsistentAtStartup"/>). resgrid-setup writes it
		/// true on new installs and asks once on upgrade (decision ERT-D1).
		/// </para>
		/// </summary>
		public static bool SelfHostedEntitlements = false;

		/// <summary>
		/// When true, new accounts must select and pay for a plan during registration.
		/// Free tier signups are not allowed. Intended for EU-Central deployments.
		/// </summary>
		public static bool RequirePlanSelectionDuringSignup = false;

		/// <summary>
		/// For self-hosted/open-source installs. Sign Up (Account/Register) is otherwise only offered when
		/// the Billing API is configured (<see cref="BillingApiBaseUrl"/>), so a self-hosted install could never
		/// create its first account and department. Set to true to offer Sign Up without a Billing API
		/// (<see cref="ApiConfig.BackendInternalApikey"/> must still be set); new departments get the free plan.
		/// Anyone who can reach the website can then create a department, so only enable it where that is
		/// acceptable, or turn it back off once the department exists.
		/// </summary>
		public static bool AllowSignupWithoutBilling = false;

		/// <summary>
		/// This will prevent the system from sending any outbound messages, for example
		/// email, push, text or call. Allows for testing the system without risk of sending
		/// out a broadcast to unknowing users.
		/// </summary>
		public static bool DoNotBroadcast = false;

		/// <summary>
		/// These departments will bypass the DoNotBroadcast value
		/// </summary>
		public static HashSet<int> BypassDoNotBroadcastDepartments = new HashSet<int>()
		{
			1
		};

		/// <summary>
		/// This will initially redirect default route landing at Home\Index to the Account\Login
		/// view to facilitate quick logins to the system. This is the default behavior for
		/// on-prem installs as there is no public part of the website that users need to access.
		/// </summary>
		public static bool RedirectHomeToLogin = true;

		/// <summary>
		/// Tells the system if it's running on Microsoft's Azure environment. This would trigger
		/// some back-end systems, like SQL Server queuing instead of a service bus. It's recommended
		/// to leave this always set to true, and instead configure services, like the Service Bus, to
		/// use non-Azure implementations as the pure "non-azure" implementations are no longer supported.
		/// </summary>
		public static bool IsAzure = true;

		/// <summary>
		/// Should the system use the cache provider or not. If this is disabled no caching
		/// will occur and calls will bypass getting items from cache.
		/// </summary>
		public static bool CacheEnabled = true;

		/// <summary>
		/// Forces the use of the in memory cache provider instead of Redis
		/// </summary>
		public static bool UseInternalCache = false;

		/// <summary>
		/// Used to encrypt the publicly accessible url key values
		/// </summary>
		public static string ExternalLinkUrlParamPassphrase = "";

		/// <summary>
		/// Used to encrypt the url parameters for the external audio links
		/// </summary>
		public static string ExternalAudioUrlParamPasshprase = "";

		/// <summary>
		/// Used to encrypt payloads for the API auth token
		/// </summary>
		public static string ApiTokenEncryptionPassphrase = "";

		/// <summary>
		/// Shared key trusted monitoring must present (X-Resgrid-Health-Key header) to call
		/// the deep /health/full endpoint, which runs real SQL/Redis/TTS probes and returns
		/// dependency detail. Empty (the default) disables /health/full entirely; the
		/// shallow /health liveness endpoint is unaffected.
		/// </summary>
		public static string FullHealthCheckKey = "";

		/// <summary>
		/// The length the API token will be valid for once a user logs into the app
		/// </summary>
		public static int APITokenMonthsTTL = 12;

		/// <summary>
		/// Sets the type of Service bus to use for the system, options are Azure or Rabbit
		/// </summary>
		public static ServiceBusTypes ServiceBusType = ServiceBusTypes.Rabbit;

		/// <summary>
		/// Sets the type of External error and logging provider for the system to use
		/// </summary>
		public static ErrorLoggerTypes ErrorLoggerType = ErrorLoggerTypes.Console;

		/// <summary>
		/// Sets the type of outbound email server or provider to use
		/// </summary>
		public static OutboundEmailTypes OutboundEmailType = OutboundEmailTypes.Smtp;

		/// <summary>
		/// Sets the type of url link shortner provider to use
		/// </summary>
		public static LinksProviderTypes LinkProviderType = LinksProviderTypes.Polr;

		/// <summary>
		/// Sets the type of voip provider to use
		/// </summary>
		public static VoipProviderTypes VoipProviderType = VoipProviderTypes.LiveKit;

		/// <summary>
		/// Sets the type of sms provider to use
		/// </summary>
		public static SmsProviderTypes SmsProviderType = SmsProviderTypes.SignalWire;

		/// <summary>
		/// Sets the type of backup sms provider to use
		/// </summary>
		public static SmsProviderTypes BackupSmsProviderType = SmsProviderTypes.Twilio;

		/// <summary>
		/// If you wish to always send sms messages via the email to sms gateway as well even if
		/// the provider has a direct send option.
		/// </summary>
		public static bool SendCallsToSmsEmailGatewayAdditionally = false;

		/// <summary>
		/// These are specific departments that will be forced to go through the om-prem SMS gateway no matter the send status, i.e. Direct or Gateway
		/// </summary>
		public static HashSet<int> DepartmentsToForceSmsGateway = new HashSet<int>()
		{

		};

		/// <summary>
		/// These are specific departments that will be forced to go through the backup sms provider
		/// </summary>
		public static HashSet<int> DepartmentsToForceBackupSmsProvider = new HashSet<int>()
		{

		};

		/// <summary>
		/// For usage with DepartmentsToForceBackupSmsProvider, this will determine if we also want to send text messages to the primary provider as well
		/// </summary>
		public static bool AlsoSendToPrimarySmsProvider = false;

		/// <summary>
		/// To send push notifications with your on-prem Resgrid installation with our apps in the App Stores (Google and Apple)
		/// you need to pay for a site key to send push notifications through our push infrastructure. To get a site key, which is
		/// an annual payment, please contact team@resgrid.com.
		/// </summary>
		public static string SiteKey = "";

		/// <summary>
		/// A notice to display on the login page.
		/// Legacy key, kept so existing on-prem configs keep working. New configs should set
		/// NoticeConfig.LoginPageNotice instead; read through NoticeConfig.EffectiveLoginPageNotice.
		/// </summary>
		public static string LoginPageNotice = "";

		/// <summary>
		/// The Url to the help and support site
		/// </summary>
		public static string HelpAndSupportUrl = "https://resgrid.zohodesk.com/portal/en/home";

		/// <summary>
		/// The Resgrid Academy (short product lessons and walkthroughs). The Help menu links to it, and to the lesson for the
		/// current module. Air-gapped installs can point it at a local mirror, or blank it to hide the Academy links.
		/// </summary>
		public static string AcademyUrl = "https://academy.resgrid.com/";

		/// <summary>
		/// Where Academy lesson videos and caption tracks are served from (A2). Blank uses <see cref="AcademyUrl"/>; an air-gapped install
		/// points it at a bundled media pack laid out like the lesson manifests' relative paths. Changing it re-links the seeded lessons.
		/// </summary>
		public static string AcademyMediaUrl = "";

		/// <summary>
		/// Contact Us Url
		/// </summary>
		public static string ContactUsUrl = "https://resgrid.com/contact";

		/// <summary>
		/// Blog Url
		/// </summary>
		public static string BlogUrl = "https://blog.resgrid.com";

		/// <summary>
		/// Sets the name of the location this Resgrid system is running in
		/// </summary>
		public static string LocationName = "US-West";

		/// <summary>
		/// When true, free-form text is sanitized at the data-repository write chokepoints so it is
		/// always safe to store in a PostgreSQL UTF-8 database (strips NUL, repairs Windows-1252
		/// mojibake, replaces unpaired UTF-16 surrogates). Guards the SQL Server -> PostgreSQL migration.
		/// </summary>
		public static bool SanitizeTextForUtf8 = true;

		/// <summary>
		/// When true (and <see cref="SanitizeTextForUtf8"/> is enabled), the sanitizer also normalizes
		/// text to Unicode NFC. Not required for PostgreSQL UTF-8 validity, so off by default to avoid
		/// altering otherwise-valid user text on the write hot-path; mainly useful for the cleanup sweep.
		/// </summary>
		public static bool Utf8NormalizeToNfc = false;

		/// <summary>
		/// When true (and <see cref="SanitizeTextForUtf8"/> is enabled), the sanitizer additionally
		/// attempts a conservative repair of double-encoded UTF-8 content. Off by default because the
		/// heuristic can misfire on legitimately Latin-1-looking text.
		/// </summary>
		public static bool Utf8RepairDoubleEncoding = false;

		/// <summary>
		/// Enables the nightly UTF-8 data cleanup worker that sweeps every text column and repairs
		/// existing content in place so the database stays migration-clean.
		/// </summary>
		public static bool Utf8CleanupEnabled = true;

		/// <summary>
		/// Number of rows the cleanup worker reads per keyset-paginated batch.
		/// </summary>
		public static int Utf8CleanupBatchSize = 1000;

		/// <summary>
		/// Upper bound on the number of rows the cleanup worker will scan in a single run before
		/// stopping (it resumes from its saved watermark on the next run). 0 means unbounded.
		/// </summary>
		public static int Utf8CleanupMaxRowsPerRun = 250000;

		/// <summary>
		/// UTC hour (0-23) at which the nightly UTF-8 data cleanup worker is scheduled to run.
		/// </summary>
		public static int Utf8CleanupHourUtc = 4;

		public static string GetEnvPrefix()
		{
			switch (Environment)
			{
				case SystemEnvironment.Prod:
					return String.Empty;
				case SystemEnvironment.Staging:
					return "ST";
				case SystemEnvironment.QA:
					return "QA";
				case SystemEnvironment.Dev:
					return "DEV";
				default:
					return String.Empty;
			}
		}
	}

	public enum SystemEnvironment
	{
		Prod,
		Staging,
		QA,
		Dev,
		Backup
	}
}
