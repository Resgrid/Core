using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public sealed record ReporterSitePoint(string Label, decimal Latitude, decimal Longitude);
public sealed record ReporterSiteEntry(string Code, string Label, DateTimeOffset? StartsOnUtc, DateTimeOffset? EndsOnUtc,
	ReporterSitePoint Incident, ReporterSitePoint Entrance, ReporterSitePoint MeetingPoint)
{
	public string LocationId { get; init; }
	public string[] Aliases { get; init; }
	public ReporterSiteAccessWindow AccessChange { get; init; }
}

public sealed record ReporterSiteAccessWindow(DateTimeOffset StartsOnUtc, DateTimeOffset EndsOnUtc,
	bool EntranceClosed, ReporterSitePoint AlternateEntrance, string EscortContact, string Instructions);

public sealed record ReporterSiteMatch(int DirectoryRevision, ReporterSiteEntry Site);
public sealed record ReporterSiteDirectory(int Revision, ReporterSiteEntry[] Sites);

public interface IReporterSiteDirectoryService
{
	Task<ReporterSiteDirectory> ReadAsync(HostedDispatchLanguageApprovalActor actor, CancellationToken token);
	Task<bool> SaveAsync(HostedDispatchLanguageApprovalActor actor, int expectedRevision, ReporterSiteEntry[] sites, CancellationToken token);
	Task<ReporterSiteMatch> ResolveAsync(int departmentId, string code, CancellationToken token);
}
