using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Channel lifecycle and idempotent provisioning. Every Ensure* method is safe to call repeatedly:
	/// lookups go through the unique keys the migrations create, and a losing racer re-reads the winner.
	/// </summary>
	public class ChatChannelService : IChatChannelService
	{
		private static readonly TimeSpan ChannelListCacheLength = TimeSpan.FromSeconds(45);
		private const int MaxDerivedGroupNameLength = 100;

		/// <summary>How long a completed incident-channel backfill suppresses the next sweep for that command.</summary>
		private static readonly TimeSpan IncidentBackfillCacheLength = TimeSpan.FromMinutes(30);

		private readonly IChatChannelRepository _chatChannelRepository;
		private readonly IChatChannelMemberRepository _chatChannelMemberRepository;
		private readonly IChatChannelAccessRuleRepository _chatChannelAccessRuleRepository;
		private readonly IChatDepartmentSettingRepository _chatDepartmentSettingRepository;
		private readonly IChatPermissionService _chatPermissionService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IUnitsService _unitsService;
		private readonly IUserProfileService _userProfileService;
		private readonly ICallsService _callsService;
		private readonly IEventAggregator _eventAggregator;
		private readonly ICacheProvider _cacheProvider;
		private readonly IUnitOfWork _unitOfWork;

		// IncidentCommandService reaches back for channel provisioning through a Lazy<IChatChannelService>, so this
		// constructor edge does not close a resolution cycle.
		private readonly IIncidentCommandService _incidentCommandService;

		public ChatChannelService(IChatChannelRepository chatChannelRepository, IChatChannelMemberRepository chatChannelMemberRepository,
			IChatChannelAccessRuleRepository chatChannelAccessRuleRepository, IChatDepartmentSettingRepository chatDepartmentSettingRepository,
			IChatPermissionService chatPermissionService, IDepartmentsService departmentsService, IDepartmentGroupsService departmentGroupsService,
			IUnitsService unitsService, IUserProfileService userProfileService, ICallsService callsService, IEventAggregator eventAggregator,
			ICacheProvider cacheProvider, IUnitOfWork unitOfWork, IIncidentCommandService incidentCommandService)
		{
			_chatChannelRepository = chatChannelRepository;
			_chatChannelMemberRepository = chatChannelMemberRepository;
			_chatChannelAccessRuleRepository = chatChannelAccessRuleRepository;
			_chatDepartmentSettingRepository = chatDepartmentSettingRepository;
			_chatPermissionService = chatPermissionService;
			_departmentsService = departmentsService;
			_departmentGroupsService = departmentGroupsService;
			_unitsService = unitsService;
			_userProfileService = userProfileService;
			_callsService = callsService;
			_eventAggregator = eventAggregator;
			_cacheProvider = cacheProvider;
			_unitOfWork = unitOfWork;
			_incidentCommandService = incidentCommandService;
		}

		public async Task<ChatChannel> GetChannelByIdAsync(string chatChannelId)
		{
			return await _chatChannelRepository.GetByIdAsync(chatChannelId);
		}

		public async Task<List<ChatChannel>> GetChannelsByIdsAsync(IEnumerable<string> chatChannelIds)
		{
			var ids = chatChannelIds?
				.Where(id => !string.IsNullOrWhiteSpace(id))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();

			if (ids == null || ids.Count == 0)
				return new List<ChatChannel>();

			var channels = await _chatChannelRepository.GetByIdsAsync(ids);
			return channels?.ToList() ?? new List<ChatChannel>();
		}

		public async Task<List<ChatChannel>> GetChannelsForUserAsync(int departmentId, string userId, int? activeUnitId, bool includeArchived = false)
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) ||
				!await IsActiveDepartmentUserAsync(departmentId, userId))
				return new List<ChatChannel>();

			async Task<List<ChatChannel>> getChannels()
			{
				var results = new Dictionary<string, ChatChannel>(StringComparer.OrdinalIgnoreCase);

				var departmentChannel = await EnsureDepartmentChannelAsync(departmentId);
				if (departmentChannel != null)
					results[departmentChannel.ChatChannelId] = departmentChannel;

				// Loaded once: source for the admin group-channel matching here AND the
				// implicit-audience pass further down.
				var allChannels = await _chatChannelRepository.GetAllByDepartmentIdAsync(departmentId, includeArchived);

				// Department admins and dispatchers get every group's default channel; everyone else gets
				// only the group they belong to. Existing channels come from the bulk load above — only
				// groups with no channel yet hit provisioning, and one bad group cannot blank the list.
				var canSeeAllOperationalChannels = await _chatPermissionService.IsDepartmentAdminAsync(departmentId, userId) ||
					await _chatPermissionService.CanAccessDepartmentOperationalChannelsAsync(departmentId, userId);
				if (canSeeAllOperationalChannels)
				{
					var allGroups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(departmentId);
					if (allGroups != null && allGroups.Count > 0)
					{
						var groupChannelsByGroupId = allChannels?
							.Where(c => c.ChannelType == (int)ChatChannelType.GroupDefault && c.GroupId.HasValue)
							.GroupBy(c => c.GroupId.Value)
							.ToDictionary(g => g.Key, g => g.First());

						foreach (var departmentGroup in allGroups)
						{
							try
							{
								ChatChannel groupChannel;
								if (groupChannelsByGroupId == null || !groupChannelsByGroupId.TryGetValue(departmentGroup.DepartmentGroupId, out groupChannel))
									groupChannel = await EnsureGroupChannelAsync(departmentGroup);

								if (groupChannel != null)
									results[groupChannel.ChatChannelId] = groupChannel;
							}
							catch (Exception ex)
							{
								Logging.LogException(ex);
							}
						}
					}
				}
				else
				{
					var group = await _departmentGroupsService.GetGroupForUserAsync(userId, departmentId);
					if (group != null)
					{
						var groupChannel = await EnsureGroupChannelAsync(group);
						if (groupChannel != null)
							results[groupChannel.ChatChannelId] = groupChannel;
					}
				}

				// Chatbot channels are provisioned when a chatbot session starts — the list path only
				// surfaces an existing one, and only when the department has the chatbot enabled.
				var settings = await GetDepartmentSettingsAsync(departmentId);
				if (settings == null || settings.ChatbotEnabled)
				{
					var chatbotChannel = await _chatChannelRepository.GetChatbotChannelAsync(departmentId, userId);
					if (chatbotChannel != null)
						results[chatbotChannel.ChatChannelId] = chatbotChannel;
				}

				// Explicit memberships (DMs, ad-hoc groups, custom channel invites).
				var memberships = await _chatChannelMemberRepository.GetActiveByUserIdAsync(departmentId, userId);
				var membershipIds = memberships?.Select(m => m.ChatChannelId).Distinct().ToList();
				if (membershipIds != null && membershipIds.Count > 0)
				{
					var channels = await _chatChannelRepository.GetByIdsAsync(membershipIds);
					if (channels != null)
						foreach (var channel in channels)
						{
							// Incident/default membership rows are only read-state. They can outlive the
							// assignment that originally granted access, so every row must be re-evaluated.
							if (channel.DepartmentId == departmentId &&
								await _chatPermissionService.CanAccessChannelAsync(channel, userId, activeUnitId))
								results[channel.ChatChannelId] = channel;
						}
				}

				// Channels where the active unit is the participant (Dispatch/IC ↔ unit DMs, units
				// invited to groups) — the unit's operator must see them without a personal member row.
				// The caller-supplied unit only counts when the user actually crews it; otherwise any
				// department member could list another unit's private channels.
				if (activeUnitId.HasValue && await _chatPermissionService.CanSendAsUnitAsync(userId, activeUnitId.Value, departmentId))
				{
					// The unit's standing dispatch line is provisioned on the unit's first channel list
					// rather than at unit creation, so pre-existing units heal themselves. Best-effort:
					// the list must survive a provisioning failure.
					try
					{
						var unitDispatchChannel = await EnsureUnitDispatchChannelAsync(departmentId, activeUnitId.Value);
						if (unitDispatchChannel != null)
							results[unitDispatchChannel.ChatChannelId] = unitDispatchChannel;
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}

					var unitMemberships = await _chatChannelMemberRepository.GetActiveByUnitIdAsync(departmentId, activeUnitId.Value);
					var unitChannelIds = unitMemberships?
						.Select(m => m.ChatChannelId)
						.Distinct()
						.Where(id => !results.ContainsKey(id))
						.ToList();
					if (unitChannelIds != null && unitChannelIds.Count > 0)
					{
						var channels = await _chatChannelRepository.GetByIdsAsync(unitChannelIds);
						if (channels != null)
							foreach (var channel in channels)
							{
								if (channel.DepartmentId == departmentId &&
									await _chatPermissionService.CanAccessChannelAsync(channel, userId, activeUnitId))
									results[channel.ChatChannelId] = channel;
							}
					}
				}

				// Implicit-audience channels (custom rule-based, incident channels including the leads and
				// dispatch lines, and unit dispatch lines): evaluate access per channel; evaluations are
				// cached by the permission service.
				if (allChannels != null)
				{
					foreach (var channel in allChannels)
					{
						if (results.ContainsKey(channel.ChatChannelId))
							continue;

						var type = (ChatChannelType)channel.ChannelType;
						if (type != ChatChannelType.CustomLocked && type != ChatChannelType.Incident &&
							type != ChatChannelType.IncidentLane && type != ChatChannelType.IncidentCommand &&
							type != ChatChannelType.IncidentLeads && type != ChatChannelType.IncidentDispatch &&
							type != ChatChannelType.UnitDispatch && type != ChatChannelType.IncidentCommanderLine)
							continue;

						if (await _chatPermissionService.CanAccessChannelAsync(channel, userId, activeUnitId))
							results[channel.ChatChannelId] = channel;
					}
				}

				return results.Values
					.Where(c => c.DepartmentId == departmentId && (includeArchived || !c.IsArchived))
					.OrderByDescending(c => c.LastMessageOn ?? c.CreatedOn)
					.ToList();
			}

			if (!SystemBehaviorConfig.CacheEnabled)
				return await getChannels();

			// Brief per-user list cache; any channel mutation bumps the shared version (see
			// ChatPermissionService.InvalidateChannelCacheAsync) which rolls every list key forward.
			var version = await _cacheProvider.GetStringAsync(ChatPermissionService.ChannelListVersionCacheKey) ?? "0";
			var cacheKey = $"chatchannellist:{departmentId}:{userId?.ToLowerInvariant()}:{activeUnitId.GetValueOrDefault()}:{includeArchived}:{version}";

			return await _cacheProvider.RetrieveAsync(cacheKey, getChannels, ChannelListCacheLength);
		}

		public async Task<ChatChannel> GetOrCreateDirectMessageChannelAsync(int departmentId, string creatorUserId, string targetUserId, int? targetUnitId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var hasTargetUser = !string.IsNullOrWhiteSpace(targetUserId);
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(creatorUserId) || hasTargetUser == targetUnitId.HasValue)
				return null;

			if (!await IsActiveDepartmentUserAsync(departmentId, creatorUserId))
				throw new UnauthorizedAccessException("The creator does not belong to this department.");

			// A DM with yourself would put the same user in the member list twice and violate
			// the unique (ChatChannelId, UserId) member index; the clients never offer it.
			if (!targetUnitId.HasValue && string.Equals(creatorUserId, targetUserId, StringComparison.OrdinalIgnoreCase))
				return null;

			Unit targetUnit = null;
			if (targetUnitId.HasValue)
			{
				targetUnit = await _unitsService.GetUnitByIdAsync(targetUnitId.Value);
				if (targetUnit == null || targetUnit.DepartmentId != departmentId)
					throw new UnauthorizedAccessException("The target unit does not belong to this department.");
			}
			else if (!await IsActiveDepartmentUserAsync(departmentId, targetUserId))
			{
				throw new UnauthorizedAccessException("The target user does not belong to this department.");
			}

			var dmKey = BuildDmKey(creatorUserId, targetUserId, targetUnitId);

			var existing = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);
			if (existing != null)
				return existing.DepartmentId == departmentId ? existing : null;

			var channel = new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)ChatChannelType.DirectMessage,
				CreatedByUserId = creatorUserId,
				CreatedOn = DateTime.UtcNow,
				DmKey = dmKey
			};

			var members = new List<ChatChannelMember>
			{
				NewMemberRow(channel, ChatParticipantType.User, creatorUserId, null, null, creatorUserId)
			};

			if (targetUnitId.HasValue)
				members.Add(NewMemberRow(channel, ChatParticipantType.Unit, null, targetUnitId, targetUnit?.Name, creatorUserId));
			else
				members.Add(NewMemberRow(channel, ChatParticipantType.User, targetUserId, null, null, creatorUserId));

			ChatChannel saved;
			try
			{
				saved = await _chatChannelRepository.CreateDirectMessageChannelAsync(channel, members, cancellationToken);
			}
			catch (Exception)
			{
				// Unique (DepartmentId, DmKey) index backstops a true insert race; adopt the winner.
				var winner = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);
				if (winner != null)
					return winner;

				throw;
			}

			if (saved == null)
				saved = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);

			if (saved != null && string.Equals(saved.ChatChannelId, channel.ChatChannelId, StringComparison.OrdinalIgnoreCase))
			{
				// Roll the channel-list cache version so both participants see the new DM on their
				// next GetChannels instead of waiting out the 45s per-user list cache.
				await _chatPermissionService.InvalidateChannelCacheAsync(saved.ChatChannelId);
				PublishChannelEvent(saved, ChatEventKinds.ChannelProvisioned);
			}

			return saved;
		}

		public async Task<ChatChannel> CreateAdHocGroupChannelAsync(int departmentId, string creatorUserId, string name, List<string> memberUserIds, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(creatorUserId) ||
				!await IsActiveDepartmentUserAsync(departmentId, creatorUserId))
				throw new UnauthorizedAccessException("The creator does not belong to this department.");

			// Validate all member memberships before any write, so an invalid member never leaves an
			// orphaned channel or partial member rows to roll back.
			var validatedMemberIds = memberUserIds == null
				? new List<string>()
				: memberUserIds.Where(m => !string.IsNullOrWhiteSpace(m) && !string.Equals(m, creatorUserId, StringComparison.OrdinalIgnoreCase)).Distinct().ToList();

			// Batch-validate all memberships in a single query instead of one round trip per member.
			var membersInDepartment = await _departmentsService.GetMemberUserIdsInDepartmentAsync(departmentId, validatedMemberIds);
			if (validatedMemberIds.Any(id => !membersInDepartment.Contains(id)))
				throw new UnauthorizedAccessException("Every member must belong to this department.");

			foreach (var memberId in validatedMemberIds)
			{
				if (await _departmentsService.IsUserDisabledAsync(memberId, departmentId))
					throw new UnauthorizedAccessException("Every member must be active in this department.");
			}

			if (string.IsNullOrWhiteSpace(name))
				name = await BuildAdHocGroupNameAsync(validatedMemberIds);

			var channel = new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)ChatChannelType.AdHocGroup,
				Name = name,
				CreatedByUserId = creatorUserId,
				CreatedOn = DateTime.UtcNow
			};

			await _chatChannelRepository.InsertAsync(channel, cancellationToken);

			await AddMemberRowAsync(channel, ChatParticipantType.User, creatorUserId, null, null, creatorUserId, cancellationToken, isModerator: true);

			foreach (var memberId in validatedMemberIds)
			{
				await AddMemberRowAsync(channel, ChatParticipantType.User, memberId, null, null, creatorUserId, cancellationToken);
			}

			await _chatPermissionService.InvalidateChannelCacheAsync(channel.ChatChannelId);
			PublishChannelEvent(channel, ChatEventKinds.ChannelProvisioned);

			return channel;
		}

		private async Task<string> BuildAdHocGroupNameAsync(List<string> memberUserIds)
		{
			var names = new List<string>();
			if (memberUserIds != null && memberUserIds.Count > 0)
			{
				var profiles = await _userProfileService.GetSelectedUserProfilesAsync(memberUserIds);
				foreach (var profile in profiles ?? new List<UserProfile>())
				{
					var displayName = profile?.FullName?.AsFirstNameLastName;
					if (!string.IsNullOrWhiteSpace(displayName))
						names.Add(displayName);
				}
			}

			if (names.Count == 0)
				return "New group";

			names.Sort(StringComparer.OrdinalIgnoreCase);
			var joined = string.Join(", ", names);
			if (joined.Length <= MaxDerivedGroupNameLength)
				return joined;

			var kept = new List<string>();
			var length = 0;
			foreach (var displayName in names)
			{
				var addition = (kept.Count == 0 ? 0 : 2) + displayName.Length;
				if (length + addition + 6 > MaxDerivedGroupNameLength)
					break;

				kept.Add(displayName);
				length += addition;
			}

			if (kept.Count == 0)
				kept.Add(names[0].Length > MaxDerivedGroupNameLength - 6
					? names[0].Substring(0, MaxDerivedGroupNameLength - 6)
					: names[0]);

			var remaining = names.Count - kept.Count;
			return remaining > 0 ? $"{string.Join(", ", kept)} +{remaining}" : string.Join(", ", kept);
		}

		public async Task<ChatChannel> CreateCustomChannelAsync(int departmentId, string creatorUserId, string name, string topic, List<ChatChannelAccessRule> accessRules, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(creatorUserId) ||
				!await IsActiveDepartmentUserAsync(departmentId, creatorUserId) ||
				!await _chatPermissionService.IsDepartmentAdminAsync(departmentId, creatorUserId))
				throw new UnauthorizedAccessException("Only an administrator in this department can create a custom channel.");

			var channel = new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)ChatChannelType.CustomLocked,
				Name = name,
				Topic = topic,
				CreatedByUserId = creatorUserId,
				CreatedOn = DateTime.UtcNow
			};

			await _chatChannelRepository.InsertAsync(channel, cancellationToken);

			await AddMemberRowAsync(channel, ChatParticipantType.User, creatorUserId, null, null, creatorUserId, cancellationToken, isModerator: true);

			if (accessRules != null)
			{
				foreach (var rule in accessRules)
				{
					rule.ChatChannelAccessRuleId = Guid.NewGuid().ToString();
					rule.ChatChannelId = channel.ChatChannelId;
					rule.DepartmentId = departmentId;
					rule.AddedByUserId = creatorUserId;
					rule.AddedOn = DateTime.UtcNow;

					await _chatChannelAccessRuleRepository.InsertAsync(rule, cancellationToken);
				}
			}

			await _chatPermissionService.InvalidateChannelCacheAsync(channel.ChatChannelId);
			PublishChannelEvent(channel, ChatEventKinds.ChannelProvisioned);

			return channel;
		}

		public async Task<ChatChannel> UpdateChannelAsync(int departmentId, string chatChannelId, string name, string topic, string byUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var channel = await _chatChannelRepository.GetByIdAsync(chatChannelId);
			if (channel == null || channel.DepartmentId != departmentId ||
				!await _chatPermissionService.CanModerateChannelAsync(channel, byUserId))
				return null;

			// Targeted update: a full-row write here would rewind LastMessageSeq/LastMessageOn over the
			// atomic allocator's work.
			var modifiedOn = DateTime.UtcNow;
			await _chatChannelRepository.UpdateChannelInfoAsync(chatChannelId, name ?? channel.Name, topic, modifiedOn, cancellationToken);

			channel.Name = name ?? channel.Name;
			channel.Topic = topic;
			channel.ModifiedOn = modifiedOn;

			PublishChannelEvent(channel, ChatEventKinds.ChannelUpdated);

			return channel;
		}

		public async Task<bool> SetChannelArchivedAsync(int departmentId, string chatChannelId, bool archived, string byUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var channel = await _chatChannelRepository.GetByIdAsync(chatChannelId);
			if (channel == null || channel.DepartmentId != departmentId ||
				!await _chatPermissionService.CanModerateChannelAsync(channel, byUserId))
				return false;

			var archivedOn = archived ? DateTime.UtcNow : (DateTime?)null;
			await _chatChannelRepository.SetArchivedAsync(chatChannelId, archived, archivedOn, DateTime.UtcNow, cancellationToken);

			channel.IsArchived = archived;
			channel.ArchivedOn = archivedOn;
			channel.ModifiedOn = DateTime.UtcNow;

			await _chatPermissionService.InvalidateChannelCacheAsync(chatChannelId);

			PublishChannelEvent(channel, ChatEventKinds.ChannelUpdated);

			return true;
		}

		public async Task<List<ChatChannelMember>> GetMembersAsync(string chatChannelId)
		{
			var channel = await _chatChannelRepository.GetByIdAsync(chatChannelId);
			if (channel == null)
				return new List<ChatChannelMember>();

			var members = await _chatChannelMemberRepository.GetByChannelIdAsync(chatChannelId);
			return members?.Where(m => m.DepartmentId == channel.DepartmentId).ToList() ?? new List<ChatChannelMember>();
		}

		public async Task<List<ChatChannelMember>> GetActiveMembershipsForUserAsync(int departmentId, string userId)
		{
			var members = await _chatChannelMemberRepository.GetActiveByUserIdAsync(departmentId, userId);
			return members?.ToList() ?? new List<ChatChannelMember>();
		}

		public async Task<long> GetUnreadMessageCountForUserAsync(int departmentId, string userId, int? activeUnitId)
		{
			// The v4 channel list's reads: the access-checked channels (cached briefly per user), then the read pointers —
			// the member's own rows first, then the active unit's (first row per channel wins).
			var channels = await GetChannelsForUserAsync(departmentId, userId, activeUnitId);
			if (channels == null || channels.Count == 0)
				return 0;

			var membersByChannel = new Dictionary<string, ChatChannelMember>(StringComparer.OrdinalIgnoreCase);
			void addMembers(IEnumerable<ChatChannelMember> rows)
			{
				foreach (var member in rows ?? Enumerable.Empty<ChatChannelMember>())
				{
					if (member?.ChatChannelId != null && !membersByChannel.ContainsKey(member.ChatChannelId))
						membersByChannel.Add(member.ChatChannelId, member);
				}
			}

			addMembers(await GetActiveMembershipsForUserAsync(departmentId, userId));
			if (activeUnitId.HasValue)
				addMembers(await GetActiveMembershipsForUnitAsync(departmentId, activeUnitId.Value));

			var listed = channels.Where(c => c != null && !string.IsNullOrWhiteSpace(c.ChatChannelId)).ToList();
			if (listed.Count == 0)
				return 0;

			// The cached list can trail sends by its cache lifetime; one primary-key read brings every sequence current.
			var sequences = await _chatChannelRepository.GetLastMessageSeqsByIdsAsync(listed.Select(c => c.ChatChannelId));

			long total = 0;
			foreach (var channel in listed)
			{
				membersByChannel.TryGetValue(channel.ChatChannelId, out var member);
				var lastMessageSeq = sequences != null && sequences.TryGetValue(channel.ChatChannelId, out var current) ? Math.Max(current, channel.LastMessageSeq) : channel.LastMessageSeq;
				total += ChatReadState.UnreadCount(lastMessageSeq, member);
			}

			return total;
		}

		public async Task<List<ChatChannelUnread>> GetUnreadChannelsForUserAsync(int departmentId, string userId, bool includeRead = false)
		{
			// The same reads as the v4 channel list for a personal (not acting as a unit) caller: the access-checked channel
			// list, then the member's own rows for the read pointers (first row per channel wins, as there).
			var channels = await GetChannelsForUserAsync(departmentId, userId, null);
			if (channels == null || channels.Count == 0)
				return new List<ChatChannelUnread>();

			var membersByChannel = new Dictionary<string, ChatChannelMember>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in await GetActiveMembershipsForUserAsync(departmentId, userId))
			{
				if (member?.ChatChannelId != null && !membersByChannel.ContainsKey(member.ChatChannelId))
					membersByChannel.Add(member.ChatChannelId, member);
			}

			var result = new List<ChatChannelUnread>();
			foreach (var channel in channels.Where(c => c != null && c.DepartmentId == departmentId && !c.IsArchived))
			{
				membersByChannel.TryGetValue(channel.ChatChannelId, out var member);
				var unread = ChatReadState.UnreadCount(channel, member);

				if (unread <= 0 && !includeRead)
					continue;

				result.Add(new ChatChannelUnread { Channel = channel, Member = member, UnreadCount = unread, DisplayName = channel.Name });
			}

			await LabelDirectMessagesAsync(result, userId);

			return result
				.OrderByDescending(x => x.Channel.LastMessageOn ?? DateTime.MinValue)
				.ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
				.ToList();
		}

		/// <summary>Names an unnamed direct message after its counterpart (display-name override, else profile name), as the v4 list does.</summary>
		private async Task LabelDirectMessagesAsync(List<ChatChannelUnread> channels, string userId)
		{
			var directMessages = channels
				.Where(c => c.Channel.ChannelType == (int)ChatChannelType.DirectMessage && string.IsNullOrWhiteSpace(c.Channel.Name))
				.ToList();

			if (directMessages.Count == 0)
				return;

			var counterparts = new Dictionary<string, ChatChannelMember>(StringComparer.OrdinalIgnoreCase);
			foreach (var member in await GetActiveMembersForChannelsAsync(directMessages.Select(c => c.Channel.ChatChannelId).ToList()))
			{
				if (member?.ChatChannelId == null || (member.UserId != null && string.Equals(member.UserId, userId, StringComparison.OrdinalIgnoreCase)))
					continue;

				if (!counterparts.ContainsKey(member.ChatChannelId))
					counterparts.Add(member.ChatChannelId, member);
			}

			var userIds = counterparts.Values
				.Where(m => string.IsNullOrWhiteSpace(m.DisplayNameOverride) && !string.IsNullOrWhiteSpace(m.UserId))
				.Select(m => m.UserId)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList();

			var namesByUserId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (userIds.Count > 0)
			{
				foreach (var profile in await _userProfileService.GetSelectedUserProfilesAsync(userIds) ?? new List<UserProfile>())
				{
					if (profile?.UserId != null && !namesByUserId.ContainsKey(profile.UserId))
						namesByUserId.Add(profile.UserId, profile.FullName?.AsFirstNameLastName);
				}
			}

			foreach (var channel in directMessages)
			{
				if (!counterparts.TryGetValue(channel.Channel.ChatChannelId, out var counterpart))
					continue;

				if (!string.IsNullOrWhiteSpace(counterpart.DisplayNameOverride))
					channel.DisplayName = counterpart.DisplayNameOverride;
				else if (counterpart.UserId != null && namesByUserId.TryGetValue(counterpart.UserId, out var name) && !string.IsNullOrWhiteSpace(name))
					channel.DisplayName = name;
			}
		}

		public async Task<List<ChatChannelMember>> GetActiveMembershipsForUnitAsync(int departmentId, int unitId)
		{
			var members = await _chatChannelMemberRepository.GetActiveByUnitIdAsync(departmentId, unitId);
			return members?.ToList() ?? new List<ChatChannelMember>();
		}

		public async Task<List<ChatChannelMember>> GetActiveMembersForChannelsAsync(List<string> chatChannelIds)
		{
			if (chatChannelIds == null || chatChannelIds.Count == 0)
				return new List<ChatChannelMember>();

			var members = await _chatChannelMemberRepository.GetActiveByChannelIdsAsync(chatChannelIds);
			return members?.ToList() ?? new List<ChatChannelMember>();
		}

		public async Task<ChatChannelMember> GetUserMembershipAsync(string chatChannelId, string userId)
		{
			return await _chatChannelMemberRepository.GetUserMemberAsync(chatChannelId, userId);
		}

		public async Task<ChatChannelMember> GetUnitMembershipAsync(string chatChannelId, int unitId)
		{
			return await _chatChannelMemberRepository.GetUnitMemberAsync(chatChannelId, unitId);
		}

		public async Task<List<ChatChannelMember>> AddMembersAsync(int departmentId, string chatChannelId, List<string> userIds, string addedByUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var channel = await _chatChannelRepository.GetByIdAsync(chatChannelId);
			if (channel == null || channel.DepartmentId != departmentId)
				return new List<ChatChannelMember>();

			if (channel.ChannelType == (int)ChatChannelType.DirectMessage)
				throw new InvalidOperationException("Direct message channels have a fixed membership.");

			if (channel.ChannelType != (int)ChatChannelType.AdHocGroup && channel.ChannelType != (int)ChatChannelType.CustomLocked)
				throw new InvalidOperationException("Members cannot be added to this channel type.");

			var canModerate = await _chatPermissionService.CanModerateChannelAsync(channel, addedByUserId);
			var actorMember = await _chatChannelMemberRepository.GetUserMemberAsync(chatChannelId, addedByUserId);
			var isActiveMember = actorMember != null && actorMember.DepartmentId == departmentId && !actorMember.RemovedOn.HasValue &&
				await IsActiveDepartmentUserAsync(departmentId, addedByUserId);

			if ((channel.ChannelType == (int)ChatChannelType.CustomLocked && !canModerate) || (!isActiveMember && !canModerate))
				throw new UnauthorizedAccessException("The actor cannot add members to this channel.");

			var added = new List<ChatChannelMember>();

			if (userIds != null)
			{
				foreach (var userId in userIds.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct())
				{
					if (!await IsActiveDepartmentUserAsync(channel.DepartmentId, userId))
						throw new UnauthorizedAccessException("Every member must belong to this department.");

					var existing = await _chatChannelMemberRepository.GetUserMemberAsync(chatChannelId, userId);
					if (existing != null)
					{
						if (existing.RemovedOn.HasValue)
						{
							// Targeted re-activation: a full-row write would rewind read/delivered pointers.
							await _chatChannelMemberRepository.SetMemberActiveAsync(existing.ChatChannelMemberId, true, cancellationToken);
							existing.RemovedOn = null;
							existing.JoinedOn = DateTime.UtcNow;
							existing.AddedByUserId = addedByUserId;
							existing.ModifiedOn = DateTime.UtcNow;
							added.Add(existing);
						}

						continue;
					}

					added.Add(await AddMemberRowAsync(channel, ChatParticipantType.User, userId, null, null, addedByUserId, cancellationToken));
				}
			}

			await _chatPermissionService.InvalidateChannelCacheAsync(chatChannelId);

			if (added.Count > 0)
				PublishChannelEvent(channel, ChatEventKinds.ChannelUpdated);

			return added;
		}

		public async Task<bool> RemoveMemberAsync(int departmentId, string chatChannelId, string userId, string removedByUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var channel = await _chatChannelRepository.GetByIdAsync(chatChannelId);
			if (channel == null || channel.DepartmentId != departmentId ||
				!await IsActiveDepartmentUserAsync(departmentId, removedByUserId))
				return false;

			if (!string.Equals(userId, removedByUserId, StringComparison.OrdinalIgnoreCase) &&
				!await _chatPermissionService.CanModerateChannelAsync(channel, removedByUserId))
				return false;

			var member = await _chatChannelMemberRepository.GetUserMemberAsync(chatChannelId, userId);
			if (member == null || member.DepartmentId != departmentId || member.RemovedOn.HasValue)
				return false;

			await _chatChannelMemberRepository.SetMemberActiveAsync(member.ChatChannelMemberId, false, cancellationToken);
			await _chatPermissionService.InvalidateChannelCacheAsync(chatChannelId);

			PublishChannelEvent(channel, ChatEventKinds.ChannelUpdated);

			return true;
		}

		public async Task<bool> ReplaceAccessRulesAsync(int departmentId, string chatChannelId, List<ChatChannelAccessRule> accessRules, string byUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var channel = await _chatChannelRepository.GetByIdAsync(chatChannelId);
			if (channel == null || channel.DepartmentId != departmentId || channel.ChannelType != (int)ChatChannelType.CustomLocked ||
				!await _chatPermissionService.CanModerateChannelAsync(channel, byUserId))
				return false;

			// Open a shared connection/transaction so the delete and re-inserts commit atomically.
			_unitOfWork.CreateOrGetConnection();
			try
			{
				await _chatChannelAccessRuleRepository.DeleteByChannelIdAsync(chatChannelId, cancellationToken);

				if (accessRules != null)
				{
					foreach (var rule in accessRules)
					{
						rule.ChatChannelAccessRuleId = Guid.NewGuid().ToString();
						rule.ChatChannelId = chatChannelId;
						rule.DepartmentId = channel.DepartmentId;
						rule.AddedByUserId = byUserId;
						rule.AddedOn = DateTime.UtcNow;

						await _chatChannelAccessRuleRepository.InsertAsync(rule, cancellationToken);
					}
				}

				_unitOfWork.CommitChanges();
			}
			catch
			{
				_unitOfWork.DiscardChanges();
				throw;
			}

			await _chatPermissionService.InvalidateChannelCacheAsync(chatChannelId);

			PublishChannelEvent(channel, ChatEventKinds.ChannelUpdated);

			return true;
		}

		public async Task<ChatChannelMember> EnsureMemberStateAsync(string chatChannelId, int departmentId, string userId, int? unitId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var channel = await _chatChannelRepository.GetByIdAsync(chatChannelId);
			if (channel == null || channel.DepartmentId != departmentId || string.IsNullOrWhiteSpace(userId) ||
				!await _chatPermissionService.CanAccessChannelAsync(channel, userId, unitId))
				return null;

			// Invite-only channel types never self-grant membership: an existing row is reactivated,
			// a missing one is rejected. Implicit-audience types may lazily create the state row.
			var inviteOnly = channel.ChannelType == (int)ChatChannelType.DirectMessage ||
				channel.ChannelType == (int)ChatChannelType.AdHocGroup ||
				channel.ChannelType == (int)ChatChannelType.CustomLocked;

			if (unitId.HasValue)
			{
				var unitMember = await _chatChannelMemberRepository.GetUnitMemberAsync(chatChannelId, unitId.Value);
				if (unitMember != null)
				{
					if (inviteOnly && unitMember.RemovedOn.HasValue)
					{
						await _chatChannelMemberRepository.SetMemberActiveAsync(unitMember.ChatChannelMemberId, true, cancellationToken);
						unitMember.RemovedOn = null;
						unitMember.ModifiedOn = DateTime.UtcNow;
					}

					return unitMember;
				}

				if (inviteOnly)
					throw new UnauthorizedAccessException("Membership in this channel is by invitation only.");

				var unit = await _unitsService.GetUnitByIdAsync(unitId.Value);
				if (unit == null || unit.DepartmentId != channel.DepartmentId)
					throw new UnauthorizedAccessException("The unit does not belong to this channel's department.");

				return await _chatChannelMemberRepository.InsertAsync(new ChatChannelMember
				{
					ChatChannelMemberId = Guid.NewGuid().ToString(),
					ChatChannelId = chatChannelId,
					DepartmentId = departmentId,
					ParticipantType = (int)ChatParticipantType.Unit,
					UnitId = unitId,
					DisplayNameOverride = unit?.Name,
					JoinedOn = DateTime.UtcNow
				}, cancellationToken);
			}

			var member = await _chatChannelMemberRepository.GetUserMemberAsync(chatChannelId, userId);
			if (member != null)
			{
				if (inviteOnly && member.RemovedOn.HasValue)
				{
					await _chatChannelMemberRepository.SetMemberActiveAsync(member.ChatChannelMemberId, true, cancellationToken);
					member.RemovedOn = null;
					member.ModifiedOn = DateTime.UtcNow;
				}

				return member;
			}

			if (inviteOnly)
				throw new UnauthorizedAccessException("Membership in this channel is by invitation only.");

			return await _chatChannelMemberRepository.InsertAsync(new ChatChannelMember
			{
				ChatChannelMemberId = Guid.NewGuid().ToString(),
				ChatChannelId = chatChannelId,
				DepartmentId = departmentId,
				ParticipantType = (int)ChatParticipantType.User,
				UserId = userId,
				JoinedOn = DateTime.UtcNow
			}, cancellationToken);
		}

		public async Task<bool> SetNotificationPreferenceAsync(string chatChannelId, int departmentId, string userId, ChatNotificationPreference preference, CancellationToken cancellationToken = default(CancellationToken))
		{
			var member = await EnsureMemberStateAsync(chatChannelId, departmentId, userId, null, cancellationToken);
			if (member == null)
				return false;

			return await _chatChannelMemberRepository.SetMemberNotificationPreferenceAsync(member.ChatChannelMemberId, (int)preference, cancellationToken);
		}

		public async Task<ChatChannel> EnsureDepartmentChannelAsync(int departmentId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var existing = await _chatChannelRepository.GetDepartmentDefaultAsync(departmentId);
			if (existing != null)
				return existing;

			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
			if (department == null)
				return null;

			return await InsertProvisionedChannelAsync(new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)ChatChannelType.DepartmentDefault,
				Name = department.Name,
				CreatedOn = DateTime.UtcNow
			}, () => _chatChannelRepository.GetDepartmentDefaultAsync(departmentId), cancellationToken);
		}

		public async Task<ChatChannel> EnsureGroupChannelAsync(DepartmentGroup group, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (group == null)
				return null;

			var existing = await _chatChannelRepository.GetByGroupIdAsync(group.DepartmentGroupId);
			if (existing != null)
				return existing;

			return await InsertProvisionedChannelAsync(new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = group.DepartmentId,
				ChannelType = (int)ChatChannelType.GroupDefault,
				Name = group.Name,
				GroupId = group.DepartmentGroupId,
				CreatedOn = DateTime.UtcNow
			}, () => _chatChannelRepository.GetByGroupIdAsync(group.DepartmentGroupId), cancellationToken);
		}

		public async Task<ChatChannel> EnsureIncidentChannelAsync(int departmentId, int callId, string callName, CancellationToken cancellationToken = default(CancellationToken))
		{
			// Callers without the call in hand (the backfill) pass no name; resolve it here so healed
			// channels get the real call name instead of the "Call {id}" fallback.
			var name = !string.IsNullOrWhiteSpace(callName) ? callName.Trim() : await ResolveIncidentPrefixAsync(callId, null);

			var existing = await _chatChannelRepository.GetByCallIdAndTypeAsync(callId, (int)ChatChannelType.Incident);
			if (existing != null)
				return await ApplyProvisionedNameAsync(existing, name, cancellationToken);

			return await InsertProvisionedChannelAsync(new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)ChatChannelType.Incident,
				Name = name,
				CallId = callId,
				CreatedOn = DateTime.UtcNow
			}, () => _chatChannelRepository.GetByCallIdAndTypeAsync(callId, (int)ChatChannelType.Incident), cancellationToken);
		}

		public async Task<ChatChannel> EnsureLaneChannelAsync(CommandStructureNode node, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (node == null)
				return null;

			return await EnsureLaneChannelCoreAsync(node, await ResolveLanePrefixAsync(node.CallId), cancellationToken);
		}

		/// <summary>
		/// Incident-scoped channel names all start with the incident (or call) name; the incident channel's
		/// own name IS that prefix, so prefer reusing it over re-deriving from the call.
		/// </summary>
		private async Task<string> ResolveLanePrefixAsync(int callId)
		{
			var incidentChannel = await _chatChannelRepository.GetByCallIdAndTypeAsync(callId, (int)ChatChannelType.Incident);
			if (!string.IsNullOrWhiteSpace(incidentChannel?.Name))
				return incidentChannel.Name;

			return await ResolveIncidentPrefixAsync(callId, null);
		}

		private async Task<ChatChannel> EnsureLaneChannelCoreAsync(CommandStructureNode node, string prefix, CancellationToken cancellationToken)
		{
			var desiredName = BuildLaneChannelName(prefix, node.Name);

			var existing = await _chatChannelRepository.GetByCommandStructureNodeIdAsync(node.CommandStructureNodeId);
			if (existing != null)
				return await ApplyProvisionedNameAsync(existing, desiredName, cancellationToken);

			return await InsertProvisionedChannelAsync(new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = node.DepartmentId,
				ChannelType = (int)ChatChannelType.IncidentLane,
				Name = desiredName,
				CallId = node.CallId,
				IncidentCommandId = node.IncidentCommandId,
				CommandStructureNodeId = node.CommandStructureNodeId,
				CreatedOn = DateTime.UtcNow
			}, () => _chatChannelRepository.GetByCommandStructureNodeIdAsync(node.CommandStructureNodeId), cancellationToken);
		}

		public async Task EnsureLaneChannelsAsync(IEnumerable<CommandStructureNode> nodes, CancellationToken cancellationToken = default(CancellationToken))
		{
			var nodeList = nodes?.Where(n => n != null).ToList();
			if (nodeList == null || nodeList.Count == 0)
				return;

			// One read for the whole call's channels instead of one lookup per node (the N+1 the
			// per-node EnsureLaneChannelAsync would incur). Nodes in a single establish share one call.
			var callId = nodeList[0].CallId;
			var existing = await _chatChannelRepository.GetByCallIdAsync(callId);
			var provisionedNodeIds = new HashSet<string>(
				(existing ?? Enumerable.Empty<ChatChannel>())
					.Where(c => c.ChannelType == (int)ChatChannelType.IncidentLane && !string.IsNullOrWhiteSpace(c.CommandStructureNodeId))
					.Select(c => c.CommandStructureNodeId),
				StringComparer.OrdinalIgnoreCase);

			var prefix = (existing ?? Enumerable.Empty<ChatChannel>())
				.FirstOrDefault(c => c.ChannelType == (int)ChatChannelType.Incident)?.Name;
			if (string.IsNullOrWhiteSpace(prefix))
				prefix = await ResolveIncidentPrefixAsync(callId, null);

			foreach (var node in nodeList)
			{
				if (provisionedNodeIds.Contains(node.CommandStructureNodeId))
					continue;

				// Provisioning inserts are serialized deliberately: they share the caller's unit-of-work
				// connection (single DbConnection is not concurrency-safe). N is the template lane count
				// (single digits) on a cold, once-per-incident path, so this is not a hot loop.
				await EnsureLaneChannelCoreAsync(node, prefix, cancellationToken);
				provisionedNodeIds.Add(node.CommandStructureNodeId);
			}
		}

		public async Task<ChatChannel> EnsureCommandChannelAsync(IncidentCommand command, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (command == null)
				return null;

			return await EnsureCommandScopedChannelCoreAsync(command.DepartmentId, command.CallId, command.IncidentCommandId,
				ChatChannelType.IncidentCommand, await ResolveIncidentPrefixAsync(command.CallId, command.Name), cancellationToken);
		}

		public async Task<ChatChannel> EnsureLeadsChannelAsync(IncidentCommand command, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (command == null)
				return null;

			return await EnsureCommandScopedChannelCoreAsync(command.DepartmentId, command.CallId, command.IncidentCommandId,
				ChatChannelType.IncidentLeads, await ResolveIncidentPrefixAsync(command.CallId, command.Name), cancellationToken);
		}

		public async Task<ChatChannel> EnsureDispatchChannelAsync(int departmentId, int callId, string incidentCommandId, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (callId <= 0)
				return null;

			return await EnsureCommandScopedChannelCoreAsync(departmentId, callId, incidentCommandId,
				ChatChannelType.IncidentDispatch, await ResolveIncidentPrefixAsync(callId, null), cancellationToken);
		}

		/// <summary>
		/// Shared ensure for the three command-scoped singletons (Command/All Leads/Dispatch): an existing
		/// channel is rebound to the current command and renamed if the incident prefix drifted; a missing
		/// one is created under its "{prefix} {suffix}" name.
		/// </summary>
		private async Task<ChatChannel> EnsureCommandScopedChannelCoreAsync(int departmentId, int callId, string incidentCommandId,
			ChatChannelType channelType, string prefix, CancellationToken cancellationToken)
		{
			var desiredName = BuildCommandScopedChannelName(channelType, prefix);

			var existing = await _chatChannelRepository.GetByCallIdAndTypeAsync(callId, (int)channelType);
			if (existing != null)
			{
				var rebound = await RebindCommandScopedChannelAsync(existing, incidentCommandId, cancellationToken);
				return await ApplyProvisionedNameAsync(rebound, desiredName, cancellationToken);
			}

			return await InsertProvisionedChannelAsync(new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)channelType,
				Name = desiredName,
				CallId = callId,
				IncidentCommandId = incidentCommandId,
				CreatedOn = DateTime.UtcNow
			}, () => _chatChannelRepository.GetByCallIdAndTypeAsync(callId, (int)channelType), cancellationToken);
		}

		/// <summary>
		/// A call can host sequential incident commands (close command, establish a new one later), but its
		/// command/leads/dispatch channels are singletons per call and get reused. A reused channel still
		/// carries the closed command's id and archived state, so without this the new command's channels
		/// stay frozen and its close/reopen archive sweeps match nothing. Targeted update — a full-row
		/// write would rewind the atomic LastMessageSeq allocator.
		/// </summary>
		private async Task<ChatChannel> RebindCommandScopedChannelAsync(ChatChannel channel, string incidentCommandId, CancellationToken cancellationToken)
		{
			if (channel == null || string.IsNullOrWhiteSpace(incidentCommandId))
				return channel;

			var commandChanged = !string.Equals(channel.IncidentCommandId, incidentCommandId, StringComparison.OrdinalIgnoreCase);
			if (!commandChanged && !channel.IsArchived)
				return channel;

			// Refused when the command is no longer active (closed, or a later command took the call's channels over): the row is left
			// as stored, so nothing is announced and the channel is handed back as it was read.
			if (!await _chatChannelRepository.RebindToIncidentCommandAsync(channel.ChatChannelId, incidentCommandId, DateTime.UtcNow, cancellationToken))
				return channel;

			channel.IncidentCommandId = incidentCommandId;
			channel.IsArchived = false;
			channel.ArchivedOn = null;
			channel.ModifiedOn = DateTime.UtcNow;

			// The archive flag gates posting per cached permission verdicts; clients also need to re-read it.
			await _chatPermissionService.InvalidateChannelCacheAsync(channel.ChatChannelId);
			PublishChannelEvent(channel, ChatEventKinds.ChannelUpdated);

			return channel;
		}

		public async Task<ChatChannel> EnsureUnitDispatchChannelAsync(int departmentId, int unitId, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (unitId <= 0)
				return null;

			var unit = await _unitsService.GetUnitByIdAsync(unitId);
			if (unit == null || unit.DepartmentId != departmentId)
				return null;

			var dmKey = BuildUnitDispatchKey(unitId);
			var desiredName = BuildUnitDispatchChannelName(unit.Name);

			var existing = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);
			if (existing != null)
				return await ApplyProvisionedNameAsync(existing, desiredName, cancellationToken);

			var channel = new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)ChatChannelType.UnitDispatch,
				Name = desiredName,
				CreatedOn = DateTime.UtcNow,
				DmKey = dmKey
			};

			// The unit rides an explicit member row (like a unit DM) so its operators surface the channel
			// through the unit-membership pass; the dispatch side stays an implicit audience.
			var members = new List<ChatChannelMember>
			{
				NewMemberRow(channel, ChatParticipantType.Unit, null, unitId, unit.Name, null)
			};

			ChatChannel saved;
			try
			{
				// Same atomic channel+members insert the DM path uses; the unique (DepartmentId, DmKey)
				// index backstops concurrent provisioning.
				saved = await _chatChannelRepository.CreateDirectMessageChannelAsync(channel, members, cancellationToken);
			}
			catch (Exception)
			{
				var winner = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);
				if (winner != null)
					return winner;

				throw;
			}

			if (saved == null)
				saved = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);

			if (saved != null && string.Equals(saved.ChatChannelId, channel.ChatChannelId, StringComparison.OrdinalIgnoreCase))
			{
				// Roll the list caches so the dispatch desk sees the unit's new line without waiting out
				// the 45s per-user list cache.
				await _chatPermissionService.InvalidateChannelCacheAsync(saved.ChatChannelId);
				PublishChannelEvent(saved, ChatEventKinds.ChannelProvisioned);
			}

			return saved;
		}

		public async Task<ChatChannel> EnsureIncidentCommanderLineAsync(int departmentId, int callId, string requesterUserId,
			int? requesterUnitId, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (callId <= 0 || (string.IsNullOrWhiteSpace(requesterUserId) && !requesterUnitId.HasValue))
				return null;

			// Addressed to the command role, so there has to be a role to address. Returning null here is
			// what keeps the client's "Message the IC" button disabled until a command is established —
			// otherwise the first message would sit in a channel with nobody on the other side.
			//
			// Closing a command leaves CurrentCommanderUserId populated, so the seat looks filled long
			// after anyone is sitting in it. The status check is what actually retires the line: matching
			// EnsureIncidentChannelsAsync, a closed command provisions nothing, and reopening a reused
			// line here would lift the archive freeze the close put on it.
			var command = await _incidentCommandService.GetCommandForCallAsync(departmentId, callId);
			if (command == null || command.DepartmentId != departmentId || command.CallId != callId ||
				command.Status != (int)IncidentCommandStatus.Active ||
			    string.IsNullOrWhiteSpace(command.CurrentCommanderUserId))
				return null;

			if (!await _chatPermissionService.CanAccessIncidentAsync(departmentId, callId, requesterUserId, requesterUnitId))
				throw new UnauthorizedAccessException("The requester is not assigned to this incident.");

			if (requesterUnitId.HasValue &&
				!await _chatPermissionService.CanSendAsUnitAsync(requesterUserId, requesterUnitId.Value, departmentId))
				throw new UnauthorizedAccessException("The requester cannot act as this unit.");

			Unit requesterUnit = null;
			if (requesterUnitId.HasValue)
			{
				requesterUnit = await _unitsService.GetUnitByIdAsync(requesterUnitId.Value);
				if (requesterUnit == null || requesterUnit.DepartmentId != departmentId)
					throw new UnauthorizedAccessException("The requesting unit does not belong to this department.");
			}

			var dmKey = BuildIncidentCommanderLineKey(callId, requesterUserId, requesterUnitId);
			var prefix = await ResolveIncidentPrefixAsync(callId, command.Name);
			var desiredName = await BuildIncidentCommanderLineChannelNameAsync(prefix, requesterUnit?.Name, requesterUserId);

			// The dm key is scoped to the call and the requester, not to the command, so a call that
			// establishes a second command reuses this row. Same reason the command-scoped channels
			// rebind: left alone it keeps the closed command's id and stays archived, invisible to
			// both the new command's unarchive and its eventual close sweep.
			var existing = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);
			if (existing != null)
			{
				var rebound = await RebindCommandScopedChannelAsync(existing, command.IncidentCommandId, cancellationToken);
				return await ApplyProvisionedNameAsync(rebound, desiredName, cancellationToken);
			}

			var channel = new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)ChatChannelType.IncidentCommanderLine,
				Name = desiredName,
				CallId = callId,
				IncidentCommandId = command.IncidentCommandId,
				CreatedByUserId = requesterUserId,
				CreatedOn = DateTime.UtcNow,
				DmKey = dmKey
			};

			// Only the requester gets a member row. The commander side is deliberately implicit so the
			// channel follows the role: see ChatPermissionService's IncidentCommanderLine cases.
			var members = new List<ChatChannelMember>
			{
				requesterUnitId.HasValue
					? NewMemberRow(channel, ChatParticipantType.Unit, null, requesterUnitId, requesterUnit?.Name, requesterUserId)
					: NewMemberRow(channel, ChatParticipantType.User, requesterUserId, null, null, requesterUserId)
			};

			ChatChannel saved;
			try
			{
				saved = await _chatChannelRepository.CreateDirectMessageChannelAsync(channel, members, cancellationToken);
			}
			catch (Exception)
			{
				var winner = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);
				if (winner != null)
					return winner;

				throw;
			}

			if (saved == null)
				saved = await _chatChannelRepository.GetByDmKeyAsync(departmentId, dmKey);

			if (saved != null && string.Equals(saved.ChatChannelId, channel.ChatChannelId, StringComparison.OrdinalIgnoreCase))
			{
				await _chatPermissionService.InvalidateChannelCacheAsync(saved.ChatChannelId);
				PublishChannelEvent(saved, ChatEventKinds.ChannelProvisioned);
			}

			return saved;
		}

		public async Task EnsureIncidentChannelsAsync(IncidentCommand command, IEnumerable<CommandStructureNode> nodes, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (command == null || command.CallId <= 0)
				return;

			// A closed command's channels are a frozen record. Anything created now would be unarchived,
			// so the freeze would silently lift for a channel nobody ever posted in.
			if (command.Status != (int)IncidentCommandStatus.Active)
				return;

			var markerKey = $"chat:incidentbackfill:{command.IncidentCommandId}";

			try
			{
				if (!string.IsNullOrEmpty(await _cacheProvider.GetStringAsync(markerKey)))
					return;
			}
			catch (Exception ex)
			{
				// A cache outage must not stop the backfill — worst case it runs again on the next read.
				Logging.LogException(ex);
			}

			try
			{
				// One read of the call's channels covers every check below, instead of a lookup per Ensure*.
				var existing = (await _chatChannelRepository.GetByCallIdAsync(command.CallId))?.ToList() ?? new List<ChatChannel>();

				// Every incident-scoped channel is named "{incident name, or call name} {suffix}". This is
				// the one place the command is in hand, so names set before the command existed (or before
				// it was renamed by a re-establish) are refreshed here alongside the missing-channel fill.
				var prefix = await ResolveIncidentPrefixAsync(command.CallId, command.Name);

				var incidentChannel = existing.FirstOrDefault(c => c.ChannelType == (int)ChatChannelType.Incident);
				if (incidentChannel == null)
					await EnsureIncidentChannelAsync(command.DepartmentId, command.CallId, prefix, cancellationToken);
				else
					await ApplyProvisionedNameAsync(incidentChannel, prefix, cancellationToken);

				// Command-scoped channels are reused across sequential commands on the same call, so a
				// found channel still needs rebinding to this command (and unarchiving) — see the helper.
				foreach (var channelType in new[] { ChatChannelType.IncidentCommand, ChatChannelType.IncidentLeads, ChatChannelType.IncidentDispatch })
				{
					var channel = existing.FirstOrDefault(c => c.ChannelType == (int)channelType);
					if (channel == null)
					{
						await EnsureCommandScopedChannelCoreAsync(command.DepartmentId, command.CallId, command.IncidentCommandId, channelType, prefix, cancellationToken);
					}
					else
					{
						var rebound = await RebindCommandScopedChannelAsync(channel, command.IncidentCommandId, cancellationToken);
						await ApplyProvisionedNameAsync(rebound, BuildCommandScopedChannelName(channelType, prefix), cancellationToken);
					}
				}

				var lanesByNodeId = existing
					.Where(c => c.ChannelType == (int)ChatChannelType.IncidentLane && !string.IsNullOrWhiteSpace(c.CommandStructureNodeId))
					.GroupBy(c => c.CommandStructureNodeId, StringComparer.OrdinalIgnoreCase)
					.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

				var liveNodes = (nodes ?? Enumerable.Empty<CommandStructureNode>())
					.Where(n => n != null && !n.DeletedOn.HasValue)
					.ToList();

				// Serialized deliberately: these share the caller's unit-of-work connection, which is not
				// concurrency-safe. Bounded by the lane count on a once-per-incident path.
				foreach (var node in liveNodes)
				{
					if (lanesByNodeId.TryGetValue(node.CommandStructureNodeId, out var laneChannel))
						await ApplyProvisionedNameAsync(laneChannel, BuildLaneChannelName(prefix, node.Name), cancellationToken);
					else
						await EnsureLaneChannelCoreAsync(node, prefix, cancellationToken);
				}

				await _cacheProvider.SetStringAsync(markerKey, "1", IncidentBackfillCacheLength);
			}
			catch (Exception ex)
			{
				// Best-effort: chat provisioning must never cost the caller their board or incident view.
				Logging.LogException(ex);
			}
		}

		public async Task<ChatChannel> EnsureChatbotChannelAsync(int departmentId, string userId, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (departmentId <= 0 || string.IsNullOrWhiteSpace(userId) ||
				!await IsActiveDepartmentUserAsync(departmentId, userId))
				return null;

			var existing = await _chatChannelRepository.GetChatbotChannelAsync(departmentId, userId);
			if (existing != null)
				return existing.DepartmentId == departmentId && string.Equals(existing.OwnerUserId, userId, StringComparison.OrdinalIgnoreCase)
					? existing
					: null;

			var channel = await InsertProvisionedChannelAsync(new ChatChannel
			{
				ChatChannelId = Guid.NewGuid().ToString(),
				DepartmentId = departmentId,
				ChannelType = (int)ChatChannelType.Chatbot,
				Name = "Assistant",
				OwnerUserId = userId,
				CreatedOn = DateTime.UtcNow
			}, () => _chatChannelRepository.GetChatbotChannelAsync(departmentId, userId), cancellationToken);

			if (channel != null && channel.OwnerUserId == userId)
			{
				var ownerMember = await _chatChannelMemberRepository.GetUserMemberAsync(channel.ChatChannelId, userId);
				if (ownerMember == null)
				{
					await AddMemberRowAsync(channel, ChatParticipantType.User, userId, null, null, userId, cancellationToken);
					await _chatChannelMemberRepository.InsertAsync(new ChatChannelMember
					{
						ChatChannelMemberId = Guid.NewGuid().ToString(),
						ChatChannelId = channel.ChatChannelId,
						DepartmentId = departmentId,
						ParticipantType = (int)ChatParticipantType.Bot,
						DisplayNameOverride = "Resgrid Assistant",
						JoinedOn = DateTime.UtcNow
					}, cancellationToken);
				}
			}

			return channel;
		}

		private async Task<bool> IsActiveDepartmentUserAsync(int departmentId, string userId)
		{
			return departmentId > 0 && !string.IsNullOrWhiteSpace(userId) &&
				await _chatPermissionService.IsActiveDepartmentUserAsync(departmentId, userId);
		}

		public async Task<bool> SetIncidentChannelsArchivedAsync(int callId, bool archived, CancellationToken cancellationToken = default(CancellationToken))
		{
			var affected = await _chatChannelRepository.SetArchivedByCallIdAsync(callId, archived, archived ? DateTime.UtcNow : (DateTime?)null);
			return await PublishArchiveChangeAsync(affected);
		}

		public async Task<bool> ArchiveCallWideChannelsAsync(int callId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var affected = await _chatChannelRepository.SetArchivedByCallIdAsync(callId, true, DateTime.UtcNow, callWideOnly: true);
			return await PublishArchiveChangeAsync(affected);
		}

		public async Task<bool> SetCommandChannelsArchivedAsync(string incidentCommandId, bool archived, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (string.IsNullOrWhiteSpace(incidentCommandId))
				return false;

			var affected = await _chatChannelRepository.SetArchivedByIncidentCommandIdAsync(incidentCommandId, archived, archived ? DateTime.UtcNow : (DateTime?)null);
			return await PublishArchiveChangeAsync(affected);
		}

		/// <summary>
		/// Drops the cached permission evaluations for every channel whose archived flag just moved and
		/// tells connected clients to re-read it — a frozen channel has to stop accepting posts on every
		/// device immediately, not whenever the cache happens to expire.
		/// </summary>
		private async Task<bool> PublishArchiveChangeAsync(IEnumerable<string> affectedChannelIds)
		{
			var affectedList = affectedChannelIds?.ToList() ?? new List<string>();

			foreach (var channelId in affectedList)
				await _chatPermissionService.InvalidateChannelCacheAsync(channelId);

			if (affectedList.Count > 0)
			{
				var channels = await _chatChannelRepository.GetByIdsAsync(affectedList);
				if (channels != null)
					foreach (var channel in channels)
						PublishChannelEvent(channel, ChatEventKinds.ChannelUpdated);
			}

			return affectedList.Count > 0;
		}

		public async Task<ChatDepartmentSetting> GetDepartmentSettingsAsync(int departmentId)
		{
			var settings = await _chatDepartmentSettingRepository.GetByDepartmentIdAsync(departmentId);
			if (settings != null)
				return settings;

			// Config-driven defaults; not persisted until an admin saves.
			return new ChatDepartmentSetting
			{
				DepartmentId = departmentId,
				RetentionDays = ChatConfig.DefaultRetentionDays,
				AllowImages = true,
				AllowGifs = true,
				AllowLocationSharing = true,
				UrgentOverridesMute = true,
				MaxAttachmentSizeMb = ChatConfig.MaxAttachmentSizeMb,
				ChatbotEnabled = true,
				ChatbotFallbackEnabled = ChatConfig.ChatbotFallbackEnabled
			};
		}

		public async Task<ChatDepartmentSetting> SaveDepartmentSettingsAsync(int departmentId, string byUserId, ChatDepartmentSetting settings, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (settings == null || settings.DepartmentId != departmentId ||
				!await _chatPermissionService.IsDepartmentAdminAsync(departmentId, byUserId))
				return null;

			var existing = await _chatDepartmentSettingRepository.GetByDepartmentIdAsync(settings.DepartmentId);
			if (existing == null)
			{
				settings.ChatDepartmentSettingId = Guid.NewGuid().ToString();
				settings.ModifiedOn = DateTime.UtcNow;
				return await _chatDepartmentSettingRepository.InsertAsync(settings, cancellationToken);
			}

			existing.RetentionDays = settings.RetentionDays;
			existing.AllowImages = settings.AllowImages;
			existing.AllowGifs = settings.AllowGifs;
			existing.AllowLocationSharing = settings.AllowLocationSharing;
			existing.UrgentOverridesMute = settings.UrgentOverridesMute;
			existing.MaxAttachmentSizeMb = settings.MaxAttachmentSizeMb;
			existing.ChatbotEnabled = settings.ChatbotEnabled;
			existing.ChatbotFallbackEnabled = settings.ChatbotFallbackEnabled;
			existing.ModifiedOn = DateTime.UtcNow;

			return await _chatDepartmentSettingRepository.UpdateAsync(existing, cancellationToken);
		}

		private async Task<ChatChannel> InsertProvisionedChannelAsync(ChatChannel channel, Func<Task<ChatChannel>> reFetch, CancellationToken cancellationToken)
		{
			try
			{
				var saved = await _chatChannelRepository.InsertAsync(channel, cancellationToken);
				PublishChannelEvent(saved, ChatEventKinds.ChannelProvisioned);
				return saved;
			}
			catch (Exception)
			{
				// Unique provisioning indexes backstop concurrent Ensure* calls; adopt the winner.
				var winner = await reFetch();
				if (winner != null)
					return winner;

				throw;
			}
		}

		private async Task<ChatChannelMember> AddMemberRowAsync(ChatChannel channel, ChatParticipantType participantType, string userId, int? unitId, string displayNameOverride, string addedByUserId, CancellationToken cancellationToken, bool isModerator = false)
		{
			return await _chatChannelMemberRepository.InsertAsync(NewMemberRow(channel, participantType, userId, unitId, displayNameOverride, addedByUserId, isModerator), cancellationToken);
		}

		private static ChatChannelMember NewMemberRow(ChatChannel channel, ChatParticipantType participantType, string userId, int? unitId, string displayNameOverride, string addedByUserId, bool isModerator = false)
		{
			return new ChatChannelMember
			{
				ChatChannelMemberId = Guid.NewGuid().ToString(),
				ChatChannelId = channel.ChatChannelId,
				DepartmentId = channel.DepartmentId,
				ParticipantType = (int)participantType,
				UserId = userId,
				UnitId = unitId,
				DisplayNameOverride = displayNameOverride,
				IsModerator = isModerator,
				JoinedOn = DateTime.UtcNow,
				AddedByUserId = addedByUserId
			};
		}

		private void PublishChannelEvent(ChatChannel channel, string kind)
		{
			if (channel == null)
				return;

			_eventAggregator.SendMessage<ChatEventRaised>(new ChatEventRaised
			{
				DepartmentId = channel.DepartmentId,
				ChatChannelId = channel.ChatChannelId,
				Kind = kind,
				PayloadJson = JsonConvert.SerializeObject(new
				{
					channel.ChatChannelId,
					channel.DepartmentId,
					channel.ChannelType,
					channel.Name,
					channel.Topic,
					channel.CallId,
					channel.CommandStructureNodeId,
					channel.GroupId,
					channel.IsArchived,
					channel.IsLocked,
					channel.LastMessageSeq,
					channel.LastMessageOn
				})
			});
		}

		private static string BuildDmKey(string creatorUserId, string targetUserId, int? targetUnitId)
		{
			var parts = new List<string> { $"u:{creatorUserId?.ToLowerInvariant()}" };

			if (targetUnitId.HasValue)
				parts.Add($"unit:{targetUnitId.Value}");
			else
				parts.Add($"u:{targetUserId?.ToLowerInvariant()}");

			parts.Sort(StringComparer.Ordinal);

			return string.Join("|", parts);
		}

		/// <summary>
		/// UnitDispatch channels ride the (DepartmentId, DmKey) unique index for dedup — not a DM, but the
		/// same one-channel-per-identity constraint, and the prefix keeps the keyspaces disjoint.
		/// </summary>
		private static string BuildUnitDispatchKey(int unitId) => $"unitdispatch:{unitId}";

		/// <summary>
		/// One commander line per (call, requester), riding the same (DepartmentId, DmKey) unique index.
		/// Keyed on the CALL rather than on the commander: that is what lets command change hands without
		/// forking the conversation or stranding its history on the outgoing commander.
		/// </summary>
		private static string BuildIncidentCommanderLineKey(int callId, string requesterUserId, int? requesterUnitId)
			=> requesterUnitId.HasValue
				? $"iccommander:{callId}|unit:{requesterUnitId.Value}"
				: $"iccommander:{callId}|u:{requesterUserId?.ToLowerInvariant()}";

		/// <summary>
		/// Names the commander line. The requester is part of the name because the commander holds one of
		/// these per requester — without it their channel list is a column of identical rows.
		/// </summary>
		private async Task<string> BuildIncidentCommanderLineChannelNameAsync(string prefix, string requesterUnitName, string requesterUserId)
		{
			var requester = requesterUnitName;

			if (string.IsNullOrWhiteSpace(requester) && !string.IsNullOrWhiteSpace(requesterUserId))
			{
				try
				{
					var profile = await _userProfileService.GetProfileByUserIdAsync(requesterUserId);
					requester = profile?.FullName?.AsFirstNameLastName;
				}
				catch (Exception ex)
				{
					// Naming is cosmetic next to provisioning — never let a profile lookup block the line.
					Logging.LogException(ex);
				}
			}

			return string.IsNullOrWhiteSpace(requester)
				? $"{prefix} Incident Commander"
				: $"{prefix} Incident Commander ({requester.Trim()})";
		}

		/// <summary>
		/// The incident prefix every incident-scoped channel name starts with: the incident's own name when
		/// command gave it one, otherwise the call's number-prefixed name ("26-45 Structure Fire"), otherwise
		/// the call id. The bare "Call {id}" form is a last resort — it names nothing a responder recognizes.
		/// </summary>
		private async Task<string> ResolveIncidentPrefixAsync(int callId, string incidentName)
		{
			if (!string.IsNullOrWhiteSpace(incidentName))
				return incidentName.Trim();

			try
			{
				var call = await _callsService.GetCallByIdAsync(callId);

				var displayName = call?.GetDisplayName();
				if (!string.IsNullOrWhiteSpace(displayName))
					return displayName;
			}
			catch (Exception ex)
			{
				// Naming is cosmetic next to provisioning — never let a call lookup break channel creation.
				Logging.LogException(ex);
			}

			return $"Call {callId}";
		}

		private static string BuildCommandScopedChannelName(ChatChannelType channelType, string prefix)
		{
			switch (channelType)
			{
				case ChatChannelType.IncidentCommand:
					// The "(private)" marker is part of the contract with the apps: it is how the command
					// channel reads as command-staff-only in a flat channel list.
					return $"{prefix} Command (private)";

				case ChatChannelType.IncidentLeads:
					return $"{prefix} All Leads";

				case ChatChannelType.IncidentDispatch:
					return $"{prefix} Dispatch";

				default:
					return prefix;
			}
		}

		private static string BuildLaneChannelName(string prefix, string laneName)
			=> string.IsNullOrWhiteSpace(laneName) ? prefix : $"{prefix} {laneName.Trim()}";

		private static string BuildUnitDispatchChannelName(string unitName)
			=> string.IsNullOrWhiteSpace(unitName) ? "Dispatch" : $"{unitName.Trim()} Dispatch";

		/// <summary>
		/// Applies the computed provisioning name to an existing channel when it drifted — the incident got
		/// its name after establish, a lane or unit was renamed. Targeted update (never a full-row write,
		/// which would rewind the atomic LastMessageSeq allocator), and clients are told to re-read.
		/// </summary>
		private async Task<ChatChannel> ApplyProvisionedNameAsync(ChatChannel channel, string desiredName, CancellationToken cancellationToken)
		{
			if (channel == null || string.IsNullOrWhiteSpace(desiredName) || string.Equals(channel.Name, desiredName, StringComparison.Ordinal))
				return channel;

			channel.Name = desiredName;
			channel.ModifiedOn = DateTime.UtcNow;

			await _chatChannelRepository.UpdateChannelInfoAsync(channel.ChatChannelId, channel.Name, channel.Topic, channel.ModifiedOn.Value, cancellationToken);

			await _chatPermissionService.InvalidateChannelCacheAsync(channel.ChatChannelId);
			PublishChannelEvent(channel, ChatEventKinds.ChannelUpdated);

			return channel;
		}
	}
}
