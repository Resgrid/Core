using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using ApiClaims = Resgrid.Web.ServicesCore.Helpers.ClaimsAuthorizationHelper;
using File = System.IO.File;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>
	/// v4 Avatars/Upload and Avatars/Crop let the write through when the id was the caller's own or the caller held
	/// the department admin claim, and never asked whether the target was in the caller's department: an admin of
	/// any department could overwrite any user's avatar, and any admin could write any image type for any id. Both
	/// now check the target first, as the MVC ProfileController does: an avatar follows the EditUserProfile rule
	/// (CanUserEditProfileAsync) and a blank id is refused, with a 401 as before. Only avatars live here: the old
	/// department image type (2) never had a store (ImageService throws for it), and the department logo is the
	/// one Department > Profile uploads, so Upload answers 400 for any other type and Get answers 404.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class AvatarsControllerAuthorizationTests
	{
		private const int DepartmentId = 77;
		private const string Me = "caller";
		private const string ManagedMember = "managed-member";
		private const string OtherDepartmentMember = "other-department-member";

		private Mock<Resgrid.Model.Services.IAuthorizationService> _authorization;
		private Mock<IImageService> _images;
		private DefaultHttpContext _http;
		private AvatarsController _controller;
		private IHttpContextAccessor _previousAccessor;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ApiClaims._httpContextAccessor;

			// Both mocks are strict: an authorization question or an image read/write the test did not expect throws.
			_authorization = new Mock<Resgrid.Model.Services.IAuthorizationService>(MockBehavior.Strict);
			_authorization.Setup(a => a.CanUserEditProfileAsync(Me, DepartmentId, Me)).ReturnsAsync(true);
			_authorization.Setup(a => a.CanUserEditProfileAsync(Me, DepartmentId, ManagedMember)).ReturnsAsync(true);
			_authorization.Setup(a => a.CanUserEditProfileAsync(Me, DepartmentId, OtherDepartmentMember)).ReturnsAsync(false);
			_images = new Mock<IImageService>(MockBehavior.Strict);

			SignIn();
		}

		[TearDown]
		public void TearDown() => ApiClaims._httpContextAccessor = _previousAccessor;

		#region Upload

		[TestCase(null)]
		[TestCase((int)ImageTypes.Avatar)]
		public async Task Upload_refuses_another_departments_user_even_for_a_department_admin(int? type)
		{
			// The department admin claim used to be enough on its own; the target's department now decides.
			SignIn(departmentAdmin: true, connectUpdate: true);
			AttachImage();

			(await _controller.Upload(OtherDepartmentMember, type)).Should().BeOfType<UnauthorizedResult>();

			_authorization.Verify(a => a.CanUserEditProfileAsync(Me, DepartmentId, OtherDepartmentMember), Times.Once);
			_images.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task Upload_refuses_before_reading_the_posted_file()
		{
			// No file at all: a refused caller gets the 401, not the 400 a missing file would give.
			(await _controller.Upload(OtherDepartmentMember, null)).Should().BeOfType<UnauthorizedResult>();

			_images.Invocations.Should().BeEmpty();
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("   ")]
		public async Task Upload_refuses_an_avatar_without_a_target_before_asking_authorization(string id)
		{
			AttachImage();

			(await _controller.Upload(id, null)).Should().BeOfType<UnauthorizedResult>();

			_authorization.Invocations.Should().BeEmpty();
			_images.Invocations.Should().BeEmpty();
		}

		[TestCase(Me, null, TestName = "Upload_saves_your_own_avatar")]
		[TestCase(Me, (int)ImageTypes.Avatar, TestName = "Upload_saves_your_own_avatar_with_an_explicit_type")]
		[TestCase(ManagedMember, null, TestName = "Upload_lets_an_admin_replace_a_member_of_their_own_department")]
		public async Task Upload_saves_an_avatar_the_caller_may_edit(string target, int? type)
		{
			SignIn(departmentAdmin: target != Me);
			AttachImage();
			ExpectSave(ImageTypes.Avatar, target);

			var result = await _controller.Upload(target, type);

			StatusOf(result).Should().Be("success");
			_authorization.Verify(a => a.CanUserEditProfileAsync(Me, DepartmentId, target), Times.Once);
			_images.VerifyAll();
		}

		[TestCase((int)ImageTypes.Department, TestName = "Upload_refuses_the_retired_department_image_type_even_for_an_admin_with_connect_update")]
		[TestCase(0)]
		[TestCase(3)]
		[TestCase(99)]
		[TestCase(-1)]
		public async Task Upload_takes_only_avatars(int type)
		{
			SignIn(departmentAdmin: true, connectUpdate: true);
			AttachImage();

			// Ids that would pass any owner rule (the caller, the caller's department): the type alone decides, and
			// the answer points at Department > Profile, where the department logo is uploaded.
			foreach (var id in new[] { Me, DepartmentId.ToString() })
			{
				var result = await _controller.Upload(id, type);

				result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().BeOfType<string>()
					.Which.Should().Contain("Department > Profile");
			}

			_authorization.Invocations.Should().BeEmpty();
			_images.Invocations.Should().BeEmpty();
		}

		#endregion Upload

		#region Get

		[TestCase(null)]
		[TestCase((int)ImageTypes.Avatar)]
		public async Task Get_serves_an_avatar(int? type)
		{
			var png = AvatarsApiHarness.Png(2, 2);
			_images.Setup(i => i.GetImageAsync(ImageTypes.Avatar, Me)).ReturnsAsync(png);

			var result = await _controller.Get(Me, type);

			result.Should().BeOfType<FileContentResult>().Which.FileContents.Should().Equal(png);
		}

		[TestCase((int)ImageTypes.Department, TestName = "Get_answers_404_for_the_retired_department_image_type")]
		[TestCase(0)]
		[TestCase(99)]
		public async Task Get_answers_404_for_anything_but_an_avatar(int type)
		{
			// The department type used to reach ImageService, which throws for it (a 500 on an anonymous endpoint).
			(await _controller.Get(DepartmentId.ToString(), type)).Should().BeOfType<NotFoundResult>();

			_images.Invocations.Should().BeEmpty();
		}

		#endregion Get

		#region Crop

		[Test]
		public async Task Crop_refuses_another_departments_user_even_for_a_department_admin()
		{
			SignIn(departmentAdmin: true, connectUpdate: true);

			(await _controller.Crop(CropOf(OtherDepartmentMember))).Should().BeOfType<UnauthorizedResult>();

			_authorization.Verify(a => a.CanUserEditProfileAsync(Me, DepartmentId, OtherDepartmentMember), Times.Once);
			_images.Invocations.Should().BeEmpty("a refused crop neither reads nor writes the avatar");
		}

		[Test]
		public async Task Crop_reads_the_member_when_the_url_also_carries_a_type()
		{
			var crop = CropOf(OtherDepartmentMember);
			crop.imgUrl += "&type=1";

			(await _controller.Crop(crop)).Should().BeOfType<UnauthorizedResult>();
			_authorization.Verify(a => a.CanUserEditProfileAsync(It.IsAny<string>(), It.IsAny<int>(), OtherDepartmentMember), Times.AtLeastOnce);
		}

		[Test]
		public async Task Crop_checks_the_member_the_url_names_not_the_urls_host()
		{
			var crop = CropOf(OtherDepartmentMember);
			crop.imgUrl = $"https://resgridapi.test.attacker.example/api/v4/Avatars/Get?id={OtherDepartmentMember}";

			(await _controller.Crop(crop)).Should().BeOfType<UnauthorizedResult>();

			_images.Invocations.Should().BeEmpty();
		}

		[TestCase(Me, TestName = "Crop_saves_your_own_avatar")]
		[TestCase(ManagedMember, TestName = "Crop_lets_an_admin_crop_a_member_of_their_own_department")]
		public async Task Crop_saves_an_avatar_the_caller_may_edit(string target)
		{
			SignIn(departmentAdmin: target != Me);
			_images.Setup(i => i.GetImageAsync(ImageTypes.Avatar, target)).ReturnsAsync(AvatarsApiHarness.Png(8, 8));
			ExpectSave(ImageTypes.Avatar, target);

			var result = await _controller.Crop(CropOf(target));

			StatusOf(result).Should().Be("success");
			_authorization.Verify(a => a.CanUserEditProfileAsync(Me, DepartmentId, target), Times.Once);
			_images.VerifyAll();
		}

		[Test]
		public async Task Crop_only_ever_writes_an_avatar()
		{
			// A department image URL (id=77&type=2) is read as the avatar of member "77": no such member, so refused, and Crop never asks for or saves a department image whatever the URL says.
			_authorization.Setup(a => a.CanUserEditProfileAsync(Me, DepartmentId, "77")).ReturnsAsync(false);
			SignIn(departmentAdmin: true, connectUpdate: true);
			var crop = CropOf(Me);
			crop.imgUrl = "https://resgridapi.test/api/v4/Avatars/Get?id=77&type=2";

			(await _controller.Crop(crop)).Should().BeOfType<UnauthorizedResult>();

			_images.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task Crop_refuses_an_image_url_with_no_member_id()
		{
			var crop = CropOf(Me);
			crop.imgUrl = "https://resgridapi.test/api/v4/Avatars/Get";

			(await _controller.Crop(crop)).Should().BeOfType<UnauthorizedResult>();

			_authorization.Invocations.Should().BeEmpty();
			_images.Invocations.Should().BeEmpty();
		}

		private static IEnumerable<TestCaseData> MalformedCrops()
		{
			yield return new TestCaseData(null).SetName("Crop_rejects_a_missing_body");
			yield return new TestCaseData(new CropRequest { imgUrl = null }).SetName("Crop_rejects_a_missing_image_url");
			yield return new TestCaseData(new CropRequest { imgUrl = "not a url" }).SetName("Crop_rejects_a_relative_or_garbled_image_url");
		}

		[TestCaseSource(nameof(MalformedCrops))]
		public async Task Crop_rejects_malformed_requests_before_touching_anything(CropRequest crop)
		{
			(await _controller.Crop(crop)).Should().BeOfType<BadRequestResult>();

			_authorization.Invocations.Should().BeEmpty();
			_images.Invocations.Should().BeEmpty();
		}

		#endregion Crop

		#region Surface

		[TestCase(nameof(AvatarsController.Upload), typeof(HttpPostAttribute))]
		[TestCase(nameof(AvatarsController.Crop), typeof(HttpPutAttribute))]
		public void Image_writes_need_a_bearer_token(string action, Type verb)
		{
			var method = typeof(AvatarsController).GetMethods().Single(m => m.Name == action);

			method.GetCustomAttribute(verb).Should().NotBeNull();
			method.GetCustomAttributes<AuthorizeAttribute>().Should().Contain(a =>
				a.AuthenticationSchemes == OpenIddict.Validation.AspNetCore.OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
			method.GetCustomAttribute<AllowAnonymousAttribute>().Should().BeNull();
		}

		[Test]
		public void The_authorization_service_comes_through_the_constructor()
		{
			typeof(AvatarsController).GetConstructors().Should().ContainSingle()
				.Which.GetParameters().Select(p => p.ParameterType).Should().Contain(typeof(Resgrid.Model.Services.IAuthorizationService));
		}

		[Test]
		public void The_connect_profile_shows_the_department_profile_logo_instead_of_the_dead_croppic_uploader()
		{
			var root = RepositoryRoot();
			var view = File.ReadAllText(Path.Combine(root, "Web", "Resgrid.Web", "Areas", "User", "Views", "Connect", "Profile.cshtml"));
			var controller = File.ReadAllText(Path.Combine(root, "Web", "Resgrid.Web", "Areas", "User", "Controllers", "ConnectController.cs"));

			// The uploader posted to a v3 API that does not exist, with a malformed ?id=X?type=2 query.
			view.Should().NotContain("croppic", "the department logo is uploaded in Department > Profile");
			view.Should().NotContain("Avatars/");
			view.Should().MatchRegex(@"asp-controller=""Department""\s+asp-action=""Profile""");

			// The logo shown is Department > Profile's thumbnail rendition, not an avatar looked up by department id.
			controller.Should().NotContain("Avatars/Get");
			controller.Should().Contain("\"ProfileMedia\", \"Department\"");
			controller.Should().Contain("DepartmentProfileMediaKind.Thumbnail");
		}

		#endregion Surface

		#region Helpers

		private void SignIn(bool departmentAdmin = false, bool connectUpdate = false) =>
			(_controller, _http) = AvatarsApiHarness.SignIn(Me, DepartmentId, departmentAdmin, connectUpdate, _authorization.Object, _images.Object);

		private void AttachImage() => AvatarsApiHarness.AttachImage(_http);

		private void ExpectSave(ImageTypes type, string id) =>
			_images.Setup(i => i.SaveImageAsync(type, id, It.Is<byte[]>(b => b != null && b.Length > 0), It.IsAny<CancellationToken>())).ReturnsAsync(true);

		private static CropRequest CropOf(string userId) => AvatarsApiHarness.CropOf(userId);

		private static string StatusOf(ActionResult result)
		{
			var value = result.Should().BeOfType<CreatedAtActionResult>().Which.Value;
			return value.GetType().GetProperty("status")!.GetValue(value) as string;
		}

		private static string RepositoryRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			directory.Should().NotBeNull("the tests must be able to find the repository root");
			return directory!.FullName;
		}

		#endregion Helpers
	}

	/// <summary>
	/// The same v4 avatar Upload and Crop run against the real AuthorizationService.CanUserEditProfileAsync rather
	/// than a mock, so the people who may replace an avatar through the API are the ones EditUserProfile allows:
	/// yourself, a department admin for a member of their own department, and a group admin for a member of their
	/// own group. A plain member, a group admin outside their group and an admin reaching into another department
	/// are refused, whatever admin claim the token carries.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class AvatarsControllerProfileEditRuleTests
	{
		private const int DepartmentId = 77;
		private const int OtherDepartmentId = 78;
		private const string DeptAdmin = "dept-admin";
		private const string GroupAdmin = "group-admin";
		private const string GroupMember = "group-member";
		private const string Peer = "peer";
		private const string Outsider = "outsider";

		private Mock<IImageService> _images;
		private Resgrid.Services.AuthorizationService _authorization;
		private IHttpContextAccessor _previousAccessor;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ApiClaims._httpContextAccessor;

			var department = new Department
			{
				DepartmentId = DepartmentId,
				ManagingUserId = "owner",
				Members = new List<DepartmentMember>
				{
					new DepartmentMember { DepartmentId = DepartmentId, UserId = DeptAdmin, IsAdmin = true },
					new DepartmentMember { DepartmentId = DepartmentId, UserId = GroupAdmin },
					new DepartmentMember { DepartmentId = DepartmentId, UserId = GroupMember },
					new DepartmentMember { DepartmentId = DepartmentId, UserId = Peer }
				}
			};
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(department);
			foreach (var member in department.Members)
				departments.Setup(d => d.GetAllDepartmentsForUserAsync(member.UserId)).ReturnsAsync(new List<DepartmentMember> { member });
			departments.Setup(d => d.GetAllDepartmentsForUserAsync(Outsider))
				.ReturnsAsync(new List<DepartmentMember> { new DepartmentMember { DepartmentId = OtherDepartmentId, UserId = Outsider } });

			var station = new DepartmentGroup
			{
				DepartmentGroupId = 5,
				DepartmentId = DepartmentId,
				Members = new List<DepartmentGroupMember>
				{
					new DepartmentGroupMember { DepartmentGroupId = 5, UserId = GroupAdmin, IsAdmin = true },
					new DepartmentGroupMember { DepartmentGroupId = 5, UserId = GroupMember }
				}
			};
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetGroupForUserAsync(GroupAdmin, DepartmentId)).ReturnsAsync(station);
			groups.Setup(g => g.GetGroupForUserAsync(GroupMember, DepartmentId)).ReturnsAsync(station);

			_authorization = new Resgrid.Services.AuthorizationService(departments.Object, Mock.Of<IInvitesService>(), Mock.Of<ICallsService>(),
				Mock.Of<IMessageService>(), Mock.Of<IWorkLogsService>(), Mock.Of<ISubscriptionsService>(), groups.Object,
				Mock.Of<IPersonnelRolesService>(), Mock.Of<IUnitsService>(), Mock.Of<IPermissionsService>(), Mock.Of<ICalendarService>(),
				Mock.Of<IProtocolsService>(), Mock.Of<IShiftsService>(), Mock.Of<ICustomStateService>(), Mock.Of<ICertificationService>(),
				Mock.Of<IDocumentsService>(), Mock.Of<INotesService>(), Mock.Of<Resgrid.Model.Providers.ICacheProvider>(), Mock.Of<IContactsService>(),
				Mock.Of<Resgrid.Model.Providers.IEventAggregator>(), Mock.Of<IDispatchScopeService>());

			_images = new Mock<IImageService>(MockBehavior.Strict);
			_images.Setup(i => i.GetImageAsync(ImageTypes.Avatar, It.IsAny<string>())).ReturnsAsync(() => AvatarsApiHarness.Png(8, 8));
			_images.Setup(i => i.SaveImageAsync(ImageTypes.Avatar, It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
		}

		[TearDown]
		public void TearDown() => ApiClaims._httpContextAccessor = _previousAccessor;

		private static IEnumerable<TestCaseData> Allowed()
		{
			yield return new TestCaseData(Peer, Peer).SetName("{m}_a_member_replace_their_own_avatar");
			yield return new TestCaseData(DeptAdmin, Peer).SetName("{m}_a_department_admin_replace_a_member_of_their_department");
			yield return new TestCaseData(GroupAdmin, GroupMember).SetName("{m}_a_group_admin_replace_their_group_members_avatar");
		}

		private static IEnumerable<TestCaseData> Refused()
		{
			yield return new TestCaseData(Peer, GroupMember).SetName("{m}_a_member_replacing_another_members_avatar");
			yield return new TestCaseData(GroupAdmin, Peer).SetName("{m}_a_group_admin_outside_their_group");
			yield return new TestCaseData(DeptAdmin, Outsider).SetName("{m}_a_department_admin_reaching_into_another_department");
			yield return new TestCaseData(DeptAdmin, "no-such-user").SetName("{m}_an_unknown_user");
		}

		[TestCaseSource(nameof(Allowed))]
		public async Task Real_rule_upload_lets(string caller, string target)
		{
			var (controller, http) = SignIn(caller);
			AvatarsApiHarness.AttachImage(http);

			(await controller.Upload(target, null)).Should().BeOfType<CreatedAtActionResult>();

			_images.Verify(i => i.SaveImageAsync(ImageTypes.Avatar, target, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[TestCaseSource(nameof(Refused))]
		public async Task Real_rule_upload_refuses(string caller, string target)
		{
			var (controller, http) = SignIn(caller);
			AvatarsApiHarness.AttachImage(http);

			(await controller.Upload(target, null)).Should().BeOfType<UnauthorizedResult>();

			_images.Invocations.Should().BeEmpty();
		}

		[TestCaseSource(nameof(Allowed))]
		public async Task Real_rule_crop_lets(string caller, string target)
		{
			var (controller, _) = SignIn(caller);

			(await controller.Crop(AvatarsApiHarness.CropOf(target))).Should().BeOfType<CreatedAtActionResult>();

			_images.Verify(i => i.SaveImageAsync(ImageTypes.Avatar, target, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[TestCaseSource(nameof(Refused))]
		public async Task Real_rule_crop_refuses(string caller, string target)
		{
			var (controller, _) = SignIn(caller);

			(await controller.Crop(AvatarsApiHarness.CropOf(target))).Should().BeOfType<UnauthorizedResult>();

			_images.Invocations.Should().BeEmpty();
		}

		// Every caller carries the department admin claim, the claim the old check trusted on its own: only the
		// department's membership and admin flags decide.
		private (AvatarsController Controller, DefaultHttpContext Http) SignIn(string caller) =>
			AvatarsApiHarness.SignIn(caller, DepartmentId, departmentAdmin: true, connectUpdate: false, _authorization, _images.Object);
	}

	internal static class AvatarsApiHarness
	{
		public static (AvatarsController Controller, DefaultHttpContext Http) SignIn(string userId, int departmentId, bool departmentAdmin,
			bool connectUpdate, Resgrid.Model.Services.IAuthorizationService authorization, IImageService images)
		{
			var claims = new List<Claim>
			{
				new Claim(ClaimTypes.PrimarySid, userId),
				new Claim(ClaimTypes.PrimaryGroupSid, departmentId.ToString())
			};
			if (departmentAdmin)
				claims.Add(new Claim(ResgridClaimTypes.Resources.Department, ResgridClaimTypes.Actions.Update));
			if (connectUpdate)
				claims.Add(new Claim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.Update));

			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) };
			http.Request.Method = "POST";
			http.Request.Scheme = "https";
			http.Request.Host = new HostString("resgridapi.test");
			http.Request.Form = new FormCollection(new Dictionary<string, StringValues>());
			ApiClaims._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = new AvatarsController(images, authorization)
			{
				ControllerContext = new ControllerContext { HttpContext = http }
			};
			return (controller, http);
		}

		public static void AttachImage(DefaultHttpContext http)
		{
			var bytes = Png(4, 4);
			var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "img", "avatar.png")
			{
				Headers = new HeaderDictionary(),
				ContentType = "image/png"
			};
			http.Request.Form = new FormCollection(new Dictionary<string, StringValues>(), new FormFileCollection { file });
		}

		public static CropRequest CropOf(string userId) => new()
		{
			imgUrl = $"https://resgridapi.test/api/v4/Avatars/Get?id={userId}",
			imgInitW = 8,
			imgInitH = 8,
			imgW = 8,
			imgH = 8,
			imgX1 = 0,
			imgY1 = 0,
			cropW = 4,
			cropH = 4
		};

		public static byte[] Png(int width, int height)
		{
			using var image = new Image<Rgba32>(width, height);
			using var stream = new MemoryStream();
			image.SaveAsPng(stream);
			return stream.ToArray();
		}
	}
}
