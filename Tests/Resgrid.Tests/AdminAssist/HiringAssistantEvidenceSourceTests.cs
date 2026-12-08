using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Hiring;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.AdminAssist;

namespace Resgrid.Tests.AdminAssist
{
	/// <summary>
	/// Workforce Pro SM6: Admin Assist's callback-ledger-broken finding reads the department's charge ledger checkpoint only while the
	/// Hiring Assistant is offered, and a missing access answer fails the source instead of becoming a known "off".
	/// </summary>
	[TestFixture]
	public class HiringAssistantEvidenceSourceTests
	{
		private static readonly DateTime Now = new DateTime(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);
		private static readonly AdminAssistActor Actor = new AdminAssistActor(77, "admin-user");

		private static (Mock<ICallbackListService> Lists, Mock<ICallbackChargeChainCheckpointsRepository> Checkpoints) Sources(bool offered, bool? broken)
		{
			var lists = new Mock<ICallbackListService>();
			lists.Setup(l => l.GetAccessAsync(77, null)).ReturnsAsync(new CallbackListAccess { Offered = offered, Licensed = offered });
			var checkpoints = new Mock<ICallbackChargeChainCheckpointsRepository>();
			checkpoints.Setup(c => c.GetAsync(77)).ReturnsAsync(broken.HasValue ? new CallbackChargeChainCheckpoint { DepartmentId = 77, IsBroken = broken.Value } : null);
			return (lists, checkpoints);
		}

		private static Dictionary<string, ConfigurationEvidence> Read(Mock<ICallbackListService> lists, Mock<ICallbackChargeChainCheckpointsRepository> checkpoints) =>
			new HiringAssistantEvidenceSource(lists.Object, checkpoints.Object).ReadAsync(Actor, Now, CancellationToken.None).GetAwaiter().GetResult()
				.ToDictionary(e => e.Id);

		[Test]
		public void A_broken_ledger_is_reported_while_the_Hiring_Assistant_is_offered()
		{
			var (lists, checkpoints) = Sources(true, true);

			var evidence = Read(lists, checkpoints);

			evidence["hiringAssistantOn"].Boolean.Should().BeTrue();
			evidence["callbackLedgerBroken"].State.Should().Be(EvidenceState.Known);
			evidence["callbackLedgerBroken"].Boolean.Should().BeTrue();
		}

		[Test]
		public void A_department_without_a_checkpoint_or_without_the_Hiring_Assistant_is_not_broken()
		{
			var (lists, checkpoints) = Sources(true, null);
			Read(lists, checkpoints)["callbackLedgerBroken"].Boolean.Should().BeFalse();

			var (off, offCheckpoints) = Sources(false, true);
			var evidence = Read(off, offCheckpoints);
			evidence["hiringAssistantOn"].Boolean.Should().BeFalse();
			evidence["callbackLedgerBroken"].Boolean.Should().BeFalse();
			offCheckpoints.Verify(c => c.GetAsync(It.IsAny<int>()), Times.Never, "the ledger is not read while the Hiring Assistant is off");
		}

		[Test]
		public void A_missing_access_answer_fails_the_source()
		{
			var (lists, checkpoints) = Sources(true, false);
			lists.Setup(l => l.GetAccessAsync(77, null)).ReturnsAsync((CallbackListAccess)null);

			Assert.ThrowsAsync<InvalidOperationException>(() => new HiringAssistantEvidenceSource(lists.Object, checkpoints.Object).ReadAsync(Actor, Now, CancellationToken.None));
		}

		[Test]
		public void The_source_declares_every_fact_the_rule_reads()
		{
			var source = new HiringAssistantEvidenceSource(Mock.Of<ICallbackListService>(), Mock.Of<ICallbackChargeChainCheckpointsRepository>());
			var rule = new Resgrid.AdminAssist.ConfigurationCatalog().Rules.Single(r => r.Id == "callback-ledger-broken");

			source.EvidenceIds.Should().Contain(rule.AppliesWhen.Concat(rule.FailsWhen).Select(c => c.EvidenceId));
		}
	}
}
