using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Dashboard;
using Resgrid.Model.Dashboard.Widgets.Readiness;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;
using Resgrid.Services.Dashboard.Widgets.Readiness;
using static Resgrid.Tests.Dashboard.Widgets.ReadinessRecordsWidgetTestSupport;

namespace Resgrid.Tests.Dashboard.Widgets
{
	/// <summary>fireProtection.status: a viewer who cannot read the board sees a widget state, never an empty board (PR #595 review).</summary>
	[TestFixture]
	public class FireProtectionStatusWidgetProviderTests
	{
		[Test]
		public async Task Counts_the_board()
		{
			var fire = new Mock<IFireProtectionService>();
			fire.Setup(f => f.BoardAsync(It.IsAny<FireProtectionActor>())).ReturnsAsync(new FireProtectionBoard { ImpairedSystems = 3, OverThreshold = 1 });
			var data = (FireProtectionStatusWidgetData)await new FireProtectionStatusWidgetProvider(fire.Object).GetDataAsync(Context("fireProtection.status"), CancellationToken.None);
			data.ImpairedSystems.Should().Be(3);
			data.OverThreshold.Should().Be(1);
		}

		[TestCase(403, DashboardWidgetErrorCodes.Forbidden)]
		[TestCase(404, DashboardWidgetErrorCodes.NotFound)]
		public async Task A_refused_board_read_is_a_widget_state(int status, string code)
		{
			var fire = new Mock<IFireProtectionService>();
			fire.Setup(f => f.BoardAsync(It.IsAny<FireProtectionActor>())).ThrowsAsync(new FireProtectionException(status, status == 403 ? "MembershipRequired" : "FireProtectionUnavailable"));
			var state = await StateAsync(() => new FireProtectionStatusWidgetProvider(fire.Object).GetDataAsync(Context("fireProtection.status"), CancellationToken.None));
			state.Code.Should().Be(code);
		}

		[Test]
		public async Task Any_other_board_failure_reaches_the_dashboard_error_state()
		{
			var fire = new Mock<IFireProtectionService>();
			fire.Setup(f => f.BoardAsync(It.IsAny<FireProtectionActor>())).ThrowsAsync(new FireProtectionException(500, "OperationFailed"));
			await FluentActions.Awaiting(() => new FireProtectionStatusWidgetProvider(fire.Object).GetDataAsync(Context("fireProtection.status"), CancellationToken.None))
				.Should().ThrowAsync<FireProtectionException>();
		}
	}
}
