using System;

namespace Resgrid.Model.Services
{
	// Shifts SM5 outreach (shifts plan §4.10, SM5): the shapes IShiftOutreachService adds beyond the lead's contract, for the inbound SMS
	// reply path (Chatbot TextResponseResolver) and the voice DTMF calls (TwilioController).

	public enum OutreachReplyTargetKinds
	{
		VacancyOffer = 0,
		Recall = 1
	}

	/// <summary>
	/// An open vacancy offer or recall response a member can answer by text. <see cref="Token"/> is read again from the database each time a
	/// reply is applied (it is never parked in the chatbot session); only the kind, id and label are.
	/// </summary>
	public sealed class OutreachReplyTarget
	{
		public OutreachReplyTargetKinds Kind { get; set; }

		/// <summary>The VacancyOfferId or RecallResponseId.</summary>
		public int Id { get; set; }

		/// <summary><see cref="RecallKinds"/> for a recall target.</summary>
		public int RecallKind { get; set; }

		public string Token { get; set; }

		/// <summary>A short label in the member's language ("Open shift Mon 8 Dec 07:00", "Recall: report to Station 1").</summary>
		public string Label { get; set; }

		/// <summary>When it was sent (newest first).</summary>
		public DateTime SentOnUtc { get; set; }
	}

	/// <summary>What an outreach voice call says, in the member's language, for one offer or recall response token.</summary>
	public sealed class OutreachVoiceScript
	{
		/// <summary>The token matched an offer or recall response.</summary>
		public bool Found { get; set; }

		/// <summary>It can still be answered (the offer is sent and not expired; the recall is open).</summary>
		public bool Open { get; set; }

		public OutreachKinds Kind { get; set; }

		public int DepartmentId { get; set; }

		public string UserId { get; set; }

		/// <summary>The member's language (UserProfile.Language, normalized; "en" when none).</summary>
		public string Culture { get; set; }

		/// <summary>The TTS voice: the member's language where the TTS has it, else the department's TTS voice.</summary>
		public string Voice { get; set; }

		/// <summary>What the offer or recall is ("This is Resgrid with an open shift: ...").</summary>
		public string Prompt { get; set; }

		/// <summary>The keypad choices ("To take this shift, press 1 ...").</summary>
		public string Menu { get; set; }
	}
}
