using System;
using Autofac;
using Microsoft.Extensions.Logging;
using Quidjibo;
using Quidjibo.Autofac.Extensions;
using Quidjibo.Autofac.Modules;
using Quidjibo.DataProtection.Extensions;
using Quidjibo.Extensions;
using Quidjibo.Models;
using Quidjibo.SqlServer.Extensions;
using Resgrid.Config;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Bus;
using Resgrid.Workers.Console.Commands;
using Resgrid.Workers.Framework;
using System.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Resgrid.Workers.Console.Tasks;
using Serilog.Formatting.Json;
using Stripe;
using FluentMigrator.Runner;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Model.Repositories;
using System.Reflection;
using Sentry;
using Resgrid.Framework;
using Resgrid.Providers.MigrationsPg.Migrations;
using Quidjibo.Clients;
using Quidjibo.Postgres.Extensions;

namespace Resgrid.Workers.Console
{
	public class Program
	{
		public static IConfigurationRoot Configuration { get; private set; }

		static async Task Main(string[] args)
		{
#if DEBUG
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = true;
#endif

			System.Console.WriteLine("Resgrid Worker Engine");
			System.Console.WriteLine("-----------------------------------------");

			LoadConfiguration(args);

			Prime();

			var builder = new HostBuilder()
				.ConfigureAppConfiguration((hostingContext, config) =>
				{
					config.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true);
					config.AddEnvironmentVariables();

					if (args != null)
					{
						config.AddCommandLine(args);
					}
				})
				.ConfigureServices((hostContext, services) =>
				{
					services.AddOptions();

					var upgradeDatabase = Environment.GetEnvironmentVariable("RESGRID__DODBUPGRADE");
					var runDatabaseUpgrade = string.Equals(upgradeDatabase, "true", StringComparison.OrdinalIgnoreCase);
					services.AddSingleton(new DatabaseUpgradeState(runDatabaseUpgrade));

					if (runDatabaseUpgrade)
					{
						services.AddSingleton<IHostedService, DatabaseUpgradeService>();
					}

					services.AddSingleton<IHostedService, QueuesProcessingService>();
					services.AddSingleton<IHostedService, ScheduledJobsService>();
					services.AddSingleton<IHostedService, ReleaseNotesBootstrapService>();
					services.AddSingleton<IHostedService, AdminAssistTraceService>();
					services.AddSingleton<IHostedService, FeatureToggleUsageFlushService>();

				})
				.ConfigureLogging((hostingContext, logging) => {
					logging.AddConfiguration(hostingContext.Configuration.GetSection("Logging"));
					logging.AddConsole();
				});

			Resgrid.Framework.Logging.Initialize(ExternalErrorConfig.ExternalErrorServiceUrlForWebjobs);

			if (!String.IsNullOrWhiteSpace(ExternalErrorConfig.ExternalErrorServiceUrlForWebjobs))
			{
				SentrySdk.Init(options =>
				{
					options.Dsn = Config.ExternalErrorConfig.ExternalErrorServiceUrlForWebjobs;
					options.AttachStacktrace = true;
					options.SendDefaultPii = true;
					options.AutoSessionTracking = true;
					options.TracesSampleRate = ExternalErrorConfig.SentryPerfSampleRate;
					options.ProfilesSampleRate = ExternalErrorConfig.SentryProfilingSampleRate;
					options.IsGlobalModeEnabled = true;
					options.Environment = ExternalErrorConfig.Environment;
					options.Release = Assembly.GetEntryAssembly().GetName().Version.ToString();
					options.AddExceptionFilter(new UserFacingExceptionSentryFilter());
				});
			}


			await builder.RunConsoleAsync();
		}

		private static void Prime()
		{
			System.Console.WriteLine("Initializing Dependencies...");

			if (!String.IsNullOrWhiteSpace(Configuration["DOTNET_RUNNING_IN_CONTAINER"]))
				ConfigProcessor.LoadAndProcessConfig(System.Configuration.ConfigurationManager.AppSettings["ConfigPath"]);

			SetConnectionString();

			Bootstrapper.Initialize();

			var eventAggragator = Bootstrapper.GetKernel().Resolve<IEventAggregator>();
			var workflowProvider = Bootstrapper.GetKernel().Resolve<IWorkflowEventProvider>();
			var outbound = Bootstrapper.GetKernel().Resolve<IOutboundEventProvider>();
			var coreEventService = Bootstrapper.GetKernel().Resolve<ICoreEventService>();

			SerializerHelper.WarmUpProtobufSerializer();

			System.Console.WriteLine("Finished Initializing Dependencies.");
		}

		private static void LoadConfiguration(string[] args)
		{
			System.Console.WriteLine("Loading Configuration...");

			var builder = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
				.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
				.AddCommandLine(args)
				.AddEnvironmentVariables();

			Configuration = builder.Build();
			System.Console.WriteLine("Finished Loading Configuration.");
		}

