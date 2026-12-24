using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;
using Resgrid.Providers.Claims;
using Resgrid.Web.Areas.User.Models;
using Resgrid.Web.Areas.User.Models.Messages;
using Resgrid.Web.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Localization;
using System.Threading;
using Resgrid.Framework;
using Resgrid.Model.Messages;
using Resgrid.Model.Rotations;
using Resgrid.Localization.Areas.User.ScreenText;

namespace Resgrid.Web.Areas.User.Controllers
{
	[Area("User")]
	public class MessagesController : SecureBaseController
	{
		#region Private Members and Constructors
		private readonly IMessageService _messageService;
		private readonly IDepartmentsService _departmentsService;
		private readonly IUsersService _usersService;
		private readonly ICommunicationService _communicationService;
		private readonly Model.Services.IAuthorizationService _authorizationService;
		private readonly IDepartmentGroupsService _departmentGroupsService;
		private readonly IPersonnelRolesService _personnelRolesService;
		private readonly IShiftsService _shiftsService;
		private readonly ICalendarService _calendarService;
		private readonly IModerationService _moderationService;
		private readonly IProtectedReadService _protectedReadService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Moderation.Moderation> _moderationLocalizer;
		private readonly ICredentialStatusAudienceService _credentialAudience;
		private readonly ICertificationService _certificationService;
		private readonly IStringLocalizer<Resgrid.Localization.Areas.User.Messages.Messages> _messagesLocalizer;
		private readonly IEventRosterAudienceService _rosterAudience;
		private readonly IShiftRotationService _rotations;
		private readonly IDepartmentAbuseLimiter _departmentAbuseLimiter;

		public MessagesController(IMessageService messageService, IDepartmentsService departmentsService, IUsersService usersService,
			ICommunicationService communicationService, Model.Services.IAuthorizationService authorizationService, IDepartmentGroupsService departmentGroupsService,
			IPersonnelRolesService personnelRolesService, IShiftsService shiftsService, ICalendarService calendarService,
			IModerationService moderationService,
			IStringLocalizer<Resgrid.Localization.Areas.User.Moderation.Moderation> moderationLocalizer,
			IProtectedReadService protectedReadService,
			ICredentialStatusAudienceService credentialAudience,
			ICertificationService certificationService,
			IStringLocalizer<Resgrid.Localization.Areas.User.Messages.Messages> messagesLocalizer,
			IEventRosterAudienceService rosterAudience,
			IShiftRotationService rotations,
			IDepartmentAbuseLimiter departmentAbuseLimiter)
		{
			_departmentAbuseLimiter = departmentAbuseLimiter;
			_rosterAudience = rosterAudience;
			_rotations = rotations;
			_messagesLocalizer = messagesLocalizer;
			_credentialAudience = credentialAudience;
			_certificationService = certificationService;
			_messageService = messageService;
			_departmentsService = departmentsService;
			_usersService = usersService;
			_communicationService = communicationService;
			_authorizationService = authorizationService;
			_departmentGroupsService = departmentGroupsService;
			_personnelRolesService = personnelRolesService;
			_shiftsService = shiftsService;
			_calendarService = calendarService;
			_moderationService = moderationService;
			_moderationLocalizer = moderationLocalizer;
			_protectedReadService = protectedReadService;
		}
		#endregion Private Members and Constructors

