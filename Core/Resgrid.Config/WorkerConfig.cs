namespace Resgrid.Config
{
	public static class WorkerConfig
	{
		/// <summary>
		/// The underlying database engine for the worker database (Does not support Mongo)
		/// </summary>
		public static DatabaseTypes DatabaseType = DatabaseTypes.SqlServer;

		/// <summary>Controls new and queued call renumbering operations. Ordinary dispatch and committed cache refresh continue.</summary>
		public static bool CallRenumberingEnabled = true;
		public static bool CallNumberReassignmentEnabled = false;

		public static string WorkerDbConnectionString = "Server=rgdevserver;Database=ResgridWorkers;User Id=resgrid_workers;Password=resgrid123;MultipleActiveResultSets=True;";
		public static string PayloadKey = "XsBYpdbdHkhuGsU3tvTMawyV6d3M2F8EQ8wQ2jVLBREECQmwngACk2hm4Ykb7eW7Qsm6za8RdJBY5Z3xvN6erYry47nJ5XmL";

		/// <summary>
		/// How late, in minutes, the staffing and status schedulers still run a scheduled staffing change, staffing reset or status reset
		/// whose time passed without a run (a missed tick, a worker restart, a department-lock deferral or a failed attempt). Only the
		/// department's current local day is ever caught up, and a task still runs at most once per local day. 0 turns catch-up off.
		/// </summary>
		public static int ScheduledTaskCatchUpMinutes = 120;
	}
}
