using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using System.Threading.Tasks;
using Resgrid.Web.Services.Helpers;
using Resgrid.Model;
using System.Linq;
using System.Threading;
using Resgrid.Framework;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Messages;
using Resgrid.Model.Rotations;
using Resgrid.Web.Services.Models.v4.Messages;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Web.Services.Controllers.v4
{
	/// <summary>
	/// Messaging system interaction
	/// </summary>
	[Route("api/v{VersionId:apiVersion}/[controller]")]
	[ApiVersion("4.0")]
	[ApiExplorerSettings(GroupName = "v4")]
	public class MessagesController : V4AuthenticatedApiControllerbase
	{
		#region Members and Constructors
		private const int CalendarRsvpResponseTypeAttending = 1;
		private const int CalendarRsvpResponseTypeNotAttending = 3;

		private readonly ICallsService _callsService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUserProfileService _userProfileService;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IAuthorizationService _authorizationService;
		private readonly IMessageService _messageService;
		private readonly IUsersService _usersService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IUnitsService _unitsService;
		private readonly ICalendarService _calendarService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IShiftRotationService _rotations;
		private readonly IDepartmentAbuseLimiter _departmentAbuseLimiter;

		public MessagesController(
			ICallsService callsService,
			IDepartmentsService departmentsService,
			IUserProfileService userProfileService,
			IGeoLocationProvider geoLocationProvider,
			IAuthorizationService authorizationService,
			IMessageService messageService,
			IUsersService usersService,
			IDepartmentGroupsService departmentGroupsService,
			IPersonnelRolesService personnelRolesService,
			IUnitsService unitsService,
			ICalendarService calendarService,
			IProtectedReadService protectedReadService,
			IShiftRotationService rotations,
			IDepartmentAbuseLimiter departmentAbuseLimiter)
		{
			_departmentAbuseLimiter = departmentAbuseLimiter;
			_callsService = callsService;
			_departmentsService = departmentsService;
			_userProfileService = userProfileService;
			_geoLocationProvider = geoLocationProvider;
			_authorizationService = authorizationService;
			_messageService = messageService;
			_usersService = usersService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_unitsService = unitsService;
			_calendarService = calendarService;
			_protectedReadService = protectedReadService;
			_rotations = rotations;
		}

		/// <summary>
		/// The caller's Protected Data Grant, if they presented one. Held in app memory only and
		/// minted by DataProtection/VerifyStepUp; absent means protected values resolve to the
		/// REDACTED placeholder rather than plaintext.
		/// </summary>
		private string ProtectedGrantToken => Request.Headers[DataProtectionController.GrantHeader].ToString();

		private const int MaximumPageSize = 500;

		/// <summary>
		/// The requested page (0-based), taken before anything is decrypted or converted. Clients that send no paging headers
		/// get every message.
		/// </summary>
		private static List<Message> PageOf(List<Message> messages, int? page, int? pageSize)
		{
			if (!page.HasValue || !pageSize.HasValue)
				return messages;

			var size = Math.Clamp(pageSize.Value, 1, MaximumPageSize);
			return messages.Skip((int)Math.Min((long)Math.Max(page.Value, 0) * size, int.MaxValue)).Take(size).ToList();
		}

		/// <summary>The "Everyone" row, known by its name. A group (2) or role (3) of that name still is that group or role.</summary>
		private static bool IsEveryone(MessageRecipientInput recipient)
		{
			if (recipient?.Name != "Everyone")
				return false;

			var id = (recipient.Id ?? string.Empty).Replace("G:", "").Replace("R:", "").Trim();
			return !((recipient.Type == 2 || recipient.Type == 3) && int.TryParse(id, out var typedId) && typedId > 0);
		}

		#endregion Members and Constructors

		/// <summary>
		/// Returns all inbox messages for a user.
		/// </summary>
		/// <remarks>Note that the body of these messages is truncated to 100 characters.</remarks>
		/// <returns>Array of MessageResult objects for all the messages in the users Inbox</returns>
		[HttpGet("GetInboxMessages")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<ActionResult<GetMessagesResult>> GetInboxMessages([FromHeader(Name = "X-RESGRID-Page")] int? page, [FromHeader(Name = "X-RESGRID-PageSize")] int? pageSize)
		{
			var result = new GetMessagesResult();
			var messages =
				(await _messageService.GetInboxMessagesByUserIdAsync(UserId)).OrderByDescending(x => x.SentOn).ToList();
			var pageMessages = PageOf(messages, page, pageSize);

			// ADP (catalog v7): one broker batch for the whole page. With a valid grant the subjects
			// and bodies come back as plaintext; without one they come back as the REDACTED
			// placeholder - never as ciphertext.
			await _protectedReadService.ResolveMessagesForReadAsync(DepartmentId, pageMessages,
				ProtectedGrantToken, UserId);

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var names = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);

			var currentMessages = new List<MessageResultData>();
			if (messages.Any())
			{
				foreach (var m in pageMessages)
				{
					currentMessages.Add(ConvertMessageResultData(m, department, UserId, names));
				}

				result.Data = currentMessages;
				if (pageSize.HasValue && page.HasValue)
					result.Page = page.Value;

				result.PageSize = result.Data.Count;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>
		/// Returns all the outbox messages for a user.
		/// </summary>
		/// <remarks>Note that the body of these messages is truncated to 100 characters.</remarks>
		/// <returns>Array of MessageResult objects for all the messages in the users Inbox</returns>
		[HttpGet("GetOutboxMessages")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<ActionResult<GetMessagesResult>> GetOutboxMessages([FromHeader(Name = "X-RESGRID-Page")] int? page, [FromHeader(Name = "X-RESGRID-PageSize")] int? pageSize)
		{
			var result = new GetMessagesResult();
			var messages = (await _messageService.GetSentMessagesByUserIdAsync(UserId)).OrderByDescending(x => x.SentOn).ToList();
			var pageMessages = PageOf(messages, page, pageSize);

			// ADP (catalog v7): one broker batch for the page. Sending a message does not exempt the
			// sender - the row is encrypted under the department key, not theirs.
			await _protectedReadService.ResolveMessagesForReadAsync(DepartmentId, pageMessages,
				ProtectedGrantToken, UserId);

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var names = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);

			var currentMessages = new List<MessageResultData>();
			if (messages.Any())
			{
				foreach (var m in pageMessages)
				{
					currentMessages.Add(ConvertMessageResultData(m, department, UserId, names));
				}

				result.Data = currentMessages;
				if (pageSize.HasValue && page.HasValue)
					result.Page = page.Value;

				result.PageSize = result.Data.Count;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return Ok(result);
		}

		/// <summary>
		/// Gets a specific message by it's Id.
		/// </summary>
		/// <param name="messageId">Integer message Identifier</param>
		/// <returns>MessageResult object populated with message information from the system.</returns>
		[HttpGet("GetMessage")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<ActionResult<GetMessageResult>> GetMessage(int messageId, CancellationToken cancellationToken)
		{
			var result = new GetMessageResult();
			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
			var savedMessage = await _messageService.GetMessageByIdAsync(messageId);
			var names = await _departmentsService.GetAllPersonnelNamesForDepartmentAsync(DepartmentId);

			if (savedMessage != null)
			{
				if (!_authorizationService.CanUserViewMessage(UserId, savedMessage))
					return Unauthorized();

				await _messageService.ReadMessageRecipientAsync(messageId, UserId, cancellationToken);

				// ADP (catalog v7). Resolved AFTER the read-receipt write so the receipt is not
				// carrying decrypted values back into the row.
				await _protectedReadService.ResolveMessagesForReadAsync(DepartmentId,
					new List<Message> { savedMessage }, ProtectedGrantToken, UserId);

				result.Data = ConvertMessageResultData(savedMessage, department, UserId, names);
				result.PageSize = 1;
				result.Status = ResponseHelper.Success;
			}
			else
			{
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>
		/// Gets all the recipients in the department plus default values the system accepts
		/// </summary>
		/// <param name="disallowNoone">Disallow adding a noone option</param>
		/// <param name="includeUnits">Include units in the response list</param>
		/// <param name="includeCrews">
		/// Include Shifts SM3 crews (only while Shifts.Rotations is on): "C:*" is the on-duty crew (whoever is on duty when the message is sent)
		/// and "C:{label}" a crew (its members when sent). Off by default so existing clients see the list they always did. SendMessage expands
		/// a recipient whose id starts with "C:" whatever its Type.
		/// </param>
		/// <returns>MessageResult object populated with message information from the system.</returns>
		[HttpGet("GetRecipients")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<ActionResult<GetRecipientsResult>> GetRecipients(bool disallowNoone, bool includeUnits, bool includeCrews = false)
		{
			var result = new GetRecipientsResult();
			var groups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
			var roles = await _personnelRolesService.GetRolesForDepartmentAsync(DepartmentId);
			var personnel = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, false, false, false);

			result.Data.Add(new RecipientsResultData { Id = "0", Type = "", Name = "Everyone" });

			if (!disallowNoone)
				result.Data.Add(new RecipientsResultData { Id = "-1", Type = "", Name = "Nobody" });

			if (groups != null && groups.Any())
			{
				foreach (var group in groups)
				{
					result.Data.Add(new RecipientsResultData { Id = "G:" + group.DepartmentGroupId, Type = "Groups", Name = group.Name });
				}
			}

			if (roles != null && roles.Any())
			{
				foreach (var role in roles)
				{
					result.Data.Add(new RecipientsResultData
					{
						Id = "R:" + role.PersonnelRoleId,
						Type = "Roles",
						Name = role.Name,
						TypeIconUrl = TypeIcons.ApiIconUrl(Config.SystemBehaviorConfig.ResgridApiBaseUrl, role)
					});
				}
			}

			if (personnel != null && personnel.Any())
			{
				foreach (var p in personnel)
				{
					result.Data.Add(new RecipientsResultData { Id = "P:" + p.UserId, Type = "Personnel", Name = p.Name });
				}
			}

			if (includeUnits)
			{
				var units = await _unitsService.GetUnitsForDepartmentAsync(DepartmentId);
				if (units != null && units.Any())
				{
					var unitTypes = await _unitsService.GetUnitTypesForDepartmentAsync(DepartmentId);

					foreach (var u in units)
					{
						var unitType = string.IsNullOrWhiteSpace(u.Type) ? null : unitTypes?.FirstOrDefault(x => x.Type == u.Type);

						result.Data.Add(new RecipientsResultData
						{
							Id = "U:" + u.UnitId,
							Type = "Unit",
							Name = u.Name,
							TypeIconUrl = TypeIcons.ApiIconUrl(Config.SystemBehaviorConfig.ResgridApiBaseUrl, unitType),
							TypeMapIcon = TypeIcons.BuiltInIconName(unitType)
						});
					}
				}
			}

			if (includeCrews)
			{
				var crews = CrewAudience.Labels(await _rotations.GetCrewsAsync(DepartmentId, DateTime.UtcNow));
				if (crews.Count > 0)
				{
					result.Data.Add(new RecipientsResultData { Id = CrewAudience.ToRecipientId(CrewAudience.OnDutyCrew), Type = "Crews", Name = "On-duty crew" });
					foreach (var crew in crews)
						result.Data.Add(new RecipientsResultData { Id = CrewAudience.ToRecipientId(crew), Type = "Crews", Name = crew });
				}
			}

			result.PageSize = result.Data.Count();
			result.Status = ResponseHelper.Success;

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>
		/// Sends a new message to users in the system
		/// </summary>
		/// <param name="newMessageInput">Input data to send a new message</param>
		/// <returns>Created result if the message was sent</returns>
		[HttpPost("SendMessage")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status429TooManyRequests)]
		[Authorize(Policy = ResgridResources.Messages_Create)]
		public async Task<ActionResult<SendMessageResult>> SendMessage([FromBody] NewMessageInput newMessageInput,
			CancellationToken cancellationToken)
		{
			if (newMessageInput.Recipients == null || newMessageInput.Recipients.Count <= 0)
				return BadRequest();

			if (String.IsNullOrWhiteSpace(newMessageInput.Title))
				return BadRequest();

			if (String.IsNullOrWhiteSpace(newMessageInput.Body))
				return BadRequest();

			// The department's send caps (AbuseProtectionConfig): past one, nothing is saved or sent.
			if (!await _departmentAbuseLimiter.TryAcquireMessageSendAsync(await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false), cancellationToken))
				return StatusCode(StatusCodes.Status429TooManyRequests);

			var result = new SendMessageResult();
			Message savedMessage = null;

			try
			{
				var departmentUsers = await _departmentsService.GetAllMembersForDepartmentAsync(DepartmentId);
				var departmentGroups = await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId);
				var departmentRoles = await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId);

				var message = new Message();
				message.Subject = newMessageInput.Title;
				message.Body = System.Net.WebUtility.HtmlDecode(newMessageInput.Body);
				message.IsBroadcast = true;
				message.SendingUserId = UserId;
				message.Type = newMessageInput.Type;
				message.SentOn = DateTime.UtcNow;
				// Owned from the first save: left unset, SendMessageAsync stamps it and re-saves the whole message,
				// recipients cascade included, a second time.
				message.DepartmentId = DepartmentId;

				var usersToSendTo = new List<string>();

				// Shifts SM3: "C:{label}" is a crew (its members now) and "C:*" the on-duty crew (whoever is on duty now), matched on the id prefix
				// whatever the Type, so no new Type number. The person, group and role branches below never match a "C:" id.
				var crewTokens = newMessageInput.Recipients.Select(x => CrewAudience.FromRecipientId(x?.Id)).Where(x => x != null).ToList();

				// Current members only, however a recipient is named: a disabled one keeps their group and role rows.
				var activeUserIds = departmentUsers.Where(x => !x.IsDisabled.GetValueOrDefault() && !x.IsDeleted).Select(x => x.UserId).ToHashSet(StringComparer.OrdinalIgnoreCase);

				if (newMessageInput.Recipients.Any(IsEveryone))
				{
					foreach (var departmentMember in departmentUsers)
					{
						if (departmentMember.IsDisabled.GetValueOrDefault() || departmentMember.IsDeleted)
							continue;

						message.AddRecipient(departmentMember.UserId);
					}
				}
				else
				{
					// Add all the explict people
					foreach (var person in newMessageInput.Recipients.Where(x => x.Type == 1))
					{
						if (!String.IsNullOrWhiteSpace(person.Id))
						{
							// New RN Apps add a prefix to ID's from the Recipients list, guard against the prefix here.
							var userIdToSendTo = person.Id.Replace("P:", "").Trim();

							if (usersToSendTo.All(x => x != userIdToSendTo) && userIdToSendTo != UserId)
							{
								// Ensure the user is in the same department and not disabled/deleted
								var dm = departmentUsers.FirstOrDefault(x => x.UserId == userIdToSendTo);
								if (dm != null && !dm.IsDisabled.GetValueOrDefault() && !dm.IsDeleted)
								{
									usersToSendTo.Add(userIdToSendTo);
									message.AddRecipient(userIdToSendTo);
								}
							}
						}
					}

					// Add all memebers of the group
					foreach (var group in newMessageInput.Recipients.Where(x => x.Type == 2))
					{
						if (!String.IsNullOrWhiteSpace(group.Id))
						{
							// New RN Apps add a prefix to ID's from the Recipients list, guard against the prefix here.
							var groupIdToSendTo = group.Id.Replace("G:", "").Trim();

							int groupId = 0;
							if (int.TryParse(groupIdToSendTo, out groupId))
							{
								if (departmentGroups.Any(x => x.DepartmentGroupId == groupId))
								{
									var members = await _departmentGroupsService.GetAllMembersForGroupAsync(groupId);

									foreach (var member in members)
									{
										if (activeUserIds.Contains(member.UserId))
										{
											if (usersToSendTo.All(x => x != member.UserId) && member.UserId != UserId)
											{
												usersToSendTo.Add(member.UserId);
												message.AddRecipient(member.UserId);
											}
										}
									}
								}
							}
						}
					}

					// Add all the users of a specific role
					foreach (var role in newMessageInput.Recipients.Where(x => x.Type == 3))
					{
						if (!String.IsNullOrWhiteSpace(role.Id))
						{
							// New RN Apps add a prefix to ID's from the Recipients list, guard against the prefix here.
							var roleIdToSendTo = role.Id.Replace("R:", "").Trim();

							int roleId = 0;
							if (int.TryParse(roleIdToSendTo, out roleId))
							{
								if (departmentRoles.Any(x => x.PersonnelRoleId == roleId))
								{
									var roleMembers =
										await _personnelRolesService.GetAllMembersOfRoleAsync(roleId);

									foreach (var member in roleMembers)
									{
										if (activeUserIds.Contains(member.UserId))
										{
											if (usersToSendTo.All(x => x != member.UserId) && member.UserId != UserId)
											{
												usersToSendTo.Add(member.UserId);
												message.AddRecipient(member.UserId);
											}
										}
									}
								}
							}
						}
					}

					// Add the members of each crew (current members only, never the sender)
					if (crewTokens.Count > 0)
					{
						foreach (var crewMember in await CrewAudience.ResolveRecipientsAsync(_rotations, departmentUsers, DepartmentId, crewTokens, DateTime.UtcNow, UserId))
						{
							if (usersToSendTo.All(x => !string.Equals(x, crewMember, StringComparison.OrdinalIgnoreCase)))
							{
								usersToSendTo.Add(crewMember);
								message.AddRecipient(crewMember);
							}
						}
					}
				}

				savedMessage = await _messageService.SaveMessageAsync(message, cancellationToken);
				await _messageService.SendMessageAsync(savedMessage, "", DepartmentId, false, cancellationToken);

				result.Id = savedMessage.MessageId.ToString();
				result.PageSize = 0;
				result.Status = ResponseHelper.Created;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);

				result.Id = "";
				result.PageSize = 0;
				result.Status = ResponseHelper.Failure;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>
		/// Records a user's response to a message. Calendar RSVP responses also update event attendance.
		/// </summary>
		/// <returns>Returns OK status code if successful</returns>
		[HttpPut("RespondToMessage")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status400BadRequest)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<ActionResult<RespondToMessageResult>> RespondToMessage([FromBody] RespondToMessageInput responseInput,
			CancellationToken cancellationToken)
		{
			var result = new RespondToMessageResult();
			var message = await _messageService.GetMessageByIdAsync(responseInput.Id);

			if (message != null)
			{
				if (message.ExpireOn.HasValue && message.ExpireOn.Value <= DateTime.UtcNow)
					return NotFound();

				var response = message.MessageRecipients?.FirstOrDefault(x => x.UserId == UserId && !x.IsDeleted);

				if (response == null)
					return NotFound();

				if (message.Type == (int)MessageTypes.CalendarRsvp)
				{
					if ((responseInput.Type != CalendarRsvpResponseTypeAttending
						&& responseInput.Type != CalendarRsvpResponseTypeNotAttending)
						|| !TextResponsePromptMetadata.TryGetCalendarItemId(response.PromptMetadata, out var calendarItemId))
						return BadRequest();

					var calendarItem = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);
					if (calendarItem == null)
						return NotFound();

					if (calendarItem.DepartmentId != DepartmentId)
						return Unauthorized();

					if (calendarItem.SignupType != (int)CalendarItemSignupTypes.RSVP
						|| !await _authorizationService.CanUserRsvpToCalendarEventAsync(UserId, calendarItemId))
						return Unauthorized();

					var attending = responseInput.Type == CalendarRsvpResponseTypeAttending;
					var normalizedResponse = attending ? "Yes" : "No";
					var attendeeType = attending
						? (int)CalendarItemAttendeeTypes.RSVP
						: (int)CalendarItemAttendeeTypes.NotAttending;

					await _calendarService.SignupForEvent(calendarItemId, UserId, normalizedResponse,
						attendeeType, cancellationToken);
					response.Response = normalizedResponse;
				}
				else
				{
					response.Response = responseInput.Type.ToString();
					response.Note = responseInput.Note;
				}

				response.ReadOn = DateTime.UtcNow;

				var respondResult = await _messageService.SaveMessageRecipientAsync(response, cancellationToken);

				if (respondResult != null)
				{
					result.Id = respondResult.MessageRecipientId.ToString();
					result.PageSize = 0;
					result.Status = ResponseHelper.Created;
				}
				else
				{
					result.Id = "";
					result.PageSize = 0;
					result.Status = ResponseHelper.Failure;
				}
			}
			else
			{
				result.Id = "";
				result.PageSize = 0;
				result.Status = ResponseHelper.NotFound;
			}

			ResponseHelper.PopulateV4ResponseData(result);
			return result;
		}

		/// <summary>
		/// Deletes a messsage from the system
		/// </summary>
		/// <param name="messageId">MessageId of the message to delete</param>
		/// <returns>Returns OK status code if successful</returns>
		[HttpDelete("DeleteMessage")]
		[ProducesResponseType(StatusCodes.Status200OK)]
		[ProducesResponseType(StatusCodes.Status404NotFound)]
		[ProducesResponseType(StatusCodes.Status401Unauthorized)]
		[Authorize(Policy = ResgridResources.Messages_Delete)]
		public async Task<ActionResult<DeleteMessageResult>> DeleteMessage(int messageId, CancellationToken cancellationToken)
		{
			var user = await _usersService.GetUserByNameAsync(UserName);
			var message = await _messageService.GetMessageByIdAsync(messageId);

			if (user == null)
				return NotFound();

			if (message == null)
				return NotFound();

			if (!await _authorizationService.CanUserViewMessageAsync(user.UserId, messageId))
				return Unauthorized();

			if (message.SendingUserId == UserId)
				await _messageService.MarkMessageAsDeletedAsync(messageId, cancellationToken);
			else
				await _messageService.MarkMessageRecipientAsDeletedAsync(messageId, UserId, cancellationToken);

			var result = new DeleteMessageResult { Id = messageId.ToString(), PageSize = 0, Status = ResponseHelper.Deleted };
			ResponseHelper.PopulateV4ResponseData(result);

			return Ok(result);
		}

		public static MessageResultData ConvertMessageResultData(Message savedMessage, Department department, string currentUserId, List<PersonName> names)
		{
			var message = new MessageResultData();
			message.MessageId = savedMessage.MessageId.ToString();
			message.Subject = savedMessage.Subject;
			message.IsSystem = savedMessage.SystemGenerated;

			if (!String.IsNullOrEmpty(savedMessage.Body))
				message.Body = HtmlToTextHelper.ConvertHtml(savedMessage.Body);

			message.SentOn = savedMessage.SentOn.TimeConverter(department);
			message.SentOnUtc = savedMessage.SentOn;
			message.Type = savedMessage.Type;
			message.ExpiredOn = savedMessage.ExpireOn;

			if (savedMessage.SystemGenerated)
			{
				message.SendingUserId = savedMessage.SendingUserId;
				message.SendingName = "System";
			}
			else if (!String.IsNullOrWhiteSpace(savedMessage.SendingUserId))
			{
				message.SendingUserId = savedMessage.SendingUserId;

				if (names != null && names.Any())
				{
					var name = names.FirstOrDefault(x => x.UserId == savedMessage.SendingUserId);
					if (name != null)
						message.SendingName = name.Name;
				}
			}

			bool outboxMessage = savedMessage.SendingUserId == currentUserId && !savedMessage.SystemGenerated;

			if (!outboxMessage)
			{
				var respose = savedMessage.MessageRecipients.FirstOrDefault(x => x.UserId == currentUserId);

				if (respose != null)
				{
					if (!String.IsNullOrWhiteSpace(respose.Response))
					{
						message.Responded = true;
						message.ResponseType = respose.Response;
					}

					message.Note = respose.Note;
					message.RespondedOn = respose.ReadOn;

					if (savedMessage.Type == (int)MessageTypes.CalendarRsvp
						&& TextResponsePromptMetadata.TryGetCalendarItemId(respose.PromptMetadata, out var calendarItemId))
						message.CalendarItemId = calendarItemId.ToString();
				}
				else
				{
					message.RespondedOn = savedMessage.ReadOn;
				}

				message.Recipients = new List<MessageRecipientResultData>();

				foreach (var recipient in savedMessage.MessageRecipients)
				{
					var recipResult = new MessageRecipientResultData();
					recipResult.MessageId = savedMessage.MessageId.ToString();
					recipResult.UserId = recipient.UserId;
					recipResult.Response = recipient.Response;
					recipResult.Note = recipient.Note;
					recipResult.RespondedOn = recipient.ReadOn;

					if (names != null && names.Any())
					{
						var name = names.FirstOrDefault(x => x.UserId == recipient.UserId);
						if (name != null)
							recipResult.Name = name.Name;
					}

					message.Recipients.Add(recipResult);
				}
			}
			else
			{
				message.Recipients = new List<MessageRecipientResultData>();

				foreach (var recipient in savedMessage.MessageRecipients)
				{
					var recipResult = new MessageRecipientResultData();
					recipResult.MessageId = savedMessage.MessageId.ToString();
					recipResult.UserId = recipient.UserId;
					recipResult.Response = recipient.Response;
					recipResult.Note = recipient.Note;
					recipResult.RespondedOn = recipient.ReadOn;

					if (names != null && names.Any())
					{
						var name = names.FirstOrDefault(x => x.UserId == recipient.UserId);
						if (name != null)
							recipResult.Name = name.Name;
					}

					message.Recipients.Add(recipResult);
				}
			}

			return message;
		}
	}
}
