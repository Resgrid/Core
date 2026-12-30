using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Security
{
	/// <summary>A department's directory manages its own membership, not the account, and never removes the department's managing member.</summary>
	[TestFixture]
	public class ScimMemberRulesTests
	{
		private const int Dept = 63;
		private const string Member = "scim-member";
		private const string Owner = "scim-owner";

		private Mock<IDepartmentsService> _departments;
		private Mock<IUserProfileService> _profiles;
		private Dictionary<string, DepartmentMember> _members;
		private ScimController _controller;

		[SetUp]
		public void SetUp()
		{
			_members = new[] { Member, Owner }.ToDictionary(id => id, id => new DepartmentMember { DepartmentId = Dept, UserId = id });
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, Code = "SCIM1", ManagingUserId = Owner });
			_departments.Setup(d => d.IsMemberOfDepartmentAsync(Dept, It.IsAny<string>())).ReturnsAsync(true);
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string id, int _, bool _) => _members[id]);
			_profiles = new Mock<IUserProfileService>();
			_profiles.Setup(p => p.GetProfileByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()))
				.ReturnsAsync((string id, bool _) => new UserProfile { UserId = id, FirstName = "Own", LastName = "Name" });
			_profiles.Setup(p => p.GetSelectedUserProfilesAsync(It.IsAny<List<string>>()))
				.ReturnsAsync((List<string> ids) => ids.Select(id => new UserProfile { UserId = id, FirstName = "F-" + id }).ToList());
			var sso = new Mock<IDepartmentSsoService>();
			sso.Setup(s => s.ValidateScimBearerTokenAndGetConfigAsync("token", Dept, "SCIM1", It.IsAny<CancellationToken>()))
				.ReturnsAsync(new DepartmentSsoConfig { DepartmentId = Dept, DepartmentSsoConfigId = "cfg" });
			var users = new Mock<UserManager<IdentityUser>>(Mock.Of<IUserStore<IdentityUser>>(), null, null, null, null, null, null, null, null);
			users.Setup(u => u.FindByIdAsync(It.IsAny<string>())).ReturnsAsync((string id) => new IdentityUser { Id = id, UserName = id, Email = id + "@example.com" });

			var http = new DefaultHttpContext();
			http.Request.Headers["Authorization"] = "Bearer token";
			http.Connection.RemoteIpAddress = IPAddress.Loopback;
			_controller = new ScimController(sso.Object, _departments.Object, _profiles.Object, Mock.Of<ISystemAuditsService>(), users.Object,
				Mock.Of<IExternalIdentityLinkService>(), Mock.Of<IUserSessionService>(), Mock.Of<ILimitsService>(), Mock.Of<IMemberProvisioningService>())
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
		}

		private static ScimPatchRequest Deactivate() =>
			new ScimPatchRequest { Operations = new List<ScimPatchOperation> { new ScimPatchOperation { Op = "replace", Path = "active", Value = "false" } } };

		private static JObject Body(IActionResult result) => JObject.FromObject(result.Should().BeOfType<OkObjectResult>().Subject.Value);

		[Test]
		public async Task The_managing_member_cannot_be_disabled_or_removed()
		{
			foreach (var result in new[]
			{
				await _controller.PatchUser(Owner, Dept, Deactivate()),
				await _controller.ReplaceUser(Owner, Dept, new ScimUserResource { UserName = Owner, Active = false }),
				await _controller.DeleteUser(Owner, Dept)
			})
				result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

			_departments.Verify(d => d.SaveDepartmentMemberAsync(It.IsAny<DepartmentMember>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task Anyone_else_can_still_be_disabled_and_reads_back_as_inactive()
		{
			Body(await _controller.PatchUser(Member, Dept, Deactivate())).Value<bool>("active").Should().BeFalse();

			_members[Member].IsDisabled.Should().BeTrue();
			Body(await _controller.GetUser(Member, Dept)).Value<bool>("active").Should().BeFalse();
		}

		[TestCase("{\"Operations\":[{\"op\":\"replace\",\"value\":{\"active\":false}}]}", true)]
		[TestCase("{\"Operations\":[{\"op\":\"Replace\",\"path\":\"active\",\"value\":\"False\"}]}", true)]
		[TestCase("{\"Operations\":[{\"op\":\"replace\",\"value\":{\"displayName\":\"New Name\"}}]}", false)]
		public async Task A_deactivation_is_applied_in_every_form_a_directory_sends_it(string body, bool disabled)
		{
			await _controller.PatchUser(Member, Dept, Newtonsoft.Json.JsonConvert.DeserializeObject<ScimPatchRequest>(body));

			(_members[Member].IsDisabled == true).Should().Be(disabled);
		}

		[Test]
		public async Task Removing_the_active_attribute_does_not_enable_a_disabled_member()
		{
			_members[Member].IsDisabled = true;

			await _controller.PatchUser(Member, Dept, new ScimPatchRequest { Operations = new List<ScimPatchOperation> { new ScimPatchOperation { Op = "Remove", Path = "active" } } });

			_members[Member].IsDisabled.Should().BeTrue();
		}

		[Test]
		public async Task The_managing_member_is_protected_from_a_deactivation_without_a_path()
		{
			var request = new ScimPatchRequest { Operations = new List<ScimPatchOperation> { new ScimPatchOperation { Op = "replace", Value = JObject.Parse("{\"active\":false}") } } };

			(await _controller.PatchUser(Owner, Dept, request)).Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
		}

		[TestCase(true, 0)]
		[TestCase(false, 1)]
		public async Task A_directory_renames_only_an_account_that_is_the_departments_alone(bool shared, int saves)
		{
			_departments.Setup(d => d.IsAccountSharedOutsideDepartmentAsync(Dept, Member)).ReturnsAsync(shared);

			await _controller.ReplaceUser(Member, Dept, new ScimUserResource { UserName = Member, Name = new ScimName { GivenName = "Directory", FamilyName = "Choice" } });

			_profiles.Verify(p => p.SaveProfileAsync(Dept, It.Is<UserProfile>(x => x.FirstName == "Directory"), It.IsAny<CancellationToken>()), Times.Exactly(saves));
		}

		[Test]
		public async Task The_list_pages_in_a_stable_order_and_reads_only_the_pages_profiles()
		{
			_departments.Setup(d => d.GetAllUsersForDepartment(Dept, It.IsAny<bool>(), It.IsAny<bool>()))
				.ReturnsAsync(new[] { "c", "a", "d", "b" }.Select(id => new IdentityUser { Id = id, UserName = id }).ToList());

			var body = Body(await _controller.GetUsers(Dept, startIndex: 3, count: 1));

			body.Value<int>("totalResults").Should().Be(4);
			body["Resources"].Select(r => r.Value<string>("id")).Should().Equal("c");
			_profiles.Verify(p => p.GetSelectedUserProfilesAsync(It.Is<List<string>>(ids => ids.SequenceEqual(new[] { "c" }))), Times.Once);
			_profiles.Verify(p => p.GetProfileByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
		}
	}
}
