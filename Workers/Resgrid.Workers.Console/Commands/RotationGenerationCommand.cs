using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands
{
	/// <summary>Worker 104: rotation generation (Shifts SM3), daily. Extends rotation shifts to their horizon and writes relief (Kelly) days.</summary>
	public class RotationGenerationCommand : IQuidjiboCommand
	{
		public int Id { get; }
		public Guid? CorrelationId { get; set; }
		public Dictionary<string, string> Metadata { get; set; }

		public RotationGenerationCommand(int id)
		{
			Id = id;
		}
	}
}
