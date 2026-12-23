using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>The new-link notice goes to the managing member of the department that was linked, and only to a verified address.</summary>
	[TestFixture]
	[NonParallelizable]
	public class DepartmentLinkEmailTests
	{
		private bool _originalDoNotBroadcast;

		[SetUp]
		public void SetUp()
		{
			_originalDoNotBroadcast = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
		}

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = _originalDoNotBroadcast;

		[TestCase(true)]
		[TestCase(false)]
		public async Task The_notice_goes_to_the_linked_departments_verified_manager(bool verified)
		{
			var provider = new Mock<IEmailProvider>();
			provider.Setup(p => p.SendNewDepartmentLinkMail(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>())).ReturnsAsync(true);
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(100, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = 100, Name = "Creator", ManagingUserId = "creator" });
			departments.Setup(d => d.GetDepartmentByIdAsync(200, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = 200, Name = "Linked", ManagingUserId = "linked" });
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(p => p.GetProfileByUserIdAsync("creator", It.IsAny<bool>())).ReturnsAsync(Profile("creator@example.com", true));
			profiles.Setup(p => p.GetProfileByUserIdAsync("linked", It.IsAny<bool>())).ReturnsAsync(Profile("linked@example.com", verified));
			var service = new EmailService(profiles.Object, Mock.Of<IUsersService>(), Mock.Of<IGeoLocationProvider>(), provider.Object, departments.Object,
				Mock.Of<ICallEmailProvider>(), Mock.Of<IEmailSender>(), Mock.Of<IAmazonEmailSender>(), Mock.Of<IDepartmentProfileMediaService>());

			var sent = await service.SendNewDepartmentLinkMailAsync(new DepartmentLink { DepartmentId = 100, LinkedDepartmentId = 200 });

			sent.Should().Be(verified);
			provider.Verify(p => p.SendNewDepartmentLinkMail(It.IsAny<string>(), "Creator", It.IsAny<string>(), "linked@example.com", 200), verified ? Times.Once() : Times.Never());
			provider.Verify(p => p.SendNewDepartmentLinkMail(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "creator@example.com", It.IsAny<int>()), Times.Never());
		}

		private static UserProfile Profile(string email, bool verified) => new UserProfile
		{
			FirstName = "Pat", LastName = "Lee", EmailVerified = verified, User = new IdentityUser { Email = email }
		};
	}
}
