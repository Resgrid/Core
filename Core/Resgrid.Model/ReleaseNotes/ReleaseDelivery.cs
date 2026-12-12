using System;

namespace Resgrid.Model.ReleaseNotes;

public sealed record ReleaseDelivery(string ChangeKey, Guid BuildId, string Variant, string Platform, string Track,
	bool RolledBack = false, string ReversalReason = null);
public sealed record OutstandingReleaseChange(string Key, Guid SourceBuildId, string Text, string Platform, string Track);
public sealed record ReleaseCarryForwardResult(System.Collections.Generic.IReadOnlyList<OutstandingReleaseChange> Changes, string UnresolvedCommit);
