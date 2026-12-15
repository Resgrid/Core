using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Intake;

[TestFixture, NonParallelizable]
public sealed class HostedDispatchRecoveryTests
{
	[Test]
	public async Task Ambiguous_sms_recovery_requires_the_same_sender_and_binds_to_only_one_verified_private_line()
	{
		const string account = "AC11111111111111111111111111111111", sid = "SM22222222222222222222222222222222";
		const string sender = "+15555550100", master = "+15555550200", line = "+15555550300", original = "Entrada por la puerta C. ";
		var previous = (NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber, IntakeConfig.AmbiguousSmsRecoveryEnabled);
		var previousStaff = (IntakeConfig.RegionalSmsRecoveryReviewers, IntakeConfig.RegionalSmsRecoveryLookupKey);
		try
		{
			(NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber, IntakeConfig.AmbiguousSmsRecoveryEnabled) = (account, master, true);
			IntakeConfig.RegionalSmsRecoveryReviewers = "local-support";
			IntakeConfig.RegionalSmsRecoveryLookupKey = Convert.ToBase64String(new byte[32]);
			var rows = new List<HostedDispatchLanguageEvidenceRow>();
			var ledger = new Mock<IHostedDispatchLanguageEvidenceRepository>();
			ledger.Setup(r => r.LatestAsync(It.IsAny<int>(), It.IsAny<string>(), default))
				.ReturnsAsync((int department, string key, CancellationToken _) => rows.LastOrDefault(row => row.DepartmentId == department && row.SubjectKey == key));
			ledger.Setup(r => r.ReadAsync(It.IsAny<int>(), It.IsAny<string>(), 3, default))
				.ReturnsAsync((int department, string key, int take, CancellationToken _) =>
					rows.Where(row => row.DepartmentId == department && row.SubjectKey == key).Reverse().Take(take).ToArray());
			ledger.Setup(r => r.FindUnassignedSmsAsync(It.IsAny<string>(), It.IsAny<DateTime>(), default))
				.ReturnsAsync((string key, DateTime now, CancellationToken _) => rows.Where(row => row.InteractionKey == key && row.ExpiresOnUtc > now &&
					!rows.Any(later => later.SubjectKey == row.SubjectKey && later.Revision > 1)).ToArray());
			ledger.Setup(r => r.TryAppendAsync(It.IsAny<HostedDispatchLanguageEvidenceRow>(), null, default))
				.ReturnsAsync((HostedDispatchLanguageEvidenceRow row, int? _, CancellationToken _) =>
				{
					rows.Add(row);
					return true;
				});
			var intake = new Mock<IIntakeService>();
			intake.Setup(i => i.ReceiveAsync(It.Is<IntakeEnvelope>(input =>
				input.ChannelAddress == line && input.RecoveredSmsDepartmentId == 42 && input.Body == original &&
				input.ProviderMessageId == "RGR:" + sid && !input.OpensConversation), default))
				.ReturnsAsync(new IntakeResult { State = IntakeMessageStates.CallCreated, DepartmentId = 42, CallId = 123 });
			var service = new HostedDispatchAmbiguousSmsService(ledger.Object, new EncryptionService(), intake.Object, TimeProvider.System);
			var number = new DepartmentPhoneNumber { DepartmentId = 42, DepartmentPhoneNumberId = "number-42", PhoneNumber = line,
				Status = (int)DepartmentPhoneNumberStatuses.Active, SmsCapable = true, SmsIntakeEnabled = true };
			var other = new DepartmentPhoneNumber { DepartmentId = 43, DepartmentPhoneNumberId = "number-43", PhoneNumber = "+15555550400",
				Status = (int)DepartmentPhoneNumberStatuses.Active, SmsCapable = true, SmsIntakeEnabled = true };
			var reference = HostedDispatchAmbiguousSmsService.ReadReference(HostedDispatchAmbiguousSmsService.RecoveryCommand(account, master, sid));

			(await service.StageAsync(account, sid, sender, master, original, default)).Should().Be(HostedDispatchSmsStagingResult.Staged);
			(await service.ReadStagingAsync(account, sid, master, default)).Should().Be(HostedDispatchSmsStagingResult.PendingRecovery);
			(await service.StageAsync(account, sid, sender, master, original, default)).Should().Be(HostedDispatchSmsStagingResult.PendingRecovery);
			(await service.FindRecoveryCodesAsync("other-support", sender, default)).Should().BeNull();
			(await service.FindRecoveryCodesAsync("local-support", "+15555550999", default)).Should().BeEmpty();
			(await service.FindRecoveryCodesAsync("local-support", sender, default)).Should().ContainSingle(code => code.Code == "RGR-" + reference);
			rows.Count(row => row.SubjectKey.StartsWith("smsRecoveryAccess/", StringComparison.Ordinal)).Should().Be(2);
			(await service.RecoverAsync(number, account, other.PhoneNumber, reference, default)).Should().Be(HostedDispatchSmsRecoveryResult.Rejected);
			(await service.RecoverAsync(number, account, sender, reference, default)).Should().Be(HostedDispatchSmsRecoveryResult.Received);
			(await service.RecoverAsync(number, account, sender, reference, default)).Should().Be(HostedDispatchSmsRecoveryResult.Received);
			(await service.RecoverAsync(other, account, sender, reference, default)).Should().Be(HostedDispatchSmsRecoveryResult.Rejected);

			(await service.ReadStagingAsync(account, sid, master, default)).Should().Be(HostedDispatchSmsStagingResult.Duplicate);
			(await service.FindRecoveryCodesAsync("local-support", sender, default)).Should().BeEmpty();
			intake.Verify(i => i.ReceiveAsync(It.IsAny<IntakeEnvelope>(), default), Times.Once);
			(await service.ReadRecoveredCallAsync(42, 123, default)).Should().ContainSingle(row => row.Original == original && row.ProviderMessageId == sid);
			(await service.ReadRecoveredCallAsync(43, 123, default)).Should().BeEmpty();
			rows.Should().OnlyContain(row => row.Evidence.StartsWith("enc2:") && !row.Evidence.Contains(original));
		}
		finally
		{
			(NumberProviderConfig.TwilioAccountSid, NumberProviderConfig.TwilioResgridNumber, IntakeConfig.AmbiguousSmsRecoveryEnabled) = previous;
			(IntakeConfig.RegionalSmsRecoveryReviewers, IntakeConfig.RegionalSmsRecoveryLookupKey) = previousStaff;
		}
	}
}
