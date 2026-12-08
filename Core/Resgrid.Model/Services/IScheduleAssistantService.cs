using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM9 AI (Enhanced AI, VS29): the callback and schedule assistant. Advisory only, never commits: it drafts a ranked callback
	/// shortlist with a draft offer message for an open SM5 vacancy, and proposals (move-up, swap, fill from a named member) for the SM4
	/// look-ahead's coverage gaps. A person applies a draft on the existing pages (fill by hand, start a callback, the shift day); the assistant
	/// never writes a schedule, vacancy, offer or campaign. Who may be proposed is decided by the existing deterministic services (the campaign
	/// preview, availability, leave, the roster, role coverage, certifications, labor rules); the operator's model only orders and explains
	/// among them, sees anonymous keys and operational facts only (no names, ids, contact, health or protected data), and when it cannot run
	/// the deterministic order is returned with the reason. Gate: the Ai.ScheduleAssistant flag (child of Ai.Enhanced) and the Enhanced AI
	/// add-on (<see cref="IEnhancedAiAccessService.CanUseAsync"/>).
	/// </summary>
	public interface IScheduleAssistantService
	{
		/// <summary>The department may use the assistant: Ai.ScheduleAssistant, Ai.Enhanced and the Enhanced AI add-on (self-hosted listed departments skip billing).</summary>
		Task<bool> IsEnabledAsync(int departmentId);

		/// <summary>
		/// A ranked shortlist of the members a callback for the vacancy would offer the seat to, with a one-line reason each and a draft offer
		/// message. The vacancy must be open, not started and without a running callback, and the member must be able to manage it (Manage
		/// Vacancies, 150, with its group lock; department admins). Nothing is written.
		/// </summary>
		Task<CallbackAssistantDraft> DraftCallbackAsync(int departmentId, int staffingVacancyId, string userId, string language,
			CancellationToken cancellationToken = default);

		/// <summary>
		/// Proposals for the coverage gaps of the look-ahead the member may see (the coverage page's own scope; <paramref name="days"/> 1–28,
		/// optionally one group), each linked to the page that would apply it. Nothing is written.
		/// </summary>
		Task<ScheduleAssistantDraft> DraftScheduleAsync(int departmentId, string userId, int days, int? groupId, string language,
			CancellationToken cancellationToken = default);
	}
}
