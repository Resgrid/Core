using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	public class InvitesService : IInvitesService
	{
		private readonly IInvitesRepository _invitesRepository;
		private readonly IEmailService _emailService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUsersService _usersService;
		private readonly IUserProfileService _userProfileService;
		private readonly IDepartmentAbuseLimiter _departmentAbuseLimiter;

		public InvitesService(IInvitesRepository invitesRepository, IEmailService emailService, IDepartmentsService departmentsService,
			IUsersService usersService, IUserProfileService userProfileService, IDepartmentAbuseLimiter departmentAbuseLimiter)
		{
			_invitesRepository = invitesRepository;
			_emailService = emailService;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_userProfileService = userProfileService;
			_departmentAbuseLimiter = departmentAbuseLimiter;
		}

		public async Task<List<Invite>> GetAllInvitesForDepartmentAsync(int departmentId)
		{
			var invites = await _invitesRepository.GetAllByDepartmentIdAsync(departmentId);

			return invites.ToList();
		}

		public async Task<bool> CreateInvitesAsync(Department department, string addingUserId, List<string> emailAddresses, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (emailAddresses == null || emailAddresses.Count == 0)
				return true;

			// Invitations go to addresses the administrator typed, so they count against the department's external email cap
			// (AbuseProtectionConfig). The whole batch is refused, and nothing saved or sent, when it would pass the cap.
			if (!await _departmentAbuseLimiter.TryAcquireExternalEmailAsync(department, emailAddresses.Count, cancellationToken))
				return false;

			var sendingUser = _usersService.GetUserById(addingUserId);
			var sendingProfile = await _userProfileService.GetProfileByUserIdAsync(addingUserId);

			for (int i = 0; i < emailAddresses.Count; i++)
			{

				Invite invite = new Invite();
				invite.Code = Guid.NewGuid();
				invite.DepartmentId = department.DepartmentId;
				invite.EmailAddress = emailAddresses[i];
				invite.SendingUserId = addingUserId;
				invite.SentOn = DateTime.UtcNow;

				await _invitesRepository.SaveOrUpdateAsync(invite, cancellationToken);

				if (invite.Department == null && department != null)
					invite.Department = department;
				else if (invite.Department == null)
					invite.Department = await _departmentsService.GetDepartmentByIdAsync(department.DepartmentId);

				
				await _emailService.SendInviteAsync(invite, sendingProfile.FullName.AsFirstNameLastName, sendingUser.Email);
			}

			return true;
		}

		public async Task<JoinInviteResult> CreateJoinInviteAsync(Department department, string addingUserId, string emailAddress, CancellationToken cancellationToken = default(CancellationToken))
		{
			var invites = await _invitesRepository.GetAllByDepartmentIdAsync(department.DepartmentId) ?? Enumerable.Empty<Invite>();
			if (invites.Any(x => x.Kind == (int)InviteKinds.ImportJoin && !x.CompletedOn.HasValue && x.SendState != (int)InviteSendStates.Revoked &&
			    string.Equals(x.EmailAddress, emailAddress, StringComparison.OrdinalIgnoreCase)))
				return JoinInviteResult.AlreadyPending;

			if (!await _departmentAbuseLimiter.TryAcquireExternalEmailAsync(department, 1, cancellationToken))
				return JoinInviteResult.LimitReached;

			var sendingUser = _usersService.GetUserById(addingUserId);
			var sendingProfile = await _userProfileService.GetProfileByUserIdAsync(addingUserId);

			var invite = new Invite
			{
				Code = Guid.NewGuid(),
				DepartmentId = department.DepartmentId,
				EmailAddress = emailAddress,
				SendingUserId = addingUserId,
				SentOn = DateTime.UtcNow,
				Kind = (int)InviteKinds.ImportJoin,
				SendState = (int)InviteSendStates.Sent
			};
			await _invitesRepository.SaveOrUpdateAsync(invite, cancellationToken);

			invite.Department = department;
			await _emailService.SendInviteAsync(invite, sendingProfile?.FullName?.AsFirstNameLastName ?? department.Name, sendingUser?.Email);

			return JoinInviteResult.Sent;
		}

		public async Task<Invite> GetInviteByCodeAsync(Guid inviteCode)
		{
			return await _invitesRepository.GetInviteByCodeAsync(inviteCode);
		}

		public async Task<Invite> CompleteInviteAsync(Guid inviteCode, string userId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var invite = await GetInviteByCodeAsync(inviteCode);
			invite.CompletedOn = DateTime.UtcNow;
			invite.CompletedUserId = userId;

			return await _invitesRepository.SaveOrUpdateAsync(invite, cancellationToken);
		}

		public async Task<bool> ResendInviteAsync(int inviteId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var invite = await GetInviteByIdAsync(inviteId);

			if (invite == null)
				return false;

			var department = invite.Department ?? await _departmentsService.GetDepartmentByIdAsync(invite.DepartmentId, false);
			if (!await _departmentAbuseLimiter.TryAcquireExternalEmailAsync(department, 1, cancellationToken))
				return false;

			var sendingUser = _usersService.GetUserById(invite.SendingUserId);
			var sendingProfile = await _userProfileService.GetProfileByUserIdAsync(invite.SendingUserId);

			invite.SentOn = DateTime.UtcNow;
			invite = await _invitesRepository.SaveOrUpdateAsync(invite, cancellationToken);
			await _emailService.SendInviteAsync(invite, sendingProfile.FullName.AsFirstNameLastName, sendingUser.Email);

			return true;
		}

		public async Task<bool> DeleteInviteAsync(int inviteId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var invite = await GetInviteByIdAsync(inviteId);

			if (invite != null)
			{
				return await _invitesRepository.DeleteAsync(invite, cancellationToken);
			}

			return false;
		}

		public async Task<Invite> GetInviteByIdAsync(int inviteId)
		{
			return await _invitesRepository.GetByIdAsync(inviteId);
		}

		public async Task<Invite> GetInviteByEmailAsync(string emailAddress)
		{
			return await _invitesRepository.GetInviteByEmailAsync(emailAddress);
		}
	}
}
