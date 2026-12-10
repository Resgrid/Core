using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>Department-scoped spoken and written language declarations for Dispatcher Desk.</summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	[Authorize(Policy = ResgridResources.Call_View)]
	public sealed class DispatcherLanguagesController : V4AuthenticatedApiControllerbase
	{
		private readonly IDispatcherLanguageProfilesRepository _profiles;
		private readonly IDepartmentsService _departments;
		private readonly IDispatchAccessService _dispatchAccess;
		private readonly IAuthorizationService _authorization;
		private readonly IDispatcherDeskNotifier _notifier;
		private readonly TimeProvider _clock;

		public DispatcherLanguagesController(IDispatcherLanguageProfilesRepository profiles, IDepartmentsService departments,
			IDispatchAccessService dispatchAccess, IAuthorizationService authorization, IDispatcherDeskNotifier notifier, TimeProvider clock)
		{
			_profiles = profiles;
			_departments = departments;
			_dispatchAccess = dispatchAccess;
			_authorization = authorization;
			_notifier = notifier;
			_clock = clock;
		}

		/// <summary>Reads your current profile, or a roster member's profile if you manage the department.</summary>
		[HttpGet("Get")]
		public async Task<ActionResult<DispatcherLanguageSettingsData>> Get([FromQuery] string userId, CancellationToken cancellationToken)
		{
			var member = await AuthorizedMemberAsync(userId);
			if (member == null)
				return Forbid();

			var profiles = await _profiles.GetForDepartmentAsync(DepartmentId, cancellationToken);
			return Ok(new DispatcherLanguageSettingsData
			{
				Profile = profiles.GetValueOrDefault(member.UserId) ?? new DispatcherLanguageProfile { UserId = member.UserId },
				Languages = DispatcherLanguageRules.Options
			});
		}

		/// <summary>Replaces both declarations only if the supplied revision is current.</summary>
		[HttpPost("Save")]
		public async Task<ActionResult<DispatcherLanguageProfile>> Save([FromBody] DispatcherLanguageSettingsInput input, CancellationToken cancellationToken)
		{
			var member = await AuthorizedMemberAsync(input?.UserId);
			if (member == null)
				return Forbid();

			if (input == null || input.ExpectedRevision < 0 || input.ExpectedRevision == int.MaxValue ||
				!DispatcherLanguageRules.TryNormalizeList(input.SpokenLanguages, out var spoken) ||
				!DispatcherLanguageRules.TryNormalizeList(input.WrittenLanguages, out var written))
				return BadRequest();

			var revision = new DispatcherLanguageProfile
			{
				UserId = member.UserId,
				Revision = input.ExpectedRevision + 1,
				SpokenLanguages = spoken,
				WrittenLanguages = written,
				ConfirmedByUserId = UserId,
				ConfirmedOnUtc = _clock.GetUtcNow().UtcDateTime
			};

			if (!await _profiles.TryAppendAsync(DepartmentId, member.DepartmentMemberId, revision, cancellationToken))
				return Conflict();

			try
			{
				// The board fetches authorized data over its usual authenticated read.
				await _notifier.PublishDeskChangedAsync(DepartmentId);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Dispatcher language profile saved but the desk refresh could not be published.");
			}

			return Ok(revision);
		}

		private async Task<DepartmentMember> AuthorizedMemberAsync(string requestedUserId)
		{
			var target = string.IsNullOrWhiteSpace(requestedUserId) ? UserId : requestedUserId.Trim();
			if (DepartmentId <= 0 || string.IsNullOrWhiteSpace(UserId) || target.Length > 128)
				return null;

			var isSelf = string.Equals(UserId, target, StringComparison.OrdinalIgnoreCase);
			if (!isSelf && !await _authorization.CanUserModifyDepartmentAsync(UserId, DepartmentId))
				return null;

			var member = await _departments.GetDepartmentMemberAsync(target, DepartmentId, true);
			if (member == null || member.DepartmentId != DepartmentId || member.DepartmentMemberId <= 0 || member.IsDeleted ||
				member.IsDisabled.GetValueOrDefault() || !await _dispatchAccess.CanUseDispatchAsync(DepartmentId, member.UserId))
				return null;

			return member;
		}
	}

	public sealed class DispatcherLanguageSettingsData
	{
		public DispatcherLanguageProfile Profile { get; init; }
		public IReadOnlyList<DispatcherLanguageOption> Languages { get; init; }
	}

	public sealed class DispatcherLanguageSettingsInput
	{
		public string UserId { get; init; }
		public int ExpectedRevision { get; init; }
		public IReadOnlyList<string> SpokenLanguages { get; init; }
		public IReadOnlyList<string> WrittenLanguages { get; init; }
	}
}
