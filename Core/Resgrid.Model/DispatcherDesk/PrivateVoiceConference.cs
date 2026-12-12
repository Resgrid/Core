using System;

namespace Resgrid.Model;

public sealed record PrivateVoiceConference(string Token, string OwnerLeg, string ConferenceSid = null, bool CallerJoined = false,
	bool OwnerJoined = false, string InviteToken = null, string ReplacementLeg = null, bool ReplacementJoined = false,
	string PreviousLeg = null, bool Ended = false, DateTime? StartedOn = null, string CancelledReplacementLeg = null,
	bool ReporterRedirectPending = false, bool OwnerReleasePending = false, bool ReporterFallbackStarted = false);

public sealed record PrivateVoiceHandoffStatus(bool Available, bool Invited, bool CanConfirm)
{
	public string RecordingStatus { get; init; }
}