		/// <summary>
		/// Resolves protected message fields against the department that OWNS each message, not the
		/// caller's ambient one. An inbox is keyed by user, and a member of more than one department
		/// sees messages from all of them; resolving those under the ambient department asks the
		/// wrong policy whether protection is enforced and hands the broker a key the envelopes were
		/// never bound to (the AAD carries the owning department).
		///
		/// A message with no recorded owner is left exactly as it is. Ownership was added by M0137
		/// and backfilled; anything it could not resolve is historic, and guessing the ambient
		/// department for it would be the same mistake in a quieter form.
		/// </summary>
		private async Task<ProtectedReadResult> ResolveMessagesByOwningDepartmentAsync(
			IEnumerable<Message> messages, string grantToken)
		{
			var combined = new ProtectedReadResult();

			var groups = (messages ?? Enumerable.Empty<Message>())
				.Where(m => m != null && m.DepartmentId.HasValue && m.DepartmentId.Value > 0)
				.GroupBy(m => m.DepartmentId.Value);

			foreach (var group in groups)
			{
				var resolved = await _protectedReadService.ResolveMessagesForReadAsync(group.Key,
					group.ToList(), grantToken, UserId);

				if (resolved == null)
					continue;

				// Any protected department in the set makes the page protected, and the first real
				// reason is the one the client needs to act on (an expired grant must re-prompt).
				if (resolved.IsProtected)
					combined.IsProtected = true;

				if (combined.ProtectedReason == null && resolved.ProtectedReason != null)
					combined.ProtectedReason = resolved.ProtectedReason;
			}

			return combined;
		}

		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<IActionResult> Inbox()
		{
			MessagesInboxModel model = new MessagesInboxModel();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			
			model.User = _usersService.GetUserById(UserId);
			model.Messages = await _messageService.GetInboxMessagesByUserIdAsync(UserId);

			// ADP (catalog v7): server-rendered pages always render protected values as REDACTED - a
			// grant lives only in the browser, never in the server session.
			await ResolveMessagesByOwningDepartmentAsync(model.Messages, null);

			model.UnreadMessages = await _messageService.GetUnreadMessagesCountByUserIdAsync(UserId);
			
			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<IActionResult> Outbox()
		{
			MessagesOutboxModel model = new MessagesOutboxModel();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			
			model.User = _usersService.GetUserById(UserId);
			model.Messages = await _messageService.GetSentMessagesByUserIdAsync(UserId);

			// ADP: the sender sees placeholders too - the row is encrypted under the department key.
			await ResolveMessagesByOwningDepartmentAsync(model.Messages, null);

			return View(model);
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Messages_Create)]
		public async Task<IActionResult> Compose()
		{
			ComposeMessageModel model = new ComposeMessageModel();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.User = _usersService.GetUserById(UserId);
			model.Types = model.MessageType.ToSelectList();

			var shifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId);
			model.Shifts = new SelectList(shifts, "ShiftId", "Name");

			model.Message = new Message();

