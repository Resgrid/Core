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
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// Workforce Pro SM7 time and pay on v4 (shifts plan §4.7-§4.17): real MVC routing, binding and the controller's exception filter around a
	/// mocked <see cref="IWorkforcePayService"/> (which owns every gate). Sign-off commands reach the service with the card and its revision (a
	/// missing revision is 400 before the service) and the caller's protected-data grant header; a refusal is its status with the service's code
	/// (and validation codes); the member's own punch is an Api punch (or a Mobile punch from the Resgrid apps) at the server's clock while a
	/// correction is a Supervisor punch at the given time; excluding a line, the comp election and a finding override reach the service with
	/// their card; an export batch downloads as its file with its checksum.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class TimePayApiTests
	{
		private const string Route = "/api/v4/TimePay/";
		private const int DepartmentId = 77;
		private const string Member = "member-1";
		private const string CardId = "8d1f6b2a-3c4e-4f50-9a1b-2c3d4e5f6a7b";
		private Mock<IWorkforcePayService> _pay;
		/// <summary>The second factor this session completed (none unless a test supplies one); read by the payroll export's step-up.</summary>
		private Resgrid.Model.Security.MfaEvidence _secondFactor;
		private const string SessionId = "session-1";
		private const string SessionHeader = "Test-Session";

		[SetUp]
		public void SetUp()
		{
			_pay = new Mock<IWorkforcePayService>();
			_secondFactor = null;
		}

		private static WorkforceTimecardDetailView Card(int state, int revision) => new WorkforceTimecardDetailView
		{
			Timecard = new WorkforceTimecard { Id = CardId, DepartmentId = DepartmentId, UserId = Member, State = state, Revision = revision, TotalHours = 48m },
			IsOwn = true
		};

		[Test]
		public async Task Submit_reaches_the_service_with_the_card_its_revision_and_the_grant_and_answers_the_card()
		{
			var actors = new List<WorkforcePayActor>();
			_pay.Setup(s => s.SubmitTimecardAsync(It.IsAny<WorkforcePayActor>(), CardId, 3)).Callback<WorkforcePayActor, string, int>((actor, _, _) => actors.Add(actor))
				.ReturnsAsync(Card((int)TimecardStates.Submitted, 4));

			await WithServer(async client =>
			{
				using var request = new HttpRequestMessage(HttpMethod.Post, Route + "SubmitTimecard") { Content = Json(new { TimecardId = CardId, Revision = 3 }) };
				request.Headers.Add(DataProtectionController.GrantHeader, "grant-token");
				var response = await client.SendAsync(request);
				await Success(response);
				response.Headers.CacheControl?.NoStore.Should().BeTrue();
				var body = await Body(response);
				Prop(body, "ContractVersion").Value<int>().Should().Be(1);
				var card = Prop(body, "Data")["Timecard"];
				card["State"].Value<int>().Should().Be((int)TimecardStates.Submitted);
				card["Revision"].Value<int>().Should().Be(4);
			});

			actors.Should().ContainSingle(a => a.DepartmentId == DepartmentId && a.UserId == Member && a.GrantToken == "grant-token");
		}

		[TestCase("SubmitTimecard")]
		[TestCase("ApproveTimecard")]
		[TestCase("ReturnTimecard")]
		public async Task A_sign_off_without_a_card_or_a_revision_is_invalid_before_the_service(string action)
		{
			await WithServer(async client =>
			{
				var noRevision = await client.PostAsync(Route + action, Json(new { TimecardId = CardId, Reason = "Missing callback" }));
				((int)noRevision.StatusCode).Should().Be(400);
				Prop(await Body(noRevision), "code").Value<string>().Should().Be("InvalidInput");
				var noCard = await client.PostAsync(Route + action, Json(new { Revision = 3, Reason = "Missing callback" }));
				((int)noCard.StatusCode).Should().Be(400);
			});

			_pay.Verify(s => s.SubmitTimecardAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
			_pay.Verify(s => s.ApproveTimecardAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
			_pay.Verify(s => s.ReturnTimecardAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
		}

		[TestCase(404, "PayUnavailable")]
		[TestCase(402, "WorkforceProRequired")]
		[TestCase(403, "SeatRequired")]
		[TestCase(403, "PermissionRequired")]
		[TestCase(403, "SeparationOfDuties")]
		[TestCase(409, "Conflict")]
		[TestCase(409, "InvalidState")]
		public async Task A_refused_approval_is_its_status_with_the_code(int status, string code)
		{
			_pay.Setup(s => s.ApproveTimecardAsync(It.IsAny<WorkforcePayActor>(), CardId, 3)).ThrowsAsync(new WorkforcePayException(status, code));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "ApproveTimecard", Json(new { TimecardId = CardId, Revision = 3 }));

				((int)response.StatusCode).Should().Be(status);
				var body = await Body(response);
				Prop(body, "code").Value<string>().Should().Be(code);
				Prop(body, "type").Value<string>().Should().Be("time_pay_" + code);
			});
		}

		[Test]
		public async Task A_rejected_line_carries_the_validation_codes()
		{
			_pay.Setup(s => s.SaveEntryAsync(It.IsAny<WorkforcePayActor>(), CardId, It.IsAny<WorkforceTimeEntryInput>()))
				.ThrowsAsync(new WorkforcePayException(400, "InvalidInput", new[] { "HoursRequired", "PayCodeRequired" }));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "SaveEntry", Json(new { TimecardId = CardId, Entry = new { WorkDate = "2026-12-01" } }));

				((int)response.StatusCode).Should().Be(400);
				Prop(await Body(response), "errors").Values<string>().Should().Equal("HoursRequired", "PayCodeRequired");
			});
		}

		[Test]
		public async Task The_members_own_punch_is_an_api_punch_at_the_server_clock_and_a_correction_is_a_supervisor_punch_at_its_time()
		{
			var inputs = new List<WorkforcePunchInput>();
			_pay.Setup(s => s.PunchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<WorkforcePunchInput>())).Callback<WorkforcePayActor, WorkforcePunchInput>((_, input) => inputs.Add(input))
				.ReturnsAsync(new WorkforcePunchStatus { Enabled = true, ClockedIn = true });

			await WithServer(async client =>
			{
				await Success(await client.PostAsync(Route + "Punch", Json(new { Kind = (int)TimePunchKinds.In, PunchedOnLocal = "2026-12-01T06:00:00", Latitude = 39.5m })));
				await Success(await client.PostAsync(Route + "Punch", Json(new
				{
					UserId = "member-2", Kind = (int)TimePunchKinds.Out, PunchedOnLocal = "2026-12-02T07:30:00", Reason = "Forgot to clock out"
				})));
			});

			inputs.Should().HaveCount(2);
			inputs[0].UserId.Should().BeNull();
			inputs[0].Source.Should().Be((int)TimePunchSources.Api);
			inputs[0].PunchedOnLocal.Should().BeNull("a member cannot choose their own punch time");
			inputs[0].Latitude.Should().Be(39.5m);
			inputs[1].UserId.Should().Be("member-2");
			inputs[1].Source.Should().Be((int)TimePunchSources.Supervisor);
			inputs[1].PunchedOnLocal.Should().Be(new DateTime(2026, 12, 2, 7, 30, 0));
			inputs[1].Reason.Should().Be("Forgot to clock out");
		}

		[TestCase((int)TimePunchSources.Mobile, (int)TimePunchSources.Mobile)]
		[TestCase((int)TimePunchSources.Api, (int)TimePunchSources.Api)]
		[TestCase((int)TimePunchSources.Web, (int)TimePunchSources.Api)]
		[TestCase((int)TimePunchSources.Kiosk, (int)TimePunchSources.Api)]
		[TestCase((int)TimePunchSources.Supervisor, (int)TimePunchSources.Api)]
		[TestCase(99, (int)TimePunchSources.Api)]
		public async Task The_members_own_punch_may_say_mobile_and_any_other_source_is_an_api_punch(int requested, int recorded)
		{
			var inputs = new List<WorkforcePunchInput>();
			_pay.Setup(s => s.PunchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<WorkforcePunchInput>())).Callback<WorkforcePayActor, WorkforcePunchInput>((_, input) => inputs.Add(input))
				.ReturnsAsync(new WorkforcePunchStatus { Enabled = true, ClockedIn = true });

			await WithServer(async client => await Success(await client.PostAsync(Route + "Punch", Json(new { Kind = (int)TimePunchKinds.In, Source = requested }))));

			inputs.Should().ContainSingle(i => i.Source == recorded && i.UserId == null && i.PunchedOnLocal == null);
		}

		[Test]
		public async Task A_correction_stays_a_supervisor_punch_whatever_source_it_names()
		{
			var inputs = new List<WorkforcePunchInput>();
			_pay.Setup(s => s.PunchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<WorkforcePunchInput>())).Callback<WorkforcePayActor, WorkforcePunchInput>((_, input) => inputs.Add(input))
				.ReturnsAsync(new WorkforcePunchStatus { Enabled = true });

			await WithServer(async client => await Success(await client.PostAsync(Route + "Punch", Json(new
			{
				UserId = "member-2", Kind = (int)TimePunchKinds.In, PunchedOnLocal = "2026-12-02T06:58:00", Source = (int)TimePunchSources.Mobile, Reason = "Missed punch"
			}))));

			inputs.Should().ContainSingle(i => i.Source == (int)TimePunchSources.Supervisor && i.UserId == "member-2");
		}

		[Test]
		public async Task Excluding_a_line_the_comp_election_and_a_finding_override_reach_the_service_with_their_card()
		{
			_pay.Setup(s => s.ExcludeEntryAsync(It.IsAny<WorkforcePayActor>(), CardId, "entry-1", true, "Entered twice")).ReturnsAsync(Card((int)TimecardStates.Open, 5));
			_pay.Setup(s => s.ExcludeEntryAsync(It.IsAny<WorkforcePayActor>(), CardId, "entry-1", false, null)).ReturnsAsync(Card((int)TimecardStates.Open, 6));
			_pay.Setup(s => s.SetCompElectionAsync(It.IsAny<WorkforcePayActor>(), CardId, 6.5m)).ReturnsAsync(Card((int)TimecardStates.Open, 7));
			_pay.Setup(s => s.OverrideFindingAsync(It.IsAny<WorkforcePayActor>(), CardId, "102:20261204", "Mutual aid recall")).ReturnsAsync(Card((int)TimecardStates.Submitted, 8));

			await WithServer(async client =>
			{
				var excluded = await client.PostAsync(Route + "ExcludeEntry", Json(new { TimecardId = CardId, EntryId = "entry-1", Excluded = true, Reason = "Entered twice" }));
				await Success(excluded);
				Prop(await Body(excluded), "Data")["Timecard"]["Revision"].Value<int>().Should().Be(5);
				await Success(await client.PostAsync(Route + "ExcludeEntry", Json(new { TimecardId = CardId, EntryId = "entry-1", Excluded = false })));
				await Success(await client.PostAsync(Route + "SetCompElection", Json(new { TimecardId = CardId, Hours = 6.5m })));
				var overridden = await client.PostAsync(Route + "OverrideFinding", Json(new { TimecardId = CardId, FindingKey = "102:20261204", Reason = "Mutual aid recall" }));
				await Success(overridden);
				Prop(await Body(overridden), "Data")["Timecard"]["State"].Value<int>().Should().Be((int)TimecardStates.Submitted);
			});

			_pay.Verify(s => s.ExcludeEntryAsync(It.IsAny<WorkforcePayActor>(), CardId, "entry-1", true, "Entered twice"), Times.Once);
			_pay.Verify(s => s.ExcludeEntryAsync(It.IsAny<WorkforcePayActor>(), CardId, "entry-1", false, null), Times.Once);
			_pay.Verify(s => s.SetCompElectionAsync(It.IsAny<WorkforcePayActor>(), CardId, 6.5m), Times.Once);
			_pay.Verify(s => s.OverrideFindingAsync(It.IsAny<WorkforcePayActor>(), CardId, "102:20261204", "Mutual aid recall"), Times.Once);
		}

		[TestCase("ExcludeEntry", "{\"TimecardId\":\"" + CardId + "\"}")]
		[TestCase("ExcludeEntry", "{\"EntryId\":\"entry-1\",\"Excluded\":true,\"Reason\":\"Twice\"}")]
		[TestCase("SetCompElection", "{\"TimecardId\":\"" + CardId + "\"}")]
		[TestCase("SetCompElection", "{\"Hours\":4}")]
		[TestCase("OverrideFinding", "{\"TimecardId\":\"" + CardId + "\",\"Reason\":\"Recall\"}")]
		[TestCase("OverrideFinding", "{\"FindingKey\":\"102:20261204\",\"Reason\":\"Recall\"}")]
		public async Task A_card_command_without_its_card_line_hours_or_finding_is_invalid_before_the_service(string action, string body)
		{
			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + action, new StringContent(body, Encoding.UTF8, "application/json"));

				((int)response.StatusCode).Should().Be(400);
				Prop(await Body(response), "code").Value<string>().Should().Be("InvalidInput");
			});

			_pay.Verify(s => s.ExcludeEntryAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never);
			_pay.Verify(s => s.SetCompElectionAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<decimal>()), Times.Never);
			_pay.Verify(s => s.OverrideFindingAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[TestCase(409, "CompTimeUnavailable")]
		[TestCase(403, "PermissionRequired")]
		public async Task A_refused_comp_election_is_its_status_with_the_code(int status, string code)
		{
			_pay.Setup(s => s.SetCompElectionAsync(It.IsAny<WorkforcePayActor>(), CardId, 2m)).ThrowsAsync(new WorkforcePayException(status, code));

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "SetCompElection", Json(new { TimecardId = CardId, Hours = 2m }));

				((int)response.StatusCode).Should().Be(status);
				Prop(await Body(response), "code").Value<string>().Should().Be(code);
			});
		}

		[Test]
		public async Task A_correction_without_its_time_is_invalid_before_the_service_and_a_void_needs_none()
		{
			_pay.Setup(s => s.PunchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<WorkforcePunchInput>())).ReturnsAsync(new WorkforcePunchStatus { Enabled = true });

			await WithServer(async client =>
			{
				var missing = await client.PostAsync(Route + "Punch", Json(new { UserId = "member-2", Kind = (int)TimePunchKinds.Out, ReplacesPunchId = "punch-1", Reason = "Wrong time" }));
				((int)missing.StatusCode).Should().Be(400);
				Prop(await Body(missing), "code").Value<string>().Should().Be("InvalidInput");
				_pay.Verify(s => s.PunchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<WorkforcePunchInput>()), Times.Never);

				await Success(await client.PostAsync(Route + "Punch", Json(new { UserId = "member-2", Kind = (int)TimePunchKinds.Out, ReplacesPunchId = "punch-1", Void = true, Reason = "Duplicate" })));
			});

			_pay.Verify(s => s.PunchAsync(It.IsAny<WorkforcePayActor>(), It.Is<WorkforcePunchInput>(i => i.Void && i.PunchedOnLocal == null)), Times.Once);
		}

		[TestCase("GenerateTimecards")]
		[TestCase("LockPeriod")]
		[TestCase("CreateExportBatch")]
		public async Task A_period_command_without_its_date_is_invalid_before_the_service(string action)
		{
			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + action, Json(new { ProfileId = "profile-1", PayCalendarId = "calendar-1" }));

				((int)response.StatusCode).Should().Be(400);
				Prop(await Body(response), "code").Value<string>().Should().Be("InvalidInput");
			});

			_pay.Verify(s => s.GenerateTimecardsAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_pay.Verify(s => s.LockPeriodAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
			_pay.Verify(s => s.CreateExportBatchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>()), Times.Never);
		}

		[Test]
		public async Task A_period_command_reaches_the_service_with_its_date()
		{
			_pay.Setup(s => s.LockPeriodAsync(It.IsAny<WorkforcePayActor>(), "calendar-1", new DateTime(2026, 12, 1))).ReturnsAsync(4);

			await WithServer(async client =>
			{
				var response = await client.PostAsync(Route + "LockPeriod", Json(new { PayCalendarId = "calendar-1", PeriodDate = "2026-12-01" }));
				await Success(response);
				Prop(await Body(response), "Data").Value<int>().Should().Be(4);
			});
		}

		[Test]
		public async Task Punches_and_balances_default_to_the_caller()
		{
			_pay.Setup(s => s.GetPunchesAsync(It.IsAny<WorkforcePayActor>(), Member, It.IsAny<DateTime>(), It.IsAny<DateTime>())).ReturnsAsync(new List<WorkforceTimePunch>());
			_pay.Setup(s => s.GetLedgerAsync(It.IsAny<WorkforcePayActor>(), Member, null)).ReturnsAsync(new WorkforceAccrualLedgerView());

			await WithServer(async client =>
			{
				await Success(await client.GetAsync(Route + "GetPunches?from=2026-12-01&to=2026-12-07"));
				await Success(await client.GetAsync(Route + "GetBalances"));
			});

			_pay.Verify(s => s.GetPunchesAsync(It.IsAny<WorkforcePayActor>(), Member, new DateTime(2026, 12, 1), new DateTime(2026, 12, 7)), Times.Once);
			_pay.Verify(s => s.GetLedgerAsync(It.IsAny<WorkforcePayActor>(), Member, null), Times.Once);
		}

		[Test]
		public async Task An_export_batch_download_without_a_recent_second_factor_is_refused_before_the_service()
		{
			await WithServer(async client =>
			{
				client.DefaultRequestHeaders.Add(SessionHeader, "1");
				var response = await client.GetAsync(Route + "DownloadExportBatch/batch-1");

				((int)response.StatusCode).Should().Be(403);
				Prop(await Body(response), "type").Value<string>().Should().Be("step_up_required");
			});

			_pay.Verify(s => s.DownloadExportBatchAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task An_export_batch_downloads_as_its_file_with_its_checksum()
		{
			_secondFactor = new Resgrid.Model.Security.MfaEvidence
			{
				UserId = Member, SessionKey = Resgrid.Model.Security.MfaEvidence.TrackedSessionKey(SessionId), Method = 1, VerifiedOnUtc = DateTime.UtcNow.AddSeconds(-5)
			};
			var content = Encoding.UTF8.GetBytes("EmployeeId,PayCode,Hours\r\nE100,REG,40\r\n");
			_pay.Setup(s => s.DownloadExportBatchAsync(It.IsAny<WorkforcePayActor>(), "batch-1")).ReturnsAsync(new WorkforcePayrollExportFile
			{
				BatchId = "batch-1", FileName = "payroll-2026-12-01.csv", ContentType = "text/csv", Content = content, Checksum = "abc123"
			});

			await WithServer(async client =>
			{
				client.DefaultRequestHeaders.Add(SessionHeader, "1");
				var response = await client.GetAsync(Route + "DownloadExportBatch/batch-1");
				await Success(response);
				response.Content.Headers.ContentType?.MediaType.Should().Be("text/csv");
				response.Content.Headers.ContentDisposition?.FileName.Trim('"').Should().Be("payroll-2026-12-01.csv");
				response.Headers.GetValues("X-Resgrid-Checksum").Should().ContainSingle("abc123");
				(await response.Content.ReadAsByteArrayAsync()).Should().Equal(content);
			});
		}

		/// <summary>
		/// Owner rule 2026-12-08: Workforce Pro never calculates pay. The timecard, the board and the labor cost report carry hours × rate as an
		/// estimated labor cost and never a gross pay, pay components, employer cost or loaded cost; a pay line carries its rate and estimated cost.
		/// </summary>
		[Test]
		public async Task Money_on_the_wire_is_an_estimated_labor_cost_never_gross_pay_components_employer_or_loaded_cost()
		{
			var card = Card((int)TimecardStates.Open, 2);
			card.Money = new WorkforceTimecardMoney { Currency = "USD", BaseRate = 20m, RateSource = "member", EstimatedLaborCost = 860m };
			card.Lines.Add(new WorkforcePayLineView { Date = new DateTime(2026, 12, 1), PayCodeCode = "REG", Hours = 40m, Rate = 20m, EstimatedCost = 800m });
			card.Lines.Add(new WorkforcePayLineView { Date = new DateTime(2026, 12, 2), PayCodeCode = "OT", Hours = 2m, Rate = 30m, EstimatedCost = 60m });
			_pay.Setup(s => s.GetTimecardAsync(It.IsAny<WorkforcePayActor>(), CardId)).ReturnsAsync(card);
			_pay.Setup(s => s.GetBoardAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<string>(), It.IsAny<DateTime?>())).ReturnsAsync(new WorkforceTimecardBoardView
			{
				MoneyVisible = true, Rows = new List<WorkforceTimecardBoardRow> { new WorkforceTimecardBoardRow { UserId = Member, TimecardId = CardId, TotalHours = 42m, EstimatedLaborCost = 860m } }
			});
			_pay.Setup(s => s.GetLaborCostReportAsync(It.IsAny<WorkforcePayActor>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>())).ReturnsAsync(new WorkforceLaborCostReport
			{
				CostsIncluded = true, Totals = new WorkforceLaborCostRow { Key = "total", TotalHours = 42m, EstimatedLaborCost = 860m, EstimatedPremiumCost = 60m }
			});
			var removed = new[] { "GrossPay", "PremiumPay", "PayComponents", "EmployerCost", "LoadedCost", "LegacyEstimatedLaborCost" };

			await WithServer(async client =>
			{
				var timecard = await client.GetAsync(Route + "GetTimecard/" + CardId);
				await Success(timecard);
				var data = (JObject)Prop(await Body(timecard), "Data");
				var money = (JObject)data["Money"];
				money["EstimatedLaborCost"].Value<decimal>().Should().Be(860m);
				money["BaseRate"].Value<decimal>().Should().Be(20m);
				money.Properties().Select(p => p.Name).Should().NotContain(removed);
				var lines = ((JArray)data["Lines"]).Cast<JObject>().ToList();
				lines.Select(l => l["EstimatedCost"].Value<decimal>()).Should().Equal(800m, 60m);
				lines.Should().OnlyContain(l => l.Property("Amount") == null, "a pay line's hours × rate is an estimated cost, not an amount");

				var board = await client.GetAsync(Route + "GetBoard");
				await Success(board);
				var row = (JObject)Prop(await Body(board), "Data")["Rows"][0];
				row["EstimatedLaborCost"].Value<decimal>().Should().Be(860m);
				row.Properties().Select(p => p.Name).Should().NotContain(removed);

				var report = await client.GetAsync(Route + "GetLaborCost?from=2026-12-01&to=2026-12-14");
				await Success(report);
				var totals = (JObject)Prop(await Body(report), "Data")["Totals"];
				totals["EstimatedLaborCost"].Value<decimal>().Should().Be(860m);
				totals["EstimatedPremiumCost"].Value<decimal>().Should().Be(60m);
				totals.Properties().Select(p => p.Name).Should().NotContain(removed);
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
				.AddApplicationPart(typeof(TimePayController).Assembly)
				.AddNewtonsoftJson(o => o.SerializerSettings.ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver());
			builder.Services.AddSingleton(_pay.Object);
			// Step-up (shifts plan §12.4): approval needs no step-up here (rule off, no session); the payroll export's ProtectedData step-up has no
			// evidence and no grant, so it refuses unless a test supplies one.
			var stepUpPolicy = new Mock<IStepUpPolicyService>();
			stepUpPolicy.Setup(p => p.GetRuleAsync(It.IsAny<int>(), It.IsAny<Resgrid.Model.Security.StepUpArea>(), It.IsAny<System.Threading.CancellationToken>()))
				.ReturnsAsync(new Resgrid.Model.Security.StepUpRule { Required = false });
			builder.Services.AddSingleton(stepUpPolicy.Object);
			builder.Services.AddSingleton(Resgrid.Tests.Security.StepUpTestPolicies.Capabilities());
			var evidence = new Mock<IMfaEvidenceService>();
			evidence.Setup(e => e.GetLatestSecondFactorAsync(Member, Resgrid.Model.Security.MfaEvidence.TrackedSessionKey(SessionId), 1, It.IsAny<System.Threading.CancellationToken>()))
				.ReturnsAsync(() => _secondFactor);
			builder.Services.AddSingleton(evidence.Object);
			var mfaPolicy = new Mock<IMfaPolicyService>();
			mfaPolicy.Setup(m => m.IsEvidenceAcceptedAsync(DepartmentId, Resgrid.Model.Security.MfaMethodScope.Adp, It.IsAny<Resgrid.Model.Security.MfaEvidence>(),
				It.IsAny<System.Threading.CancellationToken>())).ReturnsAsync(true);
			builder.Services.AddSingleton(mfaPolicy.Object);
			builder.Services.AddSingleton(Mock.Of<IProtectedDataGrantService>());
			builder.Services.AddSingleton(Mock.Of<IDepartmentDataProtectionService>());
			builder.Services.AddSingleton(Mock.Of<IMfaCredentialStateService>());

			await using var app = builder.Build();
			var previous = ApiClaims._httpContextAccessor;
			ApiClaims._httpContextAccessor = app.Services.GetRequiredService<IHttpContextAccessor>();
			app.UseRouting();
			// The validated session the real pipeline leaves for the step-up checks, for a request that asks for one (the approval tests run without
			// a session, where the Signatures step-up does not apply).
			app.Use(async (context, next) =>
			{
				if (context.Request.Headers.ContainsKey(SessionHeader))
					context.Items[Resgrid.Model.Security.ProtectedGrantSessionContext.HttpItemKey] =
						new Resgrid.Model.Security.ProtectedGrantSessionContext { SessionId = SessionId, AuthenticationGeneration = 1 };
				await next();
			});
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
