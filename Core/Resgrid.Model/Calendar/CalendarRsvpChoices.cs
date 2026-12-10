namespace Resgrid.Model
{
	/// <summary>
	/// The answers a member can give from the Yes / No / Maybe buttons in a calendar RSVP email. Each maps to the
	/// attendee type the text-message RSVP already uses (CalendarRsvpHandler): Yes = RSVP, No = NotAttending,
	/// Maybe = Optional.
	/// </summary>
	public enum CalendarRsvpChoices
	{
		Yes = 1,
		No = 2,
		Maybe = 3
	}

	public static class CalendarRsvpChoiceMapping
	{
		public static int ToAttendeeType(this CalendarRsvpChoices choice)
		{
			switch (choice)
			{
				case CalendarRsvpChoices.No:
					return (int)CalendarItemAttendeeTypes.NotAttending;
				case CalendarRsvpChoices.Maybe:
					return (int)CalendarItemAttendeeTypes.Optional;
				default:
					return (int)CalendarItemAttendeeTypes.RSVP;
			}
		}

		/// <summary>The note stored on the attendee row, the same words the text-message RSVP stores.</summary>
		public static string ToNote(this CalendarRsvpChoices choice)
		{
			switch (choice)
			{
				case CalendarRsvpChoices.No:
					return "No";
				case CalendarRsvpChoices.Maybe:
					return "Maybe";
				default:
					return "Yes";
			}
		}

		/// <summary>Reads "yes" / "no" / "maybe" (any case) from a link; anything else is not a choice.</summary>
		public static bool TryParse(string value, out CalendarRsvpChoices choice)
		{
			choice = CalendarRsvpChoices.Yes;
			switch (value?.Trim().ToLowerInvariant())
			{
				case "yes":
					choice = CalendarRsvpChoices.Yes;
					return true;
				case "no":
					choice = CalendarRsvpChoices.No;
					return true;
				case "maybe":
					choice = CalendarRsvpChoices.Maybe;
					return true;
				default:
					return false;
			}
		}

		/// <summary>The current choice for an existing attendee row, or null when the row is not an RSVP answer.</summary>
		public static CalendarRsvpChoices? FromAttendeeType(int attendeeType)
		{
			switch (attendeeType)
			{
				case (int)CalendarItemAttendeeTypes.RSVP:
					return CalendarRsvpChoices.Yes;
				case (int)CalendarItemAttendeeTypes.NotAttending:
					return CalendarRsvpChoices.No;
				case (int)CalendarItemAttendeeTypes.Optional:
					return CalendarRsvpChoices.Maybe;
				default:
					return null;
			}
		}
	}
}
