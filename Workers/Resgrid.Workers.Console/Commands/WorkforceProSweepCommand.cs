using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands
{
	/// <summary>Worker 103: the Workforce Pro sweep (task reminders and escalation, add-on state announcements), every 5 minutes.</summary>
	public class WorkforceProSweepCommand : IQuidjiboCommand
	{
		public int Id { get; }
		public Guid? CorrelationId { get; set; }
		public Dictionary<string, string> Metadata { get; set; }

		public WorkforceProSweepCommand(int id)
		{
			Id = id;
		}
	}
}
