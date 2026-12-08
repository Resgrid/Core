using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands
{
	/// <summary>Worker 107: Shifts SM1 shift notices, every 5 minutes. Held (quiet hours) and digest notices, retention, the lead reminder and F1 ShiftDayStarting.</summary>
	public class ShiftNotificationsCommand : IQuidjiboCommand
	{
		public int Id { get; }
		public Guid? CorrelationId { get; set; }
		public Dictionary<string, string> Metadata { get; set; }

		public ShiftNotificationsCommand(int id)
		{
			Id = id;
		}
	}
}
