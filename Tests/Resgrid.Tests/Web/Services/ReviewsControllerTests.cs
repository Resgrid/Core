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
	/// Workforce Pro SM11 Supervisor review v4 (shifts plan §11.5): real MVC routing, binding, authentication and the controller's exception filter
	/// around a mocked <see cref="IChecklistReviewService"/> (which owns the §11.3 gate). Pins that each route reaches its service method with the
	/// review, revision, note and signature, that the actor carries the department, user and ADP grant, and that a refusal is its status with the
	/// service's code (the v4 Tasks ProblemDetails shape).
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class ReviewsApiControllerTests
	{
		private const string Route = "/api/v4/Reviews/";
		private const int DepartmentId = 78;
		private const string Member = "member-2";
		private Mock<IChecklistReviewService> _reviews;

		[SetUp]
		public void SetUp() => _reviews = new Mock<IChecklistReviewService>();

		[TestCase(404, "ReviewsUnavailable")]
		[TestCase(402, "WorkforceProRequired")]
		[TestCase(403, "SeatRequired")]
		[TestCase(403, "SeparationOfDuties")]
		[TestCase(409, "Conflict")]
		[TestCase(409, "SignatureUnavailable")]
		public async Task A_service_refusal_is_its_status_with_the_code(int status, string code)
		{
			_reviews.Setup(s => s.ReturnAsync(It.IsAny<DepartmentTaskActor>(), "r1", 3, "Redo it")).ThrowsAsync(new DepartmentTaskException(status, code));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "Return", Json(new { ReviewId = "r1", Revision = 3, Note = " Redo it " }));
				((int)response.StatusCode).Should().Be(status);
				var body = await Body(response);
				Prop(body, "code").Value<string>().Should().Be(code);
				Prop(body, "type").Value<string>().Should().Be("department_task_" + code);
			});
		}

		[Test]
		public async Task The_inbox_carries_the_actor_with_the_grant_and_clamps_the_lane_size()
		{
			var actors = new List<(DepartmentTaskActor Actor, int PerLane)>();
			_reviews.Setup(s => s.GetInboxAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<int>()))
				.Callback<DepartmentTaskActor, int>((actor, perLane) => actors.Add((actor, perLane)))
				.ReturnsAsync(new ReviewInbox { Lanes = { new ReviewInboxLaneView { Lane = ReviewInboxLanes.ChecklistRuns, Count = 1, Items = { new ReviewInboxItem { Id = "r1" } } } } });

			await WithServer(async client =>
			{
				using var request = new HttpRequestMessage(HttpMethod.Get, Route + "GetInbox?perLane=5000");
				request.Headers.Add(DataProtectionController.GrantHeader, "grant-xyz");
				var response = await client.SendAsync(request);
				await Success(response);
				var data = Prop(await Body(response), "Data");
				data["Lanes"][0]["Items"][0]["Id"].Value<string>().Should().Be("r1");
			});

			actors.Should().ContainSingle();
			actors[0].PerLane.Should().Be(200);
			actors[0].Actor.DepartmentId.Should().Be(DepartmentId);
			actors[0].Actor.UserId.Should().Be(Member);
			actors[0].Actor.GrantToken.Should().Be("grant-xyz");
		}

		[Test]
		public async Task Decisions_reach_the_service_with_the_revision_note_and_signature()
		{
			_reviews.Setup(s => s.ApproveAsync(It.IsAny<DepartmentTaskActor>(), "r1", 2, "Fine", "44")).ReturnsAsync(new ChecklistReview { Id = "r1", State = 4 });
			_reviews.Setup(s => s.AcknowledgeAsync(It.IsAny<DepartmentTaskActor>(), "r2", 1, null)).ReturnsAsync(new ChecklistReview { Id = "r2", State = 2 });
			_reviews.Setup(s => s.BatchAcknowledgeAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<IReadOnlyCollection<string>>())).ReturnsAsync(3);
			_reviews.Setup(s => s.StartCorrectionAsync(It.IsAny<DepartmentTaskActor>(), "r3")).ReturnsAsync("c-new");

			await WithServer(async client =>
			{
				var approved = await client.PostAsync(Route + "Approve", Json(new { ReviewId = "r1", Revision = 2, Note = "Fine", SignatureId = " 44 " }));
				await Success(approved);
				Prop(Prop(await Body(approved), "Data") as JObject, "State").Value<int>().Should().Be(4);

				await Success(await client.PostAsync(Route + "Acknowledge", Json(new { ReviewId = "r2", Revision = 1, Note = "" })));

				var batch = await client.PostAsync(Route + "BatchAcknowledge", Json(new { ReviewIds = new[] { "a", "", "b", "c" } }));
				await Success(batch);
				Prop(Prop(await Body(batch), "Data") as JObject, "Acknowledged").Value<int>().Should().Be(3);

				var correction = await client.PostAsync(Route + "StartCorrection", Json(new { ReviewId = "r3" }));
				await Success(correction);
				Prop(Prop(await Body(correction), "Data") as JObject, "CompletionId").Value<string>().Should().Be("c-new");
			});

			_reviews.Verify(s => s.BatchAcknowledgeAsync(It.IsAny<DepartmentTaskActor>(), It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "a", "b", "c" }))), Times.Once);
		}

		[Test]
		public async Task The_completion_review_and_the_policy_round_trip()
		{
			_reviews.Setup(s => s.GetForCompletionAsync(It.IsAny<DepartmentTaskActor>(), "c1")).ReturnsAsync((ChecklistReviewView)null);
			_reviews.Setup(s => s.GetForCompletionAsync(It.IsAny<DepartmentTaskActor>(), "c2")).ReturnsAsync(new ChecklistReviewView { Review = new ChecklistReview { Id = "r2" }, CanReturn = true });
			ChecklistReviewPolicyInput saved = null;
			_reviews.Setup(s => s.SavePolicyAsync(It.IsAny<DepartmentTaskActor>(), "d1", It.IsAny<ChecklistReviewPolicyInput>()))
				.Callback((DepartmentTaskActor _, string _, ChecklistReviewPolicyInput input) => saved = input).ReturnsAsync(new ChecklistReviewPolicy { DefinitionId = "d1", Revision = 2 });

			await WithServer(async client =>
			{
				var none = await client.GetAsync(Route + "GetForCompletion?completionId=c1");
				await Success(none);
				Prop(await Body(none), "Data").Type.Should().Be(JTokenType.Null);
				var one = await client.GetAsync(Route + "GetForCompletion?completionId=c2");
				Prop(Prop(await Body(one), "Data") as JObject, "CanReturn").Value<bool>().Should().BeTrue("Omni gates each button by the per-item flags");

				var policy = await client.PostAsync(Route + "SavePolicy", Json(new { DefinitionId = "d1", Policy = 1, ReviewerKind = 3, ReviewerId = " user-5 ", DueMinutes = 45, AllowSubmitterReview = false, Revision = 1 }));
				await Success(policy);
				(await client.GetAsync(Route + "GetForCompletion")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "a completion id is required");
			});

			saved.Should().BeEquivalentTo(new ChecklistReviewPolicyInput { Policy = 1, ReviewerKind = 3, ReviewerId = "user-5", DueMinutes = 45, Revision = 1 });
		}

		[Test]
		public async Task An_anonymous_caller_is_refused()
		{
			await WithServer(async client => ((int)(await client.GetAsync(Route + "GetInbox")).StatusCode).Should().Be(401), signIn: false);
			_reviews.VerifyNoOtherCalls();
		}

		private static StringContent Json(object value) => new StringContent(JsonConvert.SerializeObject(value), Encoding.UTF8, "application/json");
		private static async Task<JObject> Body(HttpResponseMessage response) => JObject.Parse(await response.Content.ReadAsStringAsync());
		private static JToken Prop(JObject body, string name) => body.GetValue(name, StringComparison.OrdinalIgnoreCase) ?? throw new AssertionException($"'{name}' missing from {body}");
		private static async Task Success(HttpResponseMessage response) => response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

		private async Task WithServer(Func<HttpClient, Task> test, bool signIn = true)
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
				.AddApplicationPart(typeof(ReviewsController).Assembly)
				.AddNewtonsoftJson(o => o.SerializerSettings.ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver());
			builder.Services.AddSingleton(_reviews.Object);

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
				if (signIn)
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
