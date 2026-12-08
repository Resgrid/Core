namespace Resgrid.Chatbot.Models
{
	public enum PendingTextResponseType
	{
		Poll = 1,
		CalendarRsvp = 2,
		// Shifts SM5 outreach (SourceId is the VacancyOfferId or RecallResponseId; MessageId is 0). The answer is the parsed outcome code
		// ("Yes", "No", "Yes:15"), never the member's words.
		VacancyOffer = 3,
		Recall = 4
	}

	public class PendingTextResponse
	{
		public PendingTextResponseType Type { get; set; }
		public int SourceId { get; set; }
		public int MessageId { get; set; }
		public string Label { get; set; }
	}
}
