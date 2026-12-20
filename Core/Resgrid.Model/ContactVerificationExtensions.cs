namespace Resgrid.Model
{
	/// <summary>
	/// Extension methods for interpreting the nullable-bool tri-state used on
	/// <see cref="UserProfile"/> contact verification fields.
	/// </summary>
	public static class ContactVerificationExtensions
	{
		/// <summary>
		/// Converts the nullable-bool storage value to the human-readable
		/// <see cref="ContactVerificationStatus"/> enum. A null value (never verified) reads as
		/// <see cref="ContactVerificationStatus.Pending"/>, the same as an explicit false, unless
		/// <see cref="Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts"/> restores the old grandfathering.
		/// </summary>
		public static ContactVerificationStatus ToVerificationStatus(this bool? value)
		{
			if (value is null)
				return Config.VerificationConfig.AllowLegacyUnverifiedContacts ? ContactVerificationStatus.Grandfathered : ContactVerificationStatus.Pending;

			return value.Value ? ContactVerificationStatus.Verified : ContactVerificationStatus.Pending;
		}

		/// <summary>
		/// Returns <c>true</c> when the system is allowed to send to this contact method: only once its owner has verified it
		/// (<c>true</c>). Pending (<c>false</c>) and never verified (<c>null</c>) are both blocked, so an address or number a
		/// department typed into a member's profile can never be sent to until whoever owns it proves it. Null is sendable only
		/// while <see cref="Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedContacts"/> is on (an emergency rollback).
		/// </summary>
		public static bool IsContactMethodAllowedForSending(this bool? verified)
			=> verified == true || (verified == null && Config.VerificationConfig.AllowLegacyUnverifiedContacts);

		/// <summary>
		/// The phone-number form of <see cref="IsContactMethodAllowedForSending"/>, for texts and voice calls to a mobile or home
		/// number. A number never verified (<c>null</c>) is also sendable while
		/// <see cref="Resgrid.Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers"/> is on; pending (<c>false</c>) never is.
		/// Use it only for delivery to a member's own number, never to decide who an inbound text or call is from.
		/// </summary>
		public static bool IsPhoneNumberAllowedForSending(this bool? verified)
			=> verified == true || (verified == null && (Config.VerificationConfig.AllowLegacyUnverifiedContacts || Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers));

		/// <summary>The phone-number form of <see cref="ToVerificationStatus"/>: null reads as grandfathered while legacy numbers are still sent to.</summary>
		public static ContactVerificationStatus ToPhoneVerificationStatus(this bool? value)
		{
			if (value is null)
				return Config.VerificationConfig.AllowLegacyUnverifiedContacts || Config.VerificationConfig.AllowLegacyUnverifiedPhoneNumbers
					? ContactVerificationStatus.Grandfathered : ContactVerificationStatus.Pending;

			return value.Value ? ContactVerificationStatus.Verified : ContactVerificationStatus.Pending;
		}

		/// <summary>
		/// The label shown to users for a verification state. <see cref="ContactVerificationStatus.Pending"/>
		/// reads as "Unverified" rather than "Pending": from an administrator's point of view the fact
		/// that matters is that the channel is not verified and will not be sent to, not that a code
		/// happens to be outstanding.
		/// </summary>
		public static string ToDisplayText(this ContactVerificationStatus status)
		{
			switch (status)
			{
				case ContactVerificationStatus.Verified:
					return "Verified";
				case ContactVerificationStatus.Pending:
					return "Unverified";
				case ContactVerificationStatus.Grandfathered:
					return "Grandfathered";
				default:
					return "Unknown";
			}
		}
	}
}