		private static void SetConnectionString()
		{
			string configPath = Configuration["AppOptions:ConfigPath"];

			if (string.IsNullOrWhiteSpace(configPath))
				configPath = "C:\\Resgrid\\Config\\ResgridConfig.json";

			bool configResult = ConfigProcessor.LoadAndProcessConfig(configPath);
			if (configResult)
			{
				System.Console.WriteLine($"Loaded Config: {configPath}");
			}

			var settings = System.Configuration.ConfigurationManager.ConnectionStrings;
			var element = typeof(ConfigurationElement).GetField("_readOnly", BindingFlags.Instance | BindingFlags.NonPublic);
			var collection = typeof(ConfigurationElementCollection).GetField("_readOnly", BindingFlags.Instance | BindingFlags.NonPublic);

			element.SetValue(settings, false);
			collection.SetValue(settings, false);

			if (!configResult)
			{
				if (settings["ResgridContext"] == null)
				{
					settings.Add(new System.Configuration.ConnectionStringSettings("ResgridContext", Configuration["ConnectionStrings:ResgridContext"]));
				}
			}
			else
			{
				if (settings["ResgridContext"] == null)
				{
					settings.Add(new ConnectionStringSettings("ResgridContext", DataConfig.ConnectionString));
				}
			}

			// Previously this also persisted ConnectionStrings to the on-disk .dll.config via config.Save().
			// That fails on read-only / non-root hardened (DHI) containers and is unnecessary: the in-memory
			// injection above is what downstream ConfigurationManager.ConnectionStrings consumers read
			// (this mirrors the web apps' Startup, which only inject in-memory and never write to disk).
			collection.SetValue(settings, true);
			element.SetValue(settings, true);

			ConfigProcessor.LoadAndProcessEnvVariables(Configuration.AsEnumerable());
			// G2: a self-hosted entitlement switch on a server with the Billing API must never start (REQ-G2-01).
			Resgrid.Config.SelfHostedMode.EnsureConsistentAtStartup();
		}
	}

	public sealed class DatabaseUpgradeState
	{
		private readonly TaskCompletionSource<bool> _completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public DatabaseUpgradeState(bool upgradeRequired)
		{
			if (!upgradeRequired)
				_completionSource.TrySetResult(true);
		}

		public Task WaitForCompletionAsync(CancellationToken cancellationToken)
		{
			return _completionSource.Task.WaitAsync(cancellationToken);
		}

		public void MarkCompleted()
		{
			_completionSource.TrySetResult(true);
		}

		public void MarkFailed(Exception ex)
		{
			_completionSource.TrySetException(ex);
		}
	}

	public class QueuesProcessingService : BackgroundService
	{
		private ILogger _logger;
		private readonly DatabaseUpgradeState _databaseUpgradeState;

		public QueuesProcessingService(ILogger<QueuesProcessingService> logger, DatabaseUpgradeState databaseUpgradeState)
		{
			_logger = logger;
			_databaseUpgradeState = databaseUpgradeState;
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			await _databaseUpgradeState.WaitForCompletionAsync(stoppingToken);
			_logger.Log(LogLevel.Information, "Starting Queues Event Watcher");

			Task.Run(async () =>
			{
				var queuesTask = new QueuesProcessorTask(_logger);
				await queuesTask.ProcessAsync(new QueuesProcessorCommand(4), null, stoppingToken);
			}, stoppingToken);

			return;
		}
	}

	public class ScheduledJobsService : BackgroundService
	{
		private ILogger _logger;
		private readonly DatabaseUpgradeState _databaseUpgradeState;
		private IQuidjiboClient Client { get; set; }
		private QuidjiboBuilder Builder { get; set; }

		public ScheduledJobsService(ILogger<ScheduledJobsService> logger, DatabaseUpgradeState databaseUpgradeState)
		{
			_logger = logger;
			_databaseUpgradeState = databaseUpgradeState;
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			await _databaseUpgradeState.WaitForCompletionAsync(stoppingToken);

			var aes = Aes.Create();
			var key = string.Join(",", aes.Key);
			//System.Console.CancelKeyPress += (s, e) => { cancellationToken..Cancel(); };

			_logger.Log(LogLevel.Information, "Starting Scheduler");

			var loggerFactory = LoggerFactory.Create(builder => builder.AddConsole());

			var logger = loggerFactory.CreateLogger<Program>();

			// Setup DI
			var containerBuilder = new ContainerBuilder();
			containerBuilder.RegisterModule(new QuidjiboModule(typeof(Program).Assembly));
			containerBuilder.RegisterInstance<ILogger>(logger);
			var container = containerBuilder.Build();

			// Setup Quidjibo
			if (WorkerConfig.DatabaseType == DatabaseTypes.Postgres)
			{
				Builder = new QuidjiboBuilder()
									  .ConfigureLogging(loggerFactory)
									  .UseAutofac(container)
									  .UseAes(Encoding.ASCII.GetBytes(WorkerConfig.PayloadKey))
									  .UsePostgres(WorkerConfig.WorkerDbConnectionString)
									  .ConfigurePipeline(pipeline => pipeline.UseDefault());

				// Quidjibo Client
				Client = Builder.BuildClient();
			}
			else
			{
				Builder = new QuidjiboBuilder()
									  .ConfigureLogging(loggerFactory)
									  .UseAutofac(container)
									  .UseAes(Encoding.ASCII.GetBytes(WorkerConfig.PayloadKey))
									  .UseSqlServer(WorkerConfig.WorkerDbConnectionString)
									  .ConfigurePipeline(pipeline => pipeline.UseDefault());

				// Quidjibo Client
				Client = Builder.BuildClient();
			}

			_logger.Log(LogLevel.Information, "Scheduler Started");

			//// Long Running Jobs
			////await client.PublishAsync(new SystemQueueProcessorCommand(8), cancellationToken);
			////await client.PublishAsync(new QueuesProcessorCommand(4), cancellationToken);

			var isEventsOnly = Environment.GetEnvironmentVariable("RESGRID__EVENTSONLY");

			if (String.IsNullOrWhiteSpace(isEventsOnly) || isEventsOnly.ToLower() == "false")
			{
				_logger.Log(LogLevel.Information, "Starting Scheduled Jobs");
				// Scheduled Jobs

				_logger.Log(LogLevel.Information, "Scheduling Calendar Notifications");
				await Client.ScheduleAsync("Calendar Notifications",
					new CalendarNotificationCommand(1),
					Cron.MinuteIntervals(5),
					stoppingToken);

				//System.Console.WriteLine("Scheduling Calendar Notifications");
				//await client.ScheduleAsync("Call Email Import",
				//	new CallEmailImportCommand(2),
				//	Cron.MinuteIntervals(5),
				//	cancellationToken);

				await Client.ScheduleAsync("Call Renumbering Jobs", new CallRenumberJobsCommand(108), Cron.MinuteIntervals(1), stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Call Pruning");
				await Client.ScheduleAsync("Call Pruning",
					new CallPruneCommand(3),
					Cron.MinuteIntervals(60),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Report Delivery");
				await Client.ScheduleAsync("Report Delivery",
					new ReportDeliveryTaskCommand(5),
					Cron.MinuteIntervals(5),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Shift Notifier");
				await Client.ScheduleAsync("Shift Notifier",
					new ShiftNotiferCommand(6),
					// Hourly, which is also what the former 720 gave (a minute step past 59 fires on the hour). The task depends on it: a
					// failed reminder is tried again on the next run, and a day already reminded is skipped.
					Cron.MinuteIntervals(60),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Staffing Schedule");
				await Client.ScheduleAsync("Staffing Schedule",
					new Commands.StaffingScheduleCommand(7),
					Cron.MinuteIntervals(5),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Training Notifier");
				await Client.ScheduleAsync("Training Notifier",
					new TrainingNotiferCommand(9),
					Cron.MinuteIntervals(30),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Status Schedule");
				await Client.ScheduleAsync("Status Schedule",
					new Commands.StatusScheduleCommand(11),
					Cron.MinuteIntervals(5),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Dispatch Scheduled Calls");
				await Client.ScheduleAsync("Scheduled Calls",
					new Commands.DispatchScheduledCallsCommand(12),
					Cron.MinuteIntervals(5),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling OIDC Token Cleaning");
				await Client.ScheduleAsync("Clean OIDC Tokens",
					new Commands.CleanOIDCCommand(13),
					Cron.MinuteIntervals(30),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling System SQL Queue");
				await Client.ScheduleAsync("System SQL Queue",
					new Commands.SystemSqlQueueCommand(14),
					Cron.Daily(3, 0),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Security Refresh");
				await Client.ScheduleAsync("Security Refresh",
					new Commands.SecurityRefreshScheduleCommand(15),
					Cron.Daily(2, 0),
					stoppingToken);

				// Every minute: runs the BackOffice -> System Operations requests (matrix rebuilds, cache clears, daily
				// jobs on demand) and queues a matrix rebuild on its own when Redis comes back without its data.
				_logger.Log(LogLevel.Information, "Scheduling System Operations");
				await Client.ScheduleAsync("System Operations",
					new Commands.SystemOperationsCommand(76),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Every minute: builds queued offline map packs and prunes unused ones (MapLibre plan section 19.4). Idle until
				// MappingConfig.OfflinePackStorage is configured.
				_logger.Log(LogLevel.Information, "Scheduling Offline Map Packs");
				await Client.ScheduleAsync("Offline Map Packs",
					new Commands.OfflineMapPackCommand(77),
					Cron.MinuteIntervals(1),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling GDPR Data Export");
				await Client.ScheduleAsync("GDPR Data Export",
					new Commands.GdprExportCommand(16),
					Cron.MinuteIntervals(5),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Communication Test");
				await Client.ScheduleAsync("Communication Test",
					new Commands.CommunicationTestCommand(17),
					Cron.MinuteIntervals(15),
					stoppingToken);

				if (!string.IsNullOrWhiteSpace(TtsConfig.ServiceBaseUrl) && !string.IsNullOrWhiteSpace(TtsConfig.StaticPromptAdminKey))
				{
					var refreshInterval = TtsConfig.StaticPromptRefreshIntervalMinutes > 0 ? TtsConfig.StaticPromptRefreshIntervalMinutes : 60;

					_logger.Log(LogLevel.Information, "Scheduling TTS Static Prompt Refresh");
					await Client.ScheduleAsync("TTS Static Prompt Refresh",
						new Commands.TtsStaticPromptRefreshCommand(18),
						Cron.MinuteIntervals(refreshInterval),
						stoppingToken);
				}

				_logger.Log(LogLevel.Information, "Scheduling Weather Alert Import");
				await Client.ScheduleAsync("Weather Alert Import",
					new Commands.WeatherAlertImportCommand(20),
					Cron.MinuteIntervals(5),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Reporting Rollup");
				await Client.ScheduleAsync("Reporting Rollup",
					new Commands.ReportingRollupCommand(21),
					Cron.Daily(3, 30),
					stoppingToken);

				// Frequent on purpose: PAR (personnel accountability) is safety-critical, so the backstop
				// sweep runs every minute. Each call's evaluation short-circuits cheaply when there's no
				// active incident command, and the alert is idempotent (timeline-deduped).
				_logger.Log(LogLevel.Information, "Scheduling PAR Evaluation");
				await Client.ScheduleAsync("PAR Evaluation",
					new Commands.ParEvaluationCommand(23),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 78: dispatch re-notification. Every minute so a 5 minute reminder lands within a minute of due; a
				// single indexed query when nothing is due. Departments opt in on Dispatch Settings (off by default).
				_logger.Log(LogLevel.Information, "Scheduling Dispatch Re-notify");
				await Client.ScheduleAsync("Dispatch Re-notify",
					new Commands.DispatchRenotifyCommand(78),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 82: the dispatcher desk tick (M0324): offer timeouts, overflow, queue escalation, pending/scheduled call
				// sync, break reminders and auto return, end-of-duty sign-off, purge. A few indexed queries when no desk is on.
				_logger.Log(LogLevel.Information, "Scheduling Dispatcher Desk");
				await Client.ScheduleAsync("Dispatcher Desk",
					new Commands.DispatcherDeskCommand(82),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 83: Training T0 dynamic assignment (M0339/M0340). Drains the membership-change queue (group, role, shift,
				// certification, unit crew, joining) for the members it names, then runs due training repeats. Two small queries when idle.
				_logger.Log(LogLevel.Information, "Scheduling Training Assignment");
				await Client.ScheduleAsync("Training Assignment",
					new Commands.TrainingAssignmentCommand(83),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 84: Protocols P1 lifecycle (M0342). Publishes approved versions whose effective date has come, retires
				// versions past their expiry, sends T-30 / T-7 / overdue review reminders and purges versions past their kind's
				// retention. Each step starts from a query for due work; four small queries when idle.
				_logger.Log(LogLevel.Information, "Scheduling Protocol Lifecycle");
				await Client.ScheduleAsync("Protocol Lifecycle",
					new Commands.ProtocolLifecycleCommand(84),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 89: K1 department knowledge index (M0353). Drains the reindex queue (protocol and training publish, retire,
				// audience and AI-flag changes) and runs each department's nightly repair pass; starts from a query for departments with
				// due work and asks the Enhanced AI gate once per department per run. Two small queries when idle.
				_logger.Log(LogLevel.Information, "Scheduling Knowledge Index");
				await Client.ScheduleAsync("Knowledge Index",
					new Commands.KnowledgeIndexCommand(89),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 86: Protocols P2 acknowledgments and the P1 wave-2 file text (M0347, M0348). Queues PDF/DOCX attachments without
				// text, extracts queued files, completes quiz-gated acknowledgments once the training is passed, and sends reminders at the due
				// date and after with the escalation to the supervisor or group admin. Each step starts from a due-work query; four when idle.
				_logger.Log(LogLevel.Information, "Scheduling Protocol Acknowledgments");
				await Client.ScheduleAsync("Protocol Acknowledgments",
					new Commands.ProtocolAcknowledgmentCommand(86),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 85: Training T1 history backfill (M0344, R-T3). Runs queued per-department backfill jobs (resumable, a dry run
				// only counts); a single query when idle. No billing gate: the transcript is free.
				_logger.Log(LogLevel.Information, "Scheduling Training Records");
				await Client.ScheduleAsync("Training Records",
					new Commands.TrainingRecordsCommand(85),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 91: member wellness WL0 (M0360). Builds post-call exposure suggestions for flagged calls that have ended,
				// sends the opt-in critical-incident anniversary reminders (from 09:00 department-local, claimed before sending) and erases
				// entries past their retention (30 years minimum) that no legal hold covers. Three small queries when idle; no billing gate.
				_logger.Log(LogLevel.Information, "Scheduling Member Wellness");
				await Client.ScheduleAsync("Member Wellness",
					new Commands.WellnessCommand(91),
					Cron.MinuteIntervals(15),
					stoppingToken);

				// Worker ID 90: e-Signature S1/S2 (M0356-M0359). Webhook hints (each re-fetches its envelope), envelope reconcile,
				// request expiry, pending seals with backoff (nothing while sealing is unconfigured; never a local-time seal) and
				// B-LTA re-timestamps. Due-work queries only; no billing gate.
				_logger.Log(LogLevel.Information, "Scheduling Signatures");
				await Client.ScheduleAsync("Signatures",
					new Commands.SignaturesCommand(90),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 97: e-Signature S4 approval chains (M0385-M0386). Announces approval steps whose turn started (a named approver
				// on leave is delegated first), escalates steps past their hours and syncs approvals whose signature request closed
				// elsewhere. Due-work queries only; no department sweep and no billing gate. Request expiry and reminders stay with 90.
				_logger.Log(LogLevel.Information, "Scheduling Approvals");
				await Client.ScheduleAsync("Approvals",
					new Commands.ApprovalsCommand(97),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 87: Training T2 LMS hosted video (M0349, decision 9). Claims queued uploads and transcodes them to HLS plus one MP4
				// rendition with ffmpeg (LmsConfig.FfmpegExecutable); a stale claim goes back to the queue. One small query when idle, none
				// when the LMS media store is not configured.
				_logger.Log(LogLevel.Information, "Scheduling LMS Media");
				await Client.ScheduleAsync("LMS Media",
					new Commands.LmsMediaCommand(87),
					Cron.MinuteIntervals(2),
					stoppingToken);

				// Worker ID 88: Training T2 / A1 LMS sweeps (M0350). Seeds the Academy system course set when its manifest version rose,
				// sends in-progress lesson reminders (claimed before sending) and archives hosted media 90 days after a lapse (rule 6).
				// Each step queries for due work first and asks the LMS gate once per department with due work (R-L9).
				_logger.Log(LogLevel.Information, "Scheduling LMS Sweeps");
				await Client.ScheduleAsync("LMS Sweeps",
					new Commands.LmsSweepCommand(88),
					Cron.MinuteIntervals(30),
					stoppingToken);

				// Worker ID 94: Training T3 part 2 LMS programs (M0367-M0370). Sends due scheduled reports (claimed before sending, inactive
				// recipients skipped), runs certification cycle auto-renew and alerts once per department-local day, and credits building
				// familiarization from Records visits. Three due-work queries when idle; the LMS gate once per department with due work (R-L9).
				_logger.Log(LogLevel.Information, "Scheduling LMS Programs");
				await Client.ScheduleAsync("LMS Programs",
					new Commands.LmsProgramsCommand(94),
					Cron.MinuteIntervals(15),
					stoppingToken);

				// Worker ID 95: Training T4 part 1 LMS class sessions (M0378-M0380). Sends class reminders (claimed before sending, active members
				// only), promotes waitlisted members into free seats in order, and purges deleted rosters only once their retention has passed.
				// Three due-work queries when idle; the LMS gate once per department with due work (R-L9).
				_logger.Log(LogLevel.Information, "Scheduling LMS Classes");
				await Client.ScheduleAsync("LMS Classes",
					new Commands.LmsClassesCommand(95),
					Cron.MinuteIntervals(10),
					stoppingToken);

				// Worker ID 96: Training T4 part 2 skills (M0381-M0384). Sends the skill evaluation and task book notices that are due (immediate, or
				// the department's daily or weekly digest; claimed before sending, inactive members skipped) and expires open position task books
				// past their validity. Two due-work queries when idle; no department sweep and no billing gate (R-L9).
				_logger.Log(LogLevel.Information, "Scheduling LMS Skills");
				await Client.ScheduleAsync("LMS Skills",
					new Commands.LmsSkillsCommand(96),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 99: Training T5 data exit (M0395). Builds the department training exports owners and admins queued (a few per run,
				// into the LMS store, or the database without one), requeues a stale claim and removes zips whose download link expired. Two
				// due-work queries when idle; never the add-on gate (data exit works after a lapse) and no department sweep (R-L9).
				_logger.Log(LogLevel.Information, "Scheduling LMS Data Export");
				await Client.ScheduleAsync("LMS Data Export",
					new Commands.LmsDataExportCommand(99),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 100 (round 10 A3, placeholder block 100-101): protocol and course sets over Department Links (M0415-M0416).
				// Accepts updates for auto-accepting subscriptions and locked items past their deadline, applies accepted updates at the
				// subscriber's update time, picks up edited baseline trainings, and suspends subscriptions, ends LMS sponsorships and voids
				// mutual-aid countersignature requests whose link no longer shares. Due-work and open-row queries only; no department sweep.
				_logger.Log(LogLevel.Information, "Scheduling Content Sets");
				await Client.ScheduleAsync("Content Sets",
					new Commands.ContentSetsCommand(100),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 101: Industrial ERT G3 fire protection (M0424-M0425), every minute (the ParEvaluation cadence). Impairments whose
				// out-of-service time reached the threshold in a rolling 24 hours (one alert and trigger 300 each) and fire watches with a round
				// past its grace (trigger 303 once per miss, then the watcher, supervisor, lead and page-group ladder). Starts from the departments
				// with an open impairment or an active watch; the flag Readiness.FireWatch is the kill switch.
				_logger.Log(LogLevel.Information, "Scheduling Fire Protection");
				await Client.ScheduleAsync("Fire Protection",
					new Commands.FireProtectionCommand(101),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 102: Industrial ERT G6 asset lifecycle (M0427), hourly. Raises AssetServiceDue (trigger 305) once per due date for
				// confirmed asset service requirements entering their lead window, for Readiness Pro departments; starts from the departments
				// that have such rows.
				_logger.Log(LogLevel.Information, "Scheduling Asset Lifecycle");
				await Client.ScheduleAsync("Asset Lifecycle",
					new Commands.AssetLifecycleCommand(102),
					Cron.MinuteIntervals(60),
					stoppingToken);

				// Worker ID 103: Workforce Pro sweep (shifts plan §11.7, SM10a Tasks), every 5 minutes. Task due-soon, due and overdue reminders
				// and each category's escalation rungs (once each, through the task events), TaskOverdue once and owners that became inactive;
				// then the add-on state announcer (dunning grace, lapse to read-only, reactivation; once each). Starts from the departments with
				// an open task due within the horizon and those with an add-on state row; departments that are not licensed or have
				// Workforce.Tasks off are skipped before any task query, and nothing is backfilled.
				_logger.Log(LogLevel.Information, "Scheduling Workforce Pro Sweep");
				await Client.ScheduleAsync("Workforce Pro Sweep",
					new Commands.WorkforceProSweepCommand(103),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 104: Shifts SM3 rotation generation (shifts plan SM3, free tier D28), daily. Extends every active rotation binding to its
				// horizon (today on; past days are never touched) and writes relief (Kelly) days ahead. Departments with Shifts.Rotations off are
				// skipped; every write is idempotent.
				_logger.Log(LogLevel.Information, "Scheduling Rotation Generation");
				await Client.ScheduleAsync("Rotation Generation",
					new Commands.RotationGenerationCommand(104),
					Cron.Daily(2, 15),
					stoppingToken);

				// Worker ID 105: Shifts SM4 look-ahead coverage analyzer (shifts plan SM4, SF-11, VS17, VS18; free), hourly. Departments with shift
				// days in the next week (or an open alert) and Shifts.Coverage on: shift days not started, group role counts and SM3 seats short,
				// alerts upserted by fingerprint, the scheduler digest once per new alert, ShiftUnderstaffed / ShiftCoverageRestored (340/341).
				_logger.Log(LogLevel.Information, "Scheduling Shift Coverage");
				await Client.ScheduleAsync("Shift Coverage",
					new Commands.ShiftCoverageCommand(105),
					Cron.MinuteIntervals(60),
					stoppingToken);

				// Worker ID 106: Shifts SM5 callbacks and recall (shifts plan §4.10, SM5; free), every minute. Due offer waves (claimed per wave, so
				// two hosts never send one twice), offer timeouts, campaign ends, vacancy expiry and the once-per-vacancy VacancyUnfilled notice,
				// automatic vacancies from approved time off and coverage alerts, the weekly offer log verify, then recall closes and deployment holds.
				_logger.Log(LogLevel.Information, "Scheduling Shift Callbacks");
				await Client.ScheduleAsync("Shift Callbacks",
					new Commands.ShiftCallbacksCommand(106),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 107: Shifts SM1 shift notices (shifts plan SF-19, §8 "Notification noise"; setting 158), every 5 minutes. Held (quiet
				// hours) notices that are due (claimed by delete, so two hosts never send one twice), due digests folded into one notice per member,
				// 7-day retention, then the lead reminder and F1 ShiftDayStarting (356) once per shift day and start instant (ProcessLogTypes
				// ShiftDayStarting). Due-work queries only: departments with shift days in the window, no department sweep.
				_logger.Log(LogLevel.Information, "Scheduling Shift Notifications");
				await Client.ScheduleAsync("Shift Notifications",
					new Commands.ShiftNotificationsCommand(107),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 98: Training T5 standards (M0392-M0394). Unpacks queued SCORM / cmi5 packages into the LMS media store (a stale
				// claim goes back to the queue), delivers due xAPI statements to each department's LRS with retry and backoff, and purges
				// delivered statements, expired launch sessions and AGS tokens. Due-work queries only; no department sweep, no billing gate (R-L9).
				_logger.Log(LogLevel.Information, "Scheduling LMS Standards");
				await Client.ScheduleAsync("LMS Standards",
					new Commands.LmsStandardsCommand(98),
					Cron.MinuteIntervals(2),
					stoppingToken);

				// Worker ID 93: Training T3 learning requirements (M0364-M0366). Links Academy role-path assignments to their system paths, runs
				// each department's daily pass (claimed per department-local day: states, notices, onboarding, enforcement under the blast-radius
				// guard, paths) and undoes enforcement for members who completed. Starts from a due-work query; the LMS gate once per department
				// per day (R-L9). Two small queries when idle.
				_logger.Log(LogLevel.Information, "Scheduling LMS Requirements");
				await Client.ScheduleAsync("LMS Requirements",
					new Commands.LmsRequirementsCommand(93),
					Cron.MinuteIntervals(15),
					stoppingToken);

				// Worker ID 79: background POI imports (Mapping > POIs > Import). The upload only reads the file; this geocodes
				// address-only rows and saves the POIs, resuming an import whose worker stopped. A single query when idle.
				_logger.Log(LogLevel.Information, "Scheduling POI Imports");
				await Client.ScheduleAsync("POI Imports",
					new Commands.PoiImportCommand(79),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 109: release notes mirror sync (108 is CallRenumberJobsCommand).
				if (Resgrid.Services.ReleaseNotes.ReleaseNotesService.IsMode("Mirror"))
				{
					await Client.ScheduleAsync("Release notes sync", new Commands.ReleaseNotesSyncCommand(109),
						Cron.MinuteIntervals(Math.Clamp(ReleaseNotesConfig.SyncMinutes, 1, 59)), stoppingToken);
				}

				// Worker ID 110: department announcement pushes (M0511). One indexed query when nothing is due; each push is claimed before it is
				// sent, so two hosts never send one twice.
				_logger.Log(LogLevel.Information, "Scheduling Department Announcements");
				await Client.ScheduleAsync("Department Announcements",
					new Commands.DepartmentAnnouncementsCommand(110),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 80: intake maintenance (call-intake-and-ai-destinations-plan.md). Purges intake message audit rows and voice
				// intake transcripts past retention, then lapses / releases dedicated department numbers. Two small queries when idle.
				_logger.Log(LogLevel.Information, "Scheduling Intake Maintenance");
				await Client.ScheduleAsync("Intake Maintenance",
					new Commands.IntakeMaintenanceCommand(80),
					Cron.MinuteIntervals(15),
					stoppingToken);

				// Worker ID 81: Enhanced AI destination advice reviews (call-intake-and-ai-destinations-plan.md D4). Every minute, with a
				// second pass 30 s in; a single indexed query when nothing is due. Idle while AiDestinationConfig.Enabled is off.
				_logger.Log(LogLevel.Information, "Scheduling AI Destination Advice");
				await Client.ScheduleAsync("AI Destination Advice",
					new Commands.AiDestinationAdviceCommand(81),
					Cron.MinuteIntervals(1),
					stoppingToken);

				if (UnitTrackingConfig.LocationRetentionWorkerEnabled)
				{
					var retentionHour =
						UnitTrackingConfig
							.LocationRetentionHourUtc >= 0 &&
						UnitTrackingConfig
							.LocationRetentionHourUtc <= 23
							? UnitTrackingConfig
								.LocationRetentionHourUtc
							: 4;

					_logger.Log(
						LogLevel.Information,
						"Scheduling Unit Tracking Location Retention");
					await Client.ScheduleAsync(
						"Unit Tracking Location Retention",
						new Commands
							.UnitTrackingRetentionCommand(24),
						Cron.Daily(retentionHour, 30),
						stoppingToken);
				}

				_logger.Log(LogLevel.Information, "Scheduling Chat Retention");
				await Client.ScheduleAsync("Chat Retention",
					new Commands.ChatRetentionCommand(25),
					Cron.Daily(4, 45),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Chat Export Processor");
				await Client.ScheduleAsync("Chat Export Processor",
					new Commands.ChatExportCommand(26),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Frequent on purpose: most sweeps are cheap no-ops (no queued ADP departments, or
				// overnight windows closed) and the lock-expiry liveness release should follow a dead
				// worker's safety valve promptly. All heavy work runs only inside a department's
				// selected overnight window under its operation lock.
				_logger.Log(LogLevel.Information, "Scheduling ADP Migration");
				await Client.ScheduleAsync("ADP Migration",
					new Commands.AdpMigrationCommand(27),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Hourly is plenty: the backlog only grows when someone joins a department carrying
				// legacy profile data, and it drains to a single indexed query once the move is done.
				_logger.Log(LogLevel.Information, "Scheduling Member Profile Relocation");
				await Client.ScheduleAsync("Member Profile Relocation",
					new Commands.MemberProfileRelocationCommand(28),
					Cron.MinuteIntervals(60),
					stoppingToken);

				// Worker ID 40 (Identifier Allocation Registry section 3.3). The scheduler has minute
				// granularity, so this is the durable catch-up sweep only; the 5s commit-to-dispatch budget is
				// met by the in-process post-commit dispatch, with the outbox row as the durable source.
				_logger.Log(LogLevel.Information, "Scheduling Domain Event Outbox Dispatch");
				await Client.ScheduleAsync("Domain Event Outbox Dispatch",
					new Commands.DomainEventOutboxDispatchCommand(40),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker IDs 47 and 48 (Identifier Allocation Registry section 4A, Department Import). 47 is the durable
				// sweep behind the departmentimport RabbitMQ nudge (leases 2 min, 30 s heartbeat, 50 s budget per claim,
				// watchdog every 5 min); 48 is the hourly expiry, retention purge, reminder and helpdesk outbox pass.
				_logger.Log(LogLevel.Information, "Scheduling Department Import");
				await Client.ScheduleAsync("Department Import",
					new Commands.DepartmentImportCommand(47),
					Cron.MinuteIntervals(1),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Department Import Maintenance");
				await Client.ScheduleAsync("Department Import Maintenance",
					new Commands.DepartmentImportMaintenanceCommand(48),
					Cron.MinuteIntervals(60),
					stoppingToken);

				// Worker 63 is the readiness registry allocation. Department gating and pauses are evaluated by the service.
				await Client.ScheduleAsync("Checklist Scheduling", new Commands.ChecklistSchedulingCommand(63), Cron.MinuteIntervals(5), stoppingToken);
				await Client.ScheduleAsync("Checklist Reminders", new Commands.ChecklistReminderCommand(64), Cron.MinuteIntervals(5), stoppingToken);
				await Client.ScheduleAsync("Maintenance Generation", new Commands.MaintenanceGenerationCommand(65), Cron.MinuteIntervals(5), stoppingToken);
				await Client.ScheduleAsync("Maintenance Escalation", new Commands.MaintenanceEscalationCommand(66), Cron.MinuteIntervals(5), stoppingToken);
				await Client.ScheduleAsync("Inventory Alerts", new Commands.InventoryAlertsCommand(19), Cron.MinuteIntervals(15), stoppingToken);

				// Worker ID 44 (Identifier Allocation Registry section 3.3, the Unified Search allocation absorbed by RMS-1): records search index maintenance. This
				// process holds the single Lucene writer; retention erasure still runs while search indexing is disabled.
				_logger.Log(LogLevel.Information, "Scheduling Records Search Index");
				await Client.ScheduleAsync("Records Search Index",
					new Commands.RecordsSearchIndexCommand(44),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 29 (Identifier Allocation Registry, Workforce & Business Operations plan B5): invoice maintenance —
				// overdue sweep now; Phase B2 payment-request reconciliation, connection re-verification and event purge later.
				_logger.Log(LogLevel.Information, "Scheduling Invoice Maintenance");
				await Client.ScheduleAsync("Invoice Maintenance",
					new Commands.InvoiceMaintenanceCommand(29),
					Cron.MinuteIntervals(15),
					stoppingToken);

				// Workers 31–33 (Identifier Allocation Registry, Workforce & Business Operations plan C7): contractor path sweeps.
				// Daily ticks; each pass is a single indexed query when no department holds the Business Ops add-on.
				_logger.Log(LogLevel.Information, "Scheduling Bid Expiration");
				await Client.ScheduleAsync("Bid Expiration",
					new Commands.BidExpirationCommand(31),
					Cron.Daily(4, 0),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Deployment Finance Reminder");
				await Client.ScheduleAsync("Deployment Finance Reminder",
					new Commands.DeploymentFinanceReminderCommand(32),
					Cron.Daily(4, 15),
					stoppingToken);

				// Worker ID 71 (ADP Protected Workflows): release expiry, ADP-offboarding revocation, toggle-off suspension
				// and the 30/7-day expiry notices. Daily; the run-time check blocks an expired release between ticks.
				_logger.Log(LogLevel.Information, "Scheduling Protected Workflow Sweep");
				await Client.ScheduleAsync("Admin Assist Maintenance", new Commands.AdminAssistMaintenanceCommand(72), Cron.MinuteIntervals(15), stoppingToken);
				await Client.ScheduleAsync("Protected Workflow Sweep",
					new Commands.ProtectedWorkflowSweepCommand(71),
					Cron.Daily(5, 15),
					stoppingToken);

				// Incident Back Office (registry §4C): workers 74/75 (snapshots), 52-55 (logistics), 57-58 (business). Each pass
				// skips departments with the module switched off and emits evaluated triggers once per edge.
				_logger.Log(LogLevel.Information, "Scheduling Incident Snapshot Projection");
				await Client.ScheduleAsync("Incident Snapshot Projection",
					new Commands.IncidentSnapshotProjectionCommand(74),
					Cron.MinuteIntervals(1),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Incident Snapshot Reconciliation");
				await Client.ScheduleAsync("Incident Snapshot Reconciliation",
					new Commands.IncidentSnapshotReconciliationCommand(75),
					Cron.MinuteIntervals(30),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Incident Demand Forecast");
				await Client.ScheduleAsync("Incident Demand Forecast",
					new Commands.IncidentDemandForecastCommand(52),
					Cron.MinuteIntervals(15),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Incident Vendor Validation");
				await Client.ScheduleAsync("Incident Vendor Validation",
					new Commands.IncidentVendorValidationCommand(53),
					Cron.MinuteIntervals(60),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Incident Hold Expiry");
				await Client.ScheduleAsync("Incident Hold Expiry",
					new Commands.IncidentHoldExpiryCommand(54),
					Cron.MinuteIntervals(5),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Incident Alert Evaluation");
				await Client.ScheduleAsync("Incident Alert Evaluation",
					new Commands.IncidentAlertEvaluationCommand(55),
					Cron.MinuteIntervals(2),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Incident Daily Cost");
				await Client.ScheduleAsync("Incident Daily Cost",
					new Commands.IncidentDailyCostCommand(57),
					Cron.Daily(2, 15),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Incident Retention");
				await Client.ScheduleAsync("Incident Retention",
					new Commands.IncidentRetentionCommand(58),
					Cron.Daily(3, 45),
					stoppingToken);

				_logger.Log(LogLevel.Information, "Scheduling Compliance Expiry");
				await Client.ScheduleAsync("Compliance Expiry",
					new Commands.ComplianceExpiryCommand(33),
					Cron.Daily(4, 30),
					stoppingToken);

				// Worker ID 49 (Identifier Allocation Registry, Workforce & Business Operations plan E5): California pay data
				// readiness digest (filing season only, value-free) and export artifact purge. Daily tick.
				_logger.Log(LogLevel.Information, "Scheduling Pay Data Reporting Readiness");
				await Client.ScheduleAsync("Pay Data Reporting Readiness",
					new Commands.PayDataReportingReadinessCommand(49),
					Cron.Daily(4, 45),
					stoppingToken);

				// Worker ID 34 (Identifier Allocation Registry, Workforce & Business Operations plan D5): certification expiry
				// sweep. Hourly tick; each department runs once per local day at CertificationConfig.SweepLocalHour.
				_logger.Log(LogLevel.Information, "Scheduling Certification Expiry");
				await Client.ScheduleAsync("Certification Expiry",
					new Commands.CertificationExpiryCommand(34),
					Cron.MinuteIntervals(60),
					stoppingToken);

				// Worker ID 70 (Identifier Allocation Registry section 4F, Unified Search): global search index maintenance. Same
				// single-writer process as 44; no-op while SearchConfig.Enabled is off; departments enter lazily via their state row.
				_logger.Log(LogLevel.Information, "Scheduling Search Index");
				await Client.ScheduleAsync("Search Index",
					new Commands.SearchIndexCommand(70),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 73 (call location history, M0259): purge the location index for departments that enrolled in
				// Advanced Data Protection, resume ones that left it, and backfill calls newest first in a 45-second budget.
				_logger.Log(LogLevel.Information, "Scheduling Call Location Index");
				await Client.ScheduleAsync("Call Location Index",
					new Commands.CallLocationIndexCommand(73),
					Cron.MinuteIntervals(5),
					stoppingToken);

				// Worker ID 41 (Identifier Allocation Registry section 3.3, RMS-2): NERIS submission sweep. Claims due
				// submissions with a lease, talks to the destination outside any transaction, no-op while NerisConfig.Enabled is off.
				_logger.Log(LogLevel.Information, "Scheduling Records Submission");
				await Client.ScheduleAsync("Records Submission",
					new Commands.RmsSubmissionCommand(41),
					Cron.MinuteIntervals(1),
					stoppingToken);

				// Worker ID 42 (Identifier Allocation Registry section 3.3, RMS-3): the bounded RecordOverdue evaluation.
				// Daily rather than minutely: an obligation that fell due overnight is chased once the next morning,
				// and the emit-once guarantee comes from the persisted due-state row, not from this cadence.
				_logger.Log(LogLevel.Information, "Scheduling RMS Due State Evaluation");
				await Client.ScheduleAsync("RMS Due State Evaluation",
					new Commands.RmsDueStateEvaluationCommand(42),
					Cron.Daily(4, 0),
					stoppingToken);

				// Worker ID 43 (Identifier Allocation Registry section 3.3, RMS-3): retention, legal hold and
				// attachment purge, plus the rescan of attachments the scanner could not reach at upload time.
				_logger.Log(LogLevel.Information, "Scheduling RMS Retention And Purge");
				await Client.ScheduleAsync("RMS Retention And Purge",
					new Commands.RmsRetentionAndPurgeCommand(43),
					Cron.Daily(3, 30),
					stoppingToken);

				// Worker ID 45 (Identifier Allocation Registry section 3.3, RMS-3e): department report exports on a
				// schedule. Hourly so a template due at its local hour renders within the hour; each template is due
				// once per period, and the run raises RecordExportScheduled (160) for the Workflow that carries it.
				_logger.Log(LogLevel.Information, "Scheduling RMS Scheduled Exports");
				await Client.ScheduleAsync("RMS Scheduled Exports",
					new Commands.RmsScheduledExportCommand(45),
					Cron.MinuteIntervals(60),
					stoppingToken);

				// Worker ID 46 (Identifier Allocation Registry section 3.3, RMS-1C): external ordering-system
				// connectors. Every fifteen minutes the sweep runs each enabled connector whose own poll interval
				// has elapsed; the connector's hourly request limit and terms acknowledgement gate every read.
				if (RecordsConnectorConfig.Enabled)
				{
					_logger.Log(LogLevel.Information, "Scheduling RMS Connector Poll");
					await Client.ScheduleAsync("RMS Connector Poll",
						new Commands.RmsConnectorPollCommand(46),
						Cron.MinuteIntervals(15),
						stoppingToken);
				}

				if (SystemBehaviorConfig.Utf8CleanupEnabled)
				{
					var utf8CleanupHour = SystemBehaviorConfig.Utf8CleanupHourUtc >= 0 && SystemBehaviorConfig.Utf8CleanupHourUtc <= 23
						? SystemBehaviorConfig.Utf8CleanupHourUtc
						: 4;

					_logger.Log(LogLevel.Information, "Scheduling UTF-8 Data Cleanup");
					await Client.ScheduleAsync("UTF-8 Data Cleanup",
						new Commands.Utf8CleanupCommand(22),
						Cron.Daily(utf8CleanupHour, 0),
						stoppingToken);
				}
			}
			else
			{
				_logger.Log(LogLevel.Information, "Starting in Events Only Mode!");
			}


			// Quidjibo Server
			using (var workServer = Builder.BuildServer())
			{
				// Start Quidjibo
				workServer.Start();

				// Await, never block: in events-only mode nothing above yields, so a blocking wait here held
				// Host.StartAsync open for the life of the process and every hosted service registered after this
				// one only started at shutdown, with an already-cancelled token (crashed the events pod on SIGTERM).
				try
				{
					await Task.Delay(Timeout.Infinite, stoppingToken);
				}
				catch (OperationCanceledException)
				{
				}
			}

			//var test = "a";
			//while (!cancellationToken.IsCancellationRequested)
			//{
			//	await Task.Delay(TimeSpan.FromSeconds(1));
			//}
		}
	}

	public class DatabaseUpgradeService : BackgroundService
	{
		private ILogger _logger;
		private readonly DatabaseUpgradeState _databaseUpgradeState;

		public DatabaseUpgradeService(ILogger<DatabaseUpgradeService> logger, DatabaseUpgradeState databaseUpgradeState)
		{
			_logger = logger;
			_databaseUpgradeState = databaseUpgradeState;
		}

		protected override async Task ExecuteAsync(CancellationToken stoppingToken)
		{
			_logger.Log(LogLevel.Information, "Starting Database Upgrade");
			var loggerFactory = LoggerFactory.Create(builder => builder.AddConsole());

			var logger = loggerFactory.CreateLogger<Program>();

			try
			{
				var serviceProvider = CreateServices();

				// Put the database update into a scope to ensure
				// that all resources will be disposed.
				using (var scope = serviceProvider.CreateScope())
				{
					UpdateDatabase(scope.ServiceProvider);
					await UpdateOidcDatabaseAsync(logger, scope.ServiceProvider);

					// Dispatch and the other core queues do not depend on the document database.
					// Release them as soon as the core/OIDC migrations are complete so a slow or
					// unavailable document store cannot prevent emergency notifications.
					_databaseUpgradeState.MarkCompleted();

					try
					{
						await UpdateDocumentDatabaseAsync(logger, scope.ServiceProvider);
					}
					catch (Exception ex)
					{
						logger.Log(LogLevel.Error, ex,
							"Document Database upgrade failed; core queue processing will remain available.");
					}
				}

				_logger.Log(LogLevel.Information,
					"Completed updating the core Resgrid databases; document database migration was attempted independently.");
			}
			catch (Exception ex)
			{
				_databaseUpgradeState.MarkFailed(ex);
				_logger.Log(LogLevel.Error, ex, "There was an error trying to update the Resgrid Database.");
				Environment.Exit(1);
			}

		}

		/// <summary>
		/// Update the database
		/// </summary>
		private static void UpdateDatabase(IServiceProvider serviceProvider)
		{
			// Instantiate the runner
			var runner = serviceProvider.GetRequiredService<IMigrationRunner>();

			// Execute the migrations
			runner.MigrateUp();
		}

		/// <summary>
		/// Update the database
		/// </summary>
		private static async Task UpdateOidcDatabaseAsync(ILogger<Program> logger, IServiceProvider serviceProvider)
		{
			logger.Log(LogLevel.Information, "Starting OIDC Database Upgrade");

			try
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				var oidcRepository = scope.Resolve<IOidcRepository>();
				bool result = await oidcRepository.UpdateOidcDatabaseAsync();

				if (result)
					logger.Log(LogLevel.Information, "Completed updating the OIDC Database!");
				else
					logger.Log(LogLevel.Warning, "UpdateOidcDatabaseAsync returned false; the OIDC database may not have been fully updated.");
			}
			catch (Exception ex)
			{
				logger.Log(LogLevel.Error, ex, "There was an error trying to update the OIDC Database.");
				throw;
			}
		}

		/// <summary>
		/// Update the document database
		/// </summary>
		private static async Task UpdateDocumentDatabaseAsync(ILogger<Program> logger, IServiceProvider serviceProvider)
		{
			if (Config.DataConfig.DocDatabaseType != Config.DatabaseTypes.Postgres)
				return;

			logger.Log(LogLevel.Information, "Starting Document Database Upgrade");

			try
			{
				using var scope = Bootstrapper.GetKernel().BeginLifetimeScope();
				var documentDbRepository = scope.Resolve<IDocumentDbRepository>();
				bool result = await documentDbRepository.UpdateDocumentDatabaseAsync();

				if (result)
					logger.Log(LogLevel.Information, "Completed updating the Document Database!");
				else
					throw new InvalidOperationException("UpdateDocumentDatabaseAsync returned false; the document database was not fully updated.");
			}
			catch (Exception ex)
			{
				logger.Log(LogLevel.Error, ex, "There was an error trying to update the Document Database.");
				throw;
			}
		}

		private static IServiceProvider CreateServices()
		{
			// FluentMigrator quietly swaps in its connectionless preview processor when the connection string is
			// empty: nothing is applied and the first Exists() check throws NotImplementedException (GitHub #536).
			if (String.IsNullOrWhiteSpace(Config.DataConfig.CoreConnectionString))
				throw new InvalidOperationException("DataConfig.CoreConnectionString is empty, so the database upgrade cannot connect. Set RESGRID__DataConfig__CoreConnectionString (and RESGRID__DataConfig__DatabaseType: 0 = SQL Server, 1 = PostgreSQL).");

			if (Config.DataConfig.DatabaseType == Config.DatabaseTypes.Postgres)
			{
				return new ServiceCollection()
					.AddOptions()
					// Add common FluentMigrator services
					.AddFluentMigratorCore()
					.ConfigureRunner(rb => rb
						// Add SQL Server support to FluentMigrator
						.AddPostgres11_0()
						// Set the connection string
						.WithGlobalConnectionString(Config.DataConfig.CoreConnectionString)
						// Index builds on large tables (e.g. ActionLogs) exceed the 30s default;
						// allow up to 30 minutes per command so migrations don't time out.
						.WithGlobalCommandTimeout(TimeSpan.FromMinutes(30))
						// Define the assembly containing the migrations
						.ScanIn(typeof(M0001_InitialMigrationPg).Assembly).For.Migrations().For.EmbeddedResources())
					// Enable logging to console in the FluentMigrator way
					.AddLogging(lb => lb.AddFluentMigratorConsole())
					// Build the service provider
					.BuildServiceProvider(false);
			}
			else
			{
				return new ServiceCollection()
					.AddOptions()
					// Add common FluentMigrator services
					.AddFluentMigratorCore()
					.ConfigureRunner(rb => rb
						// Add SQL Server support to FluentMigrator
						.AddSqlServer()
						// Set the connection string
						.WithGlobalConnectionString(Config.DataConfig.CoreConnectionString)
						// Index builds on large tables (e.g. ActionLogs) exceed the 30s default;
						// allow up to 30 minutes per command so migrations don't time out.
						.WithGlobalCommandTimeout(TimeSpan.FromMinutes(30))
						// Define the assembly containing the migrations
						// Include the SQL Server compatibility maintenance check before schema migrations.
						.ScanIn(typeof(M0001_InitialMigration).Assembly).For.All())
					// Enable logging to console in the FluentMigrator way
					.AddLogging(lb => lb.AddFluentMigratorConsole())
					// Build the service provider
					.BuildServiceProvider(false);
			}
		}
	}
}
