using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.PeopleCounts;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Attributes;
using Resgrid.Web.Services.Models.v4.PeopleCounts;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;
using ApiController = Resgrid.Web.Services.Controllers.v4.PeopleCountsController;

namespace Resgrid.Tests.PeopleCounts
{
	/// <summary>
	/// The People Counts v4 API: the policies and API key scopes on each action, the request limits checked before the service, times sent
	/// with an offset arriving as UTC, rejections passed back per count, and the request carrying counts only.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class PeopleCountsApiTests
	{
		private const int DepartmentId = 7;

		private IHttpContextAccessor _previous;
		private Mock<IPeopleCountsService> _service;
		private ApiController _controller;

		[SetUp]
		public void SetUp()
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.PrimarySid, "api-user"), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString()) }, "Test"))
			};
			_previous = ApiClaims._httpContextAccessor;
			ApiClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_service = new Mock<IPeopleCountsService>();
			_controller = new ApiController(_service.Object) { ControllerContext = new ControllerContext { HttpContext = http } };
		}

		[TearDown]
		public void TearDown() => ApiClaims._httpContextAccessor = _previous;

		[Test]
		public void Each_action_has_its_policy_and_api_key_scope()
		{
			static (string Policy, string Scope) Of(string action)
			{
				var method = typeof(ApiController).GetMethod(action);
				return (method.GetCustomAttributes<AuthorizeAttribute>().Single(a => a.GetType() == typeof(AuthorizeAttribute)).Policy, method.GetCustomAttribute<DepartmentApiKeyScopeAttribute>().Scope);
			}

			Of(nameof(ApiController.SubmitCounts)).Should().Be((ResgridResources.Department_Update, DepartmentApiKeyScopes.PeopleCountsWrite));
			Of(nameof(ApiController.GetCurrentCounts)).Should().Be((ResgridResources.Department_View, DepartmentApiKeyScopes.PeopleCountsRead));
			DepartmentApiKeyScopes.All.Should().Contain(new[] { DepartmentApiKeyScopes.PeopleCountsWrite, DepartmentApiKeyScopes.PeopleCountsRead });
		}

		[Test]
		public async Task Empty_and_oversized_requests_are_refused_before_the_service()
		{
			(await _controller.SubmitCounts(null, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
			(await _controller.SubmitCounts(new SubmitPeopleCountsInput(), CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
			var tooMany = new SubmitPeopleCountsInput
			{
				Counts = Enumerable.Range(0, PeopleCountFormat.MaxReadingsPerRequest + 1).Select(_ => new PeopleCountReadingInput { Area = "hall-a", Occupancy = 1 }).ToList()
			};
			(await _controller.SubmitCounts(tooMany, CancellationToken.None)).Result.Should().BeOfType<BadRequestObjectResult>();
			_service.VerifyNoOtherCalls();
		}

		[Test]
		public async Task Counts_pass_to_the_service_as_UTC_and_rejections_come_back_per_count()
		{
			IList<PeopleCountInput> sent = null;
			_service.Setup(s => s.SubmitAsync(DepartmentId, It.IsAny<IList<PeopleCountInput>>(), PeopleCountSources.Api, "api-user", It.IsAny<CancellationToken>()))
				.Callback((int _, IList<PeopleCountInput> counts, PeopleCountSources __, string ___, CancellationToken ____) => sent = counts)
				.ReturnsAsync(new PeopleCountSubmitResult
				{
					Accepted = 1,
					Rejected = new List<PeopleCountRejection> { new PeopleCountRejection { Index = 1, Area = "nowhere", Code = PeopleCountRejectionCodes.UnknownArea, Message = "No area." } }
				});
			var input = JsonConvert.DeserializeObject<SubmitPeopleCountsInput>(
				"{\"counts\":[{\"area\":\"hall-a\",\"time\":\"2026-07-04T08:15:00-07:00\",\"minutes\":15,\"entries\":120,\"exits\":98,\"occupancy\":812," +
				"\"image\":\"data:image/png;base64,AAAA\",\"deviceId\":\"aa:bb:cc\"},{\"area\":\"nowhere\",\"time\":\"2026-07-04T15:15:00Z\",\"occupancy\":1}]}");

			var response = (await _controller.SubmitCounts(input, CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SubmitPeopleCountsResult>().Which;

			sent.Should().HaveCount(2);
			sent[0].Area.Should().Be("hall-a");
			sent[0].Time.Should().Be(new DateTime(2026, 7, 4, 15, 15, 0, DateTimeKind.Utc));
			sent[0].Time.Value.Kind.Should().Be(DateTimeKind.Utc);
			sent[0].Occupancy.Should().Be(812);
			sent[0].Entries.Should().Be(120);
			sent[0].Exits.Should().Be(98);
			sent[0].Minutes.Should().Be(15);
			response.Data.Accepted.Should().Be(1);
			response.Data.Rejected.Should().ContainSingle().Which.Code.Should().Be(PeopleCountRejectionCodes.UnknownArea);
			response.Status.Should().Be(ResponseHelperSuccess());

			// The request model has nowhere to put an image, a device or a person: unknown fields are dropped on binding.
			typeof(PeopleCountReadingInput).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(new[] { "Area", "Time", "Occupancy", "Entries", "Exits", "Minutes" });
		}

		[Test]
		public async Task Current_counts_list_every_live_area()
		{
			var hall = new PeopleCountArea { PeopleCountAreaId = 1, Code = "hall-a", Name = "Hall A", DepartmentGroupId = 12, Capacity = 1000 };
			var field = new PeopleCountArea { PeopleCountAreaId = 2, Code = "field", Name = "Field" };
			_service.Setup(s => s.GetLiveAsync(DepartmentId, It.IsAny<CancellationToken>())).ReturnsAsync(new PeopleCountLiveView
			{
				Stations = new List<PeopleCountLiveStation>
				{
					new PeopleCountLiveStation { DepartmentGroupId = 12, Name = "Convention Center", Areas = new List<PeopleCountLiveArea>
					{
						new PeopleCountLiveArea { Area = hall, StationName = "Convention Center", Occupancy = 912, OccupancyOn = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc),
							Level = PeopleCountLevels.NearlyFull, PercentOfCapacity = 91.2m, EntriesToday = 4321 }
					} },
					new PeopleCountLiveStation { Areas = new List<PeopleCountLiveArea> { new PeopleCountLiveArea { Area = field, Stale = true } } }
				}
			});

			var result = (await _controller.GetCurrentCounts(CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GetCurrentPeopleCountsResult>().Which;

			result.PageSize.Should().Be(2);
			result.Data.Select(d => d.Code).Should().Equal("hall-a", "field");
			var first = result.Data[0];
			first.StationId.Should().Be("12");
			first.StationName.Should().Be("Convention Center");
			first.Occupancy.Should().Be(912);
			first.Capacity.Should().Be(1000);
			first.PercentOfCapacity.Should().Be(91.2m);
			first.Level.Should().Be("NearlyFull");
			first.EntriesToday.Should().Be(4321);
			(result.Data[1].StationId, result.Data[1].Level, result.Data[1].Stale).Should().Be((string.Empty, string.Empty, true));
		}

		private static string ResponseHelperSuccess() => Resgrid.Web.Services.Helpers.ResponseHelper.Success;
	}
}
