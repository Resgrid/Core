using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Services;
using Resgrid.Services.AdminAssist;

namespace Resgrid.Tests.AdminAssist
{
	/// <summary>
	/// PR #595 round 5: Admin Assist's fire protection counts come from the board's own gate. A failed availability lookup (folded into
	/// "not available" because it gates writes) must not become known zero counts; only the module being off is a known zero.
	/// </summary>
	[TestFixture]
	public class FireProtectionEvidenceSourceTests
	{
		private static readonly DateTime Now = new DateTime(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc);
		private static readonly AdminAssistActor Actor = new AdminAssistActor(77, "admin-user");

		private static Dictionary<string, ConfigurationEvidence> Read(Mock<IFireProtectionService> fire) =>
			new FireProtectionEvidenceSource(fire.Object).ReadAsync(Actor, Now, CancellationToken.None).GetAwaiter().GetResult().ToDictionary(e => e.Id);

		private static Mock<IFireProtectionService> Fire(bool available)
		{
			var fire = new Mock<IFireProtectionService>();
			fire.Setup(f => f.IsAvailableAsync(77)).ReturnsAsync(available);
			return fire;
		}

		[Test]
		public void Counts_are_read_from_the_board_even_when_the_availability_answer_is_false()
		{
			var fire = Fire(false);
			fire.Setup(f => f.BoardAsync(It.IsAny<FireProtectionActor>())).ReturnsAsync(new FireProtectionBoard
			{
				Impairments = new List<FireImpairmentSummary> { new FireImpairmentSummary { NeedsMeasure = true }, new FireImpairmentSummary() },
				WatchesWithoutWatcher = 2
			});

			var evidence = Read(fire);

			evidence["fireProtectionAvailable"].Boolean.Should().BeFalse();
			evidence["impairmentsNeedingMeasure"].State.Should().Be(EvidenceState.Known);
			evidence["impairmentsNeedingMeasure"].Number.Should().Be(1, "an impairment already open keeps its state when the add-on lapses or a billing lookup fails");
			evidence["watchesWithoutWatcher"].Number.Should().Be(2);
		}

		[Test]
		public void A_module_switched_off_is_a_known_zero_and_a_failed_lookup_is_unknown()
		{
			var off = Fire(false);
			off.Setup(f => f.BoardAsync(It.IsAny<FireProtectionActor>())).ThrowsAsync(new FireProtectionException(404, "FireProtectionUnavailable"));
			var evidence = Read(off);
			evidence["impairmentsNeedingMeasure"].State.Should().Be(EvidenceState.Known);
			evidence["impairmentsNeedingMeasure"].Number.Should().Be(0);

			var failed = Fire(false);
			failed.Setup(f => f.BoardAsync(It.IsAny<FireProtectionActor>())).ThrowsAsync(new FireProtectionException(503, "FireProtectionUnavailable"));
			evidence = Read(failed);
			evidence["impairmentsNeedingMeasure"].State.Should().Be(EvidenceState.Unknown);
			evidence["watchesWithoutWatcher"].State.Should().Be(EvidenceState.Unknown);
			evidence["watchesWithoutWatcher"].ReasonCode.Should().Be("SourceUnavailable");
		}
	}
}
