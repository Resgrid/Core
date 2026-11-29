using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands
{
	/// <summary>Worker 101: Industrial ERT fire protection (impairment thresholds, missed fire-watch rounds and their escalation).</summary>
	public class FireProtectionCommand : IQuidjiboCommand
	{
		public int Id { get; }
		public Guid? CorrelationId { get; set; }
		public Dictionary<string, string> Metadata { get; set; }

		public FireProtectionCommand(int id)
		{
			Id = id;
		}
	}
}
