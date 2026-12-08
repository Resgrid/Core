using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Roster;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Shifts;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Shifts SM1 roster settings page: department admins only, validated, saved through the roster service and audited.</summary>
	[TestFixture]
	public class ShiftRosterSettingsControllerTests
	{
		private const int DepartmentId = 12;
		private const string Me = "admin-user";

		private IHttpContextAccessor _previousAccessor;
		private Mock<IRosterService> _roster;
		private Mock<IEventAggregator> _events;
		private List<AuditEvent> _audits;
		private ShiftRosterPolicy _stored;

		private ShiftRosterSettingsController Build(bool departmentAdmin)
		{
			var claims = new List<Claim>
			{
				new Claim(ClaimTypes.PrimarySid, Me),
				new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
			};
			if (departmentAdmin)
				claims.Add(new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));

			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) };
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var strings = new Mock<IStringLocalizer<Resgrid.Localization.Areas.User.Shifts.Shifts>>();
			strings.Setup(x => x[It.IsAny<string>()]).Returns((string key) => new LocalizedString(key, key));

			return new ShiftRosterSettingsController(_roster.Object, _events.Object, strings.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
		}

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;
			_stored = new ShiftRosterPolicy();
			_audits = new List<AuditEvent>();
			_roster = new Mock<IRosterService>();
			_roster.Setup(x => x.GetPolicyAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(() => _stored.Clone());
			_roster.Setup(x => x.SavePolicyAsync(DepartmentId, It.IsAny<ShiftRosterPolicy>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, ShiftRosterPolicy policy, CancellationToken __) => _stored = policy.Normalized());
			_events = new Mock<IEventAggregator>();
			_events.Setup(x => x.SendMessage(It.IsAny<AuditEvent>())).Callback((AuditEvent e) => _audits.Add(e));
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		[Test]
		public async Task Members_who_are_not_department_admins_are_turned_away()
		{
			var controller = Build(false);

			(await controller.Index()).Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");
			(await controller.Index(new RosterSettingsView { StaticCrewsOnDuty = true }, CancellationToken.None))
				.Should().BeOfType<RedirectResult>().Which.Url.Should().Be("/Public/Unauthorized");
			_roster.Verify(x => x.SavePolicyAsync(It.IsAny<int>(), It.IsAny<ShiftRosterPolicy>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task The_page_shows_the_stored_options_with_warn_as_the_default()
		{
			var result = await Build(true).Index();

			var model = result.Should().BeOfType<ViewResult>().Which.Model.Should().BeOfType<RosterSettingsView>().Subject;
			model.StaticCrewsOnDuty.Should().BeTrue("D6: static crews count by default");
			model.QualificationMode.Should().Be((int)RosterQualificationModes.Warn);
			model.QualificationModes.Select(x => x.Value).Should().Equal("0", "1", "2");
			model.QualificationModes.Single(x => x.Selected).Value.Should().Be("0");
		}

		[Test]
		public async Task Saving_stores_the_options_and_audits_before_and_after()
		{
			var result = await Build(true).Index(new RosterSettingsView
			{
				StaticCrewsOnDuty = false,
				QualificationMode = (int)RosterQualificationModes.Off,
				HideConflicts = true
			}, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>().Which.ActionName.Should().Be("Index");
			_stored.StaticCrewsOnDuty.Should().BeFalse();
			_stored.Qualification.Should().Be(RosterQualificationModes.Off);
			_stored.HideConflicts.Should().BeTrue();

			var audit = _audits.Should().ContainSingle().Subject;
			audit.Type.Should().Be(AuditLogTypes.ShiftRosterPolicyChanged);
			audit.DepartmentId.Should().Be(DepartmentId);
			audit.Before.Should().Contain("\"StaticCrewsOnDuty\":true");
			audit.After.Should().Contain("\"StaticCrewsOnDuty\":false").And.Contain("\"DepartmentId\":12");
		}

		[Test]
		public async Task An_unknown_qualification_mode_is_refused()
		{
			var controller = Build(true);

			var result = await controller.Index(new RosterSettingsView { QualificationMode = 7 }, CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			controller.ModelState.IsValid.Should().BeFalse();
			_roster.Verify(x => x.SavePolicyAsync(It.IsAny<int>(), It.IsAny<ShiftRosterPolicy>(), It.IsAny<CancellationToken>()), Times.Never);
			_audits.Should().BeEmpty();
		}

		[Test]
		public async Task A_value_that_failed_to_bind_is_not_saved_as_its_default()
		{
			var controller = Build(true);
			controller.ModelState.AddModelError(nameof(RosterSettingsView.StaticCrewsOnDuty), "The value 'maybe' is not valid.");

			var result = await controller.Index(new RosterSettingsView { StaticCrewsOnDuty = false, QualificationMode = 0 }, CancellationToken.None);

			result.Should().BeOfType<ViewResult>();
			_roster.Verify(x => x.SavePolicyAsync(It.IsAny<int>(), It.IsAny<ShiftRosterPolicy>(), It.IsAny<CancellationToken>()), Times.Never);
			_audits.Should().BeEmpty();
		}
	}
}
