using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands
{
	/// <summary>Worker 106: Shifts SM5 callbacks and recall, every minute. Waves, offer timeouts, campaign ends, vacancy expiry, unfilled alerts, automatic vacancies, the weekly offer log verify, recall closes and deployment holds.</summary>
	public class ShiftCallbacksCommand : IQuidjiboCommand
	{
		public int Id { get; }
		public Guid? CorrelationId { get; set; }
		public Dictionary<string, string> Metadata { get; set; }

		public ShiftCallbacksCommand(int id)
		{
			Id = id;
		}
	}
}
