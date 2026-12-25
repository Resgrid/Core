using System;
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
using Stripe;
using System.Configuration;
using System.IO;
using System.Net;
using System.Reflection;
using Autofac.Extensions.DependencyInjection;
using Autofac.Extras.CommonServiceLocator;
using CommonServiceLocator;
using Microsoft.AspNetCore.HttpOverrides;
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
using Resgrid.Web.Eventing.Hubs;
using OpenIddict.Validation.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Microsoft.IdentityModel.Logging;
using IPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;
using System.Net.Http;
using Resgrid.Providers.Messaging;

namespace Resgrid.Web.Eventing
{
	public class Startup
	{
		public IConfigurationRoot Configuration { get; private set; }
		public ILifetimeScope AutofacContainer { get; private set; }
		public AutofacServiceLocator Locator { get; private set; }
		public IServiceCollection Services { get; private set; }
		private readonly IHostingEnvironment _environment;

		public Startup(IHostingEnvironment env)
		{
			_environment = env;
			var builder = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
				.SetBasePath(env.ContentRootPath)
				.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
				.AddJsonFile($"appsettings.{env.EnvironmentName}.json", optional: true)
				.AddEnvironmentVariables();

			this.Configuration = builder.Build();
			Configuration = builder.Build();
		}

		// This method gets called by the runtime. Use this method to add services to the container.
		public void ConfigureServices(IServiceCollection services)
		{
			IdentityModelEventSource.ShowPII = _environment.IsDevelopment();

			bool configResult = ConfigProcessor.LoadAndProcessConfig(Configuration["AppOptions:ConfigPath"]);
			bool envConfigResult = ConfigProcessor.LoadAndProcessEnvVariables(Configuration.AsEnumerable());
			// G2: a self-hosted entitlement switch on a server with the Billing API must never start (REQ-G2-01).
			Resgrid.Config.SelfHostedMode.EnsureConsistentAtStartup();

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

			Framework.Logging.Initialize(ExternalErrorConfig.ExternalErrorServiceUrlForEventing);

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

			services.AddCors();

			services.AddControllers().AddNewtonsoftJson(options =>
			{
				options.SerializerSettings.ContractResolver = new DefaultContractResolver();
			});

			var signalr = services.AddSignalR(hubOptions =>
			{
				// A HubException's message always reaches the caller; any other exception's text only in development.
				hubOptions.EnableDetailedErrors = _environment.IsDevelopment();
				hubOptions.KeepAliveInterval = TimeSpan.FromSeconds(10);
				hubOptions.HandshakeTimeout = TimeSpan.FromSeconds(5);
				hubOptions.AddFilter<Resgrid.Web.Eventing.Middleware.SessionValidationHubFilter>();
			});
			Resgrid.Web.Helpers.SignalRRedisBackplaneExtensions.AddResilientStackExchangeRedis(
				signalr,
				CacheConfig.RedisConnectionString,
				options =>
				{
					options.Configuration.ChannelPrefix = StackExchange.Redis.RedisChannel.Literal($"{Config.SystemBehaviorConfig.GetEnvPrefix()}resgrid-evt-sr");
				});

			// Realtime location visibility: this instance's geolocation connections and their groups.
			services.AddSingleton<Resgrid.Web.Eventing.Services.GeolocationConnectionTracker>();
			// Open connections by session, for the session sweep and session events (slice 16).
			services.AddSingleton<Resgrid.Services.SessionConnectionRegistry>();
			services.AddSingleton<Resgrid.Web.Eventing.Services.GeolocationMembership>();
			services.AddSingleton<Resgrid.Web.Eventing.Services.GeolocationBroadcaster>();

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

			// The shared helper (every other host uses it): the IPv4-mapped form's prefix is offset by 96 bits. The inline form here
			// trusted every IPv4 client as a proxy, which made RemoteIpAddress spoofable — the e-sign webhook allowlist relies on it.
			services.Configure<ForwardedHeadersOptions>(options =>
				Resgrid.Web.Helpers.ForwardedHeadersSetup.Configure(options, WebConfig.IngressProxyNetwork, WebConfig.IngressProxyNetworkCidr));

			services.Configure<IdentityOptions>(options =>
			{
				options.ClaimsIdentity.UserNameClaimType = Claims.Name;
				options.ClaimsIdentity.UserIdClaimType = Claims.Subject;
				options.ClaimsIdentity.RoleClaimType = Claims.Role;
			});

			// Eventing is a SignalR resource server that validates access tokens via remote introspection
			// against the API (Resgrid.Web.Services). It must not register OpenIddict Core/Server (or load
			// OidcConfig server certificates) because it never issues or locally decrypts/signs tokens.
			services.AddOpenIddict()
				.AddValidation(options =>
				{
					options.SetIssuer(SystemBehaviorConfig.ResgridApiBaseUrl);
					options.AddAudiences(JwtConfig.EventsClientId);

					options.UseIntrospection()
						.SetClientId(JwtConfig.EventsClientId)
						.SetClientSecret(JwtConfig.EventsClientSecret);

					options.UseSystemNetHttp();

					// Register the ASP.NET Core host (extracts Bearer headers and SignalR access_token query strings).
					options.UseAspNetCore();
				});

			services.AddAuthentication(options =>
			{
				const string bearer = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
				options.DefaultScheme = bearer;
				// Identity sets its cookie as DefaultAuthenticateScheme. Validate bearer sessions before authorization runs.
				options.DefaultAuthenticateScheme = bearer;
				options.DefaultChallengeScheme = bearer;
			});

			services.AddAuthorization(options =>
			{
				options.AddPolicy(ResgridResources.Chat_View, policy => policy
					.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
					.RequireChatAccessClaims());
			});

			//services.AddHostedService<Worker>();
		}

