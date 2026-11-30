namespace Resgrid.Model
{
	/// <summary>Fixed <see cref="WorkflowRun.ErrorMessage"/> values the platform itself writes (not a step's own error).</summary>
	public static class WorkflowRunErrors
	{
		/// <summary>
		/// An in-process (envelope-free) event's run whose enqueue returned false or threw, closed as Failed while still Pending. The send
		/// outcome is not known (a publish can fail after the broker took the message), so a worker that receives the message may still
		/// claim the run on its first attempt; the run then no longer carries this error.
		/// </summary>
		public const string Unqueued = "The workflow queue did not accept this run; the event was not processed.";
	}
}
