namespace Resgrid.Model
{
	/// <summary>Whether a department's plan includes text messages and phone calls.</summary>
	public enum TextAndVoiceAccess
	{
		/// <summary>The Billing API did not answer. Texts and calls still go out: a page is never held back by a billing outage.</summary>
		Unknown = 0,

		Included = 1,

		/// <summary>Billing answered: the free plan, or no plan at all.</summary>
		NotIncluded = 2
	}
}
