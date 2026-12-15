using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.ReleaseNotes;

public sealed record ReleaseBuildArtifact(string Name, string Variant, string Platform, string Architecture, string Version,
	string Registry, string Digest);
public sealed record ReleaseBuildChange(string Key, string Text, string[] Variants, string[] Platforms, bool Shared, string Reverts);
public sealed record ReleaseBuildSubmission
{
	public int Schema { get; init; }
	public string Provider { get; init; }
	public string Project { get; init; }
	public string Pipeline { get; init; }
	public string Run { get; init; }
	public int Attempt { get; init; }
	public string Job { get; init; }
	public string Status { get; init; }
	public string Product { get; init; }
	public string Build { get; init; }
	public string Ref { get; init; }
	public string Commit { get; init; }
	public string BaseCommit { get; init; }
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool ChangesTruncated { get; init; }
	public DateTimeOffset CompletedUtc { get; init; }
	public string Notes { get; init; }
	public string RunUrl { get; init; }
	public Guid? Supersedes { get; init; }
	public ReleaseBuildArtifact[] Artifacts { get; init; } = [];
	public ReleaseBuildChange[] Changes { get; init; } = [];
}

public sealed record ReleaseBuildReceipt(Guid BuildId, bool Duplicate);
public sealed record ReleaseBuildRecord(Guid Id, string Producer, string Hash, DateTimeOffset ReceivedOn, ReleaseBuildSubmission Source);

public interface IReleaseBuildRepository
{
	Task<ReleaseBuildReceipt> SubmitAsync(string producer, ReleaseBuildSubmission input, CancellationToken cancellationToken);
	Task<ReleaseBuildRecord[]> ListAsync(string product, int take, CancellationToken cancellationToken);
	Task<ReleaseBuildRecord[]> FindCommitAsync(string product, string project, string commit, CancellationToken cancellationToken);
	Task<ReleaseBuildRecord> GetAsync(Guid id, CancellationToken cancellationToken);
	Task<int> PruneUnlinkedFailedAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken);
}
