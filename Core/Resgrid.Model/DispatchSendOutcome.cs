namespace Resgrid.Model
{
	/// <summary>What became of one recipient's page for a call on one channel.</summary>
	public enum DispatchSendOutcome
	{
		/// <summary>The recipient is not paged at all: disabled, removed, held back or suppressed by staffing.</summary>
		NotEligible,

		/// <summary>The recipient is paged, but not on this channel: turned off, not verified, or refused by the provider for good.</summary>
		NothingToSend,

		/// <summary>Handed to the provider. Not a delivery receipt.</summary>
		Sent,

		/// <summary>The provider could not be reached or did not answer; worth another try.</summary>
		Failed
	}
}
