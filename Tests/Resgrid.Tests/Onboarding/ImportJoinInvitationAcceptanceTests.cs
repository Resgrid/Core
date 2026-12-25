using System;
using System.Collections.Generic;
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
using Resgrid.Services;
using Resgrid.Services.Onboarding;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Onboarding
{
	/// <summary>
	/// An account that exists elsewhere joins a department only when its signed-in owner accepts the invitation Add Person sent.
	/// </summary>
	[TestFixture]
	public class ImportJoinInvitationAcceptanceTests
	{
		private const int Dept = 44;
		private const string Sender = "SENDER-1";
		private const string Person = "person-1";

		private Department _department;
		private Invite _invite;
		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentGroupsService> _groups;
		private Mock<IImportTimelineService> _timeline;
		private Mock<ILimitsService> _limits;

		[SetUp]
		public void SetUp()
		{
			_department = new Department { DepartmentId = Dept, Name = "Join Dept", ManagingUserId = "owner", AdminUsers = new List<string>() };
			_invite = new Invite
			{
				InviteId = 5, Code = Guid.NewGuid(), DepartmentId = Dept, EmailAddress = "person@example.com", SendingUserId = Sender,
				Kind = (int)InviteKinds.ImportJoin, SendState = (int)InviteSendStates.Sent
			};
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => _department);
			_groups = new Mock<IDepartmentGroupsService>();
			_groups.Setup(g => g.GetGroupForUserAsync(Sender, Dept)).ReturnsAsync(new DepartmentGroup
			{
				DepartmentGroupId = 8, DepartmentId = Dept,
				Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentGroupId = 8, UserId = Sender, IsAdmin = true } }
			});
			_timeline = new Mock<IImportTimelineService>();
			_limits = new Mock<ILimitsService>();
			_limits.Setup(l => l.CanDepartmentAddNewUserAsync(Dept, true)).ReturnsAsync(true);
		}

		private Task<ImportInvitationAcceptance> AcceptAsync(string userId = Person)
		{
			var invites = new Mock<IImportInvitesRepository>();
			invites.Setup(i => i.GetByCodeAsync(_invite.Code, It.IsAny<CancellationToken>())).ReturnsAsync(_invite);
			var accounts = new Mock<IMemberAccountService>();
			accounts.Setup(a => a.FindByIdAsync(Person)).ReturnsAsync(new IdentityUser { Id = Person, Email = "Person@example.com" });
			accounts.Setup(a => a.FindByIdAsync("stranger")).ReturnsAsync(new IdentityUser { Id = "stranger", Email = "stranger@example.com" });

			return new ImportActivationService(Mock.Of<IImportWorkspacesRepository>(), Mock.Of<IImportDatasetsRepository>(), Mock.Of<IImportRunsRepository>(),
				Mock.Of<IImportExternalIdsRepository>(), Mock.Of<IImportReconciliationsRepository>(), Mock.Of<IImportStagedRowsRepository>(), invites.Object,
				Mock.Of<IImportValidationService>(), _departments.Object, Mock.Of<IUserProfileService>(), accounts.Object, Mock.Of<IEmailService>(),
				Mock.Of<IUsersService>(), _limits.Object, Mock.Of<IDepartmentImportAccessService>(), Mock.Of<IDepartmentSettingsService>(), _timeline.Object,
				new ImportEffectsRunner(Mock.Of<IEventAggregator>(), _departments.Object, Mock.Of<IUsersService>(), Mock.Of<IUserProfileService>(), Mock.Of<ILimitsService>(),
					Mock.Of<ICustomStateService>(), Mock.Of<ICallsService>(), Mock.Of<ISearchIndexMaintenanceService>(), Mock.Of<ISystemOperationsService>()),
				Mock.Of<IImportRunQueue>(), Mock.Of<IDepartmentAbuseLimiter>(), _groups.Object).AcceptJoinInvitationAsync(_invite.Code, userId);
		}

		private void VerifyAdded(Times times) =>
			_departments.Verify(d => d.AddExistingUserAsync(Dept, It.IsAny<string>(), It.IsAny<CancellationToken>()), times);

		private void VerifyMoved(Times times) =>
			_groups.Verify(g => g.MoveUserIntoGroupAsync(Person, 8, false, Dept, It.IsAny<CancellationToken>()), times);

		[Test]
		public async Task The_invited_person_joins_and_lands_in_the_sending_group_admins_group()
		{
			var result = await AcceptAsync();

			result.Succeeded.Should().BeTrue();
			VerifyAdded(Times.Once());
			VerifyMoved(Times.Once());
			_invite.CompletedUserId.Should().Be(Person);
			_timeline.Invocations.Should().BeEmpty("an invitation from Add Person belongs to no import");
		}

		[Test]
		public async Task An_invitation_sent_by_a_department_admin_moves_nobody()
		{
			_department.AdminUsers.Add(Sender);

			(await AcceptAsync()).Succeeded.Should().BeTrue();

			VerifyAdded(Times.Once());
			VerifyMoved(Times.Never());
		}

		[Test]
		public async Task Another_account_cannot_accept_it()
		{
			var result = await AcceptAsync("stranger");

			result.Succeeded.Should().BeFalse();
			result.ErrorCode.Should().Be("invite_wrong_account");
			VerifyAdded(Times.Never());
		}

		[Test]
		public async Task An_acceptance_past_the_personnel_limit_adds_nobody()
		{
			_limits.Setup(l => l.CanDepartmentAddNewUserAsync(Dept, true)).ReturnsAsync(false);

			(await AcceptAsync()).ErrorCode.Should().Be("department_full");

			VerifyAdded(Times.Never());
			_invite.CompletedOn.Should().BeNull();
		}

		// ---- sending ----------------------------------------------------------------------------------------------------

		private static (InvitesService Service, Mock<IInvitesRepository> Saved, Mock<IEmailService> Email, Mock<IDepartmentAbuseLimiter> Limiter) Sending(params Invite[] existing)
		{
			var saved = new Mock<IInvitesRepository>();
			saved.Setup(r => r.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(existing);
			var email = new Mock<IEmailService>();
			var limiter = new Mock<IDepartmentAbuseLimiter>();
			limiter.Setup(l => l.TryAcquireExternalEmailAsync(It.IsAny<Department>(), 1, It.IsAny<CancellationToken>())).ReturnsAsync(true);
			var users = new Mock<IUsersService>();
			users.Setup(u => u.GetUserById(Sender, It.IsAny<bool>())).Returns(new IdentityUser { Id = Sender, Email = "admin@example.com" });
			return (new InvitesService(saved.Object, email.Object, Mock.Of<IDepartmentsService>(), users.Object, Mock.Of<IUserProfileService>(), limiter.Object), saved, email, limiter);
		}

		[Test]
		public async Task The_invitation_is_saved_as_a_join_and_mailed_once()
		{
			var (service, saved, email, _) = Sending();

			(await service.CreateJoinInviteAsync(_department, Sender, "person@example.com")).Should().Be(JoinInviteResult.Sent);

			saved.Verify(r => r.SaveOrUpdateAsync(It.Is<Invite>(i => i.Kind == (int)InviteKinds.ImportJoin && i.DepartmentId == Dept && i.EmailAddress == "person@example.com" &&
				i.SendingUserId == Sender && i.Code != Guid.Empty && i.WorkspaceId == null), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
			email.Verify(e => e.SendInviteAsync(It.IsAny<Invite>(), It.IsAny<string>(), "admin@example.com"), Times.Once);
		}

		[Test]
		public async Task A_pending_invitation_is_not_mailed_again()
		{
			var (service, _, email, limiter) = Sending(new Invite { DepartmentId = Dept, EmailAddress = "PERSON@example.com", Kind = (int)InviteKinds.ImportJoin });

			(await service.CreateJoinInviteAsync(_department, Sender, "person@example.com")).Should().Be(JoinInviteResult.AlreadyPending);

			email.Invocations.Should().BeEmpty();
			limiter.Invocations.Should().BeEmpty();
		}

		[Test]
		public async Task Past_the_external_email_cap_nothing_is_saved_or_mailed()
		{
			var (service, saved, email, limiter) = Sending(new Invite { DepartmentId = Dept, EmailAddress = "person@example.com", Kind = (int)InviteKinds.ImportJoin, CompletedOn = DateTime.UtcNow });
			limiter.Setup(l => l.TryAcquireExternalEmailAsync(It.IsAny<Department>(), 1, It.IsAny<CancellationToken>())).ReturnsAsync(false);

			(await service.CreateJoinInviteAsync(_department, Sender, "person@example.com")).Should().Be(JoinInviteResult.LimitReached);

			saved.Verify(r => r.SaveOrUpdateAsync(It.IsAny<Invite>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			email.Invocations.Should().BeEmpty();
		}
	}
}
