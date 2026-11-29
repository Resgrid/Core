using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands
{
	/// <summary>Worker 102: Industrial ERT asset lifecycle (service due events).</summary>
	public class AssetLifecycleCommand : IQuidjiboCommand
	{
		public int Id { get; }
		public Guid? CorrelationId { get; set; }
		public Dictionary<string, string> Metadata { get; set; }

		public AssetLifecycleCommand(int id)
		{
			Id = id;
		}
	}
}
