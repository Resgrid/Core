using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Chatbot.Interfaces;
using Resgrid.Chatbot.Localization;
using Resgrid.Chatbot.Models;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Messages;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;

namespace Resgrid.Chatbot.Services
{
	public class TextResponseResolver : ITextResponseResolver
	{
		private const int MaxMessagesToScan = 25;

		private readonly IMessageService _messageService;
		private readonly ICalendarService _calendarService;
		private readonly IAuthorizationService _authorizationService;
		private readonly IShiftOutreachService _outreach;
		private readonly IVacancyService _vacancies;
		private readonly IRecallService _recalls;
		private readonly IUnitOfWork _unitOfWork;

		public TextResponseResolver(IMessageService messageService, ICalendarService calendarService,
			IAuthorizationService authorizationService, IShiftOutreachService outreach, IVacancyService vacancies, IRecallService recalls,
			IUnitOfWork unitOfWork)
		{
			_messageService = messageService;
			_calendarService = calendarService;
			_authorizationService = authorizationService;
			_outreach = outreach;
			_vacancies = vacancies;
			_recalls = recalls;
			_unitOfWork = unitOfWork;
		}

		public async Task<IReadOnlyList<PendingTextResponse>> GetPendingResponsesAsync(string userId,
			int departmentId, DateTime sinceUtc)
		{
			var pending = new List<PendingTextResponse>();
			await AddOutreachTargetsAsync(pending, userId, departmentId);
			var inbox = await _messageService.GetInboxMessagesByUserIdAsync(userId);
			var candidates = inbox?
				.Where(m => !m.IsDeleted && m.SentOn >= sinceUtc
					&& (m.ExpireOn == null || m.ExpireOn > DateTime.UtcNow)
					&& (m.Type == (int)MessageTypes.Poll || m.Type == (int)MessageTypes.CalendarRsvp))
				.OrderByDescending(m => m.SentOn)
				.Take(MaxMessagesToScan)
				.ToList();

			if (candidates == null)
				return pending;

			var seenCalendarItems = new HashSet<int>();
			foreach (var message in candidates)
			{
				var recipient = await _messageService.GetMessageRecipientByMessageAndUserAsync(message.MessageId, userId);
				if (recipient == null || recipient.IsDeleted || !string.IsNullOrWhiteSpace(recipient.Response))
					continue;

				if (message.Type == (int)MessageTypes.Poll)
				{
					if (!TextResponsePromptMetadata.TryGetPollDepartmentId(recipient.PromptMetadata, out var pollDepartmentId)
						|| pollDepartmentId != departmentId)
						continue;

					pending.Add(new PendingTextResponse
					{
						Type = PendingTextResponseType.Poll,
						SourceId = message.MessageId,
						MessageId = message.MessageId,
						Label = CleanLabel(message.Subject, "Poll", "Poll:")
					});
					continue;
				}

				if (!TextResponsePromptMetadata.TryGetCalendarItemId(recipient.PromptMetadata, out var calendarItemId)
					|| !seenCalendarItems.Add(calendarItemId))
					continue;

				var calendarItem = await _calendarService.GetCalendarItemByIdAsync(calendarItemId);
				if (calendarItem == null || calendarItem.DepartmentId != departmentId
					|| calendarItem.SignupType != (int)CalendarItemSignupTypes.RSVP
					|| await _calendarService.GetCalendarItemAttendeeByUserAsync(calendarItemId, userId) != null
					|| !await _authorizationService.CanUserRsvpToCalendarEventAsync(userId, calendarItemId))
					continue;

				pending.Add(new PendingTextResponse
				{
					Type = PendingTextResponseType.CalendarRsvp,
					SourceId = calendarItemId,
					MessageId = message.MessageId,
					Label = CleanLabel(calendarItem.Title, "Calendar event")
				});
			}

			return pending;
		}

