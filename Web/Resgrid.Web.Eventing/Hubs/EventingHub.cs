using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using OpenIddict.Validation.AspNetCore;
using Resgrid.Model;
using Resgrid.Model.Helpers;
using Resgrid.Model.Services;

namespace Resgrid.Web.Eventing.Hubs
{
	public interface IEventingHub
	{
		Task Connect(int departmentId);
		Task SubscribeToDepartmentLink(int linkId);
		Task UnsubscribeToDepartmentLink(int linkId);
		Task SubscribeToCall(int callId);
		Task UnsubscribeToCall(int callId);
	}

	/// <summary>
	/// Authenticated subscription-only hub for general department events. Events are published
	/// by the server-side worker through IHubContext; callers cannot manufacture broadcasts.
	/// </summary>
	[Authorize(AuthenticationSchemes = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)]
	public class EventingHub : Hub
	{
		private readonly IDepartmentLinksService _departmentLinksService;
		private readonly ICallsService _callsService;
		private readonly IDispatchAccessService _dispatchAccess;

		public EventingHub(IDepartmentLinksService departmentLinksService, ICallsService callsService, IDispatchAccessService dispatchAccess = null)
		{
			_departmentLinksService = departmentLinksService;
			_callsService = callsService;
			_dispatchAccess = dispatchAccess;
		}

		private int GetDepartmentId()
		{
			var claim = Context.User?.FindFirst(ClaimTypes.PrimaryGroupSid);
			return claim != null && int.TryParse(claim.Value, out var departmentId) ? departmentId : 0;
		}

		public async Task Connect(int departmentId)
		{
			var authenticatedDepartmentId = GetDepartmentId();
			if (authenticatedDepartmentId <= 0 || departmentId != authenticatedDepartmentId)
				throw new HubException("Not authorized for this department.");

			if (ConnectionClosed)
				return;

			await Groups.AddToGroupAsync(Context.ConnectionId, authenticatedDepartmentId.ToString());
			var actor = HostedDispatchLanguageApprovalActor.FromPrincipal(Context.User, HostedDispatchLanguageApprovalSurface.Api);
			if (actor?.DepartmentId == authenticatedDepartmentId && !string.IsNullOrWhiteSpace(actor.UserId) &&
				(_dispatchAccess == null || await _dispatchAccess.CanUseDispatchAsync(authenticatedDepartmentId, actor.UserId)))
				await Groups.AddToGroupAsync(Context.ConnectionId, HostedCaptionGroup(authenticatedDepartmentId, actor.UserId));
			await Clients.Caller.SendAsync("onConnected", Context.ConnectionId);
		}

		internal static string HostedCaptionGroup(int departmentId, string userId) => $"desk-captions:{departmentId}:{userId.ToLowerInvariant()}";

		/// <summary>
		/// Joins the per-kind share groups of the other department for the kinds it shares toward the caller over an
		/// enabled link — never the other department's own group, which carries all of its traffic. The groups carry the
		/// other department's access epoch, so disabling, deleting or narrowing the link later strands this subscription.
		/// </summary>
		public async Task SubscribeToDepartmentLink(int linkId)
		{
			var shareGroups = await _departmentLinksService.GetShareGroupsForSubscriberAsync(linkId, GetDepartmentId());
			if (shareGroups == null)
				throw new HubException("Department link updates are temporarily unavailable.");
			if (shareGroups.Count == 0)
				throw new HubException("Not authorized for this department link.");

			if (ConnectionClosed)
				return;

			foreach (var shareGroup in shareGroups)
				await Groups.AddToGroupAsync(Context.ConnectionId, shareGroup);

			DepartmentLinkSharing.RecordSubscription(Context.Items, linkId, shareGroups);
		}

		/// <summary>
		/// Leaves the groups this connection joined for the link. Nothing is looked up: the link may be gone and the
		/// epoch rotated since, and a connection that never subscribed has nothing to leave.
		/// </summary>
		public async Task UnsubscribeToDepartmentLink(int linkId)
		{
			if (ConnectionClosed)
				return;

			foreach (var shareGroup in DepartmentLinkSharing.TakeSubscription(Context.Items, linkId))
				await Groups.RemoveFromGroupAsync(Context.ConnectionId, shareGroup);
		}

		public async Task SubscribeToCall(int callId)
		{
			var call = await _callsService.GetCallByIdAsync(callId);
			if (call == null || call.DepartmentId != GetDepartmentId())
				throw new HubException("Not authorized for this call.");

			if (ConnectionClosed)
				return;

			await Groups.AddToGroupAsync(Context.ConnectionId, GetCallGroupName(callId));
		}

		public Task UnsubscribeToCall(int callId) =>
			ConnectionClosed ? Task.CompletedTask : Groups.RemoveFromGroupAsync(Context.ConnectionId, GetCallGroupName(callId));

		/// <summary>
		/// True when the connection closed while this call was running (SignalR does not wait for in-flight
		/// calls before disconnecting). No server holds the connection any more, so the Redis backplane would
		/// wait 30 seconds for a group ack that never comes and then throw.
		/// </summary>
		private bool ConnectionClosed => Context.ConnectionAborted.IsCancellationRequested;

		/// <summary>
		/// Single source of truth for the per-call group name, so a publisher added later cannot drift from
		/// what subscribers actually joined.
		/// </summary>
		public static string GetCallGroupName(int callId) => $"CallUpdated:{callId}";

		public Task PersonnelStatusUpdated(int departmentId, int id) =>
			PublishAsync("PersonnelStatusUpdated", departmentId, id, DepartmentLinkShareTypes.Personnel);

		public Task PersonnelStaffingUpdated(int departmentId, int id) =>
			PublishAsync("PersonnelStaffingUpdated", departmentId, id, DepartmentLinkShareTypes.Personnel);

		public Task UnitStatusUpdated(int departmentId, int id) =>
			PublishAsync("UnitStatusUpdated", departmentId, id, DepartmentLinkShareTypes.Units);

		public Task CallsUpdated(int departmentId, int id) =>
			PublishAsync("CallsUpdated", departmentId, id, DepartmentLinkShareTypes.Calls);

		private async Task PublishAsync(string method, int departmentId, int id, DepartmentLinkShareTypes shareType)
		{
			DemandInternalPublisher();
			await Clients.Group(departmentId.ToString()).SendAsync(method, id);

			// The current epoch's group only; null when no epoch exists (nobody subscribed) or the cache is unavailable.
			var shareGroup = await _departmentLinksService.GetShareGroupNameAsync(departmentId, shareType);
			if (shareGroup != null)
				await Clients.Group(shareGroup).SendAsync(method, id);
		}

		private void DemandInternalPublisher()
		{
			var subject = Context.User?.FindFirst("sub")?.Value ??
				Context.User?.FindFirst(ClaimTypes.PrimarySid)?.Value;
			if (!string.Equals(subject, "system_eventing", System.StringComparison.Ordinal))
				throw new HubException("This operation is reserved for the eventing publisher.");
		}
	}
}