			return View(await FillComposeMessageModel(model));
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_Create)]
		public async Task<IActionResult> Compose(ComposeMessageModel model, IFormCollection collection, CancellationToken cancellationToken)
		{
			// Always a new message built from the fields the form shows: a posted id or recipient rows would make the save update
			// other messages by key.
			model.Message = new Message { Subject = model.Message?.Subject, Body = model.Message?.Body, ExpireOn = model.Message?.ExpireOn };

			var roles = new List<string>();
			var groups = new List<string>();
			var users = new List<string>();
			var shifts = new List<string>();

			if (collection.ContainsKey("roles"))
				roles.AddRange(collection["roles"].ToString().Split(char.Parse(",")));

			if (collection.ContainsKey("groups"))
				groups.AddRange(collection["groups"].ToString().Split(char.Parse(",")));

			if (collection.ContainsKey("users"))
				users.AddRange(collection["users"].ToString().Split(char.Parse(",")));

			if (collection.ContainsKey("exludedShifts"))
				shifts.AddRange(collection["exludedShifts"].ToString().Split(char.Parse(",")));

			// The member lookups below load by id alone, so only this department's groups, roles and shifts are kept.
			if (groups.Count > 0)
				groups = KeepOwnIds(groups, (await _departmentGroupsService.GetAllGroupsForDepartmentAsync(DepartmentId))?.Select(x => x.DepartmentGroupId));

			if (roles.Count > 0)
				roles = KeepOwnIds(roles, (await _personnelRolesService.GetAllRolesForDepartmentAsync(DepartmentId))?.Select(x => x.PersonnelRoleId));

			if (shifts.Count > 0)
				shifts = KeepOwnIds(shifts, (await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId))?.Select(x => x.ShiftId));

			// Shifts SM3 crew audience: crew labels and "*" (the on-duty crew). Resolved at send time below; a crew label never holds a comma.
			var crews = collection.ContainsKey("crews") && !model.SendToAll
				? collection["crews"].ToString().Split(',').Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
				: new List<string>();

			// Training T3 (LMS): "members whose certification X is expired / expiring within N days / missing". Resolved only while the
			// LMS gate is open (one read); always active members only.
			var credentialRecipients = new List<string>();
			var credentialAudienceAsked = int.TryParse(collection["credentialTypeId"].ToString(), out var credentialTypeId) && credentialTypeId > 0 && !model.SendToAll;
			if (credentialAudienceAsked && await _credentialAudience.IsAvailableAsync(DepartmentId))
			{
				var credentialStatus = int.TryParse(collection["credentialStatus"].ToString(), out var status) && Enum.IsDefined(typeof(CredentialAudienceStatuses), status)
					? (CredentialAudienceStatuses)status : CredentialAudienceStatuses.Expired;
				var withinDays = int.TryParse(collection["credentialDays"].ToString(), out var days) ? days : 30;
				credentialRecipients = await _credentialAudience.ResolveAsync(DepartmentId, credentialTypeId, credentialStatus, withinDays, DateTime.UtcNow) ?? new List<string>();
				if (credentialRecipients.Count == 0 && (roles.Count + groups.Count + users.Count) == 0)
					ModelState.AddModelError("", _messagesLocalizer["CredentialAudienceNoMatch"].Value);
			}

			// Training T4 (LMS): "members of class X who are enrolled / attended / absent / waitlisted" (event roster status). Same rules as
			// the credential audience: resolved only while the LMS gate is open, active members only; added to the recipients chosen above.
			var rosterAudienceAsked = int.TryParse(collection["rosterSessionId"].ToString(), out var rosterSessionId) && rosterSessionId > 0 && !model.SendToAll;
			if (rosterAudienceAsked && await _rosterAudience.IsAvailableAsync(DepartmentId))
			{
				var rosterStatus = int.TryParse(collection["rosterStatus"].ToString(), out var rosterValue) && Enum.IsDefined(typeof(EventRosterAudienceStatuses), rosterValue)
					? (EventRosterAudienceStatuses)rosterValue : EventRosterAudienceStatuses.Enrolled;
				var rosterRecipients = await _rosterAudience.ResolveAsync(DepartmentId, rosterSessionId, rosterStatus) ?? new List<string>();
				if (rosterRecipients.Count == 0 && (roles.Count + groups.Count + users.Count + credentialRecipients.Count) == 0)
					ModelState.AddModelError("", _messagesLocalizer["RosterAudienceNoMatch"].Value);
				credentialRecipients.AddRange(rosterRecipients);
			}

			// Shifts SM3: a crew label is the crew's members and "*" whoever is on duty now, at send time (current members, never the sender).
			// Crews join the recipients in every mode, as the audiences above do: Send to matching only matches groups and roles, not crews.
			if (crews.Count > 0)
			{
				var crewRecipients = await CrewAudience.ResolveRecipientsAsync(_rotations, await _departmentsService.GetAllMembersForDepartmentAsync(DepartmentId),
					DepartmentId, crews, DateTime.UtcNow, UserId);
				if (crewRecipients.Count == 0 && (roles.Count + groups.Count + users.Count + credentialRecipients.Count) == 0)
					ModelState.AddModelError("", _messagesLocalizer["CrewAudienceNoMatch"].Value);
				credentialRecipients.AddRange(crewRecipients);
			}

			if (!model.SendToAll && (roles.Count + groups.Count + users.Count + credentialRecipients.Count + crews.Count) == 0 && !credentialAudienceAsked && !rosterAudienceAsked)
				ModelState.AddModelError("", ScreenTexts.Get("Msg.Messages.RecipientRequired"));

			if (model.SendToMatchOnly && (roles.Count + groups.Count) == 0)
				ModelState.AddModelError("", ScreenTexts.Get("Msg.Messages.GroupOrRoleRequired"));

			// Counted against the department's send caps (AbuseProtectionConfig) once every other check has passed, so a form
			// refused for another reason does not spend them.
			if (ModelState.IsValid &&
			    !await _departmentAbuseLimiter.TryAcquireMessageSendAsync(await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false), cancellationToken))
				ModelState.AddModelError("", _messagesLocalizer["SendLimitReached"].Value);

			if (ModelState.IsValid)
			{
				var excludedUsers = new List<string>();

				if (shifts.Any())
				{
					// SM2 VS9: the standing roster is effective-dated; who is on the shift today (department-local).
					var shiftDepartment = await _departmentsService.GetDepartmentByIdAsync(DepartmentId, false);
					foreach (var shiftId in shifts)
					{
						var shift = await _shiftsService.GetShiftByIdAsync(int.Parse(shiftId));
						excludedUsers.AddRange(Resgrid.Model.Roster.StandingRoster.Current(shift?.Personnel, shiftDepartment).Select(x => x.UserId));
					}
				}
				
				model.Message.Type = (int)model.MessageType;
				if (model.SendToAll)
				{
					var allUsers = await _departmentsService.GetAllUsersForDepartmentAsync(DepartmentId, true, true);
					foreach (var user in allUsers)
					{
						if (user.UserId != UserId && (!excludedUsers.Any() || !excludedUsers.Contains(user.UserId)))
							model.Message.AddRecipient(user.UserId);
					}
				}
				else if (model.SendToMatchOnly)
				{
					var usersInRoles = new Dictionary<int, List<string>>();

					foreach (var role in roles)
					{
						var roleMembers = await _personnelRolesService.GetAllMembersOfRoleAsync(int.Parse(role));
						usersInRoles.Add(int.Parse(role), roleMembers.Select(x => x.UserId).ToList());
					}

					foreach (var group in groups)
					{
						var members = await _departmentGroupsService.GetAllMembersForGroupAsync(int.Parse(group));

						foreach (var member in members)
						{
							bool isInRoles = false;
							if (model.Message.GetRecipients().All(x => x != member.UserId) && member.UserId != UserId &&
							    (!excludedUsers.Any() || !excludedUsers.Contains(member.UserId)))
							{
								foreach (var key in usersInRoles)
								{
									if (key.Value.Any(x => x == member.UserId))
									{
										isInRoles = true;
										break;
									}
								}

								if (isInRoles)
									model.Message.AddRecipient(member.UserId);
							}
								
						}
					}
				}
				else
				{
					foreach (var user in users)
					{
						var member = await _departmentsService.GetDepartmentMemberAsync(user, DepartmentId, false);
						if (member == null || member.IsDisabled.GetValueOrDefault() || member.IsDeleted)
							continue;

						model.Message.AddRecipient(user);
					}

					// Add all members of the group
					foreach (var group in groups)
					{
						var members = await _departmentGroupsService.GetAllMembersForGroupAsync(int.Parse(group));

						foreach (var member in members)
						{
							if (model.Message.GetRecipients().All(x => x != member.UserId) && member.UserId != UserId && (!excludedUsers.Any() || !excludedUsers.Contains(member.UserId)))
								model.Message.AddRecipient(member.UserId);
						}
					}

					// Add all the users of a specific role
					foreach (var role in roles)
					{
						var roleMembers = await _personnelRolesService.GetAllMembersOfRoleAsync(int.Parse(role));

						foreach (var member in roleMembers)
						{
							if (model.Message.GetRecipients().All(x => x != member.UserId) && member.UserId != UserId && (!excludedUsers.Any() || !excludedUsers.Contains(member.UserId)))
								model.Message.AddRecipient(member.UserId);
						}
					}
				}
				
				foreach (var credentialRecipient in credentialRecipients)
				{
					if (model.Message.GetRecipients().All(x => !string.Equals(x, credentialRecipient, StringComparison.OrdinalIgnoreCase)) &&
					    !string.Equals(credentialRecipient, UserId, StringComparison.OrdinalIgnoreCase) && (!excludedUsers.Any() || !excludedUsers.Contains(credentialRecipient)))
						model.Message.AddRecipient(credentialRecipient);
				}

				model.Message.SentOn = DateTime.UtcNow;
				model.Message.SendingUserId = UserId;
				model.Message.Body = System.Net.WebUtility.HtmlDecode(model.Message.Body);
				model.Message.IsBroadcast = true;
				// Owned by the sender's department from the first save (never a posted value). Left unset, SendMessageAsync
				// stamps it and re-saves the whole message, recipients cascade included, a second time.
				model.Message.DepartmentId = DepartmentId;

				var savedMessage = await _messageService.SaveMessageAsync(model.Message, cancellationToken);
				await _messageService.SendMessageAsync(savedMessage, "", DepartmentId, false, cancellationToken);

				return RedirectToAction("Inbox");
			}

			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.User = _usersService.GetUserById(UserId);
			model.Types = model.MessageType.ToSelectList();

			var savedShifts = await _shiftsService.GetAllShiftsByDepartmentAsync(DepartmentId);
			model.Shifts = new SelectList(savedShifts, "ShiftId", "Name");
			model.Message.Body = System.Net.WebUtility.HtmlDecode(model.Message.Body);

			return View(await FillComposeMessageModel(model));
		}

		[HttpGet]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<IActionResult> ViewMessage(int messageId, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserViewMessageAsync(UserId, messageId))
				return Unauthorized();

			ViewMessageView model = new ViewMessageView();
			model.User = _usersService.GetUserById(UserId);
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.Message = await _messageService.GetMessageByIdAsync(messageId);
			if (model.Message == null || (model.Message.ExpireOn.HasValue && model.Message.ExpireOn.Value <= DateTime.UtcNow))
				return RedirectToAction("Inbox");

			model.UnreadMessages = await _messageService.GetUnreadMessagesCountByUserIdAsync(UserId);
			model.UserGroupsAndRoles = await _usersService.GetUserGroupAndRolesByDepartmentIdAsync(DepartmentId, true, true, true);
			var moderationRequest = await _moderationService.GetReporterRequestAsync(DepartmentId, UserId,
				ModerationItemType.Message, messageId.ToString());
			model.HasModerationReport = moderationRequest != null;
			model.ModerationStatus = moderationRequest?.Status;
			model.ModerationAdminNote = moderationRequest?.AdminNote;
			model.ModerationMessage = TempData["ModerationMessage"] as string;

			if (model.Message.Type == (int)MessageTypes.CalendarRsvp)
			{
				var recipient = model.Message.MessageRecipients?.FirstOrDefault(x => x.UserId == UserId && !x.IsDeleted);
				if (recipient != null
					&& TextResponsePromptMetadata.TryGetCalendarItemId(recipient.PromptMetadata, out var calendarItemId))
				{
					var calendarItem = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);
					if (calendarItem != null && calendarItem.DepartmentId == DepartmentId
						&& calendarItem.SignupType == (int)CalendarItemSignupTypes.RSVP)
					{
						model.CanRespondToCalendarRsvp =
							await _authorizationService.CanUserRsvpToCalendarEventAsync(UserId, calendarItemId);
						var attendee = await _calendarService.GetCalendarItemAttendeeByUserAsync(calendarItemId, UserId);
						model.CalendarRsvpAttendeeType = attendee?.AttendeeType;
					}
				}
			}

			await _messageService.ReadMessageRecipientAsync(messageId, UserId, cancellationToken);

			// ADP (catalog v7): REDACTED on the server, revealed client-side through RevealMessage.
			var protectedRead = await ResolveMessagesByOwningDepartmentAsync(
				new List<Message> { model.Message }, null);
			model.IsProtectedMessage = protectedRead.IsProtected;

			return View(model);
		}

		/// <summary>
		/// ADP client-side reveal (plan 7.2). A grant proves the CALLER stepped up; it is never an
		/// authorization decision about the target, so the message is authorized exactly as the page
		/// hosting the reveal authorizes it.
		/// </summary>
		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<IActionResult> RevealMessage([FromForm] int messageId)
		{
			if (!await _authorizationService.CanUserViewMessageAsync(UserId, messageId))
				return Unauthorized();

			var message = await _messageService.GetMessageByIdAsync(messageId);
			if (message == null)
				return NotFound();

			string grantToken = Request.Headers["X-Resgrid-Protected-Grant"];
			var resolved = await ResolveMessagesByOwningDepartmentAsync(
				new List<Message> { message }, grantToken);

			if (resolved.IsProtected && resolved.ProtectedReason != null)
				return Json(new { success = false, error = resolved.ProtectedReason });

			var fields = Resgrid.Services.ProtectedReadService.MessageFieldAccessors
				.ToDictionary(a => a.Key, a => a.Value.Get(message));

			return Json(new { success = true, fields });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<IActionResult> FlagMessage(int messageId, string note, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserViewMessageAsync(UserId, messageId))
				return Unauthorized();

			var message = await _messageService.GetMessageByIdAsync(messageId);
			if (message == null || message.SystemGenerated ||
				string.Equals(message.SendingUserId, UserId, StringComparison.OrdinalIgnoreCase))
				return Unauthorized();

			await _moderationService.FlagAsync(DepartmentId, UserId, ModerationItemType.Message,
				messageId.ToString(), ModerationReason.Other, note, BuildModerationContext("Reporter"),
				cancellationToken);
			TempData["ModerationMessage"] = _moderationLocalizer["ModerationReportSubmitted"].Value;
			return RedirectToAction(nameof(ViewMessage), new { messageId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<IActionResult> CalendarRsvp(int messageId, bool attending, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserViewMessageAsync(UserId, messageId))
				return Unauthorized();

			var message = await _messageService.GetMessageByIdAsync(messageId);
			if (message == null || message.Type != (int)MessageTypes.CalendarRsvp
				|| (message.ExpireOn.HasValue && message.ExpireOn.Value <= DateTime.UtcNow))
				return RedirectToAction("Inbox");

			var recipient = message.MessageRecipients?.FirstOrDefault(x => x.UserId == UserId && !x.IsDeleted);
			if (recipient == null
				|| !TextResponsePromptMetadata.TryGetCalendarItemId(recipient.PromptMetadata, out var calendarItemId))
				return Unauthorized();

			var calendarItem = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);
			if (calendarItem == null || calendarItem.DepartmentId != DepartmentId
				|| calendarItem.SignupType != (int)CalendarItemSignupTypes.RSVP
				|| !await _authorizationService.CanUserRsvpToCalendarEventAsync(UserId, calendarItemId))
				return Unauthorized();

			var normalizedResponse = attending ? "Yes" : "No";
			var attendeeType = attending
				? (int)CalendarItemAttendeeTypes.RSVP
				: (int)CalendarItemAttendeeTypes.NotAttending;

			try
			{
				await _calendarService.SignupForEventAndUpdateMessageRecipientAsync(calendarItemId, UserId,
					normalizedResponse, attendeeType, recipient, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex,
					$"CalendarRsvp response transaction failed. messageId={messageId}, calendarItemId={calendarItemId}, UserId={UserId}.");
				return StatusCode(StatusCodes.Status500InternalServerError,
					ScreenTexts.Get("Msg.Messages.AttendanceFailed"));
			}

			return RedirectToAction("ViewMessage", new { messageId });
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_View)]
		public async Task<IActionResult> MessageResponse(int recipientId, int response, string note, CancellationToken cancellationToken)
		{
			var messageRecipient = await _messageService.GetMessageRecipientByIdAsync(recipientId);

			if (messageRecipient != null)
			{
				if (messageRecipient.UserId != UserId)
					return Unauthorized();

				messageRecipient.Response = response.ToString();
				messageRecipient.ReadOn = DateTime.UtcNow;
				messageRecipient.Note = note;

				await _messageService.SaveMessageRecipientAsync(messageRecipient, cancellationToken);
			}

			return RedirectToAction("Inbox");
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_Delete)]
		public async Task<IActionResult> DeleteMessage(int messageId, CancellationToken cancellationToken)
		{
			if (!await _authorizationService.CanUserViewMessageAsync(UserId, messageId))
				return Unauthorized();

			await _messageService.MarkMessagesAsDeletedAsync(UserId, new List<string>() { messageId.ToString() }, cancellationToken);

			return RedirectToAction("Inbox");
		}

		[HttpDelete]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_Delete)]
		public async Task<IActionResult> DeleteMessages(string messageIds, CancellationToken cancellationToken)
		{
			var ids = ParseMessageIds(messageIds);

			foreach (var id in ids)
			{
				if (!await _authorizationService.CanUserViewMessageAsync(UserId, id))
					return Unauthorized();
			}

			if (ids.Count > 0)
				await _messageService.MarkMessagesAsDeletedAsync(UserId, ids.Select(x => x.ToString()).ToList(), cancellationToken);

			// Called by script: a redirect would be followed as another DELETE, which the Inbox page does not answer.
			return Ok();
		}

		[HttpPut]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_Update)]
		public async Task<IActionResult> MarkMessagesAsRead(string messageIds, CancellationToken cancellationToken)
		{
			var ids = ParseMessageIds(messageIds);

			foreach (var id in ids)
			{
				if (!await _authorizationService.CanUserViewMessageAsync(UserId, id))
					return Unauthorized();
			}

			if (ids.Count > 0)
				await _messageService.MarkMessagesAsReadAsync(UserId, ids.Select(x => x.ToString()).ToList(), cancellationToken);

			// Called by script, as DeleteMessages is: a redirect would be followed as another PUT.
			return Ok();
		}

		[HttpPost]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_Delete)]
		public async Task<IActionResult> DeleteOutboxMessage(int messageId, CancellationToken cancellationToken)
		{
			if (!await IsSentByUserAsync(messageId))
				return Unauthorized();

			await _messageService.MarkMessageAsDeletedAsync(messageId, cancellationToken);

			return RedirectToAction("Outbox");
		}

		[HttpDelete]
		[ValidateAntiForgeryToken]
		[Authorize(Policy = ResgridResources.Messages_Delete)]
		public async Task<IActionResult> DeleteOutboxMessages(string messageIds, CancellationToken cancellationToken)
		{
			var ids = ParseMessageIds(messageIds);

			foreach (var id in ids)
			{
				if (!await IsSentByUserAsync(id))
					return Unauthorized();
			}

			foreach (var id in ids)
				await _messageService.MarkMessageAsDeletedAsync(id, cancellationToken);

			// Called by script: a redirect would be followed as another DELETE, which the Outbox page does not answer.
			return Ok();
		}

		private static List<int> ParseMessageIds(string messageIds) =>
			(messageIds ?? string.Empty).Split(',').Select(x => int.TryParse(x, out var id) ? id : 0).Where(x => x > 0).Distinct().ToList();

		/// <summary>Deleting a sent message removes it for every recipient, so only its sender may; a recipient deletes their own copy.</summary>
		private async Task<bool> IsSentByUserAsync(int messageId)
		{
			var message = await _messageService.GetMessageByIdAsync(messageId);

			return message != null && !string.IsNullOrWhiteSpace(UserId) && string.Equals(message.SendingUserId, UserId, StringComparison.OrdinalIgnoreCase);
		}

		private static List<string> KeepOwnIds(List<string> posted, IEnumerable<int> ownIds)
		{
			var own = new HashSet<int>(ownIds ?? Enumerable.Empty<int>());

			return posted.Select(x => int.TryParse(x, out var id) ? id : 0).Where(own.Contains).Distinct().Select(x => x.ToString()).ToList();
		}

		public async Task<IActionResult> GetTopUnreadMessages()
		{
			var model = new TopUnreadMessagesView();
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.UnreadMessages = await _messageService.GetUnreadInboxMessagesByUserIdAsync(UserId);

			return PartialView("_UnreadTopMessagesPartial", model);
		}

		private async Task<ComposeMessageModel> FillComposeMessageModel(ComposeMessageModel model)
		{
			model.Department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			model.User = _usersService.GetUserById(UserId);

			model.CredentialAudienceAvailable = await _credentialAudience.IsAvailableAsync(DepartmentId);
			if (model.CredentialAudienceAvailable)
				model.CertificationTypes = new SelectList(await _certificationService.GetActiveCertificationTypesAsync(DepartmentId, CertificationAppliesTo.Person) ?? new List<DepartmentCertificationType>(),
					"DepartmentCertificationTypeId", "Type");

			// The event-roster audience answers to the same LMS gate as the credential audience: no second billing read on this page.
			model.RosterAudienceAvailable = model.CredentialAudienceAvailable;
			if (model.RosterAudienceAvailable)
				model.RosterSessions = await _rosterAudience.GetSessionsAsync(DepartmentId, DateTime.UtcNow) ?? new List<EventRosterAudienceSession>();

			// Shifts SM3: crew labels for the crew picker (none while Shifts.Rotations is off). The picker is optional, so a failed rotation read
			// offers no crews rather than failing the compose page.
			try
			{
				model.Crews = CrewAudience.Labels(await _rotations.GetCrewsAsync(DepartmentId, DateTime.UtcNow));
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				Logging.LogException(ex, "Message compose: the crews could not be read; no crew picker is offered.");
				model.Crews = new List<string>();
			}

			//model.Users = _departmentsService.GetAllUsersForDepartment(model.Department.DepartmentId);

			return model;
		}

		[HttpGet]
		
		public async Task<IActionResult> GetInboxMessageList()
		{
			var messagesJson = new List<MessageJson>();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var messages = await _messageService.GetInboxMessagesByUserIdAsync(UserId);

			foreach (var message in messages)
			{
				var json = new MessageJson();
				json.MessageId = message.MessageId;
				json.Subject = message.Subject;
				json.SystemGenerated = message.SystemGenerated;
				json.Body = message.Body;
				json.SentOn = message.SentOn.TimeConverter(department).FormatForDepartment(department);
				json.IsDeleted = message.IsDeleted;
				json.ReadOn = message.ReadOn;
				json.Type = message.Type;
				json.ExpireOn = message.ExpireOn;
				json.Read = message.HasUserRead(UserId);

				if (message.SystemGenerated)
					json.SentBy = ScreenTexts.Get("Msg.Messages.SystemSender");
				else if (!String.IsNullOrWhiteSpace(message.SendingUserId))
					json.SentBy = await UserHelper.GetFullNameForUser(message.SendingUserId);
				else
					json.SentBy = ScreenTexts.Get("Msg.Messages.SystemSender");

				messagesJson.Add(json);
			}

			return Json(messagesJson);
		}

		[HttpGet]
		
		public async Task<IActionResult> GetOutboxMessageList()
		{
			var messagesJson = new List<MessageJson>();

			var department = await _departmentsService.GetDepartmentByIdAsync(DepartmentId);
			var messages = await _messageService.GetSentMessagesByUserIdAsync(UserId);

			foreach (var message in messages)
			{
				var json = new MessageJson();
				json.MessageId = message.MessageId;
				json.Subject = message.Subject;
				json.SystemGenerated = message.SystemGenerated;
				json.Body = message.Body;
				json.SentOn = message.SentOn.TimeConverter(department).FormatForDepartment(department);
				json.IsDeleted = message.IsDeleted;
				json.ReadOn = message.ReadOn;
				json.Type = message.Type;
				json.ExpireOn = message.ExpireOn;

				messagesJson.Add(json);
			}

			return Json(messagesJson);
		}

		private ChatModerationContext BuildModerationContext(string actorRole)
		{
			return new ChatModerationContext
			{
				IpAddress = HttpContext?.Connection?.RemoteIpAddress?.ToString(),
				UserAgent = Request?.Headers["User-Agent"].ToString(),
				TraceId = HttpContext?.TraceIdentifier,
				ActorRole = actorRole
			};
		}
	}
}
