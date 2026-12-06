using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Puts units on a call an inbound dispatch email created, under the department's <see cref="EmailCallUnitDispatchConfig"/>
	/// (setting 154, email-call-unit-dispatch-plan.md), so a Unit app alerts as the Responder app does. Shared by the dispatch and
	/// group dispatch addresses (EmailController) and the mailbox importer (CallEmailImporterLogic); intake channels are not affected.
	/// </summary>
	public interface IEmailCallUnitDispatchService
	{
		/// <summary>
		/// Called once the new active call is saved and run card enrichment has run, before its dispatch statuses and broadcast. When
		/// the setting is on and the call has no unit dispatch at all (the email named none and no run card picked one), adds every unit
		/// the address covers — the department's, or for <paramref name="departmentGroupId"/> that group's and its child groups' — or
		/// the chosen ones among them, skipping deleted units and units whose latest status means unavailable or committed (the run
		/// card availability matrix), then saves the call. Returns the call to carry on with (the saved one when units were added).
		/// A pending call is never touched. Never throws except for a cancelled request: a failure leaves the call as it was.
		/// </summary>
		Task<Call> FillAsync(Call call, int? departmentGroupId, CancellationToken cancellationToken = default);
	}
}
