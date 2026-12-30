using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands
{
	/// <summary>Worker 110: department announcement pushes, every minute.</summary>
	public class DepartmentAnnouncementsCommand : IQuidjiboCommand
	{
		public int Id { get; }
		public Guid? CorrelationId { get; set; }
		public Dictionary<string, string> Metadata { get; set; }

		public DepartmentAnnouncementsCommand(int id)
		{
			Id = id;
		}
	}
}
