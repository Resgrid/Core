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
	/// Hiring Assistant is offered, and a flag read that fails or answers nothing fails the source instead of becoming a known "off".
	/// </summary>
	[TestFixture]
	public class HiringAssistantEvidenceSourceTests
	{
		private static readonly DateTime Now = new DateTime(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);
		private static readonly AdminAssistActor Actor = new AdminAssistActor(77, "admin-user");

		private static Mock<IFeatureToggleService> Flags(bool pro, bool hiring)
		{
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforcePro, 77)).ReturnsAsync(new FeatureFlagEvaluation { Key = FeatureFlagKeys.WorkforcePro, IsEnabled = pro });
			flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceHiringAssistant, 77))
				.ReturnsAsync(new FeatureFlagEvaluation { Key = FeatureFlagKeys.WorkforceHiringAssistant, IsEnabled = hiring });
			return flags;
		}

		private static (Mock<IFeatureToggleService> Flags, Mock<ICallbackChargeChainCheckpointsRepository> Checkpoints) Sources(bool offered, bool? broken)
		{
			var checkpoints = new Mock<ICallbackChargeChainCheckpointsRepository>();
			checkpoints.Setup(c => c.GetAsync(77)).ReturnsAsync(broken.HasValue ? new CallbackChargeChainCheckpoint { DepartmentId = 77, IsBroken = broken.Value } : null);
			return (Flags(offered, offered), checkpoints);
		}

		private static Dictionary<string, ConfigurationEvidence> Read(Mock<IFeatureToggleService> flags, Mock<ICallbackChargeChainCheckpointsRepository> checkpoints) =>
			new HiringAssistantEvidenceSource(flags.Object, checkpoints.Object).ReadAsync(Actor, Now, CancellationToken.None).GetAwaiter().GetResult()
				.ToDictionary(e => e.Id);

		[Test]
		public void A_broken_ledger_is_reported_while_the_Hiring_Assistant_is_offered()
		{
			var (flags, checkpoints) = Sources(true, true);

			var evidence = Read(flags, checkpoints);

			evidence["hiringAssistantOn"].Boolean.Should().BeTrue();
			evidence["callbackLedgerBroken"].State.Should().Be(EvidenceState.Known);
			evidence["callbackLedgerBroken"].Boolean.Should().BeTrue();
		}

		[Test]
		public void A_department_without_a_checkpoint_or_without_the_Hiring_Assistant_is_not_broken()
		{
			var (flags, checkpoints) = Sources(true, null);
			Read(flags, checkpoints)["callbackLedgerBroken"].Boolean.Should().BeFalse();

			var (off, offCheckpoints) = Sources(false, true);
			var evidence = Read(off, offCheckpoints);
			evidence["hiringAssistantOn"].Boolean.Should().BeFalse();
			evidence["callbackLedgerBroken"].Boolean.Should().BeFalse();
			offCheckpoints.Verify(c => c.GetAsync(It.IsAny<int>()), Times.Never, "the ledger is not read while the Hiring Assistant is off");
		}

		[Test]
		public void Workforce_Pro_on_with_the_Hiring_Assistant_flag_off_is_not_offered()
		{
			var (_, checkpoints) = Sources(true, true);

			var evidence = Read(Flags(true, false), checkpoints);

			evidence["hiringAssistantOn"].Boolean.Should().BeFalse();
			evidence["callbackLedgerBroken"].Boolean.Should().BeFalse();
			checkpoints.Verify(c => c.GetAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public void A_missing_flag_answer_fails_the_source()
		{
			var (flags, checkpoints) = Sources(true, false);
			flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceHiringAssistant, 77)).ReturnsAsync((FeatureFlagEvaluation)null);

			Assert.ThrowsAsync<InvalidOperationException>(() => new HiringAssistantEvidenceSource(flags.Object, checkpoints.Object).ReadAsync(Actor, Now, CancellationToken.None));
		}

		[Test]
		public void A_flag_read_that_fails_fails_the_source_instead_of_reading_as_off()
		{
			var (flags, checkpoints) = Sources(true, true);
			flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforcePro, 77)).ThrowsAsync(new TimeoutException("flag store down"));

			Assert.ThrowsAsync<TimeoutException>(() => new HiringAssistantEvidenceSource(flags.Object, checkpoints.Object).ReadAsync(Actor, Now, CancellationToken.None));
			checkpoints.Verify(c => c.GetAsync(It.IsAny<int>()), Times.Never);
		}

		[Test]
		public void The_source_declares_every_fact_the_rule_reads()
		{
			var source = new HiringAssistantEvidenceSource(Mock.Of<IFeatureToggleService>(), Mock.Of<ICallbackChargeChainCheckpointsRepository>());
			var rule = new Resgrid.AdminAssist.ConfigurationCatalog().Rules.Single(r => r.Id == "callback-ledger-broken");

			source.EvidenceIds.Should().Contain(rule.AppliesWhen.Concat(rule.FailsWhen).Select(c => c.EvidenceId));
		}
	}
}
