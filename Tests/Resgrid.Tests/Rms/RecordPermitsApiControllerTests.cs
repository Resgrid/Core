using System.Diagnostics;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Records;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Rms
{
	/// <summary>
	/// PR #595: the v4 permit contract has none of the hot work fields (work area, operator, authorizer, fire watch type), so the v4 saves
	/// carry the stored values. They must not put back values another save committed after the controller read them.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class RecordPermitsApiControllerTests
	{
		private const int Department = 42;
		private const string Admin = "admin";
		private Mock<IRecordsPermitsService> _permits;
		private RecordPermitsController _controller;
		private Activity _activity;

		[SetUp]
		public void Setup()
		{
			_permits = new Mock<IRecordsPermitsService>();
			var cutover = new Mock<IRecordsCutoverService>();
			cutover.Setup(c => c.GetModuleStateAsync(Department, It.IsAny<bool>())).ReturnsAsync(new RecordsModuleState
			{ DepartmentId = Department, FlagEnabled = true, Activated = true, CutoverState = RmsDepartmentCutoverState.Active, LegacyWritesBlocked = true });
			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[]
			{
				new Claim(ClaimTypes.PrimarySid, Admin), new Claim(ClaimTypes.PrimaryGroupSid, Department.ToString())
			}, "test")) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };
			_activity = new Activity(nameof(RecordPermitsApiControllerTests)).Start();
			_controller = new RecordPermitsController(_permits.Object, cutover.Object) { ControllerContext = new ControllerContext { HttpContext = http } };
		}

		[TearDown] public void Cleanup() => _activity?.Stop();

		[Test]
		public async Task An_update_without_a_version_is_held_to_the_version_its_hot_work_fields_came_from()
		{
			var stored = new RmsPermit { RmsPermitId = "permit", DepartmentId = Department, RowVersion = 6, WorkArea = "Bay 4", OperatorUserId = "op", AuthorizedByUserId = "auth" };
			_permits.Setup(p => p.GetAsync(Department, Admin, "permit")).ReturnsAsync(new PermitAggregate { Permit = stored });
			RmsPermit sent = null;
			_permits.Setup(p => p.UpdateAsync(Department, Admin, It.IsAny<RmsPermit>(), It.IsAny<CancellationToken>()))
				.Callback((int d, string u, RmsPermit p, CancellationToken c) => sent = p).ReturnsAsync((int d, string u, RmsPermit p, CancellationToken c) => p);

			await _controller.Update(new PermitInput { PermitId = "permit", RowVersion = 0, ApplicantName = "Edited" }, CancellationToken.None);

			sent.RowVersion.Should().Be(6, "the service then refuses the save if the permit moved on after this read");
			sent.WorkArea.Should().Be("Bay 4"); sent.OperatorUserId.Should().Be("op"); sent.AuthorizedByUserId.Should().Be("auth");

			await _controller.Update(new PermitInput { PermitId = "permit", RowVersion = 4, ApplicantName = "Edited" }, CancellationToken.None);
			sent.RowVersion.Should().Be(4, "a version the client sent is checked as sent");
		}

		[Test]
		public async Task A_type_save_keeps_the_watch_link_inside_the_service()
		{
			_permits.Setup(p => p.SaveTypeKeepingWatchLinkAsync(Department, Admin, It.IsAny<RmsPermitType>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int d, string u, RmsPermitType t, CancellationToken c) => t);

			await _controller.SaveType(new PermitTypeData { PermitTypeId = "type", Name = "Hot work", IsActive = true }, CancellationToken.None);

			_permits.Verify(p => p.SaveTypeKeepingWatchLinkAsync(Department, Admin, It.Is<RmsPermitType>(t => t.RmsPermitTypeId == "type" && t.FireWatchTypeId == null), It.IsAny<CancellationToken>()), Times.Once);
			_permits.Verify(p => p.SaveTypeAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<RmsPermitType>(), It.IsAny<CancellationToken>()), Times.Never);
			_permits.Verify(p => p.GetTypesAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never, "no read-then-write of the link in the controller");
		}
	}
}
