using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands
{
	/// <summary>Worker 105: Shifts SM4 look-ahead coverage analyzer, hourly. Stores shortfall alerts, sends the scheduler digest and raises the coverage events.</summary>
	public class ShiftCoverageCommand : IQuidjiboCommand
	{
		public int Id { get; }
		public Guid? CorrelationId { get; set; }
		public Dictionary<string, string> Metadata { get; set; }

		public ShiftCoverageCommand(int id)
		{
			Id = id;
		}
	}
}
