using System;
using System.Collections.Generic;
using Autofac;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Resgrid.Config;
using Resgrid.Providers.Claims;
using Resgrid.Repositories.DataRepository.Stores;
using Resgrid.Web.ServicesCore.Options;
using Stripe;
using System.Configuration;
using System.IO;
using System.Net;
using System.Reflection;
using AspNetCoreRateLimit;
using Autofac.Extensions.DependencyInjection;
using Autofac.Extras.CommonServiceLocator;
using CommonServiceLocator;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;
using Newtonsoft.Json.Serialization;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.AddressVerification;
using Resgrid.Providers.Bus;
using Resgrid.Providers.Bus.Rabbit;
using Resgrid.Providers.Cache;
using Resgrid.Providers.EmailProvider;
using Resgrid.Providers.GeoLocationProvider;
using Resgrid.Providers.Marketing;
using Resgrid.Providers.NumberProvider;
using Resgrid.Providers.PdfProvider;
using Resgrid.Repositories.DataRepository;
using Resgrid.Services;
using Resgrid.Web.Services.Hubs;
using Resgrid.Web.Services.Middleware;
using Resgrid.Providers.Voip;
using Resgrid.Web.Services.Models;
using Microsoft.EntityFrameworkCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
//using OpenTelemetry.Metrics;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication;
using Sentry.Extensibility;
using Resgrid.Web.ServicesCore.Middleware;
using System.Net.Http;
using Resgrid.Providers.Messaging;
using Resgrid.Web.Services;
using Resgrid.Web.Services.Twilio;
using Resgrid.Web.Services.ApplicationCore.UnitTracking;
using Twilio.AspNet.Core;

namespace Resgrid.Web.ServicesCore
{
	public class Startup
	{
		//public IConfiguration Configuration { get; }
		public IConfigurationRoot Configuration { get; private set; }
		public ILifetimeScope AutofacContainer { get; private set; }
		public AutofacServiceLocator Locator { get; private set; }
		public IServiceCollection Services { get; private set; }
		private readonly IHostingEnvironment _environment;
		//private MeterProvider meterProvider;

		public Startup(IHostingEnvironment env)
		{
			_environment = env;
			var builder = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
					.SetBasePath(env.ContentRootPath)
					.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
					.AddJsonFile($"appsettings.{env.EnvironmentName}.json", optional: true)
					.AddEnvironmentVariables();

			if (env.IsDevelopment() || env.IsStaging())
			{
				// For more details on using the user secret store see http://go.microsoft.com/fwlink/?LinkID=532709
				//builder.AddUserSecrets();
			}

			this.Configuration = builder.Build();
			Configuration = builder.Build();
		}

