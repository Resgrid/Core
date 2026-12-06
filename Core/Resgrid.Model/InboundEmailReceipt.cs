using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	/// <summary>
	/// One inbound email delivery the API has accepted (registry M0271). Postmark deliveries to <c>api/Email/Receive</c> are keyed
	/// by Postmark's message id; v4 SaveCall / SaveCallFile requests carrying an <c>Idempotency-Key</c> (the SMTP relay sends the
	/// email's Message-Id) by "{kind}:{departmentId}:{key}". Both senders retry: Postmark every non-200 answer for about 10.5 hours
	/// (only a 403 stops it) and after waiting 2 minutes, the relay whenever the sending mail server redelivers. So the same email
	/// can arrive again after it was handled, or while it is still being handled. The receipt makes a redelivery acknowledge, wait,
	/// or finish the call or message an earlier attempt saved, instead of creating a second call and paging twice. A system
	/// record: no department column and no foreign key; rows are purged after <c>InboundEmailReceiptsService.Retention</c>.
	/// </summary>
	public class InboundEmailReceipt : IEntity
	{
		public const int ProviderMessageIdMaxLength = 128;

		[Key]
		[Required]
		[MaxLength(128)]
		public string InboundEmailReceiptId { get; set; }

		/// <summary>The provider's id for the email (Postmark <c>MessageID</c>), unique.</summary>
		[Required]
		[MaxLength(ProviderMessageIdMaxLength)]
		public string ProviderMessageId { get; set; }

		/// <summary>An <see cref="InboundEmailKinds"/> value.</summary>
		public int Kind { get; set; }

		/// <summary>An <see cref="InboundEmailReceiptStates"/> value.</summary>
		public int State { get; set; }

		/// <summary>The call (dispatch kinds) or message (group message) the email produced, once it is saved.</summary>
		public int? EntityId { get; set; }

		/// <summary><see cref="InboundEmailPendingSteps"/> still owed to <see cref="EntityId"/> while the receipt is Saved.</summary>
		public int PendingSteps { get; set; }

		/// <summary>How many times the provider delivered this email, the first included.</summary>
		public int Deliveries { get; set; }

		public DateTime ReceivedOn { get; set; }

		/// <summary>When the attempt working on the email took (or last renewed) its claim; null once no attempt holds it.</summary>
		public DateTime? ClaimedOn { get; set; }

		public DateTime? SavedOn { get; set; }

		public DateTime? CompletedOn { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get => InboundEmailReceiptId;
			set => InboundEmailReceiptId = (string)value;
		}

		[NotMapped]
		public string TableName => "InboundEmailReceipts";

		[NotMapped]
		public string IdName => "InboundEmailReceiptId";

		[NotMapped]
		public int IdType => 1;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties =>
			new[] { "IdValue", "IdType", "TableName", "IdName" };
	}

	/// <summary>
	/// What a receipt guards. 1 to 4 are Postmark deliveries to <c>api/Email/Receive</c>, by where the email was addressed; 5 and
	/// 6 are v4 requests carrying an <c>Idempotency-Key</c> (the SMTP relay sends the email's Message-Id), keyed per department;
	/// 7 to 9 are v4 status writes replayed from an app's offline outbox with the same <c>EventId</c>
	/// (<c>StatusWriteReplayKeys</c>), keyed per department; 10 is a v4 call note sent with an idempotency key (header or body
	/// <c>IdempotencyKey</c>), keyed per department; 11 is a v4 archived call (SaveArchivedCall) sent with an idempotency key, kept
	/// apart from 5 so a key reused across the two never answers one with the other's call. Persisted: never renumber.
	/// </summary>
	public enum InboundEmailKinds
	{
		Dispatch = 1,
		DistributionList = 2,
		GroupDispatch = 3,
		GroupMessage = 4,
		ApiCall = 5,
		ApiCallFile = 6,
		ApiUnitStatus = 7,
		ApiPersonStatus = 8,
		ApiPersonStaffing = 9,
		ApiCallNote = 10,
		ApiArchivedCall = 11
	}

	public enum InboundEmailReceiptStates
	{
		/// <summary>An attempt claimed the email and has not saved anything yet.</summary>
		Processing = 0,

		/// <summary>The call or message is saved (<see cref="InboundEmailReceipt.EntityId"/>); its pending steps are not done.</summary>
		Saved = 1,

		/// <summary>Fully handled: a redelivery only acknowledges.</summary>
		Completed = 2
	}

	/// <summary>
	/// Work owed to a saved call or message, finished by a redelivery when the attempt that saved it failed. v4 SaveCall clears
	/// each step as it completes, so a retry only repeats the steps that never happened (no second Call Added event or page).
	/// v4 SaveUnitStatus owes <see cref="UnitStateRoles"/> (the riding roles and their linked personnel statuses) to its saved
	/// unit state.
	/// </summary>
	[Flags]
	public enum InboundEmailPendingSteps
	{
		None = 0,
		CallBroadcast = 1,
		AiEnrichment = 2,
		MessageSend = 4,
		RunCardActivation = 8,
		WeatherAlerts = 16,
		CallAddedEvent = 32,
		DispatchStatuses = 64,
		CustomFieldValues = 128,
		UnitStateRoles = 256,
		/// <summary>The riders' own "on unit" statuses (department setting: personnel on a unit take its status).</summary>
		UnitLinkedStatuses = 512,
		/// <summary>
		/// The saved row's protected-data step: the save failed after its insert, so the row may still be plaintext and a resumed
		/// request protects it before answering.
		/// </summary>
		ProtectedWrite = 1024,
		/// <summary>
		/// What a status save does after its row is protected and that the failed save never reached: the staffing event, or a unit
		/// state's call close-out, outstanding-requirement fill and navigation end. Run once by the resumed request.
		/// </summary>
		StatusFollowUp = 2048,
		/// <summary>
		/// The call's dispatch record rows: the call row committed and a dispatch row after it did not (the repository writes the call's
		/// child rows after the call). A resumed request adds the ones its dispatch list names that the call is still missing.
		/// </summary>
		DispatchRecords = 4096
	}
}
