using System;
using System.Collections.Generic;
using Quidjibo.Commands;

namespace Resgrid.Workers.Console.Commands;

public sealed class ReleaseNotesSyncCommand(int id) : IQuidjiboCommand
{
	public int Id { get; } = id;
	public Guid? CorrelationId { get; set; }
	public Dictionary<string, string> Metadata { get; set; }
}
