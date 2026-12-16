using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.Academy;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// What a department has (modules, feature flags, add-ons) for Academy and release-note visibility (R-S2 "visibility follows entitlement").
	/// Add-ons in one billing call per request, and only when a key needs one; fails closed (an add-on item is hidden on any error).
	/// Baseline code calls this seam rather than <see cref="ILmsEntitlementService"/> so it stays free of LMS course types (§17.3).
	/// </summary>
	public interface IAcademyEntitlementService
	{
		Task<AcademyEntitlements> GetEntitlementsAsync(int departmentId, IEnumerable<string> visibilityKeys);
	}

	/// <summary>
	/// A3 in-product guidance (plan §15): guided tours per role built on the walkthrough lessons, a "What's new" micro-lesson per release
	/// (both manifest-driven, dismissible and remembered per member) and the free Help-menu keyword search over the Academy and the Admin
	/// Assist reference corpus. No AI here; "how do I…" answers go through IAiKnowledgeService when the department has knowledge answers.
	/// </summary>
	public interface IAcademyGuidanceService
	{
		/// <summary>The dashboard card: the member's role tour while it is open, and the newest release lesson not yet dismissed.</summary>
		Task<AcademyGuidanceView> GetDashboardAsync(AcademyGuidanceActor actor, DateTime utcNow, CancellationToken cancellationToken = default);

		/// <summary>
		/// The tour this member gets by default (dispatcher, training officer, member); null for a department administrator, whose
		/// walkthrough is the Admin Assist Setup Wizard.
		/// </summary>
		Task<string> GetDefaultTourKeyAsync(AcademyGuidanceActor actor);

		/// <summary>Every tour in the member's language with their progress; the member's own role tour first.</summary>
		Task<System.Collections.Generic.List<AcademyTourView>> GetToursAsync(AcademyGuidanceActor actor, CancellationToken cancellationToken = default);

		/// <summary>Marks one task done (or not done); finishing the last task completes the tour. False for an unknown tour or task.</summary>
		Task<bool> SetTaskDoneAsync(AcademyGuidanceActor actor, string tourKey, string taskKey, bool done, CancellationToken cancellationToken = default);

		/// <summary>Closes a tour or a release lesson for this member ("tour:…" or "whatsnew:…"); it stays closed.</summary>
		Task<bool> DismissAsync(AcademyGuidanceActor actor, string guidanceKey, CancellationToken cancellationToken = default);

		/// <summary>Opens a dismissed or finished tour again, keeping the tasks done.</summary>
		Task<bool> ReopenTourAsync(AcademyGuidanceActor actor, string tourKey, CancellationToken cancellationToken = default);

		/// <summary>One release's lesson in the member's language (the newest when <paramref name="release"/> is empty).</summary>
		Task<AcademyWhatsNewView> GetWhatsNewAsync(AcademyGuidanceActor actor, string release, CancellationToken cancellationToken = default);

		/// <summary>Free keyword search over the lessons the department can see and the Admin Assist reference corpus.</summary>
		Task<AcademyHelpSearchResult> SearchAsync(AcademyGuidanceActor actor, string query, CancellationToken cancellationToken = default);
	}

	/// <summary>
	/// Applies the policy of major Academy lesson revisions (A2): for each pending update, the completed learners of every department that
	/// assigned the lesson are notified or re-assigned (active members only), department by department with a stored cursor. Worker 88.
	/// </summary>
	public interface IAcademyManifestUpdateService
	{
		/// <summary>Processes pending updates; returns the number of learners notified or re-assigned.</summary>
		Task<int> ApplyPendingAsync(DateTime utcNow, CancellationToken cancellationToken = default);
	}

	/// <summary>
	/// Where the Academy actually serves its lesson videos. The Academy site publishes each video as a content-addressed GitHub Release
	/// asset (the Pages site itself holds no video files) and lists them in its <c>site-manifest.json</c>: a relative media path from the
	/// lesson manifests ("deep-dive/media/01-setup-wizard.mp4") maps to the asset's permanent URL. The seed resolves stored video URLs
	/// through this list, so the LMS plays what the Academy publishes rather than a path the site no longer serves.
	/// </summary>
	public interface IAcademyMediaService
	{
		/// <summary>
		/// The published videos (relative media path → absolute URL). Empty when nothing is published by path mapping: a bundled media
		/// pack (<c>AcademyMediaUrl</c>) or an Academy without a site manifest serves files at their relative paths. Null when the list is
		/// not known right now (the Academy could not be reached and nothing was read before): callers keep what they stored.
		/// </summary>
		Task<IReadOnlyDictionary<string, string>> GetPublishedVideosAsync(CancellationToken cancellationToken = default);
	}
}
