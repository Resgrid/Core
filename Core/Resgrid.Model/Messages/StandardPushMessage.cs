namespace Resgrid.Model.Messages
{
	public class StandardPushMessage
	{
		public int MessageId { get; set; }
		public string Title { get; set; }
		public string SubTitle { get; set; }
		public string Id { get; set; }
		public string DepartmentCode { get; set; }
		public int? DepartmentId { get; set; }

		/// <summary>
		/// A dispatcher notice: a notification also goes to the recipient's Dispatch app ({code}_Dispatch_User_{userId}) when
		/// they run it. For notices whose event code is shared with responder notices (Enhanced AI destination advice uses
		/// "NC:", like call-closed notices); recurring-call alerts ("RCA:") and case reviews ("PQ:") are known by their code.
		/// </summary>
		public bool ToDispatchApp { get; set; }

		/// <summary>
		/// A critical notification (Shifts SM5 emergency recall): it goes out when either the call or the notification push opt-in is on, on
		/// the critical call channel with the emergency sound, like a dispatch.
		/// </summary>
		public bool Critical { get; set; }
	}
}
