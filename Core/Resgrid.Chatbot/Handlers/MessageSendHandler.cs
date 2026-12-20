using System;
using System.Threading.Tasks;
using Resgrid.Chatbot.Interfaces;
using Resgrid.Chatbot.Localization;
using Resgrid.Chatbot.Models;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Chatbot.Handlers
{
	/// <summary>
	/// Sends a message to a single department member resolved by name (intent <see cref="ChatbotIntentType.SendMessage"/>).
	/// Recipient resolution is department-scoped (security addendum §2/§3); responses localized to the user's culture.
	/// Sending needs Security &gt; Permissions &gt; Create Message, evaluated exactly as ClaimsLogic derives the Messages_Create
	/// claim the web and v4 SendMessage require (no row means everyone).
	/// </summary>
	public class MessageSendHandler : IChatbotActionHandler
	{
		private readonly IMessageService _messageService;
		private readonly IChatbotUserSearchService _userSearchService;
		private readonly IPermissionsService _permissionsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IDepartmentAbuseLimiter _departmentAbuseLimiter;

		public MessageSendHandler(IMessageService messageService, IChatbotUserSearchService userSearchService, IPermissionsService permissionsService,
			IDepartmentsService departmentsService, IDepartmentGroupsService departmentGroupsService, IPersonnelRolesService personnelRolesService,
			IDepartmentAbuseLimiter departmentAbuseLimiter)
		{
			_departmentAbuseLimiter = departmentAbuseLimiter;
			_messageService = messageService;
			_userSearchService = userSearchService;
			_permissionsService = permissionsService;
			_departmentsService = departmentsService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
		}

		public ChatbotIntentType IntentType => ChatbotIntentType.SendMessage;

		public async Task<ChatbotResponse> HandleAsync(ChatbotMessage message, ChatbotIntent intent, ChatbotSession session)
		{
			var culture = session.Culture;
			try
			{
				intent.Parameters.TryGetValue("recipient", out var recipient);
				intent.Parameters.TryGetValue("body", out var body);

				if (string.IsNullOrWhiteSpace(recipient) || string.IsNullOrWhiteSpace(body))
					return new ChatbotResponse { Text = ChatbotResources.Get("Msg_SendUsage", culture), Processed = false };

				if (!await CanUserCreateMessageAsync(session.UserId, session.DepartmentId))
					return new ChatbotResponse { Text = ChatbotResources.Get("Msg_NoSendPermission", culture), Processed = false };

				// Resolve the recipient strictly within the sender's active department.
				var match = await _userSearchService.ResolveSingleAsync(session.DepartmentId, recipient);
				if (match == null)
					return new ChatbotResponse { Text = ChatbotResources.Get("Msg_NoSingleMatch", culture, recipient), Processed = true };

				// Counted against the department's send caps like web Compose and v4 SendMessage, once every other check passed.
				if (!await _departmentAbuseLimiter.TryAcquireMessageSendAsync(await _departmentsService.GetDepartmentByIdAsync(session.DepartmentId, false)))
					return new ChatbotResponse { Text = ChatbotResources.Get("Msg_SendLimitReached", culture), Processed = true };

				var msg = new Message
				{
					Subject = "Message via assistant",
					Body = body.Truncate(4000),
					SendingUserId = session.UserId,
					SentOn = DateTime.UtcNow,
					IsBroadcast = false,
					Type = 0
				};
				msg.AddRecipient(match.UserId);

				var saved = await _messageService.SaveMessageAsync(msg);
				await _messageService.SendMessageAsync(saved, string.Empty, session.DepartmentId, false);

				var name = string.IsNullOrWhiteSpace(match.FullName) ? recipient : match.FullName.Trim();
				return new ChatbotResponse { Text = ChatbotResources.Get("Msg_MessageSent", culture, name), Processed = true };
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				return new ChatbotResponse { Text = ChatbotResources.Get("Msg_ErrorSending", culture), Processed = false };
			}
		}

		/// <summary>The Create Message row, read the way ClaimsLogic.AddMessageClaims grants Messages_Create.</summary>
		private async Task<bool> CanUserCreateMessageAsync(string userId, int departmentId)
		{
			var permission = await _permissionsService.GetPermissionByDepartmentTypeAsync(departmentId, PermissionTypes.CreateMessage);

			var department = await _departmentsService.GetDepartmentByIdAsync(departmentId);
			var group = await _departmentGroupsService.GetGroupForUserAsync(userId, departmentId);
			var roles = await _personnelRolesService.GetRolesForUserAsync(userId, departmentId);

			return _permissionsService.IsUserAllowed(permission, department != null && department.IsUserAnAdmin(userId),
				group != null && group.IsUserGroupAdmin(userId), roles);
		}
	}
}
