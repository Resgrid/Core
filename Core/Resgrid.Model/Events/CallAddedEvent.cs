namespace Resgrid.Model.Events
{
	public class CallAddedEvent
	{
		public int DepartmentId { get; set; }
		public Call Call { get; set; }

		/// <summary>
		/// The call was entered after the fact (v4 SaveArchivedCall), not received now. Set on the event so a consumer that acts only on
		/// new calls can tell, whatever state the call is in by the time the event goes out (a retry may finish a call someone reopened).
		/// </summary>
		public bool IsArchived { get; set; }
	}
}