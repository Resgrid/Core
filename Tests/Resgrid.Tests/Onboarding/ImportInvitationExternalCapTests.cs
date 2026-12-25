using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Onboarding;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Onboarding;

namespace Resgrid.Tests.Onboarding
{
	/// <summary>
	/// Department import invitations go to addresses an administrator typed (the import file), so the batched sender counts
	/// each against the department's daily external email cap. Past it the invitation waits without spending an attempt.
	/// </summary>
	[TestFixture]
	public class ImportInvitationExternalCapTests
	{
		private const int DepartmentId = 12;

		private Mock<IImportInvitesRepository> _invites;
		private Mock<IEmailService> _email;
		private Mock<IDepartmentAbuseLimiter> _limiter;
		private List<Invite> _due;

		/// <summary>A zone where it is daytime now (07:00 to 21:00 is outside quiet hours), with an hour's margin either side.</summary>
		private static string DaytimeZone()
		{
			var now = DateTime.UtcNow;
			return TimeZoneInfo.GetSystemTimeZones().First(z =>
			{
				var hour = TimeZoneInfo.ConvertTimeFromUtc(now, z).Hour;
				return hour >= 8 && hour < 20;
			}).Id;
		}

		[SetUp]
		public void SetUp()
		{
			_due = new List<Invite>
			{
				new Invite { InviteId = 1, DepartmentId = DepartmentId, EmailAddress = "a@example.com", SendingUserId = "ADMIN", SendAttempts = 0 },
				new Invite { InviteId = 2, DepartmentId = DepartmentId, EmailAddress = "b@example.com", SendingUserId = "ADMIN", SendAttempts = 2 }
			};
			_invites = new Mock<IImportInvitesRepository>();
			_invites.Setup(x => x.GetDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _due);
			_email = new Mock<IEmailService>();
			_email.Setup(x => x.SendInviteAsync(It.IsAny<Invite>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
			_limiter = new Mock<IDepartmentAbuseLimiter>();
			_limiter.Setup(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
		}

		private ImportActivationService Activation()
		{
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>()))
				.ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Import Dept", TimeZone = DaytimeZone() });

			return new ImportActivationService(Mock.Of<IImportWorkspacesRepository>(), Mock.Of<IImportDatasetsRepository>(), Mock.Of<IImportRunsRepository>(),
				Mock.Of<IImportExternalIdsRepository>(), Mock.Of<IImportReconciliationsRepository>(), Mock.Of<IImportStagedRowsRepository>(), _invites.Object,
				Mock.Of<IImportValidationService>(), departments.Object, Mock.Of<IUserProfileService>(), Mock.Of<IMemberAccountService>(), _email.Object,
				Mock.Of<IUsersService>(), Mock.Of<ILimitsService>(), Mock.Of<IDepartmentImportAccessService>(), Mock.Of<IDepartmentSettingsService>(),
				Mock.Of<IImportTimelineService>(),
				new ImportEffectsRunner(Mock.Of<IEventAggregator>(), departments.Object, Mock.Of<IUsersService>(), Mock.Of<IUserProfileService>(), Mock.Of<ILimitsService>(),
					Mock.Of<ICustomStateService>(), Mock.Of<ICallsService>(), Mock.Of<ISearchIndexMaintenanceService>(), Mock.Of<ISystemOperationsService>()),
				Mock.Of<IImportRunQueue>(), _limiter.Object, Mock.Of<IDepartmentGroupsService>());
		}

		[Test]
		public async Task Invitations_past_the_external_email_cap_wait_without_spending_an_attempt()
		{
			_limiter.Setup(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
			var before = DateTime.UtcNow;

			var sent = await Activation().SendDueInvitationsAsync();

			sent.Should().Be(0);
			_email.Verify(x => x.SendInviteAsync(It.IsAny<Invite>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
			_limiter.Verify(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once,
				"once the department is capped, the rest of its batch waits without asking again");
			_invites.Verify(x => x.SetSendStateAsync(1, InviteSendStates.Pending, 0, null,
				It.Is<DateTime?>(d => d >= before.Add(ImportActivationService.SendCapRetry)), It.IsAny<CancellationToken>()), Times.Once);
			_invites.Verify(x => x.SetSendStateAsync(2, InviteSendStates.Pending, 2, null,
				It.Is<DateTime?>(d => d >= before.Add(ImportActivationService.SendCapRetry)), It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Invitations_within_the_cap_each_count_one_external_email()
		{
			var sent = await Activation().SendDueInvitationsAsync();

			sent.Should().Be(2);
			_limiter.Verify(x => x.TryAcquireExternalEmailAsync(It.Is<Department>(d => d.DepartmentId == DepartmentId), 1, It.IsAny<CancellationToken>()), Times.Exactly(2));
			_email.Verify(x => x.SendInviteAsync(It.IsAny<Invite>(), It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(2));
		}
	}
}