		public void ConfigureContainer(ContainerBuilder builder)
		{
			builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>().SingleInstance();
			//builder.RegisterType<EventingHubService>().As<EventingHubService>().SingleInstance();

			builder.RegisterModule(new DataModule());
			builder.RegisterModule(new NoSqlDataModule());
			builder.RegisterModule(new ServicesModule());
			builder.RegisterModule(new ProviderModule());
			builder.RegisterModule(new EmailProviderModule());
			builder.RegisterModule(new BusModule());
			builder.RegisterModule(new RabbitBusModule());
			builder.RegisterModule(new AddressVerificationModule());
			builder.RegisterModule(new NumbersProviderModule());
			builder.RegisterModule(new CacheProviderModule());
			builder.RegisterModule(new MarketingModule());
			builder.RegisterModule(new PdfProviderModule());
			builder.RegisterModule(new MessagingProviderModule());
			// The chat hub's service chain (ChatChannelService -> ChatPermissionService ->
			// IncidentCommandService -> IncidentVoiceService) needs the weather and voip providers.
			builder.RegisterModule(new Resgrid.Providers.Voip.VoipProviderModule());
			builder.RegisterModule(new Resgrid.Providers.Weather.WeatherProviderModule());
			// ADP broker CLIENT (no key material) — CallsService's write safety net resolves it.
			builder.RegisterModule(new Resgrid.Providers.ProtectedData.ProtectedDataBrokerClientModule());

			builder.RegisterType<IdentityUserStore>().As<IUserStore<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<IdentityRoleStore>().As<IRoleStore<Model.Identity.IdentityRole>>().InstancePerLifetimeScope();
			builder.RegisterType<ClaimsPrincipalFactory<Model.Identity.IdentityUser, Model.Identity.IdentityRole>>().As<IUserClaimsPrincipalFactory<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();

			builder.RegisterType<PasswordValidator<Model.Identity.IdentityUser>>().As<IPasswordValidator<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<PasswordHasher<Model.Identity.IdentityUser>>().As<IPasswordHasher<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<UpperInvariantLookupNormalizer>().As<ILookupNormalizer>().InstancePerLifetimeScope();
			builder.RegisterType<DefaultUserConfirmation<Model.Identity.IdentityUser>>().As<IUserConfirmation<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<UserManager<Model.Identity.IdentityUser>>().As<UserManager<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
			builder.RegisterType<SignInManager<Model.Identity.IdentityUser>>().As<SignInManager<Model.Identity.IdentityUser>>().InstancePerLifetimeScope();
		}

		// This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
		public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
		{
			// Caller IP: X-Forwarded-For through the trusted KnownNetworks configured through DI, then the trusted client IP
			// headers (CF-Connecting-IP) while the address is still a proxy's. Reports once if no client address is found.
			Resgrid.Web.Helpers.ResgridForwardedHeadersExtensions.UseResgridForwardedHeaders(app, WebConfig.IngressProxyNetwork,
				WebConfig.IngressProxyNetworkCidr, WebConfig.TrustedClientIpHeaders, Resgrid.Framework.Logging.LogError);

			this.AutofacContainer = app.ApplicationServices.GetAutofacRoot();
			var eventAggregator = this.AutofacContainer.Resolve<IEventAggregator>();
			var outbound = this.AutofacContainer.Resolve<IOutboundEventProvider>();
			var eventService = this.AutofacContainer.Resolve<ICoreEventService>();

			this.Locator = new AutofacServiceLocator(this.AutofacContainer);
			ServiceLocator.SetLocatorProvider(() => this.Locator);

			var workflowProvider = this.AutofacContainer.Resolve<IWorkflowEventProvider>();

			//app.UseHttpsRedirection();

			// global cors policy: the configured Resgrid base hosts, their subdomains, sibling apps
			// under the same parent domain (dispatch.resgrid.com alongside events.resgrid.com) and any
			// extra origins in ApiConfig.CorsAllowedOrigins. See Resgrid.Config.CorsHelper.
			app.UseCors(x => x
				.AllowAnyMethod()
				.AllowAnyHeader()
				.SetIsOriginAllowed(CorsHelper.IsAllowedOrigin)
				.AllowCredentials()); // allow credentials

			app.UseAuthentication();

			app.UseRouting();
			app.UseMiddleware<Resgrid.Web.Eventing.Middleware.SessionValidationMiddleware>();

			app.UseAuthorization();

			app.UseWebSockets(new WebSocketOptions
			 {
				 KeepAliveInterval = TimeSpan.FromSeconds(120),
			 });

			app.UseEndpoints(endpoints =>
			{
				endpoints.MapControllers();

				endpoints.MapHub<EventingHub>("/eventingHub", options => options.CloseOnAuthenticationExpiration = true);
				endpoints.MapHub<GeolocationHub>("/geolocationHub", options => options.CloseOnAuthenticationExpiration = true);
				endpoints.MapHub<ChatHub>("/chatHub", options => options.CloseOnAuthenticationExpiration = true);
			});
		}

	}
}
