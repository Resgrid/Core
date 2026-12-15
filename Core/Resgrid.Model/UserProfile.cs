using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Resgrid.Model.Identity;
using ProtoBuf;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	[ProtoContract]
	[Table("UserProfiles")]
	public class UserProfile: IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		[ProtoMember(1)]
		public int UserProfileId { get; set; }

		[Required]
		[ProtoMember(2)]
		public string UserId { get; set; }

		[ForeignKey("UserId")]
		[ProtoMember(27)]
		public virtual IdentityUser User { get; set; }

		[ProtoMember(3)]
		public string FirstName { get; set; }

		[ProtoMember(4)]
		public string LastName { get; set; }

		[ProtoMember(5)]
		public string TimeZone { get; set; }

		[ProtoMember(6)]
		public string MobileNumber { get; set; }

		[ProtoMember(7)]
		public int MobileCarrier { get; set; }

		[ProtoMember(8)]
		public string HomeNumber { get; set; }

		/// <summary>
		/// Legacy migration source for the department-scoped home address. Current application
		/// writes exclude this property through IgnoredProperties while Dapper reads still hydrate it.
		/// </summary>
		[ProtoMember(9)]
		public int? HomeAddressId { get; set; }

		/// <summary>
		/// Legacy migration source for the department-scoped mailing address. Current application
		/// writes exclude this property through IgnoredProperties while Dapper reads still hydrate it.
		/// </summary>
		[ProtoMember(10)]
		public int? MailingAddressId { get; set; }

		[ProtoMember(11)]
		public bool SendEmail { get; set; }

		[ProtoMember(12)]
		public bool SendPush { get; set; }

		[ProtoMember(13)]
		public bool SendSms { get; set; }

		[ProtoMember(14)]
		public bool SendMessageEmail { get; set; }

		[ProtoMember(15)]
		public bool SendMessagePush { get; set; }

		[ProtoMember(16)]
		public bool SendMessageSms { get; set; }

		[ProtoMember(19)]
		public bool SendNotificationEmail { get; set; }

		[ProtoMember(20)]
		public bool SendNotificationPush { get; set; }

		[ProtoMember(21)]
		public bool SendNotificationSms { get; set; }

		//[ProtoMember(17)]
		[ProtoMember(60)]
		public bool DoNotRecieveNewsletters { get; set; }

		/// <summary>
		/// LEGACY MIGRATION SOURCE. A profile is global to a person across every department they
		/// belong to, so new values live on DepartmentMemberSensitiveData per department and are
		/// cataloged there. Until the later contract migration removes the column, Dapper SELECT *
		/// queries deliberately still hydrate this property for MemberProfileRelocationService.
		/// Generic inserts/updates ignore it, so current application paths cannot add or change
		/// legacy values while the relocation is active. JsonIgnore also keeps the temporary
		/// plaintext source out of profile JSON and audit payloads.
		/// </summary>
		[NotMapped]
		[JsonIgnore]
		[ProtoMember(18)]
		public string IdentificationNumber { get; set; }

		[ProtoMember(22)]
		public bool VoiceForCall { get; set; }

		[ProtoMember(23)]
		public bool VoiceCallMobile { get; set; }

		[ProtoMember(24)]
		public bool VoiceCallHome { get; set; }

		[ProtoMember(25)]
		public byte[] Image { get; set; }

		[ProtoMember(26)]
		public DateTime? LastUpdated { get; set; }

		[ProtoMember(28)]
		public bool CustomPushSounds { get; set; }

		[NotMapped]
		[ProtoMember(29)]
		public string MembershipEmail { get; set; }

		[ProtoMember(30)]
		public DateTime? StartDate { get; set; }

		[ProtoMember(31)]
		public DateTime? EndDate { get; set; }

		[ProtoMember(32)]
		public string Language { get; set; }

		// ── Contact Verification ──────────────────────────────────────────────────────

		/// <summary>
		/// NULL = grandfathered/pre-existing (allowed to send), true = verified, false = pending verification.
		/// </summary>
		[ProtoMember(33)]
		public bool? EmailVerified { get; set; }

		/// <summary>
		/// NULL = grandfathered/pre-existing (allowed to send), true = verified, false = pending verification.
		/// </summary>
		[ProtoMember(34)]
		public bool? MobileNumberVerified { get; set; }

		/// <summary>
		/// NULL = grandfathered/pre-existing (allowed to send), true = verified, false = pending verification.
		/// </summary>
		[ProtoMember(35)]
		public bool? HomeNumberVerified { get; set; }

		[ProtoMember(36)]
		public string EmailVerificationCode { get; set; }

		[ProtoMember(37)]
		public string MobileVerificationCode { get; set; }

		[ProtoMember(38)]
		public string HomeVerificationCode { get; set; }

		[ProtoMember(39)]
		public DateTime? EmailVerificationCodeExpiry { get; set; }

		[ProtoMember(40)]
		public DateTime? MobileVerificationCodeExpiry { get; set; }

		[ProtoMember(41)]
		public DateTime? HomeVerificationCodeExpiry { get; set; }

		[ProtoMember(42)]
		public int EmailVerificationAttempts { get; set; }

		[ProtoMember(43)]
		public int MobileVerificationAttempts { get; set; }

		[ProtoMember(44)]
		public int HomeVerificationAttempts { get; set; }

		[ProtoMember(45)]
		public DateTime? EmailVerificationAttemptsResetDate { get; set; }

		[ProtoMember(46)]
		public DateTime? MobileVerificationAttemptsResetDate { get; set; }

		[ProtoMember(47)]
		public DateTime? HomeVerificationAttemptsResetDate { get; set; }

		/// <summary>
		/// The user-specific GUID used to validate encrypted external calendar subscription URLs.
		/// When null the user has not activated calendar sync. Regenerating this value invalidates
		/// all previously issued subscription URLs.
		/// </summary>
		[ProtoMember(48)]
		public string CalendarSyncToken { get; set; }

		[ProtoMember(49)]
		public bool MobileVerificationVoiceCodeConsumed { get; set; }

		[ProtoMember(50)]
		public bool HomeVerificationVoiceCodeConsumed { get; set; }

		/// <summary>
		/// AES-encrypted (via IEncryptionService) 4-digit security PIN used as a step-up check for
		/// dangerous/department-wide chatbot and SMS actions. Null = no PIN set yet.
		/// </summary>
		[ProtoMember(51)]
		public string SecurityPin { get; set; }

		/// <summary>
		/// The user opted in to requiring their security PIN for dangerous chatbot/SMS actions.
		/// The department-level ForceChatbotSecurityPin setting overrides this to on for everyone.
		/// </summary>
		[ProtoMember(52)]
		public bool SecurityPinEnabled { get; set; }

		// ProtoMember 53 is retired: it was EnableModernApplicationSounds, the per-user opt-in to modern
		// notification sounds, which are now on for everyone. Do not reuse 53; cached profiles may still
		// carry it. The UserProfiles column (M0100) is left in place and is no longer read or written.

		// ── Verification send-window tracking (separate from the daily confirm-attempt counters) ──

		[ProtoMember(54)]
		public int EmailVerificationSendCount { get; set; }

		[ProtoMember(55)]
		public int MobileVerificationSendCount { get; set; }

		[ProtoMember(56)]
		public int HomeVerificationSendCount { get; set; }

		[ProtoMember(57)]
		public DateTime? EmailVerificationSendWindowStart { get; set; }

		[ProtoMember(58)]
		public DateTime? MobileVerificationSendWindowStart { get; set; }

		[ProtoMember(59)]
		public DateTime? HomeVerificationSendWindowStart { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return UserProfileId; }
			set { UserProfileId = (int)value; }
		}

		[NotMapped]
		public string TableName => "UserProfiles";

		[NotMapped]
		public string IdName => "UserProfileId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "User", "MembershipEmail", "IdentificationNumber", "HomeAddressId", "MailingAddressId" };

		[NotMapped]
		public FullNameFormat FullName
		{
			get { return new FullNameFormat(FirstName, LastName); }
		}

		public string GetPhoneNumber()
		{
			if (!String.IsNullOrEmpty(MobileNumber))
				return MobileNumber.Trim().Replace("(", "").Replace(")", "").Replace("-", "").Replace(" ", "").Replace("+", "").Replace(".", "");
			return string.Empty;
		}

		public string GetHomePhoneNumber()
		{
			if (!String.IsNullOrEmpty(HomeNumber))
				return HomeNumber.Trim().Replace("(", "").Replace(")", "").Replace("-", "").Replace(" ", "").Replace("+", "").Replace(".", "");
			return string.Empty;
		}
	}

	public class FullNameFormat
	{
		private string _lastName;
		private string _firstName;

		public FullNameFormat(string firstName, string lastName)
		{
			_firstName = firstName ?? string.Empty;
			_lastName = lastName ?? string.Empty;
		}
		public string AsFirstNameLastName
		{
			get
			{
				return string.Format("{0} {1}", _firstName, _lastName);
			}
		}
	}
}
