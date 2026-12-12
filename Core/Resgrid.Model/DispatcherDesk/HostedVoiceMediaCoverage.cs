using System;
using System.Text.Json.Serialization;

namespace Resgrid.Model;

[JsonConverter(typeof(JsonStringEnumConverter<HostedVoiceMediaKind>))]
public enum HostedVoiceMediaKind { Guided = 1, Captions = 2 }

[JsonConverter(typeof(JsonStringEnumConverter<HostedVoiceMediaEnd>))]
public enum HostedVoiceMediaEnd
{
	Completed = 1, CarrierStopped, CallerBypass, AuthorizationEnded, CapacityLimit, ConnectionLost,
	DiscontinuousAudio, InvalidFrame, AudioLimit, DeadlineExceeded, ProviderFailed, EvidenceWriteFailed, LeaseExpired, AudioBacklog
}

public sealed record HostedVoiceMediaStart(int DepartmentId, string RunId, string InteractionKey, HostedVoiceMediaKind Kind,
	string SessionId, int? QuestionIndex, int? QuestionAttempt, string AuthorizationSubject, int AuthorizationRevision, int ApprovalRevision);

public sealed record HostedVoiceMediaProgress(int ReceivedBytes, int StoredBytes, int LastChunk, int? ObservedChunk = null);

/// <summary>Content-free coverage observed for a validated stream. Counters describe evidence confirmed at the last checkpoint.</summary>
public sealed class HostedVoiceMediaCoverage
{
	public string RunId { get; set; }
	public string InteractionKey { get; set; }
	public HostedVoiceMediaKind Kind { get; set; }
	public string SessionId { get; set; }
	public int? QuestionIndex { get; set; }
	public int? QuestionAttempt { get; set; }
	public DateTime StartedOnUtc { get; set; }
	public DateTime ObservedOnUtc { get; set; }
	public DateTime? EndedOnUtc { get; set; }
	public HostedVoiceMediaEnd? EndReason { get; set; }
	public int ReceivedBytes { get; set; }
	public int StoredBytes { get; set; }
	public int LastChunk { get; set; }
	public int? ObservedChunk { get; set; }
	public bool HasAudioGap => ReceivedBytes > StoredBytes || EndReason is HostedVoiceMediaEnd.CapacityLimit or HostedVoiceMediaEnd.ConnectionLost
		or HostedVoiceMediaEnd.DiscontinuousAudio or HostedVoiceMediaEnd.InvalidFrame or HostedVoiceMediaEnd.AudioLimit
		or HostedVoiceMediaEnd.DeadlineExceeded or HostedVoiceMediaEnd.ProviderFailed or HostedVoiceMediaEnd.EvidenceWriteFailed
		or HostedVoiceMediaEnd.LeaseExpired or HostedVoiceMediaEnd.AudioBacklog;
}
