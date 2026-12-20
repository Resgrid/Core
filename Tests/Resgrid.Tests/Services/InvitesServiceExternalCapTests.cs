using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Department invitations go to addresses the administrator typed, so each counts against the department's daily external
	/// email cap: a batch past it is refused whole (nothing saved, nothing sent), and so is a resend.
	/// </summary>
	[TestFixture]
	public class InvitesServiceExternalCapTests
	{
		private const string Sender = "SENDER-1";

		private Department _department;
		private Mock<IInvitesRepository> _invites;
		private Mock<IEmailService> _email;
		private Mock<IDepartmentAbuseLimiter> _limiter;
		private InvitesService _service;

		[SetUp]
		public void SetUp()
		{
			_department = new Department { DepartmentId = 44, Name = "Invite Dept" };
			_invites = new Mock<IInvitesRepository>();
			_invites.Setup(x => x.SaveOrUpdateAsync(It.IsAny<Invite>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((Invite i, CancellationToken c, bool f) => i);
			_email = new Mock<IEmailService>();
			_email.Setup(x => x.SendInviteAsync(It.IsAny<Invite>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
			var users = new Mock<IUsersService>();
			users.Setup(x => x.GetUserById(Sender, It.IsAny<bool>())).Returns(new IdentityUser { Id = Sender, Email = "admin@example.com" });
			var profiles = new Mock<IUserProfileService>();
			profiles.Setup(x => x.GetProfileByUserIdAsync(Sender, It.IsAny<bool>())).ReturnsAsync(new UserProfile { UserId = Sender, FirstName = "Ada", LastName = "Admin" });
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(_department.DepartmentId, It.IsAny<bool>())).ReturnsAsync(_department);
			_limiter = new Mock<IDepartmentAbuseLimiter>();
			_limiter.Setup(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			_service = new InvitesService(_invites.Object, _email.Object, departments.Object, users.Object, profiles.Object, _limiter.Object);
		}

		[Test]
		public async Task A_batch_within_the_cap_counts_every_address_once_and_sends_each()
		{
			var sent = await _service.CreateInvitesAsync(_department, Sender, new List<string> { "a@example.com", "b@example.com", "c@example.com" });

			sent.Should().BeTrue();
			_limiter.Verify(x => x.TryAcquireExternalEmailAsync(_department, 3, It.IsAny<CancellationToken>()), Times.Once);
			_email.Verify(x => x.SendInviteAsync(It.IsAny<Invite>(), It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(3));
		}

		[Test]
		public async Task A_batch_past_the_cap_saves_and_sends_nothing()
		{
			_limiter.Setup(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

			var sent = await _service.CreateInvitesAsync(_department, Sender, new List<string> { "a@example.com", "b@example.com" });

			sent.Should().BeFalse();
			_invites.Verify(x => x.SaveOrUpdateAsync(It.IsAny<Invite>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_email.Verify(x => x.SendInviteAsync(It.IsAny<Invite>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task A_resend_past_the_cap_sends_nothing_and_keeps_the_sent_date()
		{
			var sentOn = new System.DateTime(2026, 12, 1, 0, 0, 0, System.DateTimeKind.Utc);
			_invites.Setup(x => x.GetByIdAsync(7)).ReturnsAsync(new Invite
			{
				InviteId = 7, DepartmentId = _department.DepartmentId, EmailAddress = "a@example.com", SendingUserId = Sender, SentOn = sentOn
			});
			_limiter.Setup(x => x.TryAcquireExternalEmailAsync(It.IsAny<Department>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

			var sent = await _service.ResendInviteAsync(7);

			sent.Should().BeFalse();
			_limiter.Verify(x => x.TryAcquireExternalEmailAsync(_department, 1, It.IsAny<CancellationToken>()), Times.Once);
			_invites.Verify(x => x.SaveOrUpdateAsync(It.IsAny<Invite>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_email.Verify(x => x.SendInviteAsync(It.IsAny<Invite>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
		}
	}
}
