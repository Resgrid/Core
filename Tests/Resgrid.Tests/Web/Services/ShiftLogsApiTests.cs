using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Workforce Pro SM12 shift log review on v4 (shifts plan §11.5, §11.6): real MVC routing, binding and the controller's exception filter around
	/// a mocked <see cref="IShiftLogService"/> (which owns the gate). MarkReviewed reaches the service with the log and its revision (a missing
	/// revision is 400 before the service), a refusal is its status with the service's code, and the log DTO carries the review and the
	/// CanMarkReviewed flag Omni gates the button by.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class ShiftLogsApiTests
	{
		private const string Route = "/api/v4/ShiftLogs/";
		private const int DepartmentId = 77;
		private const string Member = "member-1";
		private const string LogId = "3f2b0c9e-6a1d-4c55-9f0e-1d2c3b4a5f60";
		private Mock<IShiftLogService> _logs;

		[SetUp]
		public void SetUp() => _logs = new Mock<IShiftLogService>();

		private static ShiftLogDetail Reviewed() => new ShiftLogDetail
		{
			Log = new ShiftLogSummary
			{
				Id = LogId, State = (int)ShiftLogStates.Finalized, FinalizedOn = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc), FinalizedByUserId = "lead-1",
				ReviewedByUserId = Member, ReviewedOn = new DateTime(2026, 11, 28, 14, 0, 0, DateTimeKind.Utc), Revision = 5
			},
			Can = new ShiftLogPermissions { CanReopen = true }
		};

		[Test]
		public async Task Mark_reviewed_reaches_the_service_with_the_log_and_its_revision_and_answers_the_reviewed_log()
		{
			var actors = new List<DepartmentTaskActor>();
			_logs.Setup(s => s.MarkReviewedAsync(It.IsAny<DepartmentTaskActor>(), LogId, 4)).Callback<DepartmentTaskActor, string, int>((actor, _, _) => actors.Add(actor)).ReturnsAsync(Reviewed());

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "MarkReviewed", Json(new { LogId, Revision = 4 }));
				await Success(response);
				var log = Prop(await Body(response), "Data")["Log"];
				log["ReviewedByUserId"].Value<string>().Should().Be(Member);
				log["ReviewedOn"].Value<DateTime>().Should().Be(new DateTime(2026, 11, 28, 14, 0, 0, DateTimeKind.Utc));
				log["FinalizedByUserId"].Value<string>().Should().Be("lead-1");
			});

			actors.Should().ContainSingle(a => a.DepartmentId == DepartmentId && a.UserId == Member);
		}

		[Test]
		public async Task Mark_reviewed_without_a_log_or_a_revision_is_invalid_before_the_service()
		{
			await WithServer(async client =>
			{
				var noRevision = await client.PostAsync(Route + "MarkReviewed", Json(new { LogId }));
				((int)noRevision.StatusCode).Should().Be(400);
				Prop(await Body(noRevision), "code").Value<string>().Should().Be("InvalidInput");
				var noLog = await client.PostAsync(Route + "MarkReviewed", Json(new { Revision = 4 }));
				((int)noLog.StatusCode).Should().Be(400);
			});

			_logs.Verify(s => s.MarkReviewedAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
		}

		[TestCase(403, "SeparationOfDuties")]
		[TestCase(403, "SeatRequired")]
		[TestCase(403, "PermissionRequired")]
		[TestCase(402, "WorkforceProRequired")]
		[TestCase(409, "LogNotFinalized")]
		[TestCase(409, "AlreadyReviewed")]
		[TestCase(409, "Conflict")]
		[TestCase(404, "ShiftLogUnavailable")]
		public async Task A_refused_review_is_its_status_with_the_code(int status, string code)
		{
			_logs.Setup(s => s.MarkReviewedAsync(It.IsAny<DepartmentTaskActor>(), LogId, 4)).ThrowsAsync(new ShiftLogException(status, code));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "MarkReviewed", Json(new { LogId, Revision = 4 }));

				((int)response.StatusCode).Should().Be(status);
				var body = await Body(response);
				Prop(body, "code").Value<string>().Should().Be(code);
				Prop(body, "type").Value<string>().Should().Be("shift_log_" + code);
			});
		}

		[Test]
		public async Task The_log_carries_the_review_and_the_mark_reviewed_flag()
		{
			var detail = Reviewed();
			detail.Log.ReviewedByUserId = null; detail.Log.ReviewedOn = null;
			detail.Can.CanMarkReviewed = true;
			_logs.Setup(s => s.GetLogAsync(It.IsAny<DepartmentTaskActor>(), LogId)).ReturnsAsync(detail);

			await WithServer(async client =>
			{
				var response = await client.GetAsync(Route + "GetLog/" + LogId);
				await Success(response);
				var data = Prop(await Body(response), "Data");
				data["Can"]["CanMarkReviewed"].Value<bool>().Should().BeTrue("Omni gates the button by the per-log flag");
				data["Log"]["ReviewedOn"].Type.Should().Be(JTokenType.Null);
				data["Log"]["Revision"].Value<int>().Should().Be(5, "the revision MarkReviewed sends back");
			});
		}

		private static StringContent Json(object value) => new StringContent(JsonConvert.SerializeObject(value), Encoding.UTF8, "application/json");
		private static async Task<JObject> Body(HttpResponseMessage response) => JObject.Parse(await response.Content.ReadAsStringAsync());
		private static JToken Prop(JObject body, string name) => body.GetValue(name, StringComparison.OrdinalIgnoreCase) ?? throw new AssertionException($"'{name}' missing from {body}");
		private static async Task Success(HttpResponseMessage response) => response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

		private async Task WithServer(Func<HttpClient, Task> test)
		{
			var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
			builder.Logging.ClearProviders();
			builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.AddHttpContextAccessor();
			builder.Services.AddLocalization();
			builder.Services.AddApiVersioning();
			const string scheme = OpenIddict.Validation.AspNetCore.OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
			builder.Services.AddAuthentication(scheme).AddScheme<AuthenticationSchemeOptions, TestAuthentication>(scheme, _ => { });
			builder.Services.AddAuthorization(options => options.AddPolicy(ResgridResources.Department_View,
				policy => policy.RequireClaim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.View)));
			builder.Services.AddControllers(options => Resgrid.Web.Services.Filters.MutationCancellationTokenBinderProvider.Register(options))
				.AddApplicationPart(typeof(ShiftLogsController).Assembly)
				.AddNewtonsoftJson(o => o.SerializerSettings.ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver());
			builder.Services.AddSingleton(_logs.Object);

			await using var app = builder.Build();
			var previous = ApiClaims._httpContextAccessor;
			ApiClaims._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			app.UseRouting();
			app.UseAuthentication();
			app.UseAuthorization();
			app.MapControllers();
			try
			{
				await app.StartAsync();
				using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
				client.DefaultRequestHeaders.Add("Test-Member", Member);
				await test(client);
			}
			finally
			{
				await app.StopAsync();
				ApiClaims._httpContextAccessor = previous;
			}
		}

		private sealed class TestAuthentication : AuthenticationHandler<AuthenticationSchemeOptions>
		{
			public TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : base(options, logger, encoder) { }

			protected override Task<AuthenticateResult> HandleAuthenticateAsync()
			{
				if (!Request.Headers.TryGetValue("Test-Member", out var user))
					return Task.FromResult(AuthenticateResult.NoResult());
				var claims = new List<Claim>
				{
					new Claim(ClaimTypes.PrimarySid, user.ToString()), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()),
					new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.View)
				};
				return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
			}
		}
	}
}
