using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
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
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Areas.User.Models.Profile;
using Resgrid.Web.Helpers;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using File = System.IO.File;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Profile/Upload and Profile/Crop (the croppic endpoints behind the EditUserProfile avatar) saved the posted
	/// image for whatever id the request named, so any member holding Profile_Update could replace another
	/// member's avatar. Both now check the target first: an avatar follows the EditUserProfile rule
	/// (CanUserEditProfileAsync), and any other image type is refused, the old department image type included
	/// (no store behind it; the department logo is uploaded in Department > Profile, and the v4 Avatars API
	/// refuses it too). Both also validate the antiforgery token, which the page now sends as a header through
	/// croppic. The dead SaveAvatar action is gone.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class ProfileImageAuthorizationTests
	{
		private const int DepartmentId = 77;
		private const string Me = "caller";
		private const string ManagedMember = "managed-member";
		private const string OtherMember = "other-member";

		private Mock<Resgrid.Model.Services.IAuthorizationService> _authorization;
		private Mock<IImageService> _images;
		private DefaultHttpContext _http;
		private ProfileController _controller;
		private IHttpContextAccessor _previousAccessor;

		[SetUp]
		public void SetUp()
		{
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;

			// Both mocks are strict: an authorization question or an image read/write the test did not expect throws.
			_authorization = new Mock<Resgrid.Model.Services.IAuthorizationService>(MockBehavior.Strict);
			_authorization.Setup(a => a.CanUserEditProfileAsync(Me, DepartmentId, Me)).ReturnsAsync(true);
			_authorization.Setup(a => a.CanUserEditProfileAsync(Me, DepartmentId, ManagedMember)).ReturnsAsync(true);
			_authorization.Setup(a => a.CanUserEditProfileAsync(Me, DepartmentId, OtherMember)).ReturnsAsync(false);
			_images = new Mock<IImageService>(MockBehavior.Strict);

			SignIn();
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		#region Upload

		[TestCase(null)]
		[TestCase((int)ImageTypes.Avatar)]
		public async Task Upload_refuses_another_members_avatar_without_saving(int? type)
		{
			AttachImage();

			(await _controller.Upload(OtherMember, type, CancellationToken.None)).Should().BeOfType<NotFoundResult>();

			_authorization.Verify(a => a.CanUserEditProfileAsync(Me, DepartmentId, OtherMember), Times.Once);
			_images.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task Upload_refuses_before_reading_the_posted_file()
		{
			// No file at all: an unauthorized caller learns nothing from a 400 about the upload itself.
			(await _controller.Upload(OtherMember, null, CancellationToken.None)).Should().BeOfType<NotFoundResult>();

			_images.Invocations.Should().BeEmpty();
		}

		[TestCase(null)]
		[TestCase("")]
		[TestCase("   ")]
		public async Task Upload_refuses_an_avatar_without_a_target_before_asking_authorization(string id)
		{
			AttachImage();

			(await _controller.Upload(id, null, CancellationToken.None)).Should().BeOfType<NotFoundResult>();

			_authorization.Verify(a => a.CanUserEditProfileAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>()), Times.Never);
			_images.Invocations.Should().BeEmpty();
		}

		[TestCase(Me, null, TestName = "Upload_saves_your_own_avatar")]
		[TestCase(Me, (int)ImageTypes.Avatar, TestName = "Upload_saves_your_own_avatar_with_an_explicit_type")]
		[TestCase(ManagedMember, null, TestName = "Upload_lets_an_admin_replace_a_members_avatar")]
		public async Task Upload_saves_an_avatar_the_caller_may_edit_and_passes_cancellation(string target, int? type)
		{
			using var cancellation = new CancellationTokenSource();
			AttachImage();
			ExpectSave(ImageTypes.Avatar, target, cancellation.Token);

			var result = await _controller.Upload(target, type, cancellation.Token);

			StatusOf(result).Should().Be("success");
			_authorization.Verify(a => a.CanUserEditProfileAsync(Me, DepartmentId, target), Times.Once);
			_images.VerifyAll();
		}

		[TestCase((int)ImageTypes.Department, TestName = "Upload_refuses_the_retired_department_image_type_even_for_a_connect_profile_editor")]
		[TestCase(0)]
		[TestCase(3)]
		[TestCase(99)]
		[TestCase(-1)]
		public async Task Upload_refuses_image_types_with_no_owner_to_check(int type)
		{
			SignIn(connectUpdate: true);
			AttachImage();

			// Ids that would pass the avatar and department rules: the type alone decides.
			(await _controller.Upload(Me, type, CancellationToken.None)).Should().BeOfType<NotFoundResult>();
			(await _controller.Upload(DepartmentId.ToString(), type, CancellationToken.None)).Should().BeOfType<NotFoundResult>();

			_authorization.Invocations.Should().BeEmpty();
			_images.Invocations.Should().BeEmpty();
		}

		#endregion Upload

		#region Crop

		[Test]
		public async Task Crop_refuses_another_members_avatar_without_reading_or_saving()
		{
			(await _controller.Crop(CropOf(OtherMember), CancellationToken.None)).Should().BeOfType<NotFoundResult>();

			_authorization.Verify(a => a.CanUserEditProfileAsync(Me, DepartmentId, OtherMember), Times.Once);
			_images.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task Crop_checks_the_member_the_url_names_not_the_urls_host()
		{
			var crop = CropOf(OtherMember);
			crop.imgUrl = $"https://resgrid.test.attacker.example/User/Profile/GetAvatar?id={OtherMember}";

			(await _controller.Crop(crop, CancellationToken.None)).Should().BeOfType<NotFoundResult>();

			_images.Invocations.Should().BeEmpty();
		}

		[TestCase(Me, TestName = "Crop_saves_your_own_avatar")]
		[TestCase(ManagedMember, TestName = "Crop_lets_an_admin_crop_a_members_avatar")]
		public async Task Crop_saves_an_avatar_the_caller_may_edit_and_passes_cancellation(string target)
		{
			using var cancellation = new CancellationTokenSource();
			_images.Setup(i => i.GetImageAsync(ImageTypes.Avatar, target)).ReturnsAsync(Png(8, 8));
			ExpectSave(ImageTypes.Avatar, target, cancellation.Token);

			var result = await _controller.Crop(CropOf(target), cancellation.Token);

			StatusOf(result).Should().Be("success");
			_authorization.Verify(a => a.CanUserEditProfileAsync(Me, DepartmentId, target), Times.Once);
			_images.VerifyAll();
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
			(await _controller.Crop(crop, CancellationToken.None)).Should().BeOfType<BadRequestResult>();

			_authorization.Invocations.Should().BeEmpty();
			_images.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task Crop_refuses_an_image_url_with_no_member_id()
		{
			var crop = CropOf(Me);
			crop.imgUrl = "https://resgrid.test/User/Profile/GetAvatar";

			(await _controller.Crop(crop, CancellationToken.None)).Should().BeOfType<NotFoundResult>();

			_authorization.Invocations.Should().BeEmpty();
			_images.Invocations.Should().BeEmpty();
		}

		#endregion Crop

		#region Surface

		[TestCase(nameof(ProfileController.Upload), typeof(HttpPostAttribute))]
		[TestCase(nameof(ProfileController.Crop), typeof(HttpPutAttribute))]
		public void Image_writes_require_their_verb_csrf_and_profile_update(string action, Type verb)
		{
			var method = typeof(ProfileController).GetMethods().Single(m => m.Name == action);

			method.GetCustomAttribute(verb).Should().NotBeNull();
			method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>().Should().NotBeNull();
			method.GetCustomAttribute<IgnoreAntiforgeryTokenAttribute>().Should().BeNull();
			method.GetCustomAttributes<AuthorizeAttribute>().Should().Contain(a => a.Policy == ResgridResources.Profile_Update);
			method.GetCustomAttribute<AllowAnonymousAttribute>().Should().BeNull();
		}

		[Test]
		public void The_dead_SaveAvatar_action_and_its_script_are_gone()
		{
			typeof(ProfileController).GetMethods().Should().NotContain(m => m.Name == "SaveAvatar");

			var root = RepositoryRoot();
			File.Exists(Path.Combine(root, "Web", "Resgrid.Web", "wwwroot", "clib", "croppic", "js", "site.avatar.js")).Should().BeFalse();
		}

		[Test]
		public void The_edit_profile_page_sends_the_antiforgery_header_through_croppic()
		{
			var root = RepositoryRoot();
			var view = File.ReadAllText(Path.Combine(root, "Web", "Resgrid.Web", "Areas", "User", "Views", "Home", "EditUserProfile.cshtml"));
			var croppic = File.ReadAllText(Path.Combine(root, "Web", "Resgrid.Web", "wwwroot", "clib", "croppic", "js", "croppic.js"));

			view.Should().MatchRegex(@"requestHeaders:\s*\{\s*'RequestVerificationToken':\s*\$\('#edit_user input\[name=""__RequestVerificationToken""\]'\)\.val\(\)\s*\}",
				"Upload and Crop validate the token, and the crop is a JSON PUT so it can only travel as a header");

			// The upload POST and the crop PUT both carry the configured headers; the old-browser XHR path sets them too.
			Regex.Matches(croppic, @"headers:\s*that\.options\.requestHeaders").Count.Should().Be(2);
			croppic.Should().Contain("XHR.setRequestHeader(header, that.options.requestHeaders[header])");
		}

		#endregion Surface

		#region Helpers

		private void SignIn(bool connectUpdate = false) =>
			(_controller, _http) = ProfileImageHarness.SignIn(Me, DepartmentId, connectUpdate, _authorization.Object, _images.Object);

		private void AttachImage() => ProfileImageHarness.AttachImage(_http);

		private void ExpectSave(ImageTypes type, string id, CancellationToken cancellation) =>
			_images.Setup(i => i.SaveImageAsync(type, id, It.Is<byte[]>(b => b != null && b.Length > 0), cancellation)).ReturnsAsync(true);

		private static CropRequest CropOf(string userId) => new()
		{
			imgUrl = $"https://resgrid.test/User/Profile/GetAvatar?id={userId}",
			imgInitW = 8,
			imgInitH = 8,
			imgW = 8,
			imgH = 8,
			imgX1 = 0,
			imgY1 = 0,
			cropW = 4,
			cropH = 4
		};

		private static byte[] Png(int width, int height) => ProfileImageHarness.Png(width, height);

		private static string StatusOf(IActionResult result)
		{
			var value = result.Should().BeOfType<JsonResult>().Which.Value;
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
	/// The same avatar upload run against the real AuthorizationService.CanUserEditProfileAsync rather than a mock,
	/// so the people who may replace an avatar are the ones EditUserProfile already allows: yourself, a department
	/// admin for a member of this department, and a group admin for a member of their own group. A plain member,
	/// a group admin outside their group and an admin reaching into another department are refused.
	/// </summary>
	[TestFixture, NonParallelizable]
	public sealed class ProfileImageProfileEditRuleTests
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
			_previousAccessor = ClaimsAuthorizationHelper._httpContextAccessor;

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
			_images.Setup(i => i.SaveImageAsync(ImageTypes.Avatar, It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previousAccessor;

		[TestCase(Peer, Peer, TestName = "Real_rule_lets_a_member_replace_their_own_avatar")]
		[TestCase(DeptAdmin, Peer, TestName = "Real_rule_lets_a_department_admin_replace_a_members_avatar")]
		[TestCase(GroupAdmin, GroupMember, TestName = "Real_rule_lets_a_group_admin_replace_their_group_members_avatar")]
		public async Task Allowed_callers_replace_the_avatar(string caller, string target)
		{
			var (controller, http) = ProfileImageHarness.SignIn(caller, DepartmentId, connectUpdate: false, _authorization, _images.Object);
			ProfileImageHarness.AttachImage(http);

			(await controller.Upload(target, null, CancellationToken.None)).Should().BeOfType<JsonResult>();

			_images.Verify(i => i.SaveImageAsync(ImageTypes.Avatar, target, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
		}

		[TestCase(Peer, GroupMember, TestName = "Real_rule_refuses_a_member_replacing_another_members_avatar")]
		[TestCase(GroupAdmin, Peer, TestName = "Real_rule_refuses_a_group_admin_outside_their_group")]
		[TestCase(DeptAdmin, Outsider, TestName = "Real_rule_refuses_a_department_admin_reaching_into_another_department")]
		[TestCase(DeptAdmin, "no-such-user", TestName = "Real_rule_refuses_an_unknown_user")]
		public async Task Refused_callers_save_nothing(string caller, string target)
		{
			var (controller, http) = ProfileImageHarness.SignIn(caller, DepartmentId, connectUpdate: false, _authorization, _images.Object);
			ProfileImageHarness.AttachImage(http);

			(await controller.Upload(target, null, CancellationToken.None)).Should().BeOfType<NotFoundResult>();

			_images.Invocations.Should().BeEmpty();
		}
	}

	internal static class ProfileImageHarness
	{
		public static (ProfileController Controller, DefaultHttpContext Http) SignIn(string userId, int departmentId, bool connectUpdate,
			Resgrid.Model.Services.IAuthorizationService authorization, IImageService images)
		{
			var claims = new List<Claim>
			{
				new Claim(ClaimTypes.PrimarySid, userId),
				new Claim(ClaimTypes.PrimaryGroupSid, departmentId.ToString())
			};
			if (connectUpdate)
				claims.Add(new Claim(ResgridClaimTypes.Resources.Connect, ResgridClaimTypes.Actions.Update));

			var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) };
			http.Request.Method = "POST";
			http.Request.Scheme = "https";
			http.Request.Host = new HostString("resgrid.test");
			http.Request.Form = new FormCollection(new Dictionary<string, StringValues>());
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			var controller = new ProfileController(
				departmentsService: Mock.Of<IDepartmentsService>(), usersService: Mock.Of<IUsersService>(), authorizationService: authorization,
				userProfileService: null, scheduledTasksService: null, certificationService: null,
				customStateService: null, imageService: images, appOptionsAccessor: null,
				emailService: null, userManager: null, signInManager: null,
				departmentSsoService: null, secLocalizer: null, deleteService: null,
				externalIdentityLinkService: null, userSessionService: null, systemAuditsService: null,
				departmentGroupsService: null, departmentSettingsService: null, passwordRecoveryService: null,
				eventAggregator: null, protectedReadService: null, businessOperationsAccess: Mock.Of<IBusinessOperationsAccessService>(),
				limitsService: null, profileLocalizer: null, mfaPolicyService: null, mfaEvidenceService: null, ssoBroker: null, ssoReturnTargets: null, joinCodeThrottle: null)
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

		public static byte[] Png(int width, int height)
		{
			using var image = new Image<Rgba32>(width, height);
			using var stream = new MemoryStream();
			image.SaveAsPng(stream);
			return stream.ToArray();
		}
	}
}
