namespace Resgrid.Model
{
	/// <summary>Preference/contact gates used by the ordinary notification sender, before provider/device checks.</summary>
	public sealed record NotificationChannelSelection(bool Sms, bool Email, bool Push)
	{
		/// <summary>
		/// A member with no profile has no verified contact method, so only push (sent to the member's own signed-in devices)
		/// stays on: SMS and email go only to an address or number its owner has verified.
		/// </summary>
		public static NotificationChannelSelection From(UserProfile profile) => profile == null
			? new(false, false, true)
			: From(profile.SendNotificationSms, profile.MobileNumberVerified, profile.SendNotificationEmail,
				profile.EmailVerified, profile.SendNotificationPush);
		public static NotificationChannelSelection From(bool sms, bool? mobileVerified, bool email, bool? emailVerified, bool push) =>
			new(sms && mobileVerified.IsPhoneNumberAllowedForSending(), email && emailVerified.IsContactMethodAllowedForSending(), push);
	}
}