		// This method gets called by the runtime. Use this method to add services to the container.
		public void ConfigureServices(IServiceCollection services)
		{
			bool configResult = ConfigProcessor.LoadAndProcessConfig(Configuration["AppOptions:ConfigPath"]);
			bool envConfigResult = ConfigProcessor.LoadAndProcessEnvVariables(Configuration.AsEnumerable());
			// G2: a self-hosted entitlement switch on a server with the Billing API must never start (REQ-G2-01).
			Resgrid.Config.SelfHostedMode.EnsureConsistentAtStartup();

			Framework.Logging.Initialize(ExternalErrorConfig.ExternalErrorServiceUrlForApi);

			//var manager = new ApplicationPartManager();
			//manager.ApplicationParts.Add(new AssemblyPart(typeof(Startup).Assembly));

			// Add framework services.
			var settings = System.Configuration.ConfigurationManager.ConnectionStrings;
			var element = typeof(ConfigurationElement).GetField("_readOnly", BindingFlags.Instance | BindingFlags.NonPublic);
			var collection = typeof(ConfigurationElementCollection).GetField("_readOnly", BindingFlags.Instance | BindingFlags.NonPublic);

			element.SetValue(settings, false);
			collection.SetValue(settings, false);

			if (!configResult && !envConfigResult)
				settings.Add(new System.Configuration.ConnectionStringSettings("ResgridContext", Configuration["ConnectionStrings:ResgridContext"]));
			else
				settings.Add(new ConnectionStringSettings("ResgridContext", DataConfig.ConnectionString));

			// Repeat above line as necessary

			collection.SetValue(settings, true);
			element.SetValue(settings, true);

			if (Config.ApiConfig.BypassSslChecks && !(_environment.IsDevelopment() || _environment.IsStaging()))
				throw new InvalidOperationException("ApiConfig.BypassSslChecks cannot be enabled outside development or staging.");

			if (Config.ApiConfig.BypassSslChecks)
			{
				services.AddHttpClient("ByPassSSLHttpClient")
					 .ConfigurePrimaryHttpMessageHandler(() =>
					 {
						 var handler = new HttpClientHandler
						 {
							 AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
							 ServerCertificateCustomValidationCallback = (sender, certificate, chain, errors) =>
							 {
								 return true;
							 }
						 };
						 return handler;
					 });
			}
			else
			{
				services.AddHttpClient("ByPassSSLHttpClient");
			}

			services.AddHttpClient<AzureDispatchSmsTranslator>(client =>
			{
				client.Timeout = TimeSpan.FromSeconds(5);
				client.MaxResponseContentBufferSize = 32768;
			}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

			services.AddScoped<IUserStore<Model.Identity.IdentityUser>, IdentityUserStore>();
			services.AddScoped<IRoleStore<Model.Identity.IdentityRole>, IdentityRoleStore>();
			services.AddScoped<IUserClaimsPrincipalFactory<Model.Identity.IdentityUser>, ClaimsPrincipalFactory<Model.Identity.IdentityUser, Model.Identity.IdentityRole>>();

			// Before AddIdentity, which adds its own validator only when there is none.
			services.AddScoped<IUserValidator<Model.Identity.IdentityUser>, ResgridUserValidator>();
			services.AddIdentity<Model.Identity.IdentityUser, Model.Identity.IdentityRole>(config =>
			{
				config.SignIn.RequireConfirmedAccount = false;
				config.SignIn.RequireConfirmedEmail = false;
				config.SignIn.RequireConfirmedPhoneNumber = false;
				config.User.RequireUniqueEmail = true;
				config.User.AllowedUserNameCharacters = " abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@";
				config.Password.RequireDigit = true;
				config.Password.RequireLowercase = true;
				config.Password.RequireUppercase = true;
				config.Password.RequireNonAlphanumeric = false;
				config.Password.RequiredLength = 8;
				config.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
				config.Lockout.MaxFailedAccessAttempts = 5;
				config.Lockout.AllowedForNewUsers = true;
			}).AddDefaultTokenProviders()
				// One-time TOTP steps (passkey plan section 7.5 rule 8): replaces Identity's authenticator provider.
				.AddTokenProvider<ResgridAuthenticatorTokenProvider>(TokenOptions.DefaultAuthenticatorProvider)
				.AddClaimsPrincipalFactory<ClaimsPrincipalFactory<Model.Identity.IdentityUser, Model.Identity.IdentityRole>>();

			services.AddCors(options =>
			{
				// Global API CORS policy: configured Resgrid hosts, sibling apps and ApiConfig.CorsAllowedOrigins.
				options.AddDefaultPolicy(policy => policy
					.AllowAnyMethod()
					.AllowAnyHeader()
					.SetIsOriginAllowed(CorsHelper.IsAllowedOrigin)
					.AllowCredentials());

				// Anonymous public changelog / snapshot CORS: GET/HEAD/OPTIONS only, never credentialed.
				options.AddPolicy("ReleaseNotesPublic", policy => policy
					.WithMethods("GET", "HEAD", "OPTIONS")
					.AllowAnyHeader()
					.SetIsOriginAllowed(origin =>
					{
						var configured = ReleaseNotesConfig.AllowedPublicOrigins;
						if (!string.IsNullOrWhiteSpace(configured))
						{
							foreach (var entry in configured.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
							{
								if (string.Equals(entry, origin, StringComparison.OrdinalIgnoreCase))
									return true;
							}
							return false;
						}
						return CorsHelper.IsAllowedOrigin(origin);
					}));
			});

			// v4 controllers (Admin Assist, Checklists, Inventory, Work Orders) take IStringLocalizer<T>. Without this
			// registration none of them can be constructed and every request to them fails with a 500.
			services.AddLocalization();

			services.AddControllers(options =>
			{
				// ADP department operation lock: refuses department-scoped mutations with 423 Locked
				// while a migration window holds the department's lock; reads pass through untouched.
				options.Filters.Add<Resgrid.Web.Services.Filters.DepartmentLockActionFilter>();
				// A department made through sign up is refused (403) until its registering member verifies their email address.
				options.Filters.Add<Resgrid.Web.Services.Filters.DepartmentActivationActionFilter>();
				// ADP response-boundary net: for a protected department, redacts any value that
				// reached the response still carrying an envelope, and logs the surface that missed
				// its resolve call. Defence in depth, not a substitute for resolving.
				options.Filters.Add<Resgrid.Web.Services.Filters.ProtectedDataEgressFilter>();
				// Statuses saved by an API request record who set them and from which app (M0260), so reports can tell a
				// dispatcher's or incident commander's entry from the crew's own.
				options.Filters.Add<Resgrid.Web.Services.Filters.StatusWriteActorFilter>();
				// A Records module not enabled for the department is a message for the caller, never a 500 (or a Sentry issue).
				options.Filters.Add<Resgrid.Web.Services.Filters.RecordsModuleDisabledExceptionFilter>();
				// A write runs to the end once it starts, so an app that drops its connection partway never leaves a call half saved.
				Resgrid.Web.Services.Filters.MutationCancellationTokenBinderProvider.Register(options);
			}).AddNewtonsoftJson(options =>
			{
				options.SerializerSettings.ContractResolver = new DefaultContractResolver();
			});
			services.AddTwilioRequestValidation((serviceProvider, options) =>
			{
				options.AuthToken = NumberProviderConfig.TwilioAuthToken;
				options.AllowLocal = false;
				// BaseUrlOverride ensures the URL used for signature validation matches
				// what Twilio used when signing the request, regardless of any scheme
				// override applied by upstream middleware (e.g. http → https rewrites).
				if (!string.IsNullOrWhiteSpace(Config.SystemBehaviorConfig.ResgridApiBaseUrl))
					options.BaseUrlOverride = Config.SystemBehaviorConfig.ResgridApiBaseUrl;
			});

			services.AddApiVersioning(x =>
			{
				x.DefaultApiVersion = new ApiVersion(4, 0);
				x.AssumeDefaultVersionWhenUnspecified = true;
				x.ReportApiVersions = true;
			});

			services.AddMemoryCache();

			// Shallow "self" check backs /health (liveness probes). The full checks run real
			// dependency probes (SQL, Redis, TTS microservice) and only execute when
			// /health/full is called explicitly.
			services.AddHealthChecks()
				.AddCheck("self", () => Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult.Healthy("API process is responsive."), tags: new[] { "live" })
				.AddCheck<Resgrid.Web.Services.Health.SqlDatabaseHealthCheck>("database", tags: new[] { "full" })
				.AddCheck<Resgrid.Web.Services.Health.RedisHealthCheck>("redis", tags: new[] { "full" })
				.AddCheck<Resgrid.Web.Services.Health.TtsServiceHealthCheck>("tts_service", tags: new[] { "full" })
				.AddCheck<Resgrid.Web.Services.Health.HostedDispatchHealthCheck>("hosted_dispatch_configuration", tags: new[] { "full" });

			AddIpRateLimiting(services, Configuration);
			//services.AddSingleton<IRateLimitCounterStore, MemoryCacheRateLimitCounterStore>();

			services.AddSwaggerGen();
			services.AddSwaggerGenNewtonsoftSupport();
			services.ConfigureSwaggerGen(ConfigureSwagger);

			var signalr = services.AddSignalR(hubOptions =>
			{
				// A HubException's message always reaches the caller; any other exception's text only in development.
				hubOptions.EnableDetailedErrors = _environment.IsDevelopment();
				hubOptions.AddFilter<Resgrid.Web.Services.Middleware.SessionValidationHubFilter>();
			});
			Resgrid.Web.Helpers.SignalRRedisBackplaneExtensions.AddResilientStackExchangeRedis(
				signalr,
				CacheConfig.RedisConnectionString,
				options =>
				{
					options.Configuration.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal($"{Config.SystemBehaviorConfig.GetEnvPrefix()}resgrid-evt-sr");
				});

			services.Configure<ForwardedHeadersOptions>(options =>
				Resgrid.Web.Helpers.ForwardedHeadersSetup.Configure(options, WebConfig.IngressProxyNetwork, WebConfig.IngressProxyNetworkCidr));

			#region Auth Roles
			services.AddAuthorization(options =>
			{
				options.AddPolicy(ResgridResources.SystemAdmin, policy => policy.RequireClaim(System.Security.Claims.ClaimTypes.Role, "Admins"));

				// Department API key scopes: a key principal needs the action's scope; any other principal passes unchanged.
				// A key that did not authenticate while a bearer token did (both sent) is refused, never silently ignored.
				foreach (var apiKeyScope in Resgrid.Model.DepartmentApiKeyScopes.All)
				{
					var requiredScope = apiKeyScope;
					options.AddPolicy(Resgrid.Model.DepartmentApiKeyScopes.PolicyName(requiredScope), policy => policy
						.RequireAuthenticatedUser()
						.RequireAssertion(context =>
						{
							var isKeyPrincipal = DepartmentApiKeyAuthHandler.IsDepartmentApiKeyPrincipal(context.User);

							if (!isKeyPrincipal && context.Resource is Microsoft.AspNetCore.Http.HttpContext http &&
								http.Request.Headers.ContainsKey(DepartmentApiKeyAuthHandler.HeaderName))
								return false;

							return !isKeyPrincipal || context.User.HasClaim(Resgrid.Model.DepartmentApiKeyScopes.ScopeClaimType, requiredScope);
						}));
				}
				options.AddPolicy(ResgridResources.Department_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Department_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Department_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Department_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Group_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Group, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Group_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Group, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Group_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Group, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Group_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Group, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Call_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Call_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Call_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Call_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Call, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Action_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Action, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Action_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Action, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Action_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Action, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Action_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Action, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Log_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Log_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Log_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Log_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Log, ResgridClaimTypes.Actions.Delete));

				// Records (RMS) policies, registry section 4.2; keep byte-identical in Web and Web.Services.
				options.AddPolicy(ResgridResources.Record_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Record_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Record_Review, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Review));
				options.AddPolicy(ResgridResources.Record_Approve, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Approve));
				options.AddPolicy(ResgridResources.Record_Finalize, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Finalize));
				options.AddPolicy(ResgridResources.Record_Submit, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Submit));
				options.AddPolicy(ResgridResources.Record_Amend, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Amend));
				options.AddPolicy(ResgridResources.Record_Void, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Void));
				options.AddPolicy(ResgridResources.Record_Export, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Export));
				options.AddPolicy(ResgridResources.Record_Share, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Share));
				options.AddPolicy(ResgridResources.Record_Reassign, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.Reassign));
				options.AddPolicy(ResgridResources.RecordLegacy_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.RecordLegacy, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.RecordRestricted_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.RecordRestricted, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.WorkOrder_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkOrder, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.WorkOrder_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkOrder, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Invoicing_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Invoicing_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Invoicing_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Invoicing_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Invoicing, ResgridClaimTypes.Actions.Delete));
				options.AddPolicy(ResgridResources.Certifications_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Certifications_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Certifications_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Certifications_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.Delete));
				options.AddPolicy(ResgridResources.Certifications_Setup, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Certifications, ResgridClaimTypes.Actions.Setup));
				options.AddPolicy(ResgridResources.Deployments_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Deployments, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Deployments_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Deployments, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.TimeReports_Approve, policy => policy.RequireClaim(ResgridClaimTypes.Resources.TimeReports, ResgridClaimTypes.Actions.Approve));
				options.AddPolicy(ResgridResources.Bids_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Bids, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Bids_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Bids, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Bids_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Bids, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Bids_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Bids, ResgridClaimTypes.Actions.Delete));
				options.AddPolicy(ResgridResources.ServiceContracts_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.ServiceContracts, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.ServiceContracts_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.ServiceContracts, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.MutualAidReimbursement_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.MutualAidReimbursement, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.MutualAidReimbursement_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.MutualAidReimbursement, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.MutualAidReimbursement_Submit, policy => policy.RequireClaim(ResgridClaimTypes.Resources.MutualAidReimbursement, ResgridClaimTypes.Actions.Submit));
				options.AddPolicy(ResgridResources.MutualAidReimbursement_Reconcile, policy => policy.RequireClaim(ResgridClaimTypes.Resources.MutualAidReimbursement, ResgridClaimTypes.Actions.Reconcile));
				options.AddPolicy(ResgridResources.DepartmentImport_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.DepartmentImport, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.RecordImports_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.RecordImports, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentBackOffice_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentBackOffice_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.IncidentBackOffice_Approve, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.Approve));
				options.AddPolicy(ResgridResources.IncidentBackOffice_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentBackOffice, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentPosition_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentPosition, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentPosition_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentPosition, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.IncidentPosition_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentPosition, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentParticipant_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentParticipant, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentParticipant_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentParticipant, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.IncidentParticipant_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentParticipant, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentParticipantSensitive_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentParticipantSensitive, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentRequest_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentRequest_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.IncidentRequest_Approve, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.Approve));
				options.AddPolicy(ResgridResources.IncidentRequest_Order, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.Order));
				options.AddPolicy(ResgridResources.IncidentRequest_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentRequest, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentFacility_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentFacility, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentFacility_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentFacility, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentLodging_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentLodging, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentLodging_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentLodging, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentLodgingDetail_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentLodgingDetail, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentFeeding_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentFeeding, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentFeeding_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentFeeding, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentService_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentService, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentService_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentService, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentGroundSupport_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentGroundSupport, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentGroundSupport_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentGroundSupport, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentComms_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentComms, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentComms_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentComms, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Vendor_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Vendor_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Vendor_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.VendorProtected_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.VendorProtected, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Vendor_Order, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Vendor, ResgridClaimTypes.Actions.Order));
				options.AddPolicy(ResgridResources.IncidentProcurement_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentProcurement_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.IncidentProcurement_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentProcurement_Commit, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.Commit));
				options.AddPolicy(ResgridResources.IncidentProcurement_Approve, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentProcurement, ResgridClaimTypes.Actions.Approve));
				options.AddPolicy(ResgridResources.IncidentBudget_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentBudget, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentBudget_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentBudget, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentBudget_Approve, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentBudget, ResgridClaimTypes.Actions.Approve));
				options.AddPolicy(ResgridResources.IncidentTime_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentTime_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.IncidentTime_Certify, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.Certify));
				options.AddPolicy(ResgridResources.IncidentTime_Approve, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentTime, ResgridClaimTypes.Actions.Approve));
				options.AddPolicy(ResgridResources.IncidentCost_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentCost, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentCost_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentCost, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentCost_Export, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentCost, ResgridClaimTypes.Actions.Export));
				options.AddPolicy(ResgridResources.IncidentClaim_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentClaim, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentClaim_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentClaim, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.IncidentClaimProtected_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentClaimProtected, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentIap_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentIap, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.IncidentIap_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.IncidentIap, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.CoordinationBoard_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.CoordinationBoard_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.CoordinationBoard_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.CoordinationBoard_Share, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CoordinationBoard, ResgridClaimTypes.Actions.Share));
				options.AddPolicy(ResgridResources.Workforce_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Workforce, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Workforce_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Workforce, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.WorkforceCompensation_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkforceCompensation, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.WorkforceCompensation_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkforceCompensation, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.InternalCosts_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.InternalCosts, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.PayDataReporting_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.PayDataReporting, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.PayDataReporting_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.PayDataReporting, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.PayDataReporting_Export, policy => policy.RequireClaim(ResgridClaimTypes.Resources.PayDataReporting, ResgridClaimTypes.Actions.Export));
				options.AddPolicy(ResgridResources.Checklist_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Checklist, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.ChecklistResults_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.ChecklistResults, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.RecordDefinition_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.RecordDefinition, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.RecordDefinition_Publish, policy => policy.RequireClaim(ResgridClaimTypes.Resources.RecordDefinition, ResgridClaimTypes.Actions.Publish));
				options.AddPolicy(ResgridResources.RecordReport_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.RecordReport, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.RecordDisclosure_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.RecordDisclosure, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.RecordLegalHold_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.RecordLegalHold, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Record_PreventionAdmin, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Record, ResgridClaimTypes.Actions.PreventionAdmin));

				options.AddPolicy(ResgridResources.Shift_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Shift_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Shift_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Shift_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Shift, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Personnel_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Personnel_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Personnel_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Personnel_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Personnel, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Role_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Role, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Role_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Role, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Role_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Role, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Role_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Role, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Unit_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Unit_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Unit_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Unit_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Unit, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.UnitLog_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.UnitLog, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.UnitLog_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.UnitLog, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.UnitLog_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.UnitLog, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.UnitLog_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.UnitLog, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Messages_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Chat_View, policy => policy.RequireChatAccessClaims());
				options.AddPolicy(ResgridResources.Messages_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Messages_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Messages_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Messages, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Profile_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Profile, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Profile_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Profile, ResgridClaimTypes.Actions.Update));

				options.AddPolicy(ResgridResources.Reports_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Reports, ResgridClaimTypes.Actions.View));

				options.AddPolicy(ResgridResources.GenericGroup_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.GenericGroup_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.GenericGroup_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.GenericGroup_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.GenericGroup, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Documents_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Documents_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Documents_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Documents_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Documents, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Notes_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Notes_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Notes_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Notes_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Notes, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Schedule_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Schedule_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Schedule_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Schedule_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Schedule, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Training_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Training_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Training_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Training_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.Delete));
				options.AddPolicy(ResgridResources.Training_RecordCompletions, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Training, ResgridClaimTypes.Actions.RecordCompletions));

				options.AddPolicy(ResgridResources.PersonalInfo_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.PersonalInfo_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.PersonalInfo_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.PersonalInfo_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.PersonalInfo, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Inventory_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Inventory_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Inventory_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Inventory_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Inventory, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Command_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Command, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Command_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Command, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Command_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Command, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Command_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Command, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Connect_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Connect_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Connect_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Connect_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Protocol_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Protocol_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Protocol_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Protocol_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Delete));
				options.AddPolicy(ResgridResources.Protocol_Approve, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Approve));
				options.AddPolicy(ResgridResources.Protocol_ManageAcknowledgments, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Protocols, ResgridClaimTypes.Actions.Assign));

				options.AddPolicy(ResgridResources.Forms_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Forms, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Forms_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Forms, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Forms_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Forms, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Forms_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Forms, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Voice_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Voice, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Voice_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Voice, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Voice_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Voice, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Voice_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Voice, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.CustomStates_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CustomStates, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.CustomStates_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CustomStates, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.CustomStates_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CustomStates, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.CustomStates_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CustomStates, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Contacts_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Contacts_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Contacts_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Contacts_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Contacts, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Workflow_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Workflow_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Workflow_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Workflow_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Workflow, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.WorkflowCredential_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.WorkflowCredential_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.WorkflowCredential_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.WorkflowCredential_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkflowCredential, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.WorkflowRun_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.WorkflowRun_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.WorkflowRun_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.WorkflowRun_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WorkflowRun, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Sso_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Sso, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Sso_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Sso, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Sso_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Sso, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Sso_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Sso, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Scim_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Scim, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Scim_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Scim, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Scim_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Scim, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Scim_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Scim, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Udf_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Udf_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Udf_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Udf_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Udf, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.Route_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.Route_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.Route_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.Route_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.Route, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.CommunicationTest_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CommunicationTest, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.CommunicationTest_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CommunicationTest, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.CommunicationTest_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CommunicationTest, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.CommunicationTest_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.CommunicationTest, ResgridClaimTypes.Actions.Delete));

				options.AddPolicy(ResgridResources.WeatherAlert_View, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.View));
				options.AddPolicy(ResgridResources.WeatherAlert_Update, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.Update));
				options.AddPolicy(ResgridResources.WeatherAlert_Create, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.Create));
				options.AddPolicy(ResgridResources.WeatherAlert_Delete, policy => policy.RequireClaim(ResgridClaimTypes.Resources.WeatherAlert, ResgridClaimTypes.Actions.Delete));
			});
			#endregion Auth Roles

			var configOptions = Configuration.GetSection("AppOptions").Get<AppOptions>();
			services.Configure<AppOptions>(Configuration.GetSection("AppOptions"));

			StripeConfiguration.ApiKey = Config.PaymentProviderConfig.IsTestMode ? PaymentProviderConfig.TestApiKey : PaymentProviderConfig.ProductionApiKey;

			// Register the Identity services.
			//services.AddIdentity<ApplicationUser, IdentityRole>()
			//	.AddEntityFrameworkStores<ApplicationDbContext>()
			//	.AddDefaultTokenProviders();

			// Configure Identity to use the same JWT claims as OpenIddict instead
			// of the legacy WS-Federation claims it uses by default (ClaimTypes),
			// which saves you from doing the mapping in your authorization controller.
			services.Configure<IdentityOptions>(options =>
			{
				options.ClaimsIdentity.UserNameClaimType = Claims.Name;
				options.ClaimsIdentity.UserIdClaimType = Claims.Subject;
				options.ClaimsIdentity.RoleClaimType = Claims.Role;
			});

			//// OpenIddict offers native integration with Quartz.NET to perform scheduled tasks
			//// (like pruning orphaned authorizations/tokens from the database) at regular intervals.
			//services.AddQuartz(options =>
			//{
			//	options.UseMicrosoftDependencyInjectionJobFactory();
			//	options.UseSimpleTypeLoader();
			//	options.UseInMemoryStore();
			//});

			//// Register the Quartz.NET service and configure it to block shutdown until jobs are complete.
			//services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);

			if (OidcConfig.DatabaseType == DatabaseTypes.Postgres)
			{
				services.AddDbContext<AuthorizationDbContext>(options =>
				{
					// Configure the context to use Microsoft SQL Server.
					options.UseNpgsql(
						Config.OidcConfig.ConnectionString,
						opt =>
						{
							opt.EnableRetryOnFailure(
								maxRetryCount: 10,
								maxRetryDelay: TimeSpan.FromSeconds(30),
								errorCodesToAdd: new List<string>() { });

							opt.UseAdminDatabase("postgres");
						});//.UseLowerCaseNamingConvention();

					options.UseOpenIddict<Guid>();
				});

				AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
			}
			else
			{
				services.AddDbContext<AuthorizationDbContext>(options =>
				{
					// Configure the context to use Microsoft SQL Server.
					options.UseSqlServer(OidcConfig.ConnectionString);

					// Register the entity sets needed by OpenIddict.
					// Note: use the generic overload if you need
					// to replace the default OpenIddict entities.
					options.UseOpenIddict<Guid>();
				});
			}

			services.AddOpenIddict()
				// Register the OpenIddict core components.
				.AddCore(options =>
				{
					// Configure OpenIddict to use the Entity Framework Core stores and models.
					// Note: call ReplaceDefaultEntities() to replace the default OpenIddict entities.
					options.UseEntityFrameworkCore()
						.UseDbContext<AuthorizationDbContext>()
						.ReplaceDefaultEntities<Guid>();

					// Enable Quartz.NET integration.
					//options.UseQuartz();
				})
				// Register the OpenIddict server components.
				.AddServer(options =>
				{
					// The scopes, token endpoints and grants (connect/token and the legacy connect/external-token exchange).
					Resgrid.Web.Services.Helpers.ResgridTokenEndpoints.UseResgridTokenEndpoints(options);
					options.SetIntrospectionEndpointUris("/api/v4/connect/introspect");

					options.SetAccessTokenLifetime(TimeSpan.FromMinutes(OidcConfig.AccessTokenExpiryMinutes));
					options.SetRefreshTokenLifetime(TimeSpan.FromDays(OidcConfig.RefreshTokenExpiryDays));

					// Access tokens leave as an opaque handle and the token itself stays in the token store. Validation below
					// (UseLocalServer) then resolves handles from the store, and Eventing already introspects. Not in
					// ResgridTokenEndpoints: the HTTP tests run in degraded mode, which has no store to keep them in.
					if (OidcConfig.UseReferenceAccessTokens)
						options.UseReferenceAccessTokens();

					// Accept anonymous clients (i.e clients that don't send a client_id).
					options.AcceptAnonymousClients();

					Resgrid.Web.Services.Helpers.OidcServerCertificates.AddConfiguredCertificates(options);

					//options.AddEncryptionKey(new SymmetricSecurityKey(
					//	Convert.FromBase64String(OidcConfig.Key)));

					// Register the signing and encryption credentials.
					//options.AddDevelopmentEncryptionCertificate()
					//	   .AddDevelopmentSigningCertificate();

					// Register the ASP.NET Core host and configure the ASP.NET Core-specific options.
					options.UseAspNetCore()
						   .EnableTokenEndpointPassthrough();
				})
				// Register the OpenIddict validation components.
				.AddValidation(options =>
				{
					// Import the configuration from the local OpenIddict server instance.
					options.UseLocalServer();

					// Register the ASP.NET Core host.
					options.UseAspNetCore();
				});


			//builder.Logging.AddOpenTelemetry(options =>
			//{
			//	options
			//		.SetResourceBuilder(
			//			ResourceBuilder.CreateDefault()
			//				.AddService("ResgridApi"))
			//		.AddConsoleExporter();
			//});
			//services.AddOpenTelemetry()
			//	  .ConfigureResource(resource => resource.AddService("ResgridApi"))
			//	  .WithTracing(tracing => tracing
			//		  .AddAspNetCoreInstrumentation()
			//		  .AddConsoleExporter())
			//	  .WithMetrics(metrics => metrics
			//		  .AddAspNetCoreInstrumentation()
			//		  .AddConsoleExporter());

			//// For options which can be bound from IConfiguration.
			//services.Configure<AspNetCoreTraceInstrumentationOptions>(this.Configuration.GetSection("AspNetCoreInstrumentation"));

			//// For options which can be configured from code only.
			//services.Configure<AspNetCoreTraceInstrumentationOptions>(options =>
			//{
			//	options.Filter = (req) =>
			//	{
			//		return req.Request.Host != null;
			//	};
			//});


			services.AddAuthentication(options =>
				{
					const string bearer = OpenIddict.Validation.AspNetCore.OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
					options.DefaultScheme = bearer;
					// Identity sets its cookie as DefaultAuthenticateScheme. Validate API bearer sessions before authorization runs.
					options.DefaultAuthenticateScheme = bearer;
				})
				.AddScheme<AuthenticationSchemeOptions, SystemApiKeyAuthHandler>("SystemApiKey", null)
				// Department API keys (X-Resgrid-ApiKey). Never the default scheme: it runs only on actions marked with
				// [DepartmentApiKeyScope], which is what keeps a key off every other endpoint.
				.AddScheme<AuthenticationSchemeOptions, DepartmentApiKeyAuthHandler>(DepartmentApiKeyAuthHandler.SchemeName, null);

			//// TODO: Add IServiceCollection.AddOpenTelemetryMetrics extension method
			//var providerBuilder = Sdk.CreateMeterProviderBuilder()
			//	.AddAspNetCoreInstrumentation();

			//// TODO: Add configuration switch for Prometheus and OTLP export
			//providerBuilder
			//	.AddConsoleExporter();

			//this.meterProvider = providerBuilder.Build();

			services.AddTransient<ISentryEventProcessor, SentryEventProcessor>();

			services.AddHostedService<Worker>();
			services.AddHostedService<OidcTokenPruneService>();
			// Open SignalR connections by session, closed by the sweep once their session ends or locks (slice 16).
			services.AddSingleton<Resgrid.Services.SessionConnectionRegistry>();
			services.AddHostedService<Resgrid.Web.Services.Middleware.SessionConnectionSweepService>();
			// Flag evaluation counts are buffered per process; this host writes its own to FeatureFlagUsages.
			services.AddHostedService<Resgrid.Web.Services.Middleware.FeatureToggleUsageFlushService>();
			services.AddScoped<ITwilioVoiceResponseService, TwilioVoiceResponseService>();
			// Dispatcher desk (M0324): unknown callers and texters to a department number (the voicemail's pending call is ServicesModule's).
			services.AddScoped<IDispatcherInboundVoiceHandler, DispatcherInboundVoiceHandler>();
			services.AddScoped<HostedDispatchVoiceCallFlow>();
			services.AddScoped<HostedDispatchVoiceReplies>();
			services.AddScoped<HostedDispatchVoiceCaptions>();
			services.AddScoped<DeepgramDispatchRecognizer>();
			services.AddSingleton<HostedDispatchProviderCapacity>();
			services.AddHttpClient<AzureDispatchSpeech>().ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.HttpClientHandler { AllowAutoRedirect = false });
			services.AddScoped<IDispatcherInboundTextHandler, DispatcherInboundTextHandler>();
			this.Services = services;

			//if (Config.ExternalErrorConfig.ApplicationInsightsEnabled)
			//{
			//	services.AddSingleton<ITelemetryInitializer, ApiTelemetryInitializer>();

			//	var aiOptions = new ApplicationInsightsServiceOptions();
			//	aiOptions.InstrumentationKey = ExternalErrorConfig.ApplicationInsightsInstrumentationKey;
			//	aiOptions.ConnectionString = ExternalErrorConfig.ApplicationInsightsConnectionString;

			//	services.AddApplicationInsightsTelemetry(aiOptions);
			//}
		}

		/// <summary>
		/// The v4 OpenAPI document settings. Shared with SwaggerDocumentTests, which generates the whole document,
		/// so a conflicting method/path pair fails the test suite instead of /swagger/v4/swagger.json in production.
		/// </summary>
		/// <summary>
		/// Registers AspNetCoreRateLimit's IP rate limiting from the "IpRateLimiting" section. The limiter counts
		/// <c>Connection.RemoteIpAddress</c>, which UseResgridForwardedHeaders has already set to the client address, reading
		/// client address headers only from the ingress proxy network. The library's own RealIpHeader defaults to "X-Real-IP" and
		/// is read from any caller, so a client could send a new value on every request and never reach a limit: it is cleared
		/// here whatever the configuration says. An empty name is used because a null one falls back to ClientRateLimitOptions,
		/// whose default is "X-Real-IP" too.
		/// </summary>
		internal static void AddIpRateLimiting(IServiceCollection services, IConfiguration configuration)
		{
			services.Configure<IpRateLimitOptions>(configuration.GetSection("IpRateLimiting"));
			services.PostConfigure<IpRateLimitOptions>(options => options.RealIpHeader = string.Empty);
			services.AddSingleton<IIpPolicyStore, MemoryCacheIpPolicyStore>();
			services.AddInMemoryRateLimiting();
			services.AddSingleton<IRateLimitConfiguration, RateLimitConfiguration>();
		}

		public static void ConfigureSwagger(SwaggerGenOptions options)
		{
			options.CustomSchemaIds(type => type.ToString());

			// add JWT Authentication
			var securityScheme = new OpenApiSecurityScheme
			{
				Name = "JWT Authentication",
				Description = "Enter JWT Bearer token **_only_**",
				In = ParameterLocation.Header,
				Type = SecuritySchemeType.Http,
				Scheme = "bearer", // must be lower case
				BearerFormat = "JWT",
				Reference = new OpenApiReference
				{
					Id = JwtBearerDefaults.AuthenticationScheme,
					Type = ReferenceType.SecurityScheme
				}
			};

			options.AddSecurityDefinition(securityScheme.Reference.Id, securityScheme);
			options.AddSecurityRequirement(new OpenApiSecurityRequirement
			{
				{securityScheme, new string[] { }}
			});

			options.SwaggerDoc("v4",

				new OpenApiInfo
				{
					Title = "Resgrid API",
					Version = "v4",
					Description = "The Resgrid Computer Aided Dispatch (CAD) API reference. Documentation: https://resgrid-core.readthedocs.io/en/latest/api/index.html",
					Contact = new OpenApiContact() { Email = "team@resgrid.com", Name = "Resgrid Team", Url = new Uri("https://resgrid.com") },
					TermsOfService = new Uri("https://resgrid.com/Public/Terms")
				}
			);

			var filePath = Path.Combine(AppContext.BaseDirectory, "Resgrid.Web.Services.xml");
			options.IncludeXmlComments(filePath);
			//options.DescribeAllEnumsAsStrings();
		}

		public void ConfigureContainer(ContainerBuilder builder)
		{
			builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>().SingleInstance();

			builder.RegisterModule(new DataModule());
			builder.RegisterModule(new NoSqlDataModule());
			builder.RegisterModule(new ServicesModule());
			builder.RegisterType<Resgrid.Web.Services.Helpers.HttpProtectedGrantContext>().As<IProtectedGrantContext>().InstancePerLifetimeScope();
			builder.RegisterModule(new Resgrid.Search.SearchModule());
			builder.RegisterModule(new Resgrid.Providers.Scanning.ScanningProviderModule());
			builder.RegisterModule(new Resgrid.Providers.Import.ImportProviderModule());
			builder.RegisterModule(new Resgrid.Providers.Neris.NerisProviderModule());
			builder.RegisterModule(new ProviderModule());
			builder.RegisterModule(new EmailProviderModule());
			builder.RegisterModule(new BusModule());
			builder.RegisterModule(new RabbitBusModule());
			builder.RegisterModule(new AddressVerificationModule());
			builder.RegisterModule(new NumbersProviderModule());
			builder.RegisterModule(new CacheProviderModule());
			builder.RegisterModule(new MarketingModule());
			builder.RegisterModule(new PdfProviderModule());
			builder.RegisterModule(new VoipProviderModule());
			builder.RegisterModule(new MessagingProviderModule());
			builder.RegisterModule(new Resgrid.Providers.Workflow.WorkflowProviderModule());
			builder.RegisterModule(new Resgrid.Providers.Weather.WeatherProviderModule());
			builder.RegisterModule(new Resgrid.Providers.Payments.PaymentsProviderModule());
			builder.RegisterModule(new Resgrid.Chatbot.ChatbotModule());
			builder.RegisterModule(new Resgrid.Chatbot.NLU.NLUModule());
			builder.RegisterModule(new Resgrid.Providers.Chatbot.ChatbotProviderModule());
			// ADP broker CLIENT only (no key material, no KMS route) — the app tier asks the broker
			// to act on a caller's grant. The real KMS adapter module is broker-host-only.
			builder.RegisterModule(new Resgrid.Providers.ProtectedData.ProtectedDataBrokerClientModule());
			// WebAuthn ceremonies for passkey enrollment and step-up; every passkey gate starts off (PasskeyConfig).
			builder.RegisterModule(new Resgrid.Providers.Authentication.AuthenticationProviderModule());
			builder.RegisterType<IdentityUserStore>().As<IUserStore<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<IdentityRoleStore>().As<IRoleStore<Model.Identity.IdentityRole>>().InstancePerLifetimeScope();
			builder.RegisterType<ClaimsPrincipalFactory<Model.Identity.IdentityUser, Model.Identity.IdentityRole>>().As<IUserClaimsPrincipalFactory<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<UnitTrackingHttpAuthenticationService>().AsSelf().InstancePerLifetimeScope();
			builder.RegisterType<UnitTrackingJsonPayloadParser>().AsSelf().InstancePerLifetimeScope();
			builder.RegisterType<UnitTrackingRateLimiter>().AsSelf().SingleInstance();
			builder.RegisterType<Resgrid.Web.Services.ApplicationCore.FitCheck.FitCheckCatalogProvider>().AsSelf().SingleInstance();
			builder.RegisterType<Resgrid.Web.Services.ApplicationCore.FitCheck.FitCheckRateLimiter>().AsSelf().SingleInstance();
			builder.RegisterType<Resgrid.Web.Services.ApplicationCore.FitCheck.FitCheckService>().AsSelf().InstancePerLifetimeScope();

			builder.RegisterType<PasswordValidator<Model.Identity.IdentityUser>>().As<IPasswordValidator<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<PasswordHasher<Model.Identity.IdentityUser>>().As<IPasswordHasher<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<UpperInvariantLookupNormalizer>().As<ILookupNormalizer>().InstancePerLifetimeScope();
			builder.RegisterType<DefaultUserConfirmation<Model.Identity.IdentityUser>>().As<IUserConfirmation<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<UserManager<Model.Identity.IdentityUser>>().As<UserManager<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<SignInManager<Model.Identity.IdentityUser>>().As<SignInManager<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
		}

		// This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
		public void Configure(IApplicationBuilder app, IHostingEnvironment env, ILoggerFactory loggerFactory)
		{
			// Passkeys fail closed on a bad relying-party configuration; say so at startup (plan section 10.3).
			Resgrid.Services.PasskeyReadinessReporter.Report(app.ApplicationServices.GetService(typeof(Resgrid.Model.Services.IRelyingPartyRegistry)) as Resgrid.Model.Services.IRelyingPartyRegistry);
			Resgrid.Repositories.DataRepository.Stores.AuthenticatorSeedProtector.ReportReadiness();
			Resgrid.Services.EncryptionReadinessReporter.Report(_environment.IsDevelopment());

			// Caller IP: X-Forwarded-For through the trusted KnownNetworks configured through DI, then the trusted client IP
			// headers (CF-Connecting-IP) while the address is still a proxy's. Reports once if no client address is found.
			Resgrid.Web.Helpers.ResgridForwardedHeadersExtensions.UseResgridForwardedHeaders(app, WebConfig.IngressProxyNetwork,
				WebConfig.IngressProxyNetworkCidr, WebConfig.TrustedClientIpHeaders, Resgrid.Framework.Logging.LogError);
			app.UseMiddleware<CapabilityPathRedactionMiddleware>();

			//loggerFactory.AddConsole(Configuration.GetSection("Logging"));
			//loggerFactory.AddDebug();

			this.AutofacContainer = app.ApplicationServices.GetAutofacRoot();
			var eventAggregator = this.AutofacContainer.Resolve<IEventAggregator>();
			var outbound = this.AutofacContainer.Resolve<IOutboundEventProvider>();
			var eventService = this.AutofacContainer.Resolve<ICoreEventService>();

			this.Locator = new AutofacServiceLocator(this.AutofacContainer);
			ServiceLocator.SetLocatorProvider(() => this.Locator);

			var workflowProvider = this.AutofacContainer.Resolve<IWorkflowEventProvider>();

			app.Use(async (context, next) =>
			{
				context.Response.Headers.Add("Strict-Transport-Security", "max-age=31536000");
				context.Request.Scheme = "https";
				context.Request.Path = Resgrid.Web.Services.Middleware.ApiVersionPath.Normalize(context.Request.Path.Value);
				await next.Invoke();
			});

			app.UseWhen(
				context => context.Request.Path.StartsWithSegments("/api/Twilio", StringComparison.OrdinalIgnoreCase),
				twilioApp => twilioApp.UseTwilioRequestValidation());

			app.UseWebSockets();
			app.UseRouting();
			app.UseCors();
			app.UseStaticFiles();
			app.UseWhen(context => !Resgrid.Web.Services.Middleware.InternalCallerRateLimitExemption.Applies(context.Request),
				limitedApp => limitedApp.UseIpRateLimiting());

			static bool IsAnonymousOrMachineReleaseNotesPath(PathString path) =>
				path.StartsWithSegments("/api/v4/ReleaseNotes/Public", StringComparison.OrdinalIgnoreCase) ||
				path.StartsWithSegments("/api/v4/ReleaseNotes/PublicRelease", StringComparison.OrdinalIgnoreCase) ||
				path.StartsWithSegments("/api/v4/ReleaseNotes/PublicSnapshot", StringComparison.OrdinalIgnoreCase) ||
				path.StartsWithSegments("/api/v4/ReleaseNotes/Feed", StringComparison.OrdinalIgnoreCase) ||
				path.StartsWithSegments("/api/v4/ReleaseNotes/Builds", StringComparison.OrdinalIgnoreCase);

			app.UseWhen(
				context => !IsAnonymousOrMachineReleaseNotesPath(context.Request.Path),
				memberApp =>
				{
					memberApp.UseAuthentication();
					memberApp.UseMiddleware<Resgrid.Web.Services.Middleware.SessionValidationMiddleware>();
				});
			app.UseAuthorization();
			// The signed-in user's department for code with no department parameter (its own geocoding account, setting 125).
			app.Use(async (context, next) =>
			{
				var claim = context.User?.FindFirst(System.Security.Claims.ClaimTypes.PrimaryGroupSid);
				var departmentId = claim != null && int.TryParse(claim.Value, out var parsed) ? parsed : 0;
				using (Resgrid.Framework.RequestDepartment.Enter(departmentId))
					await next();
			});

			app.UseSwagger();
			app.UseSwaggerUI(c =>
			{
				//c.SwaggerEndpoint($"/swagger/v3/swagger.json", "Resgrid API V3");
				c.SwaggerEndpoint($"/swagger/v4/swagger.json", "Resgrid API V4");

				c.RoutePrefix = string.Empty;
			});

			// Deep-probe gate: /health/full runs real SQL/Redis/TTS probes and returns
			// dependency detail, so it is restricted to trusted monitoring via the
			// configured shared key (SystemBehaviorConfig.FullHealthCheckKey). An
			// unconfigured key fails closed. The shallow /health endpoint stays public.
			app.UseWhen(
				context => context.Request.Path.StartsWithSegments("/health/full", StringComparison.OrdinalIgnoreCase),
				healthApp => healthApp.Use(async (context, next) =>
				{
					if (!Resgrid.Web.Services.Health.FullHealthCheckAccess.IsAuthorized(context.Request))
					{
						context.Response.StatusCode = StatusCodes.Status401Unauthorized;
						return;
					}

					await next.Invoke();
				}));

			app.UseEndpoints(endpoints =>
			{
				endpoints.MapControllers();

				endpoints.MapHub<EventingHub>("/eventingHub", options => options.CloseOnAuthenticationExpiration = true);

				// Shallow liveness: process is up and serving requests, no external calls.
				// Point k8s liveness probes here.
				endpoints.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
				{
					Predicate = registration => !registration.Tags.Contains("full"),
					ResponseWriter = Resgrid.Web.Services.Health.HealthResponseWriter.WriteAsync
				});

				// Deep dependency probe: SQL, Redis, and TTS microservice reachability.
				// For monitoring and diagnostics — do not wire probes to this endpoint.
				// Requires the X-Resgrid-Health-Key header (gate registered above);
				// without a configured FullHealthCheckKey the endpoint returns 401.
				endpoints.MapHealthChecks("/health/full", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
				{
					ResponseWriter = Resgrid.Web.Services.Health.HealthResponseWriter.WriteAsync
				});
			});
		}

	}
}
