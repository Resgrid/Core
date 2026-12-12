using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.ReleaseNotes;

public sealed record ReleaseFeed(int Schema, string Scope, string Source, bool Full, long Through, ReleaseFeedEntry[] Entries);
public sealed record ReleaseFeedEntry(long Revision, ReleaseProduct Product, string VariantKey, string Version, string Op, ReleaseNote Release);
public sealed record ReleaseFeedCheckpoint(string Source, string Scope, long Revision,
	DateTimeOffset? LastCheckedUtc = null, DateTimeOffset? LastImportedUtc = null, string LastError = null);

public interface IReleaseFeedRepository
{
	Task<ReleaseFeed> ExportAsync(string scope, string source, long? since, CancellationToken cancellationToken);
	Task<ReleaseFeedCheckpoint> GetCheckpointAsync(CancellationToken cancellationToken);
	Task ApplyAsync(ReleaseFeed feed, ReleaseFeedCheckpoint expected, CancellationToken cancellationToken);
	Task RecordSyncStatusAsync(DateTimeOffset checkedUtc, string error, CancellationToken cancellationToken);
}
