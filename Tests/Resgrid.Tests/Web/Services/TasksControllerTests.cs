using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Workforce Pro SM10a Tasks v4 (shifts plan §11.4 "v4"): real MVC routing, binding, authentication and the controller's exception filter
	/// around a mocked <see cref="IDepartmentTasksService"/> (which owns the §11.3 gate). Pins that each route reaches its service method with
	/// the task, revision and note, that the actor carries the department, user and ADP grant, and that a refusal is its status with the
	/// service's code.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class TasksControllerTests
	{
		private const string Route = "/api/v4/Tasks/";
		private const int DepartmentId = 77;
		private const string Member = "member-1";
		private Mock<IDepartmentTasksService> _tasks;

		[SetUp]
		public void SetUp() => _tasks = new Mock<IDepartmentTasksService>();

		[TestCase(404, "TasksUnavailable")]
		[TestCase(402, "WorkforceProRequired")]
		[TestCase(403, "SeatRequired")]
		[TestCase(403, "PermissionRequired")]
		[TestCase(403, "SeparationOfDuties")]
		[TestCase(409, "Conflict")]
		[TestCase(400, "InvalidTransition")]
		[TestCase(404, "TaskNotFound")]
		public async Task A_service_refusal_is_its_status_with_the_code(int status, string code)
		{
			_tasks.Setup(s => s.ClaimAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3)).ThrowsAsync(new DepartmentTaskException(status, code));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "Claim", Json(new { TaskId = "t1", Revision = 3 }));

				((int)response.StatusCode).Should().Be(status);
				var body = await Body(response);
				Prop(body, "code").Value<string>().Should().Be(code);
				Prop(body, "type").Value<string>().Should().Be("department_task_" + code);
				Prop(body, "status").Value<int>().Should().Be(status);
				Prop(body, "IsRedacted").Value<bool>().Should().BeFalse();
			});
		}

		[Test]
		public async Task A_missing_grant_reads_as_protected_data_required_and_redacted()
		{
			_tasks.Setup(s => s.GetAsync(It.IsAny<DepartmentTaskActor>(), "t1")).ThrowsAsync(new DepartmentTaskException(403, "ProtectedDataRequired"));

			await WithServer(async client =>
			{
				var response = await client.GetAsync(Route + "GetTask/t1");

				response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
				var body = await Body(response);
				Prop(body, "type").Value<string>().Should().Be("protected_data_required");
				Prop(body, "code").Value<string>().Should().Be("ProtectedDataRequired");
				Prop(body, "IsRedacted").Value<bool>().Should().BeTrue();
			});
		}

		[Test]
		public async Task The_actor_carries_the_department_user_grant_and_request_metadata()
		{
			var actors = new List<DepartmentTaskActor>();
			_tasks.Setup(s => s.GetAsync(It.IsAny<DepartmentTaskActor>(), "t1"))
				.Callback<DepartmentTaskActor, string>((actor, _) => actors.Add(actor))
				.ReturnsAsync(new DepartmentTaskDetail { Task = new DepartmentTaskSummary { Id = "t1" }, Can = new DepartmentTaskPermissions { CanClaim = true } });

			await WithServer(async client =>
			{
				client.DefaultRequestHeaders.UserAgent.ParseAdd("OmniTest/1.0");
				using (var request = new HttpRequestMessage(HttpMethod.Get, Route + "GetTask/t1"))
				{
					request.Headers.Add(DataProtectionController.GrantHeader, "grant-abc");
					var response = await client.SendAsync(request);
					await Success(response);
					var data = Prop(await Body(response), "Data");
					data["Can"]["CanClaim"].Value<bool>().Should().BeTrue("Omni gates each button by the per-item flags");
				}

				await Success(await client.GetAsync(Route + "GetTask/t1"));
			});

			actors.Should().HaveCount(2);
			actors[0].DepartmentId.Should().Be(DepartmentId);
			actors[0].UserId.Should().Be(Member);
			actors[0].GrantToken.Should().Be("grant-abc");
			actors[0].IpAddress.Should().NotBeNullOrWhiteSpace();
			actors[0].UserAgent.Should().Contain("OmniTest/1.0");
			actors[1].GrantToken.Should().BeNull("no header is no grant, never an empty token");
		}

		[Test]
		public async Task Each_step_reaches_its_service_method_with_the_task_revision_and_note()
		{
			var claimed = new DepartmentTaskSummary { Id = "t1", Revision = 4, State = (int)DepartmentTaskStates.InProgress };
			_tasks.Setup(s => s.ClaimAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3)).ReturnsAsync(claimed);
			var steps = new[] { "Claim", "Release", "Start", "Block", "Unblock", "Complete", "Verify", "Return", "Cancel", "Reopen" };

			await WithServer(async client =>
			{
				foreach (var step in steps)
				{
					var response = await client.PostAsync(Route + step, Json(new { TaskId = "t1", Revision = 3, Note = step + " note" }));
					await Success(response);
					if (step == "Claim")
						Prop(await Body(response), "Data")["Revision"].Value<int>().Should().Be(4);
				}
			});

			_tasks.Verify(s => s.ClaimAsync(It.Is<DepartmentTaskActor>(a => a.DepartmentId == DepartmentId && a.UserId == Member), "t1", 3), Times.Once);
			_tasks.Verify(s => s.ReleaseAsync(It.Is<DepartmentTaskActor>(a => a.DepartmentId == DepartmentId && a.UserId == Member), "t1", 3), Times.Once);
			_tasks.Verify(s => s.StartAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3), Times.Once);
			_tasks.Verify(s => s.BlockAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3, "Block note"), Times.Once);
			_tasks.Verify(s => s.UnblockAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3), Times.Once);
			// SM10b: Complete carries the session's signature proof (a category may ask for a signature); the note rides the completion input.
			_tasks.Verify(s => s.CompleteAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3,
				It.Is<DepartmentTaskCompletionInput>(i => i.Note == "Complete note" && i.Proof != null && i.Proof.UserId == Member && i.File == null), It.IsAny<CancellationToken>()), Times.Once);
			_tasks.Verify(s => s.VerifyAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3), Times.Once);
			_tasks.Verify(s => s.ReturnAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3, "Return note"), Times.Once);
			_tasks.Verify(s => s.CancelAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3, "Cancel note"), Times.Once);
			_tasks.Verify(s => s.ReopenAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3, "Reopen note"), Times.Once);
			_tasks.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Sm10b_routes_reach_their_service_methods()
		{
			_tasks.Setup(s => s.GetFileAsync(It.IsAny<DepartmentTaskActor>(), "f1")).ReturnsAsync(new DepartmentTaskFileDownload { FileName = "gauge.png", ContentType = "image/png", Data = new byte[] { 1, 2, 3 } });

			await WithServer(async client =>
			{
				using (var form = new MultipartFormDataContent())
				{
					form.Add(new StringContent("t1"), "TaskId"); form.Add(new StringContent("3"), "Revision"); form.Add(new StringContent("Replaced"), "Note");
					var file = new ByteArrayContent(new byte[] { 9, 9 }); file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
					form.Add(file, "File", "after.png");
					await Success(await client.PostAsync(Route + "CompleteWithFile", form));
				}
				using (var form = new MultipartFormDataContent())
				{
					form.Add(new StringContent("t1"), "TaskId"); form.Add(new StringContent("Before"), "Note");
					var file = new ByteArrayContent(new byte[] { 7 }); file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
					form.Add(file, "File", "manual.pdf");
					await Success(await client.PostAsync(Route + "AttachFile", form));
				}
				var download = await client.GetAsync(Route + "GetFile/f1");
				await Success(download);
				(await download.Content.ReadAsByteArrayAsync()).Should().Equal(1, 2, 3);
				download.Content.Headers.ContentType.MediaType.Should().Be("image/png");

				await Success(await client.PostAsync(Route + "Promote", Json(new { TaskId = "t1", Revision = 3, Note = "To maintenance" })));
				await Success(await client.PostAsync(Route + "SkipOccurrence", Json(new { TaskId = "t2", Revision = 1 })));
				await Success(await client.PostAsync(Route + "Bulk", Json(new { Action = 2, Note = "Duplicate", Items = new[] { new { TaskId = "a", Revision = 1 }, new { TaskId = "b", Revision = 2 } } })));
				await Success(await client.PostAsync(Route + "SaveRecurrence", Json(new { RecurrenceId = "", Recurrence = new { Title = "Weekly check", Frequency = 3, TimesOfDay = "08:00" } })));
				await Success(await client.PostAsync(Route + "SetRecurrenceActive", Json(new { RecurrenceId = "r1", Revision = 2, Active = false })));
				await Success(await client.GetAsync(Route + "GetLinkedTasks?sourceKind=4&sourceRef=501"));
				await Success(await client.GetAsync(Route + "GetCompletionReport?fromUtc=2026-11-01T00:00:00Z&untilUtc=2026-12-01T00:00:00Z&groupBy=2"));
			});

			_tasks.Verify(s => s.CompleteAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3,
				It.Is<DepartmentTaskCompletionInput>(i => i.Note == "Replaced" && i.File != null && i.File.FileName == "after.png" && i.File.ContentType == "image/png" && i.File.Data.Length == 2 && i.Proof != null),
				It.IsAny<CancellationToken>()), Times.Once);
			_tasks.Verify(s => s.AttachFileAsync(It.IsAny<DepartmentTaskActor>(), "t1", It.Is<DepartmentTaskFileUpload>(u => u.FileName == "manual.pdf"), "Before", It.IsAny<CancellationToken>()), Times.Once);
			_tasks.Verify(s => s.PromoteAsync(It.IsAny<DepartmentTaskActor>(), "t1", 3, "To maintenance"), Times.Once);
			_tasks.Verify(s => s.SkipOccurrenceAsync(It.IsAny<DepartmentTaskActor>(), "t2", 1, null), Times.Once);
			_tasks.Verify(s => s.BulkAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskBulkInput>(b => b.Action == 2 && b.Items.Count == 2 && b.Items[1].Revision == 2 && b.Note == "Duplicate")), Times.Once);
			_tasks.Verify(s => s.SaveRecurrenceAsync(It.IsAny<DepartmentTaskActor>(), null, It.Is<DepartmentTaskRecurrenceInput>(r => r.Title == "Weekly check" && r.Frequency == 3)), Times.Once);
			_tasks.Verify(s => s.SetRecurrenceActiveAsync(It.IsAny<DepartmentTaskActor>(), "r1", 2, false), Times.Once);
			_tasks.Verify(s => s.GetLinkedTasksAsync(It.IsAny<DepartmentTaskActor>(), 4, "501"), Times.Once);
			_tasks.Verify(s => s.GetReportAsync(It.IsAny<DepartmentTaskActor>(), It.Is<DepartmentTaskReportQuery>(q => q.GroupBy == 2 && q.FromUtc.Month == 11)), Times.Once);
		}

		[Test]
		public async Task Reassign_edit_and_comment_reach_their_service_methods()
		{
			await WithServer(async client =>
			{
				await Success(await client.PostAsync(Route + "Reassign", Json(new { TaskId = "t1", Revision = 5, AudienceKind = (int)DepartmentTaskAudienceKinds.Role, AudienceId = "12" })));
				await Success(await client.PostAsync(Route + "EditTask", Json(new { TaskId = "t1", Revision = 6, Title = "Replace hose", Description = "Engine 1", Priority = 3, CategoryId = "c1" })));
				await Success(await client.PostAsync(Route + "Comment", Json(new { TaskId = "t1", Note = "Ordered" })));
			});

			_tasks.Verify(s => s.ReassignAsync(It.IsAny<DepartmentTaskActor>(), "t1", 5, (int)DepartmentTaskAudienceKinds.Role, "12"), Times.Once);
			_tasks.Verify(s => s.EditAsync(It.IsAny<DepartmentTaskActor>(), "t1",
				It.Is<DepartmentTaskEdit>(e => e.Revision == 6 && e.Title == "Replace hose" && e.Description == "Engine 1" && e.Priority == 3 && e.CategoryId == "c1")), Times.Once);
			_tasks.Verify(s => s.CommentAsync(It.IsAny<DepartmentTaskActor>(), "t1", "Ordered"), Times.Once);
			_tasks.Verify(s => s.GetAsync(It.IsAny<DepartmentTaskActor>(), "t1"), Times.Once, "a comment returns the task with its timeline");
		}

		[Test]
		public async Task A_task_without_an_audience_is_the_members_own_and_the_write_runs_to_completion()
		{
			var inputs = new List<(DepartmentTaskInput Input, CancellationToken Token)>();
			_tasks.Setup(s => s.CreateAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskInput>(), It.IsAny<CancellationToken>()))
				.Callback<DepartmentTaskActor, DepartmentTaskInput, CancellationToken>((_, input, token) => inputs.Add((input, token)))
				.ReturnsAsync(new DepartmentTaskSummary { Id = "t9" });
			var requestId = Guid.NewGuid().ToString("D");

			await WithServer(async client =>
			{
				await Success(await client.PostAsync(Route + "CreateTask", Json(new { Title = "Check SCBA", DueOn = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc), RequestId = requestId })));
				await Success(await client.PostAsync(Route + "CreateTask", Json(new { Title = "Truck check", AudienceKind = (int)DepartmentTaskAudienceKinds.Unit, AudienceId = "5", CallId = 42 })));
			});

			inputs.Should().HaveCount(2);
			inputs[0].Input.AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Person);
			inputs[0].Input.AudienceId.Should().Be(Member, "D35: a member's own task needs no seat");
			inputs[0].Input.SourceKind.Should().Be((int)DepartmentTaskSourceKinds.Manual);
			inputs[0].Input.RequestId.Should().Be(requestId);
			inputs[0].Input.Title.Should().Be("Check SCBA");
			inputs[0].Token.CanBeCanceled.Should().BeFalse("a client that drops its connection must not leave a half-written task");
			inputs[1].Input.AudienceKind.Should().Be((int)DepartmentTaskAudienceKinds.Unit);
			inputs[1].Input.AudienceId.Should().Be("5");
			inputs[1].Input.CallId.Should().Be(42);
		}

		[Test]
		public async Task My_tasks_maps_lane_states_and_paging_and_refuses_the_board_lane()
		{
			var queries = new List<DepartmentTaskQuery>();
			_tasks.Setup(s => s.ListAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskQuery>()))
				.Callback<DepartmentTaskActor, DepartmentTaskQuery>((_, query) => queries.Add(query))
				.ReturnsAsync(new DepartmentTaskPage { Items = new List<DepartmentTaskSummary> { new DepartmentTaskSummary { Id = "t1" } }, Total = 1 });

			await WithServer(async client =>
			{
				var mine = await client.GetAsync(Route + "GetMyTasks");
				await Success(mine);
				Prop(await Body(mine), "PageSize").Value<int>().Should().Be(1);

				await Success(await client.GetAsync(Route + "GetMyTasks?lane=2&states=1&states=3&categoryId=c1&overdueOnly=true&skip=-5&take=500"));

				var board = await client.GetAsync(Route + "GetMyTasks?lane=4");
				board.StatusCode.Should().Be(HttpStatusCode.BadRequest);
				Prop(await Body(board), "code").Value<string>().Should().Be("InvalidInput");
			});

			queries.Should().HaveCount(2, "the board lane is refused before the service is asked");
			queries[0].Lane.Should().Be(DepartmentTaskLanes.Mine);
			queries[0].States.Should().BeNull("no states means open work plus Done awaiting verification");
			queries[0].Take.Should().Be(50);
			queries[1].Lane.Should().Be(DepartmentTaskLanes.MyAudiences);
			queries[1].States.Should().Equal(1, 3);
			queries[1].CategoryId.Should().Be("c1");
			queries[1].OverdueOnly.Should().BeTrue();
			queries[1].Skip.Should().Be(0);
			queries[1].Take.Should().Be(TasksController.MaxTake);
		}

		[Test]
		public async Task The_board_and_the_reads_reach_their_service_methods()
		{
			var queries = new List<DepartmentTaskQuery>();
			_tasks.Setup(s => s.ListAsync(It.IsAny<DepartmentTaskActor>(), It.IsAny<DepartmentTaskQuery>()))
				.Callback<DepartmentTaskActor, DepartmentTaskQuery>((_, query) => queries.Add(query))
				.ReturnsAsync(new DepartmentTaskPage());
			_tasks.Setup(s => s.GetBoardCountsAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(new DepartmentTaskBoardCounts { Overdue = 3, NeedsOwner = 1 });
			_tasks.Setup(s => s.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(new DepartmentTaskModuleAccess { Offered = true, Writable = true, HoldsSeat = true, HasManagePermission = true });
			_tasks.Setup(s => s.GetCategoriesAsync(It.IsAny<DepartmentTaskActor>(), true)).ReturnsAsync(new List<DepartmentTaskCategory> { new DepartmentTaskCategory { Id = "c1", Name = "Maintenance" } });
			_tasks.Setup(s => s.GetRecordWorkAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync(new List<DepartmentTaskRecordWorkItem> { new DepartmentTaskRecordWorkItem { AssignmentId = "a1" } });

			await WithServer(async client =>
			{
				await Success(await client.GetAsync(Route + "GetBoard?states=3&audienceKind=2&audienceId=12&overdueOnly=true&take=20&skip=40"));

				var counts = await client.GetAsync(Route + "GetBoardCounts");
				await Success(counts);
				Prop(await Body(counts), "Data")["Overdue"].Value<int>().Should().Be(3);

				var access = await client.GetAsync(Route + "GetAccess");
				await Success(access);
				Prop(await Body(access), "Data")["CanManage"].Value<bool>().Should().BeTrue();

				var categories = await client.GetAsync(Route + "GetCategories?includeArchived=true");
				await Success(categories);
				Prop(await Body(categories), "PageSize").Value<int>().Should().Be(1);

				var recordWork = await client.GetAsync(Route + "GetRecordWork");
				await Success(recordWork);
				Prop(await Body(recordWork), "Data")[0]["AssignmentId"].Value<string>().Should().Be("a1");
			});

			queries.Should().ContainSingle();
			queries[0].Lane.Should().Be(DepartmentTaskLanes.Board);
			queries[0].States.Should().Equal(3);
			queries[0].AudienceKind.Should().Be(2);
			queries[0].AudienceId.Should().Be("12");
			queries[0].OverdueOnly.Should().BeTrue();
			queries[0].Skip.Should().Be(40);
			queries[0].Take.Should().Be(20);
			_tasks.Verify(s => s.GetCategoriesAsync(It.IsAny<DepartmentTaskActor>(), true), Times.Once);
		}

		[Test]
		public async Task A_missing_body_or_task_id_is_invalid_input_and_never_reaches_the_service()
		{
			await WithServer(async client =>
			{
				foreach (var step in new[] { "Claim", "Complete", "Reassign", "Comment", "EditTask" })
				{
					var response = await client.PostAsync(Route + step, Json(new { Revision = 1 }));
					response.StatusCode.Should().Be(HttpStatusCode.BadRequest, step);
					Prop(await Body(response), "code").Value<string>().Should().Be("InvalidInput", step);
				}

				var empty = await client.PostAsync(Route + "CreateTask", new StringContent("null", Encoding.UTF8, "application/json"));
				empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
			});

			_tasks.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Tasks_need_a_signed_in_department_member()
		{
			await WithServer(async client =>
			{
				using (var anonymous = new HttpRequestMessage(HttpMethod.Get, Route + "GetAccess"))
				{
					anonymous.Headers.Remove("Test-Member");
					(await client.SendAsync(anonymous)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
				}
			}, signIn: false);

			await WithServer(async client =>
			{
				client.DefaultRequestHeaders.Add("Test-No-Department-View", "true");
				(await client.GetAsync(Route + "GetAccess")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
			});

			_tasks.VerifyNoOtherCalls();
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
				.AddApplicationPart(typeof(TasksController).Assembly)
				.AddNewtonsoftJson(o => o.SerializerSettings.ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver());
			builder.Services.AddSingleton(_tasks.Object);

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
				var claims = new List<Claim> { new Claim(ClaimTypes.PrimarySid, user.ToString()), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) };
				if (Request.Headers["Test-No-Department-View"] != "true")
					claims.Add(new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.View));
				return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
			}
		}
	}

	/// <summary>
	/// The navigation-level Workforce Pro rights on Security/GetCurrentUsersRights (shifts plan §12.4 rule 7): TasksOffered,
	/// HoldsWorkforceProSeat and CanManageTasks from the Tasks module access, failing closed without failing the rights call.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class SecurityControllerWorkforceProRightsTests
	{
		private const int DepartmentId = 10;
		private const string UserId = "officer-1";

		[TearDown]
		public void TearDown() => ApiClaims._httpContextAccessor = null;

		[TestCase(true, true, true, true, true, true, true)]
		[TestCase(true, true, true, false, true, true, false)]
		[TestCase(true, false, true, true, true, false, false)]
		[TestCase(true, true, false, true, true, true, false)]
		[TestCase(false, true, true, true, false, false, false)]
		public async Task The_rights_carry_the_tasks_access(bool offered, bool holdsSeat, bool writable, bool managePermission, bool expectOffered, bool expectSeat, bool expectManage)
		{
			var tasks = new Mock<IDepartmentTasksService>();
			tasks.Setup(x => x.GetAccessAsync(It.Is<DepartmentTaskActor>(a => a.DepartmentId == DepartmentId && a.UserId == UserId)))
				.ReturnsAsync(new DepartmentTaskModuleAccess { Offered = offered, HoldsSeat = holdsSeat, Writable = writable, ReadOnly = !writable, HasManagePermission = managePermission });

			var result = await CreateController(tasks.Object).GetCurrentUsersRights();

			result.Value.Data.TasksOffered.Should().Be(expectOffered);
			result.Value.Data.HoldsWorkforceProSeat.Should().Be(expectSeat);
			result.Value.Data.CanManageTasks.Should().Be(expectManage);
		}

		[Test]
		public async Task A_failing_access_read_fails_closed_and_the_rights_still_answer()
		{
			var tasks = new Mock<IDepartmentTasksService>();
			tasks.Setup(x => x.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ThrowsAsync(new InvalidOperationException("billing down"));

			var result = await CreateController(tasks.Object).GetCurrentUsersRights();

			result.Value.Should().NotBeNull();
			result.Value.Data.DepartmentId.Should().Be(DepartmentId.ToString());
			result.Value.Data.TasksOffered.Should().BeFalse();
			result.Value.Data.HoldsWorkforceProSeat.Should().BeFalse();
			result.Value.Data.CanManageTasks.Should().BeFalse();
		}

		[Test]
		public async Task A_tasks_refusal_or_no_access_reads_as_not_offered()
		{
			var refused = new Mock<IDepartmentTasksService>();
			refused.Setup(x => x.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ThrowsAsync(new DepartmentTaskException(404, "TasksUnavailable"));
			(await CreateController(refused.Object).GetCurrentUsersRights()).Value.Data.TasksOffered.Should().BeFalse();

			var none = new Mock<IDepartmentTasksService>();
			none.Setup(x => x.GetAccessAsync(It.IsAny<DepartmentTaskActor>())).ReturnsAsync((DepartmentTaskModuleAccess)null);
			(await CreateController(none.Object).GetCurrentUsersRights()).Value.Data.CanManageTasks.Should().BeFalse();
		}

		private static SecurityController CreateController(IDepartmentTasksService tasks)
		{
			var httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, UserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			ApiClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, Code = "ABCD", Name = "Station 9" });
			departments.Setup(x => x.GetDepartmentMemberAsync(UserId, DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentMember { UserId = UserId, DepartmentId = DepartmentId });

			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(x => x.GetRolesForUserAsync(UserId, DepartmentId)).ReturnsAsync(new List<PersonnelRole>());

			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetProfileByUserIdAsync(UserId, It.IsAny<bool>()))
				.ReturnsAsync(new UserProfile { UserId = UserId, FirstName = "Matt", LastName = "Casey" });

			return new SecurityController(departments.Object, Mock.Of<IDepartmentGroupsService>(), Mock.Of<IPermissionsService>(), roles.Object, profiles.Object,
				Mock.Of<INovuProvider>(), tasks, Mock.Of<ITimeOffService>(), Mock.Of<IShiftTradeLedgerService>(), Mock.Of<IRecallService>(), Mock.Of<IVacancyService>())
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext }
			};
		}
	}
}
