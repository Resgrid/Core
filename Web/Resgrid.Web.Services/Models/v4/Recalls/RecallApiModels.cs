using System;
using System.Collections.Generic;

namespace Resgrid.Web.Services.Models.v4.Recalls
{
	// Shifts SM5 emergency recall and deployment availability poll (v4; shifts plan §4.10, VS26, VS28). Moments are UTC. Every route is 404
	// while the Shifts module or the department's Shifts.Recall flag is off. Start, close and the console need Start Recall (151) or a
	// department admin (403 otherwise); every active member reads and answers their own recalls. Refusals carry a snake_case ErrorCode.

	/// <summary>One recall or poll as a list row.</summary>
	public class RecallResultData
	{
		public int RecallId { get; set; }

		/// <summary>0 emergency recall, 1 deployment availability poll.</summary>
		public int Kind { get; set; }

		/// <summary>0 open, 1 closed.</summary>
		public int Status { get; set; }

		public string Message { get; set; }

		public string ReportTo { get; set; }

		public int? GroupId { get; set; }

		public List<int> RoleIds { get; set; } = new List<int>();

		public int? NeededCount { get; set; }

		public string DeploymentId { get; set; }

		/// <summary>OutreachChannels flags the recall may use (1 push, 2 SMS, 4 voice, 8 email).</summary>
		public int Channels { get; set; }

		public bool IncludeOnDuty { get; set; }

		public int Recipients { get; set; }

		public DateTime StartedOn { get; set; }

		public string StartedByUserId { get; set; }

		public DateTime? ClosesOn { get; set; }

		public DateTime? ClosedOn { get; set; }
	}

	public class GetRecallsResult : StandardApiResponseV4Base
	{
		public List<RecallResultData> Data { get; set; } = new List<RecallResultData>();
	}

	/// <summary>The headcount of a recall: every recipient once, by answer.</summary>
	public class RecallHeadcountResultData
	{
		public int Recipients { get; set; }

		/// <summary>Coming (a poll: available).</summary>
		public int Coming { get; set; }

		public int Cant { get; set; }

		public int Pending { get; set; }

		public int NoAnswer { get; set; }

		/// <summary>Nothing could be delivered.</summary>
		public int NotReached { get; set; }

		/// <summary>Still being sent.</summary>
		public int Unsent { get; set; }

		public int? Needed { get; set; }

		/// <summary>How many more are needed (0 when met or no number was set).</summary>
		public int Short { get; set; }
	}

	public class RecallResponseResultData
	{
		public string UserId { get; set; }

		public string Name { get; set; }

		/// <summary>0 waiting, 1 coming (a poll: available), 2 can't come, 3 no answer, 4 not reached.</summary>
		public int Answer { get; set; }

		public int? EtaMinutes { get; set; }

		/// <summary>OutreachChannels flags that were delivered.</summary>
		public int ChannelsSent { get; set; }

		public DateTime? SentOn { get; set; }

		public DateTime? RespondedOn { get; set; }

		/// <summary>0 push, 1 SMS, 2 voice, 3 website, 4 Resgrid app, 5 API.</summary>
		public int? ResponseChannel { get; set; }

		/// <summary>A poll: already on the deployment's roster.</summary>
		public bool OnDeployment { get; set; }
	}

	public class RecallConsoleResultData
	{
		public RecallResultData Recall { get; set; }

		public RecallHeadcountResultData Headcount { get; set; }

		public string GroupName { get; set; }

		public List<string> RoleNames { get; set; } = new List<string>();

		public string DeploymentName { get; set; }

		public List<RecallResponseResultData> Responses { get; set; } = new List<RecallResponseResultData>();
	}

	public class GetRecallResult : StandardApiResponseV4Base
	{
		public RecallConsoleResultData Data { get; set; }
	}

	/// <summary>Start an emergency recall (StartRecall) or a deployment poll (StartDeploymentPoll).</summary>
	public class StartRecallInput
	{
		/// <summary>What recipients read (at most 250). Required for a recall; a poll left empty reads the deployment's name.</summary>
		public string Message { get; set; }

		/// <summary>Where to report (at most 200), optional.</summary>
		public string ReportTo { get; set; }

		/// <summary>Only this group and its subgroups; empty: the whole department.</summary>
		public int? GroupId { get; set; }

		/// <summary>Only members holding any of these roles (at most 50); empty: any role.</summary>
		public List<int> RoleIds { get; set; } = new List<int>();

		/// <summary>How many are needed (1–10000), optional.</summary>
		public int? NeededCount { get; set; }

		/// <summary>OutreachChannels flags requested (push is always included); the delivery policy may narrow them.</summary>
		public int Channels { get; set; } = 1;

		/// <summary>Also ask members on duty now.</summary>
		public bool IncludeOnDuty { get; set; }

		/// <summary>Answers close after this many minutes (1–10080); empty: open until closed.</summary>
		public int? ClosesInMinutes { get; set; }

		/// <summary>The call the recall is for, optional.</summary>
		public int? CallId { get; set; }

		/// <summary>StartDeploymentPoll only: the active deployment.</summary>
		public string DeploymentId { get; set; }
	}

	public class CloseRecallInput
	{
		public int RecallId { get; set; }

		/// <summary>Send a stand-down push to the members who said they were coming.</summary>
		public bool StandDown { get; set; }
	}

	public class RecallActionResultData
	{
		public bool Success { get; set; }

		/// <summary>Empty on success, else a snake_case refusal code (not_allowed, invalid_message, no_recipients ...).</summary>
		public string ErrorCode { get; set; }

		public int? RecallId { get; set; }

		public int Recipients { get; set; }

		/// <summary>Sent while the request ran; the rest go out within a minute.</summary>
		public int Sent { get; set; }
	}

	public class RecallActionResult : StandardApiResponseV4Base
	{
		public RecallActionResultData Data { get; set; }
	}

	/// <summary>One of the caller's own open recalls with their answer.</summary>
	public class MyRecallResultData
	{
		public RecallResultData Recall { get; set; }

		public int Answer { get; set; }

		public int? EtaMinutes { get; set; }

		public DateTime? RespondedOn { get; set; }

		/// <summary>The answer token (the "RC:{token}" push code carries it).</summary>
		public string Token { get; set; }
	}

	public class GetMyRecallsResult : StandardApiResponseV4Base
	{
		public List<MyRecallResultData> Data { get; set; } = new List<MyRecallResultData>();
	}

	/// <summary>Answer one's own recall by its token (from the "RC:{token}" push code) or its id. Changeable while the recall is open.</summary>
	public class RecallRespondInput
	{
		public string Token { get; set; }

		public int? RecallId { get; set; }

		/// <summary>Coming (a poll: available); false: can't come.</summary>
		public bool Coming { get; set; }

		/// <summary>Minutes until arrival (0–720), Coming only.</summary>
		public int? EtaMinutes { get; set; }
	}

	public class RecallRespondResultData
	{
		public bool Recorded { get; set; }

		/// <summary>Empty when recorded, else recall_closed, not_found or invalid_eta.</summary>
		public string ErrorCode { get; set; }

		public int? RecallId { get; set; }

		public int Kind { get; set; }

		public string ReportTo { get; set; }
	}

	public class RecallRespondResult : StandardApiResponseV4Base
	{
		public RecallRespondResultData Data { get; set; }
	}
}
