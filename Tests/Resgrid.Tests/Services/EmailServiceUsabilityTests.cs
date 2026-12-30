using System;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Identity;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	[NonParallelizable]
	public class EmailServiceUsabilityTests
	{
		private bool _originalDoNotBroadcast;

		[SetUp]
		public void SetUp()
		{
			_originalDoNotBroadcast = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = _originalDoNotBroadcast;
		}

		[TestCase(false, null)]
		[TestCase(true, "09/02/2026 7:12:00 AM")]
		public async Task SendTroubleAlert_WithPersonnelAndTimestamp_ForwardsCompleteDetailsToEmailProvider(bool departmentFound, string expectedTime)
		{
			// Arrange
			var emailProvider = new Mock<IEmailProvider>();
			emailProvider
				.Setup(provider => provider.SendTroubleAlertMail(It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<string>()))
				.ReturnsAsync(true);

			var departmentsService = new Mock<IDepartmentsService>();
			departmentsService.Setup(service => service.GetDepartmentByIdAsync(42, It.IsAny<bool>()))
				.ReturnsAsync(departmentFound ? new Department { DepartmentId = 42, TimeZone = "Pacific Standard Time" } : null);

			var service = new EmailService(
				new Mock<IUserProfileService>().Object,
				new Mock<IUsersService>().Object,
				new Mock<IGeoLocationProvider>().Object,
				emailProvider.Object,
				departmentsService.Object,
				new Mock<ICallEmailProvider>().Object,
				new Mock<IEmailSender>().Object,
				new Mock<IAmazonEmailSender>().Object,
				new Mock<IDepartmentProfileMediaService>().Object);

			var timestamp = new DateTime(2026, 9, 2, 14, 12, 0, DateTimeKind.Utc);
			var alert = new TroubleAlertEvent
			{
				TimeStamp = timestamp,
				Latitude = "38.9399",
				Longitude = "-119.9772"
			};
			var unit = new Unit { DepartmentId = 42, Name = "Engine 1" };
			var profile = new UserProfile
			{
				SendEmail = true,
				EmailVerified = true,
				User = new IdentityUser { Email = "member@example.com" }
			};

			// Act
			await service.SendTroubleAlert(alert, unit, null, "100 Main St", "101 Main St",
				"Alex Smith, Jamie Lee", profile);

			// Assert
			emailProvider.Verify(provider => provider.SendTroubleAlertMail(
				"member@example.com",
				"Engine 1",
				"38.9399,-119.9772",
				"Alex Smith, Jamie Lee",
				"100 Main St",
				"101 Main St",
				departmentFound ? expectedTime : timestamp.ToString("G") + " UTC",
				"No Active Call"), Times.Once);
		}

		/// <summary>4:30 AM UTC on the 2nd is still the evening of the 1st in a Pacific department.</summary>
		[Test]
		public async Task Billing_emails_give_dates_in_department_time()
		{
			var emailProvider = new Mock<IEmailProvider>();
			var department = new Department { DepartmentId = 42, Name = "Example Fire", ManagingUserId = "chief", TimeZone = "Pacific Standard Time" };
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetProfileByUserIdAsync(It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync(new UserProfile { FirstName = "Alex", LastName = "Smith" });
			var users = new Mock<IUsersService>();
			users.Setup(x => x.GetUserById("chief", It.IsAny<bool>())).Returns(new IdentityUser { UserId = "chief", Email = "chief@example.com" });
			var service = new EmailService(profiles.Object, users.Object, new Mock<IGeoLocationProvider>().Object, emailProvider.Object, new Mock<IDepartmentsService>().Object,
				new Mock<ICallEmailProvider>().Object, new Mock<IEmailSender>().Object, new Mock<IAmazonEmailSender>().Object, new Mock<IDepartmentProfileMediaService>().Object);
			var start = new DateTime(2026, 9, 2, 4, 30, 0);
			var end = new DateTime(2026, 10, 2, 4, 30, 0);
			var localStart = new DateTime(2026, 9, 1).ToShortDateString();
			var localEnd = new DateTime(2026, 10, 1, 21, 30, 0);
			var plan = new Resgrid.Model.Plan { Name = "Standard" };
			var payment = new Payment { PaymentId = 7, Plan = plan, PurchaseOn = start, EffectiveOn = start, EndingOn = end };

			await service.SendPaymentReceiptEmailAsync(payment, department);
			await service.SendUpgradePaymentReceiptEmail(payment, payment, department);
			await service.SendCancellationEmailAsync(payment, department);
			await service.SendChargeFailedEmailAsync(payment, department, plan);

			var range = $"{localStart} to {localEnd.ToShortDateString()}";
			var nextBilling = localEnd.ToShortDateString() + " " + localEnd.ToShortTimeString();
			emailProvider.Verify(x => x.SendPaymentReciept("Example Fire", It.IsAny<string>(), localStart, It.IsAny<string>(), "chief@example.com", It.IsAny<string>(), It.IsAny<string>(), "Standard", range, nextBilling, 7), Times.Once);
			emailProvider.Verify(x => x.SendUpgradePaymentReciept("Example Fire", localStart, It.IsAny<string>(), "chief@example.com", It.IsAny<string>(), It.IsAny<string>(), "Standard", "Standard", range, nextBilling), Times.Once);
			emailProvider.Verify(x => x.SendCancellationReciept(It.IsAny<string>(), "chief@example.com", localEnd.ToShortDateString(), "Example Fire"), Times.Once);
			emailProvider.Verify(x => x.SendChargeFailed(It.IsAny<string>(), "chief@example.com", localEnd.ToShortDateString(), "Example Fire", "Standard"), Times.Once);
		}
	}
}
