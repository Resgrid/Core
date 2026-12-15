using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;

namespace Resgrid.Tests.Services.DispatcherDesk
{
	public partial class DispatcherDeskServiceTests
	{
		[Test]
		public async Task Late_screening_hold_does_not_withdraw_private_dispatch_intake_items()
		{
			var h = new Harness();
			h.OnDuty("ann");
			h.SignedIn("ann");
			var call = h.PendingCall(6101);
			call.IsPrivateDispatchIntake = true;

			var offered = await h.Routing.EnqueueAsync(new DispatcherEnqueueRequest
			{
				DepartmentId = Dept,
				Kind = DispatcherQueueItemKinds.PendingCall,
				CallId = 6101
			}, CancellationToken.None);

			offered.Outcome.Should().Be(DispatcherRouteOutcomes.Offered);

			// Late screening arrives after the private-dispatch report is already offered.
			h.Screenings[6101] = IntakeScreenings.LikelyNotIncident;
			await h.Routing.OnCallChangedAsync(Dept, 6101);

			var after = h.Item(offered.Item.DispatcherQueueItemId);
			after.State.Should().Be((int)DispatcherQueueItemStates.Offered,
				"private-dispatch human-review reports must never be silently withdrawn by late screening holds");
			after.AssignedUserId.Should().Be("ann");
		}
	}
}