		public async Task<ChatbotResponse> RecordResponseAsync(PendingTextResponse target, string answer,
			ChatbotSession session)
		{
			if (target == null || session == null || string.IsNullOrWhiteSpace(answer))
				return null;

			if (IsOutreach(target.Type))
				return await RecordOutreachResponseAsync(target, answer, session);

			var recipient = await _messageService.GetMessageRecipientByMessageAndUserAsync(target.MessageId, session.UserId);
			if (recipient == null || recipient.IsDeleted || !string.IsNullOrWhiteSpace(recipient.Response))
				return null;

			if (target.Type == PendingTextResponseType.Poll)
			{
				if (!TextResponsePromptMetadata.TryGetPollDepartmentId(recipient.PromptMetadata, out var pollDepartmentId)
					|| pollDepartmentId != session.DepartmentId)
					return null;

				recipient.Response = answer;
				recipient.ReadOn ??= DateTime.UtcNow;
				await _messageService.SaveMessageRecipientAsync(recipient);

				return new ChatbotResponse
				{
					Text = ChatbotResources.Get("Poll_ResponseRecorded", session.Culture, answer, target.Label),
					Processed = true
				};
			}

			var calendarItem = await _calendarService.GetCalendarItemByIdAsync(target.SourceId);
			if (calendarItem == null || calendarItem.DepartmentId != session.DepartmentId
				|| calendarItem.SignupType != (int)CalendarItemSignupTypes.RSVP
				|| await _calendarService.GetCalendarItemAttendeeByUserAsync(target.SourceId, session.UserId) != null
				|| !await _authorizationService.CanUserRsvpToCalendarEventAsync(session.UserId, target.SourceId))
				return null;

			var isYes = string.Equals(answer, "Yes", StringComparison.OrdinalIgnoreCase);
			var attendeeType = isYes
				? (int)CalendarItemAttendeeTypes.RSVP
				: (int)CalendarItemAttendeeTypes.NotAttending;
			var normalizedAnswer = isYes ? "Yes" : "No";

			// Keep the attendee and the recipient (including the protected-message write) in the same transaction.
			var ownsTransaction = _unitOfWork.Transaction == null;
			if (ownsTransaction)
				await _unitOfWork.CreateOrGetConnectionAsync();

			var previousResponse = recipient.Response;
			var previousReadOn = recipient.ReadOn;
			try
			{
				if (await _calendarService.SignupForEvent(calendarItem.CalendarItemId, session.UserId, normalizedAnswer, attendeeType) == null)
					throw new InvalidOperationException("The calendar attendee could not be saved.");

				recipient.Response = normalizedAnswer;
				recipient.ReadOn ??= DateTime.UtcNow;
				if (await _messageService.SaveMessageRecipientAsync(recipient) == null)
					throw new InvalidOperationException("The calendar RSVP message response could not be saved.");
				if (ownsTransaction)
					_unitOfWork.CommitChanges();
			}
			catch
			{
				if (ownsTransaction)
					_unitOfWork.DiscardChanges();
				recipient.Response = previousResponse;
				recipient.ReadOn = previousReadOn;
				throw;
			}

			return new ChatbotResponse
			{
				Text = ChatbotResources.Get("Cal_RsvpDone", session.Culture, normalizedAnswer, calendarItem.Title),
				Processed = true
			};
		}

		/// <summary>Shifts SM5 outreach targets: an open shift offer or a recall / deployment poll response.</summary>
		public static bool IsOutreach(PendingTextResponseType type) =>
			type == PendingTextResponseType.VacancyOffer || type == PendingTextResponseType.Recall;

