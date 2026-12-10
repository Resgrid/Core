using System;

namespace Resgrid.Model;

public sealed record PrivateVoiceConference(string Token, string OwnerLeg, string ConferenceSid = null, bool CallerJoined = false,
	bool OwnerJoined = false, string InviteToken = null, string ReplacementLeg = null, bool ReplacementJoined = false,
	string PreviousLeg = null, bool Ended = false, DateTime? StartedOn = null);

public sealed record PrivateVoiceHandoffStatus(bool Available, bool Invited, bool CanConfirm);
