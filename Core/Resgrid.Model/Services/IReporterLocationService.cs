using System;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public enum ReporterLocationStatus { Ready, Sending, CarrierAccepted, DeliveryUnconfirmed, Submitted, Declined, Expired, Revoked, Reviewed, Dismissed, Delivered, DeliveryFailed, Applied }
public enum ReporterLocationRelevance { Unknown, AtIncident, Elsewhere }

public sealed record ReporterLocationObservation(decimal? Latitude, decimal? Longitude, decimal? AccuracyMeters, DateTimeOffset? DeviceTime,
	string Landmark, ReporterLocationRelevance Relevance, bool Declined, decimal? SuggestedIncidentLatitude = null, decimal? SuggestedIncidentLongitude = null, string SiteCode = null);
public sealed record ReporterLocationState(ReporterLocationStatus Status, DateTimeOffset? ExpiresOnUtc, ReporterLocationObservation Observation,
	DateTimeOffset? SubmittedOnUtc, string ReviewNote, int Revision, bool CanApplyIncidentPoint = false, ReporterSiteMatch SiteMatch = null);

public interface IReporterLocationService
{
	Task<ReporterLocationState> StatusAsync(HostedDispatchLanguageApprovalActor actor, string itemId, CancellationToken token);
	Task<ReporterLocationState> RequestAsync(HostedDispatchLanguageApprovalActor actor, string itemId, int revision, bool permission, string language, CancellationToken token);
	Task<ReporterLocationState> ReviewAsync(HostedDispatchLanguageApprovalActor actor, string itemId, int revision, bool accept, string reason, CancellationToken token);
	Task<ReporterLocationState> ApplyIncidentPointAsync(HostedDispatchLanguageApprovalActor actor, string itemId, int revision, CancellationToken token);
	Task<ReporterLocationState> RevokeAsync(HostedDispatchLanguageApprovalActor actor, string itemId, int revision, CancellationToken token);
	Task<bool> SubmitAsync(string capability, ReporterLocationObservation observation, CancellationToken token);
}