		/// <summary>
		/// The member's open shift offers and recall responses, newest first and ahead of polls and RSVPs (shifts plan §4.10, SM5). Only the
		/// kind, id and label are parked in the session; the token is read again when the answer is applied. A failure leaves them out.
		/// </summary>
		private async Task AddOutreachTargetsAsync(List<PendingTextResponse> pending, string userId, int departmentId)
		{
			try
			{
				var targets = await _outreach.GetReplyTargetsAsync(departmentId, userId, DateTime.UtcNow);
				foreach (var target in targets ?? new List<OutreachReplyTarget>())
				{
					var offer = target.Kind == OutreachReplyTargetKinds.VacancyOffer;
					pending.Add(new PendingTextResponse
					{
						Type = offer ? PendingTextResponseType.VacancyOffer : PendingTextResponseType.Recall,
						SourceId = target.Id,
						MessageId = 0,
						Label = CleanLabel(target.Label, offer ? "Open shift" : "Recall")
					});
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Chatbot: the member's open shift offers and recalls could not be read.");
			}
		}

		/// <summary>
		/// Applies a parsed answer ("Yes", "No", "Yes:15") to an open offer or recall response through the vacancy or recall service. Only
		/// that outcome reaches them; the member's words are never stored. Null when the target is no longer open.
		/// </summary>
		private async Task<ChatbotResponse> RecordOutreachResponseAsync(PendingTextResponse target, string answer, ChatbotSession session)
		{
			var reply = OutreachReply.FromAnswerCode(answer);
			if (!reply.IsKnown)
				return null;

			var kind = target.Type == PendingTextResponseType.VacancyOffer ? OutreachReplyTargetKinds.VacancyOffer : OutreachReplyTargetKinds.Recall;
			try
			{
				var open = (await _outreach.GetReplyTargetsAsync(session.DepartmentId, session.UserId, DateTime.UtcNow))?
					.FirstOrDefault(t => t != null && t.Kind == kind && t.Id == target.SourceId);
				if (open == null || string.IsNullOrWhiteSpace(open.Token))
					return null;

				if (kind == OutreachReplyTargetKinds.VacancyOffer)
				{
					var offer = await _vacancies.RespondByTokenAsync(open.Token, reply.IsYes, OutreachResponseChannels.Sms, CancellationToken.None);
					return OutreachText(OfferReplyKey(offer?.Outcome), session, target.Label);
				}

				var eta = reply.IsYes ? reply.EtaMinutes : null;
				var recall = await _recalls.RespondByTokenAsync(open.Token, reply.IsYes, eta, OutreachResponseChannels.Sms, CancellationToken.None);
				return RecallReply(recall, reply.IsYes, eta, session);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Chatbot: a text answer to a shift offer or recall could not be recorded.");
				return OutreachText("Outreach_Failed", session);
			}
		}

		private static string OfferReplyKey(OfferResponseOutcomes? outcome)
		{
			switch (outcome)
			{
				case OfferResponseOutcomes.Filled: return "Outreach_OfferFilled";
				case OfferResponseOutcomes.Declined: return "Outreach_OfferDeclined";
				case OfferResponseOutcomes.TooLate: return "Outreach_OfferTooLate";
				case OfferResponseOutcomes.Expired: return "Outreach_OfferExpired";
				case OfferResponseOutcomes.AlreadyAnswered: return "Outreach_OfferAlready";
				case OfferResponseOutcomes.Blocked: return "Outreach_OfferBlocked";
				case OfferResponseOutcomes.Conflict: return "Outreach_OfferConflict";
				case OfferResponseOutcomes.BidRecorded: return "Outreach_OfferBidRecorded";
				default: return "Outreach_NotFound";
			}
		}

		private static ChatbotResponse RecallReply(RecallResponseResult result, bool coming, int? eta, ChatbotSession session)
		{
			if (result == null || result.Outcome == RecallResponseOutcomes.NotFound)
				return OutreachText("Outreach_NotFound", session);
			if (result.Outcome == RecallResponseOutcomes.Closed)
				return OutreachText("Outreach_RecallClosed", session);
			if (result.Kind == (int)RecallKinds.DeploymentPoll)
				return OutreachText(coming ? "Outreach_PollAvailable" : "Outreach_PollUnavailable", session);
			if (!coming)
				return OutreachText("Outreach_RecallCant", session);

			var text = eta.HasValue
				? ChatbotResources.Get("Outreach_RecallComingEta", session.Culture, eta.Value)
				: ChatbotResources.Get("Outreach_RecallComing", session.Culture);
			if (!string.IsNullOrWhiteSpace(result.ReportTo))
				text += " " + ChatbotResources.Get("Outreach_ReportTo", session.Culture, CleanLabel(result.ReportTo, string.Empty));
			return new ChatbotResponse { Text = text, Processed = true };
		}

		private static ChatbotResponse OutreachText(string key, ChatbotSession session, string label = null) =>
			new ChatbotResponse { Text = ChatbotResources.Get(key, session.Culture, label ?? string.Empty), Processed = true };

		private static string CleanLabel(string value, string fallback, string prefix = null)
		{
			if (string.IsNullOrWhiteSpace(value))
				return fallback;

			var label = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
			if (!string.IsNullOrWhiteSpace(prefix)
				&& label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				label = label.Substring(prefix.Length).Trim();

			return label.Truncate(100);
		}
	}
}
