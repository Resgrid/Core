using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Announcements;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Messages;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Department announcements (M0511, free). The audience is worked out when it is read, not when it is published, so a member who joins a
	/// group sees what is showing for it. The push is an ordinary notification, sent by worker 110 when the announcement starts, and only to
	/// members who have not closed it. Audit rows carry ids, times and flags; the text itself stays in the announcement.
	/// </summary>
	public class DepartmentAnnouncementsService : IDepartmentAnnouncementsService
	{
		/// <summary>Announcements one worker pass pushes at most (the next pass takes the rest).</summary>
		public const int PushBatch = 50;

		private const int PushTextMaxLength = 180;

		private readonly IDepartmentAnnouncementsRepository _announcements;
		private readonly IContentAudienceService _audience;
		private readonly IDepartmentsService _departments;
		private readonly IDepartmentGroupsService _groups;
		private readonly IPersonnelRolesService _roles;
		private readonly IPermissionsService _permissions;
		private readonly ICertificationService _certifications;
		private readonly IUnitsService _units;
		private readonly IShiftsService _shifts;
		private readonly IUserProfileService _profiles;
		private readonly IPushService _push;
		private readonly IDepartmentAbuseLimiter _abuseLimiter;
		private readonly IEventAggregator _events;

		public DepartmentAnnouncementsService(IDepartmentAnnouncementsRepository announcements, IContentAudienceService audience, IDepartmentsService departments,
			IDepartmentGroupsService groups, IPersonnelRolesService roles, IPermissionsService permissions, ICertificationService certifications, IUnitsService units,
			IShiftsService shifts, IUserProfileService profiles, IPushService push, IDepartmentAbuseLimiter abuseLimiter, IEventAggregator events)
		{
			_announcements = announcements;
			_audience = audience;
			_departments = departments;
			_groups = groups;
			_roles = roles;
			_permissions = permissions;
			_certifications = certifications;
			_units = units;
			_shifts = shifts;
			_profiles = profiles;
			_push = push;
			_abuseLimiter = abuseLimiter;
			_events = events;
		}

		private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		#region Members

		private async Task<DepartmentMember> CurrentMemberAsync(int departmentId, string userId)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId))
				return null;

			var member = await _departments.GetDepartmentMemberAsync(userId, departmentId, false);
			return DepartmentMemberStateHelper.IsCurrentMember(member, departmentId) ? member : null;
		}

		public async Task<List<DepartmentAnnouncement>> GetActiveForUserAsync(int departmentId, string userId, CancellationToken cancellationToken = default)
		{
			if (await CurrentMemberAsync(departmentId, userId) == null)
				return new List<DepartmentAnnouncement>();

			var open = await _announcements.GetUnacknowledgedAsync(departmentId, userId, DateTime.UtcNow, cancellationToken) ?? new List<DepartmentAnnouncement>();
			if (open.Count == 0)
				return open;

			// Everyone means every current member, a hidden one included: hidden keeps someone off lists, not out of the department. What the
			// member belongs to is only read when an announcement needs it.
			static bool ForEveryone(DepartmentAnnouncement a) => a.Audience.Any(r => r.Kind == (int)ContentAudienceKinds.Everyone);
			if (open.All(ForEveryone))
				return open;

			var facts = await _audience.GetMemberFactsAsync(departmentId, userId);
			return open.Where(a => ForEveryone(a) || ContentAudienceMatcher.Matches(facts, a.Audience)).ToList();
		}

		public async Task<bool> AcknowledgeAsync(int departmentId, string userId, int announcementId, int revision, DateTime? acknowledgedOnUtc, CancellationToken cancellationToken = default)
		{
			if (await CurrentMemberAsync(departmentId, userId) == null)
				return false;

			// Late is fine: a device that was offline reports what it closed after the announcement ended, was withdrawn or was edited.
			var announcement = await _announcements.GetAsync(departmentId, announcementId, cancellationToken);
			if (announcement == null || revision < 1 || revision > announcement.Revision)
				return false;

			var now = DateTime.UtcNow;
			var at = acknowledgedOnUtc.HasValue && acknowledgedOnUtc.Value >= announcement.CreatedOn && acknowledgedOnUtc.Value <= now ? acknowledgedOnUtc.Value : now;
			await _announcements.AcknowledgeAsync(new DepartmentAnnouncementAck
			{
				DepartmentAnnouncementId = announcementId,
				DepartmentId = departmentId,
				UserId = userId,
				Revision = revision,
				AcknowledgedOn = at,
				ReceivedOn = now
			}, cancellationToken);
			return true;
		}

		#endregion Members

		#region Publishers

		public async Task<bool> CanPublishAsync(int departmentId, string userId)
		{
			var member = await CurrentMemberAsync(departmentId, userId);
			if (member == null)
				return false;

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (member.IsAdmin == true || department?.IsUserAnAdmin(userId) == true)
				return true;

			var permission = await _permissions.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.PublishAnnouncements);
			var action = permission?.Action ?? (int)DepartmentAnnouncementPermissionCatalog.Get(PermissionTypes.PublishAnnouncements).NoRowDefault;
			var isGroupAdmin = false;
			if (action == (int)PermissionActions.DepartmentAndGroupAdmins || action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
				isGroupAdmin = (await _groups.GetAllGroupAdminsByDepartmentIdAsync(departmentId) ?? new List<DepartmentGroupMember>())
					.Any(a => a != null && a.DepartmentId == departmentId && a.IsAdmin == true && Same(a.UserId, userId));
			var roles = new List<PersonnelRole>();
			if (action == (int)PermissionActions.DepartmentAdminsAndSelectRoles || action == (int)PermissionActions.DepartmentAndGroupAdminsAndSelectRoles)
				roles = (await _roles.GetRolesForUserAsync(userId, departmentId) ?? new List<PersonnelRole>()).Where(r => r != null && r.DepartmentId == departmentId).ToList();
			return RecordPermissionEvaluation.IsSatisfied(action, permission?.Data, false, isGroupAdmin, roles);
		}

		public async Task<List<DepartmentAnnouncement>> GetAllAsync(int departmentId, string userId, CancellationToken cancellationToken = default) =>
			await CanPublishAsync(departmentId, userId) ? await _announcements.GetForDepartmentAsync(departmentId, cancellationToken) : null;

		public async Task<Dictionary<int, int>> GetAckCountsAsync(int departmentId, string userId, CancellationToken cancellationToken = default) =>
			await CanPublishAsync(departmentId, userId) ? await _announcements.GetAckCountsAsync(departmentId, cancellationToken) : new Dictionary<int, int>();

		public async Task<DepartmentAnnouncementReceipts> GetReceiptsAsync(int departmentId, string userId, int announcementId, CancellationToken cancellationToken = default)
		{
			if (!await CanPublishAsync(departmentId, userId))
				return null;

			var announcement = await _announcements.GetAsync(departmentId, announcementId, cancellationToken);
			if (announcement == null)
				return null;

			var acks = await _announcements.GetAcksAsync(departmentId, announcementId, announcement.Revision, cancellationToken) ?? new List<DepartmentAnnouncementAck>();
			var audience = await _audience.ResolveAsync(departmentId, announcement.Audience);
			var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var name in await _departments.GetAllPersonnelNamesForDepartmentAsync(departmentId) ?? new List<PersonName>())
				if (!string.IsNullOrWhiteSpace(name?.UserId))
					names[name.UserId] = name.Name;
			string NameOf(string id) => names.TryGetValue(id, out var name) && !string.IsNullOrWhiteSpace(name) ? name : id;

			var closed = new HashSet<string>(acks.Select(a => a.UserId), StringComparer.OrdinalIgnoreCase);
			return new DepartmentAnnouncementReceipts
			{
				Announcement = announcement,
				Acknowledged = acks.Select(a => new DepartmentAnnouncementReceipt { UserId = a.UserId, Name = NameOf(a.UserId), AcknowledgedOn = a.AcknowledgedOn }).ToList(),
				Waiting = audience.MemberUserIds.Where(id => !closed.Contains(id)).Select(id => new DepartmentAnnouncementReceipt { UserId = id, Name = NameOf(id) })
					.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
			};
		}

		public async Task<DepartmentAnnouncementResult> SaveAsync(int departmentId, DepartmentAnnouncementInput input, DepartmentAnnouncementActor actor, CancellationToken cancellationToken = default)
		{
			if (input == null || !await CanPublishAsync(departmentId, actor?.UserId))
				return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.NotAllowed);

			var now = DateTime.UtcNow;
			DepartmentAnnouncement existing = null;
			if (input.DepartmentAnnouncementId != 0)
			{
				existing = await _announcements.GetAsync(departmentId, input.DepartmentAnnouncementId, cancellationToken);
				if (existing == null)
					return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.NotFound);
				if (!IsOpen(existing, now))
					return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.Closed);
			}

			// A NUL cannot be stored by PostgreSQL and is never meant.
			var title = (input.Title ?? string.Empty).Replace("\0", string.Empty).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
			var body = (input.Body ?? string.Empty).Replace("\0", string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
			if (title.Length == 0) return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.TitleRequired);
			if (title.Length > DepartmentAnnouncementFormat.TitleMaxLength) return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.TitleTooLong);
			if (body.Length == 0) return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.BodyRequired);
			if (body.Length > DepartmentAnnouncementFormat.BodyMaxLength) return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.BodyTooLong);

			// A start that has passed means "now"; one that is already showing keeps the time it really started.
			var startsOn = input.StartsOn ?? existing?.StartsOn ?? now;
			if (startsOn < now)
				startsOn = existing != null && existing.StartsOn < now ? existing.StartsOn : now;
			if (input.EndsOn.HasValue && input.EndsOn.Value <= now) return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.EndInPast);
			if (input.EndsOn.HasValue && input.EndsOn.Value <= startsOn) return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.EndBeforeStart);

			var (audienceError, audience) = await CheckAudienceAsync(departmentId, input.Audience);
			if (audienceError != DepartmentAnnouncementErrors.None)
				return DepartmentAnnouncementResult.Fail(audienceError);

			if (existing == null && await _announcements.CountOpenAsync(departmentId, now, cancellationToken) >= DepartmentAnnouncementFormat.MaxOpen)
				return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.TooManyOpen);

			// Counted last, so a refused announcement uses nothing; one already waiting to be sent was counted when it was asked for.
			var pushPending = existing != null && existing.SendPush && !existing.PushedOn.HasValue;
			if (input.SendPush && !pushPending &&
				!await _abuseLimiter.TryAcquireMessageSendAsync(await _departments.GetDepartmentByIdAsync(departmentId, false), cancellationToken))
				return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.PushLimit);

			var before = existing == null ? null : Snapshot(existing);
			var announcement = existing ?? new DepartmentAnnouncement { DepartmentId = departmentId, Revision = 1, CreatedOn = now, CreatedByUserId = actor.UserId };
			announcement.Title = title;
			announcement.Body = body;
			announcement.StartsOn = startsOn;
			announcement.EndsOn = input.EndsOn;
			announcement.SendPush = input.SendPush;
			announcement.UpdatedOn = now;
			announcement.UpdatedByUserId = actor.UserId;
			announcement.Audience = audience;

			if (existing == null)
			{
				announcement = await _announcements.CreateAsync(announcement, cancellationToken);
			}
			else
			{
				if (!await _announcements.UpdateContentAsync(announcement, input.ShowAgain, now, cancellationToken))
					return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.Closed);
				announcement = await _announcements.GetAsync(departmentId, announcement.DepartmentAnnouncementId, cancellationToken) ?? announcement;
			}

			Audit(departmentId, actor, existing == null ? AuditLogTypes.AnnouncementPublished : AuditLogTypes.AnnouncementEdited, before, Snapshot(announcement));
			return DepartmentAnnouncementResult.Ok(announcement);
		}

		public async Task<DepartmentAnnouncementResult> WithdrawAsync(int departmentId, int announcementId, DepartmentAnnouncementActor actor, CancellationToken cancellationToken = default)
		{
			if (!await CanPublishAsync(departmentId, actor?.UserId))
				return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.NotAllowed);

			var announcement = await _announcements.GetAsync(departmentId, announcementId, cancellationToken);
			if (announcement == null)
				return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.NotFound);

			var before = Snapshot(announcement);
			var now = DateTime.UtcNow;
			if (!IsOpen(announcement, now) || !await _announcements.WithdrawAsync(departmentId, announcementId, actor.UserId, now, cancellationToken))
				return DepartmentAnnouncementResult.Fail(DepartmentAnnouncementErrors.Closed);

			announcement.WithdrawnOn = now;
			announcement.WithdrawnByUserId = actor.UserId;
			Audit(departmentId, actor, AuditLogTypes.AnnouncementWithdrawn, before, Snapshot(announcement));
			return DepartmentAnnouncementResult.Ok(announcement);
		}

		private static bool IsOpen(DepartmentAnnouncement announcement, DateTime utcNow) =>
			announcement.StateAt(utcNow) is DepartmentAnnouncementStates.Scheduled or DepartmentAnnouncementStates.Active;

		/// <summary>The rules to store: every one a kind that is offered (no single member) and an id of this department.</summary>
		private async Task<(DepartmentAnnouncementErrors Error, List<DepartmentAnnouncementAudience> Audience)> CheckAudienceAsync(int departmentId, List<ContentAudienceRule> rules)
		{
			var given = (rules ?? new List<ContentAudienceRule>()).Where(r => r != null).ToList();
			if (given.Count == 0)
				return (DepartmentAnnouncementErrors.AudienceRequired, null);

			// Refused rather than dropped: a rule that cannot be read must not quietly change who sees the announcement.
			if (given.Any(r => r.Kind != (int)ContentAudienceKinds.Everyone &&
				(r.Kind == (int)ContentAudienceKinds.User || !Enum.IsDefined(typeof(ContentAudienceKinds), r.Kind) || !ContentAudienceMatcher.TryId(r, out _))))
				return (DepartmentAnnouncementErrors.AudienceUnknown, null);

			var normalized = ContentAudienceMatcher.Normalize(given);
			foreach (var rule in normalized)
				if (rule.Kind != (int)ContentAudienceKinds.Everyone && !await BelongsAsync(departmentId, rule))
					return (DepartmentAnnouncementErrors.AudienceUnknown, null);

			return (DepartmentAnnouncementErrors.None,
				normalized.Select(r => new DepartmentAnnouncementAudience { DepartmentId = departmentId, Kind = r.Kind, RefId = r.RefId ?? string.Empty }).ToList());
		}

		private async Task<bool> BelongsAsync(int departmentId, IContentAudienceRule rule)
		{
			ContentAudienceMatcher.TryId(rule, out var id);
			return (ContentAudienceKinds)rule.Kind switch
			{
				ContentAudienceKinds.Group => (await _groups.GetGroupByIdAsync(id, false))?.DepartmentId == departmentId,
				ContentAudienceKinds.Role => (await _roles.GetRoleByIdAsync(id))?.DepartmentId == departmentId,
				ContentAudienceKinds.CertificationType => (await _certifications.GetCertificationTypeByIdAsync(id))?.DepartmentId == departmentId,
				ContentAudienceKinds.UnitType => (await _units.GetUnitTypeByIdAsync(id))?.DepartmentId == departmentId,
				ContentAudienceKinds.Shift => (await _shifts.GetShiftByIdAsync(id))?.DepartmentId == departmentId,
				_ => false
			};
		}

		#endregion Publishers

		#region Push

		public async Task<int> SendDuePushesAsync(DateTime utcNow, CancellationToken cancellationToken = default)
		{
			var pushed = 0;
			foreach (var announcement in await _announcements.GetPushDueAsync(utcNow, PushBatch, cancellationToken) ?? new List<DepartmentAnnouncement>())
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					// Claimed first: a crash part way loses the rest of this push rather than sending everyone a second one. The announcement
					// itself still shows when the app is opened.
					if (!await _announcements.TryClaimPushAsync(announcement.DepartmentAnnouncementId, utcNow, cancellationToken))
						continue;

					await PushAsync(announcement, cancellationToken);
					pushed++;
				}
				catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
				{
					throw;
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"The push of announcement {announcement.DepartmentAnnouncementId} (department {announcement.DepartmentId}) failed.");
				}
			}
			return pushed;
		}

		private async Task PushAsync(DepartmentAnnouncement announcement, CancellationToken cancellationToken)
		{
			var departmentId = announcement.DepartmentId;
			if (!ConfigHelper.CanTransmit(departmentId))
				return;

			var department = await _departments.GetDepartmentByIdAsync(departmentId, false);
			if (department == null)
				return;

			var members = (await _audience.ResolveAsync(departmentId, announcement.Audience)).MemberUserIds;
			members.ExceptWith((await _announcements.GetAcksAsync(departmentId, announcement.DepartmentAnnouncementId, announcement.Revision, cancellationToken)
				?? new List<DepartmentAnnouncementAck>()).Select(a => a.UserId));
			if (members.Count == 0)
				return;

			var profiles = new Dictionary<string, UserProfile>(await _profiles.GetAllProfilesForDepartmentAsync(departmentId) ?? new Dictionary<string, UserProfile>(),
				StringComparer.OrdinalIgnoreCase);
			var text = announcement.Body.Replace('\n', ' ');
			if (text.Length > PushTextMaxLength)
				text = text.Substring(0, PushTextMaxLength - 1).TrimEnd() + "…";

			foreach (var userId in members)
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					profiles.TryGetValue(userId, out var profile);
					await _push.PushNotification(new StandardPushMessage
					{
						Id = DepartmentAnnouncementFormat.PushCodePrefix + announcement.DepartmentAnnouncementId,
						Title = announcement.Title,
						SubTitle = text,
						DepartmentCode = department.Code,
						DepartmentId = departmentId,
						ToDispatchApp = true
					}, userId, profile);
				}
				catch (Exception ex) when (ex is not OperationCanceledException)
				{
					Logging.LogException(ex, $"Announcement {announcement.DepartmentAnnouncementId} could not be pushed to a member of department {departmentId}.");
				}
			}
		}

		#endregion Push

		/// <summary>What the audit row keeps: ids, times and flags. The text is not copied (the current text is on the announcement).</summary>
		private static string Snapshot(DepartmentAnnouncement a) => JsonConvert.SerializeObject(new
		{
			a.DepartmentAnnouncementId,
			a.StartsOn,
			a.EndsOn,
			a.Revision,
			a.SendPush,
			a.WithdrawnOn,
			Audience = string.Join(", ", a.Audience.Select(r => ((ContentAudienceKinds)r.Kind) + (string.IsNullOrEmpty(r.RefId) ? string.Empty : ":" + r.RefId)))
		});

		private void Audit(int departmentId, DepartmentAnnouncementActor actor, AuditLogTypes type, string before, string after)
		{
			_events.SendMessage(new AuditEvent
			{
				DepartmentId = departmentId,
				UserId = actor.UserId,
				Type = type,
				Before = before,
				After = after,
				IpAddress = actor.IpAddress,
				UserAgent = actor.UserAgent,
				ServerName = Environment.MachineName,
				Successful = true
			});
		}
	}
}
