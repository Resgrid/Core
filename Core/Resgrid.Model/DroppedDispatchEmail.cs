using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	/// <summary>
	/// An inbound email that reached a department's dispatch address (or one of its groups' dispatch addresses) and did not become
	/// a call, because the department's email format found no call in it (DroppedDispatchEmails, M0503). The provider was answered
	/// 403 as before; this row only lets the department see that the email arrived, on Department → Call Settings → Updates from
	/// your CAD, and test it against its format. Support finds a dropped email by department and provider message id here, which
	/// the receipts (M0271, deliberately department-less) cannot give.
	/// <para>
	/// Who sent it, when, the subject and the format are what is needed to run the import, so they are kept as they are. The body
	/// can carry caller identity or a patient narrative: it is kept, shortened, only for a department that never enrolled in
	/// Advanced Data Protection, and withheld (<see cref="DroppedDispatchEmailBodyStates.Withheld"/>) for every other one. No foreign
	/// keys: UnlinkedDepartmentCleanup removes the rows with the department, and the CleanOIDC worker after
	/// <c>DroppedDispatchEmailsService.Retention</c>.
	/// </para>
	/// </summary>
	public class DroppedDispatchEmail : IEntity
	{
		public const int SenderMaxLength = 256;
		public const int SubjectMaxLength = 500;
		public const int BodyMaxLength = 4000;
		public const int ProviderMessageIdMaxLength = 128;

		[Key]
		[Required]
		[MaxLength(36)]
		public string DroppedDispatchEmailId { get; set; }

		public int DepartmentId { get; set; }

		/// <summary>The group whose dispatch address the email reached; null for the department's own dispatch address.</summary>
		public int? DepartmentGroupId { get; set; }

		/// <summary>A <see cref="CallEmailUpdateSources"/> value: <see cref="CallEmailUpdateSources.DispatchAddress"/> or <see cref="CallEmailUpdateSources.GroupDispatchAddress"/>.</summary>
		public int Source { get; set; }

		/// <summary>When Resgrid received it (UTC).</summary>
		public DateTime ReceivedOn { get; set; }

		/// <summary>The sender's address, as the provider gave it.</summary>
		[MaxLength(SenderMaxLength)]
		public string Sender { get; set; }

		[MaxLength(SubjectMaxLength)]
		public string Subject { get; set; }

		/// <summary>The plain-text body (else the HTML one), shortened to <see cref="BodyMaxLength"/>; null unless <see cref="BodyState"/> keeps it.</summary>
		[MaxLength(BodyMaxLength)]
		public string Body { get; set; }

		/// <summary>A <see cref="DroppedDispatchEmailBodyStates"/> value.</summary>
		public int BodyState { get; set; }

		/// <summary>The department's email format (<see cref="CallEmailTypes"/>) that read the email.</summary>
		public int FormatType { get; set; }

		/// <summary>A <see cref="DroppedDispatchEmailReasons"/> value.</summary>
		public int Reason { get; set; }

		/// <summary>The provider's id for the email (Postmark <c>MessageID</c>).</summary>
		[MaxLength(ProviderMessageIdMaxLength)]
		public string ProviderMessageId { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get => DroppedDispatchEmailId;
			set => DroppedDispatchEmailId = (string)value;
		}

		[NotMapped]
		public string TableName => "DroppedDispatchEmails";

		[NotMapped]
		public string IdName => "DroppedDispatchEmailId";

		[NotMapped]
		public int IdType => 1;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>Why a dispatch email did not become a call. Persisted: never renumber.</summary>
	public enum DroppedDispatchEmailReasons
	{
		/// <summary>The department's email format found no call in the email (and it was not a close the CAD update settings read).</summary>
		FormatFoundNoCall = 1
	}

	/// <summary>What <see cref="DroppedDispatchEmail.Body"/> holds. Persisted: never renumber.</summary>
	public enum DroppedDispatchEmailBodyStates
	{
		/// <summary>The email had no body.</summary>
		Empty = 0,

		/// <summary>The whole body.</summary>
		Kept = 1,

		/// <summary>The first <see cref="DroppedDispatchEmail.BodyMaxLength"/> characters.</summary>
		Shortened = 2,

		/// <summary>Not kept: the department is (or was) enrolled in Advanced Data Protection, or its state could not be read.</summary>
		Withheld = 3
	}
}
