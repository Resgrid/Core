using System;
using System.Collections.Generic;
using System.Linq;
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
		private readonly IShiftDispatchersService _shifts;
		private readonly IDispatcherPresencesRepository _presence;
		private readonly Lazy<IDispatcherRoutingService> _routing;

		public DispatcherLanguagesController(IDispatcherLanguageProfilesRepository profiles, IDepartmentsService departments,
			IDispatchAccessService dispatchAccess, IAuthorizationService authorization, IDispatcherDeskNotifier notifier, TimeProvider clock,
			IShiftDispatchersService shifts, IDispatcherPresencesRepository presence, Lazy<IDispatcherRoutingService> routing = null)
		{
			_profiles = profiles;
			_departments = departments;
			_dispatchAccess = dispatchAccess;
			_authorization = authorization;
			_notifier = notifier;
			_clock = clock;
			_shifts = shifts;
			_presence = presence;
			_routing = routing;
		}

		/// <summary>Reads your current profile, or a roster member's profile if you manage the department.</summary>
		[HttpGet("Get")]
		public async Task<ActionResult<DispatcherLanguageSettingsData>> Get([FromQuery] string userId, CancellationToken cancellationToken)
		{
			var member = await AuthorizedMemberAsync(userId);
			if (member == null)
				return Forbid();

			var profiles = await _profiles.GetForDepartmentAsync(DepartmentId, cancellationToken);
			var now = _clock.GetUtcNow().UtcDateTime;
			var duty = await GetScheduledDutyAsync(member.UserId, now, cancellationToken);
			DispatcherShiftLanguageOverride shift = null;
			if (duty?.Covers(now) == true && duty.ShiftDayId > 0)
			{
				shift = (await _profiles.GetShiftOverridesAsync(DepartmentId, [duty.ShiftDayId], cancellationToken))
					.SingleOrDefault(entry => string.Equals(entry.UserId, member.UserId, StringComparison.OrdinalIgnoreCase)) ??
					new(duty.ShiftDayId, member.UserId, 0, [], [], default, null);
			}
			return Ok(new DispatcherLanguageSettingsData
			{
				Profile = profiles.GetValueOrDefault(member.UserId) ?? new DispatcherLanguageProfile { UserId = member.UserId },
				Languages = DispatcherLanguageRules.Options,
				ShiftOverride = shift,
				ShiftEndsOnUtc = shift == null ? null : duty.EndUtc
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

			await RefreshDeskAsync();
			return Ok(revision);
		}

		/// <summary>Temporarily removes declared language skills for the current shift day only.</summary>
		[HttpPost("SaveShiftOverride")]
		public async Task<ActionResult<DispatcherShiftLanguageOverride>> SaveShiftOverride([FromBody] DispatcherShiftLanguageInput input, CancellationToken token)
		{
			if (input == null || input.ShiftDayId <= 0 || input.ExpectedRevision is < 0 or int.MaxValue ||
				!DispatcherLanguageRules.TryNormalizeList(input.UnavailableSpoken, out var spoken) ||
				!DispatcherLanguageRules.TryNormalizeList(input.UnavailableWritten, out var written))
				return BadRequest();
			var member = await AuthorizedMemberAsync(input.UserId);
			if (member == null)
				return Forbid();
			var now = _clock.GetUtcNow().UtcDateTime;
			var duty = await GetScheduledDutyAsync(member.UserId, now, token);
			if (duty?.ShiftDayId != input.ShiftDayId || !duty.Covers(now))
				return Conflict();
			var profiles = await _profiles.GetForDepartmentAsync(DepartmentId, token);
			var profile = profiles.GetValueOrDefault(member.UserId);
			if (spoken.Except(profile?.SpokenLanguages ?? [], StringComparer.OrdinalIgnoreCase).Any() ||
				written.Except(profile?.WrittenLanguages ?? [], StringComparer.OrdinalIgnoreCase).Any())
				return BadRequest();
			var revision = new DispatcherShiftLanguageOverride(input.ShiftDayId, member.UserId, input.ExpectedRevision + 1,
				spoken, written, now, UserId);
			if (!await _profiles.TryAppendShiftOverrideAsync(DepartmentId, member.DepartmentMemberId, revision, token))
				return Conflict();

			await RefreshDeskAsync();
			return Ok(revision);
		}

		private async Task<DispatcherDutyWindow> GetScheduledDutyAsync(string userId, DateTime now, CancellationToken token)
		{
			try
			{
				var presence = await _presence.GetForUserAsync(DepartmentId, userId, token);
				if (presence?.IsSignedIn() == true && presence.DutyMode == (int)DispatcherDutyModes.Unscheduled)
					return null;
				token.ThrowIfCancellationRequested();
				return await _shifts.GetDutyForUserAsync(DepartmentId, userId, now);
			}
			catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
			{
				Framework.Logging.LogStructuredError(error, "{Operation} failed in department {DepartmentId} for dispatcher {UserId}.",
					nameof(GetScheduledDutyAsync), DepartmentId, userId);
				throw;
			}
		}

		private async Task RefreshDeskAsync()
		{
			try
			{
				// The board fetches authorized data over its usual authenticated read.
				await _notifier.PublishDeskChangedAsync(DepartmentId);
				if (_routing != null)
					await _routing.Value.ReconcileLanguageAvailabilityAsync(DepartmentId, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, "Dispatcher language profile saved but the desk refresh could not be published.");
			}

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
		public DispatcherShiftLanguageOverride ShiftOverride { get; init; }
		public DateTime? ShiftEndsOnUtc { get; init; }
	}

	public sealed class DispatcherLanguageSettingsInput
	{
		public string UserId { get; init; }
		public int ExpectedRevision { get; init; }
		public IReadOnlyList<string> SpokenLanguages { get; init; }
		public IReadOnlyList<string> WrittenLanguages { get; init; }
	}

	public sealed record DispatcherShiftLanguageInput(string UserId, int ShiftDayId, int ExpectedRevision,
		IReadOnlyList<string> UnavailableSpoken, IReadOnlyList<string> UnavailableWritten);
}
