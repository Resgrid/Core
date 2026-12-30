using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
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
using Resgrid.Providers.Claims;
using Resgrid.Services;
using Resgrid.Web.Services.Middleware;
using ApprovalError = Resgrid.Model.HostedDispatchLanguageApprovalError;
using Scope = Resgrid.Model.HostedDispatchLanguagePurposes;

namespace Resgrid.Tests.Intake;

[TestFixture, NonParallelizable]
public sealed class HostedDispatchLanguageApprovalTests
{
	private const int DepartmentId = 31;
	private const string OwnerId = "managing-member";
	private const string NumberId = "qualified-number-1";
	private static readonly HostedDispatchLanguageApprovalActor Owner = new(DepartmentId, OwnerId, HostedDispatchLanguageApprovalSurface.Web);
	private static readonly CancellationToken Stop = CancellationToken.None;
	private readonly List<HostedDispatchLanguageApprovalRow> _rows = [];
	private Mock<IDepartmentsService> _departments;
	private Mock<IDepartmentPhoneNumbersService> _numbers;
	private Mock<IDedicatedNumberAccessService> _numberAccess;
	private Mock<IEnhancedAiAccessService> _ai;
	private Mock<IDepartmentDataProtectionService> _protection;
	private Mock<IHostedDispatchLanguageApprovalsRepository> _repository;
	private TestClock _clock;
	private HostedDispatchLanguageQualification _qualification;
	private IHostedDispatchLanguageApprovalService _service;
	private (bool Enabled, string Deployments, string Key, string TranslatorRegion, string TranslatorKey) _previous;

	[SetUp]
	public void SetUp()
	{
		_previous = (HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.ApprovedDeploymentsJson, HostedDispatchLanguageConfig.ChallengeSigningKey,
			HostedDispatchLanguageConfig.AzureTranslatorRegion, HostedDispatchLanguageConfig.AzureTranslatorKey);
		HostedDispatchLanguageConfig.Enabled = true;
		HostedDispatchLanguageConfig.AzureTranslatorRegion = "westeurope";
		HostedDispatchLanguageConfig.AzureTranslatorKey = "synthetic-test-key";
		HostedDispatchLanguageConfig.ChallengeSigningKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
		_clock = new TestClock();
		_qualification = new HostedDispatchLanguageQualification
		{
			DepartmentId = DepartmentId,
			NumberId = NumberId,
			Purposes = Scope.WrittenTranslation,
			PolicyVersion = "private-dispatch-language-v1",
			SiteName = "Training site",
			AzureTranslatorRegion = "West Europe",
			TwilioRegion = "Ireland",
			ProviderReviewReference = "synthetic-review-001",
			RetentionPolicyReference = "synthetic-retention-001",
			FallbackDrillReference = "synthetic-fallback-001",
			PublishedProfileReference = "synthetic-sms-001",
			ExpiresOnUtc = _clock.GetUtcNow().AddDays(1)
		};
		Publish(_qualification);
		_rows.Clear();

		_departments = new Mock<IDepartmentsService>();
		_departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, true))
			.ReturnsAsync(new Department { DepartmentId = DepartmentId, Name = "Training department", ManagingUserId = OwnerId });
		_departments.Setup(d => d.GetDepartmentMemberAsync(OwnerId, DepartmentId, true))
			.ReturnsAsync(new DepartmentMember { DepartmentId = DepartmentId, UserId = OwnerId });

		_numbers = new Mock<IDepartmentPhoneNumbersService>();
		_numbers.Setup(n => n.GetForDepartmentAsync(DepartmentId, It.IsAny<string>())).ReturnsAsync(new DepartmentPhoneNumber
		{
			DepartmentId = DepartmentId, DepartmentPhoneNumberId = NumberId, PhoneNumber = "+15555550100",
			Status = (int)DepartmentPhoneNumberStatuses.Active, SmsCapable = true, SmsIntakeEnabled = true
		});
		_numberAccess = new Mock<IDedicatedNumberAccessService>();
		_numberAccess.Setup(n => n.HasActiveAddonAsync(DepartmentId)).ReturnsAsync(true);
		_ai = new Mock<IEnhancedAiAccessService>();
		_ai.Setup(a => a.HasActiveAddonAsync(DepartmentId)).ReturnsAsync(true);
		_ai.Setup(a => a.IsEnabledAsync(DepartmentId)).ReturnsAsync(true);
		_protection = new Mock<IDepartmentDataProtectionService>();

		_repository = new Mock<IHostedDispatchLanguageApprovalsRepository>();
		_repository.Setup(r => r.ReadAsync(DepartmentId, It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((int _, int? before, int limit, CancellationToken _) =>
				(IReadOnlyList<HostedDispatchLanguageApprovalRow>)_rows.Where(row => !before.HasValue || row.Revision < before)
					.OrderByDescending(row => row.Revision).Take(limit).ToList());
		_repository.Setup(r => r.TryAppendAsync(It.IsAny<HostedDispatchLanguageApprovalRow>(), OwnerId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
			.ReturnsAsync((HostedDispatchLanguageApprovalRow row, string _, string _, CancellationToken _) =>
			{
				if (row.Revision != _rows.Count + 1)
					return false;
				_rows.Add(row);
				return true;
			});
		_service = new HostedDispatchLanguageApprovalService(_departments.Object, _numbers.Object, _numberAccess.Object, _ai.Object,
			_protection.Object, Mock.Of<IDispatcherDeskConfigService>(), _repository.Object, new EncryptionService(), _clock);
	}

	[Test]
	public async Task The_failover_grant_lookup_surfaces_a_storage_outage_that_the_plain_lookup_reads_as_no_grant()
	{
		// PR 606 review: GetCurrentGrantAsync logs and returns null for every failure, so the voice profile snapshot failover never saw
		// a fast database error. The failover lookup lets an outage through and still fails closed on anything else.
		_repository.Setup(r => r.ReadAsync(DepartmentId, It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new UnreachableDatabaseException());
		(await _service.GetCurrentGrantAsync(DepartmentId, NumberId, Stop)).Should().BeNull();
		await FluentActions.Awaiting(() => _service.GetCurrentGrantOrThrowOnOutageAsync(DepartmentId, NumberId, Stop))
			.Should().ThrowAsync<UnreachableDatabaseException>();

		_repository.Setup(r => r.ReadAsync(DepartmentId, It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new TimeoutException());
		(await _service.GetCurrentGrantAsync(DepartmentId, NumberId, Stop)).Should().BeNull();
		await FluentActions.Awaiting(() => _service.GetCurrentGrantOrThrowOnOutageAsync(DepartmentId, NumberId, Stop))
			.Should().ThrowAsync<TimeoutException>();

		_repository.Setup(r => r.ReadAsync(DepartmentId, It.IsAny<int?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
			.ThrowsAsync(new System.Security.Cryptography.CryptographicException());
		(await _service.GetCurrentGrantOrThrowOnOutageAsync(DepartmentId, NumberId, Stop)).Should().BeNull();
	}

	private sealed class UnreachableDatabaseException() : System.Data.Common.DbException("The primary database is unreachable.");

	[TearDown]
	public void RestoreConfiguration() =>
		(HostedDispatchLanguageConfig.Enabled, HostedDispatchLanguageConfig.ApprovedDeploymentsJson,
			HostedDispatchLanguageConfig.ChallengeSigningKey, HostedDispatchLanguageConfig.AzureTranslatorRegion,
			HostedDispatchLanguageConfig.AzureTranslatorKey) = _previous;

	[Test]
	public async Task The_owner_can_revoke_a_delegation_after_the_delegate_loses_admin_status()
	{
		var member = new DepartmentMember { DepartmentId = DepartmentId, DepartmentMemberId = 88, UserId = "former-admin", IsAdmin = false };
		_departments.Setup(d => d.GetAllMembersForDepartmentIncludingDeletedAsync(DepartmentId)).ReturnsAsync([member]);
		_departments.Setup(d => d.GetDepartmentMemberAsync(member.UserId, DepartmentId, true)).ReturnsAsync(member);
		var active = new HostedDispatchLanguageDelegation(DepartmentId, member.DepartmentMemberId, 1, true, OwnerId, _clock.GetUtcNow().UtcDateTime);
		_repository.Setup(r => r.ReadLatestDelegationsAsync(DepartmentId, Stop)).ReturnsAsync([active]);
		var revoked = active with { Revision = 2, Active = false };
		_repository.Setup(r => r.TryChangeDelegationAsync(revoked, Stop)).ReturnsAsync(true);

		var option = (await _service.DelegatesAsync(Owner, Stop)).Value.Should().ContainSingle().Subject;
		option.Should().Be(new HostedDispatchLanguageDelegateOption(member.UserId, member.UserId, 1, true));
		(await _service.ChangeDelegateAsync(Owner, option.UserId, option.Revision, false, Stop)).Error
			.Should().Be(HostedDispatchLanguageApprovalError.None);
		(await _service.ChangeDelegateAsync(Owner, option.UserId, option.Revision, true, Stop)).Error
			.Should().Be(HostedDispatchLanguageApprovalError.InvalidScope);
	}

	[Test]
	public async Task A_delegated_administrator_can_approve_but_revocation_suspends_the_provider_grant()
	{
		var actor = Owner with { UserId = "delegated-administrator" };
		var member = new DepartmentMember { DepartmentId = DepartmentId, DepartmentMemberId = 88, UserId = actor.UserId, IsAdmin = true };
		_departments.Setup(d => d.GetDepartmentMemberAsync(actor.UserId, DepartmentId, true)).ReturnsAsync(member);
		var active = new HostedDispatchLanguageDelegation(DepartmentId, member.DepartmentMemberId, 1, true, OwnerId, _clock.GetUtcNow().UtcDateTime);
		HostedDispatchLanguageDelegation current = null;
		_repository.Setup(r => r.ReadDelegationAsync(DepartmentId, member.DepartmentMemberId, Stop)).ReturnsAsync(() => current);
		_repository.Setup(r => r.TryAppendAsDelegateAsync(It.IsAny<HostedDispatchLanguageApprovalRow>(), actor.UserId, NumberId, active, Stop))
			.ReturnsAsync((HostedDispatchLanguageApprovalRow row, string _, string _, HostedDispatchLanguageDelegation _, CancellationToken _) =>
			{
				_rows.Add(row);
				return true;
			});
		(await _service.PreviewAsync(actor, Scope.WrittenTranslation, "en", Stop)).Error.Should().Be(HostedDispatchLanguageApprovalError.Forbidden);

		current = active;
		var preview = await _service.PreviewAsync(actor, Scope.WrittenTranslation, "en", Stop);
		var result = await _service.ApproveAsync(actor, preview.Value.Challenge, preview.Value.Notice.Acknowledgments.Select(item => item.Key).ToArray(), Stop);
		result.Value.ActorRole.Should().Be("DelegatedAdministrator");
		(await _service.GetCurrentGrantAsync(DepartmentId, NumberId, Stop)).Should().NotBeNull();
		(await _service.HistoryAsync(actor, null, Stop)).Error.Should().Be(HostedDispatchLanguageApprovalError.Forbidden);

		current = active with { Active = false, Revision = 2 };
		(await _service.GetCurrentGrantAsync(DepartmentId, NumberId, Stop)).Should().BeNull();
		(await _service.HistoryAsync(Owner, null, Stop)).Value.Should().ContainSingle();
	}

	[Test]
	public async Task An_unconfigured_translator_region_cannot_be_approved()
	{
		Publish(_qualification with { AzureTranslatorRegion = "japaneast" });
		var preview = await _service.PreviewAsync(Owner, Scope.WrittenTranslation, "en", Stop);

		preview.Error.Should().Be(HostedDispatchLanguageApprovalError.Unavailable);
	}

	[Test]
	public async Task Spanish_approval_preserves_the_exact_notice_and_replay_does_not_duplicate_it()
	{
		var starting = await _service.GetAsync(Owner, "es-MX", Stop);
		starting.Value.CurrentPurposes.Should().Be(Scope.None);
		starting.Value.AvailablePurposes.Select(choice => choice.Purpose).Should().Equal(Scope.WrittenTranslation);

		var preview = await ReviewAsync();
		preview.Notice.Locale.Should().Be("es");
		preview.Notice.Text.Should().Contain("amenaza inmediata").And.Contain("Microsoft Azure Translator");
		var approved = await ApproveAsync(preview);
		approved.Error.Should().Be(ApprovalError.None);
		approved.Value.Notice.Should().BeEquivalentTo(preview.Notice);
		_rows.Should().ContainSingle().Which.Evidence.Should().StartWith("enc2:").And.NotContain("Training site");

		var replay = await ApproveAsync(preview);
		replay.Value.DecisionId.Should().Be(approved.Value.DecisionId);
		_rows.Should().ContainSingle();
		var history = await _service.HistoryAsync(Owner, null, Stop);
		history.Value.Should().ContainSingle().Which.Should().BeEquivalentTo(approved.Value);
		(await _service.GetAsync(Owner, "en", Stop)).Value.CurrentPurposes.Should().Be(Scope.WrittenTranslation);
	}

	[Test]
	public async Task Every_core_locale_has_its_own_disclosure_and_its_exact_text_is_kept_on_approval()
	{
		var english = (await _service.PreviewAsync(Owner, Scope.WrittenTranslation, "en", Stop)).Value.Notice;
		foreach (var locale in Resgrid.Localization.SupportedLocales.GetSupportedCultures().Where(locale => locale != "en" && Resgrid.Localization.SupportedLocales.IsComplete(locale)))
		{
			var preview = (await _service.PreviewAsync(Owner, Scope.WrittenTranslation, locale, Stop)).Value;
			preview.Notice.Locale.Should().Be(locale);
			preview.Notice.Text.Should().NotBe(english.Text).And.Contain("Training site").And.Contain("Microsoft Azure Translator");
			preview.Notice.Acknowledgments.Select(ack => ack.Text).Should().NotEqual(english.Acknowledgments.Select(ack => ack.Text));
			(await ApproveAsync(preview)).Value.Notice.Should().BeEquivalentTo(preview.Notice);
		}
	}

	[Test]
	public async Task A_language_without_its_own_disclosure_is_recorded_as_the_English_it_shows()
	{
		var english = (await _service.PreviewAsync(Owner, Scope.WrittenTranslation, "en", Stop)).Value.Notice;
		(await _service.PreviewAsync(Owner, Scope.WrittenTranslation, "nl", Stop)).Value.Notice.Should().BeEquivalentTo(english);
	}

	[Test]
	public async Task A_modified_expired_or_cross_surface_challenge_and_incomplete_acknowledgments_are_refused()
	{
		var preview = await ReviewAsync();
		var keys = Keys(preview);
		(await _service.ApproveAsync(Owner, preview.Challenge, [keys[0], keys[0], keys[2]], Stop)).Error
			.Should().Be(ApprovalError.AcknowledgmentRequired);
		(await _service.ApproveAsync(Owner, "A" + preview.Challenge[1..], keys, Stop)).Error.Should().Be(ApprovalError.InvalidChallenge);
		(await _service.ApproveAsync(Owner with { Surface = HostedDispatchLanguageApprovalSurface.Api }, preview.Challenge, keys, Stop)).Error
			.Should().Be(ApprovalError.InvalidChallenge);
		(await _service.ApproveAsync(Owner with { DepartmentId = DepartmentId + 1 }, preview.Challenge, keys, Stop)).Error
			.Should().Be(ApprovalError.Forbidden);
		_clock.UtcNow = preview.ExpiresOnUtc;
		(await ApproveAsync(preview)).Error.Should().Be(ApprovalError.InvalidChallenge);
		_rows.Should().BeEmpty();
	}

	[Test]
	public async Task Withdrawal_works_after_rollout_or_billing_is_disabled_and_prevents_reusing_older_reviews()
	{
		var previous = await ReviewAsync();
		(await ApproveAsync(previous)).Error.Should().Be(ApprovalError.None);
		var openReview = await ReviewAsync();

		_protection.Setup(x => x.GetPolicyByDepartmentIdAsync(DepartmentId, true))
			.ThrowsAsync(new TimeoutException("Protection state temporarily unavailable."));
		var suspended = await _service.GetAsync(Owner, "en", Stop);
		suspended.Value.RecordedPurposes.Should().Be(Scope.WrittenTranslation);
		suspended.Value.CurrentPurposes.Should().Be(Scope.None);

		HostedDispatchLanguageConfig.Enabled = false;
		_numberAccess.Setup(n => n.HasActiveAddonAsync(DepartmentId)).ReturnsAsync(false);
		var withdrawn = await _service.WithdrawAsync(Owner, 1, Stop);
		withdrawn.Value.Purposes.Should().Be(Scope.None);
		withdrawn.Value.PreviousPurposes.Should().Be(Scope.WrittenTranslation);

		HostedDispatchLanguageConfig.Enabled = true;
		_numberAccess.Setup(n => n.HasActiveAddonAsync(DepartmentId)).ReturnsAsync(true);
		_protection.Setup(x => x.GetPolicyByDepartmentIdAsync(DepartmentId, true)).ReturnsAsync((DepartmentDataProtectionPolicy)null);
		(await ApproveAsync(openReview)).Error.Should().Be(ApprovalError.Conflict);
		(await ApproveAsync(previous)).Error.Should().Be(ApprovalError.Conflict);
		(await _service.GetAsync(Owner, "en", Stop)).Value.CurrentPurposes.Should().Be(Scope.None);
		(await _service.HistoryAsync(Owner, null, Stop)).Value.Select(receipt => receipt.Revision).Should().Equal(2, 1);
	}

	[Test]
	public async Task Withdrawal_invalidates_an_unaccepted_review_and_an_identical_retry_reuses_the_receipt()
	{
		var preview = await ReviewAsync();
		var withdrawn = await _service.WithdrawAsync(Owner, 0, Stop);
		withdrawn.Error.Should().Be(ApprovalError.None);
		(await _service.WithdrawAsync(Owner, 0, Stop)).Value.DecisionId.Should().Be(withdrawn.Value.DecisionId);
		(await ApproveAsync(preview)).Error.Should().Be(ApprovalError.Conflict);
		_rows.Should().ContainSingle();
	}

	[Test]
	public async Task Deployment_changes_and_data_protection_suspend_approval_and_keep_history()
	{
		var beforeChange = await ReviewAsync();
		(await ApproveAsync(beforeChange)).Error.Should().Be(ApprovalError.None);
		Publish(_qualification with { RetentionPolicyReference = "synthetic-retention-002" });
		(await ApproveAsync(beforeChange)).Error.Should().Be(ApprovalError.Conflict);
		(await _service.GetAsync(Owner, "en", Stop)).Value.CurrentPurposes.Should().Be(Scope.None);

		Publish(_qualification);
		_protection.Setup(x => x.GetPolicyByDepartmentIdAsync(DepartmentId, true))
			.ReturnsAsync(new DepartmentDataProtectionPolicy { State = (int)DepartmentDataProtectionState.Enabled, PolicyEpoch = 7 });
		(await _service.PreviewAsync(Owner, Scope.WrittenTranslation, "en", Stop)).Error.Should().Be(ApprovalError.Unavailable);
		(await _service.GetAsync(Owner, "en", Stop)).Value.CurrentPurposes.Should().Be(Scope.None);
		(await _service.HistoryAsync(Owner, null, Stop)).Value.Should().ContainSingle();
	}

	[Test]
	public async Task Replaced_number_approval_and_a_failed_audit_write_cannot_enable_processing()
	{
		var preview = await ReviewAsync();
		_numbers.Setup(n => n.GetForDepartmentAsync(DepartmentId, It.IsAny<string>())).ReturnsAsync(new DepartmentPhoneNumber
		{
			DepartmentId = DepartmentId, DepartmentPhoneNumberId = "replacement", Status = (int)DepartmentPhoneNumberStatuses.Active,
			PhoneNumber = "+15555550101", SmsCapable = true, SmsIntakeEnabled = true
		});
		(await ApproveAsync(preview)).Error.Should().Be(ApprovalError.Unavailable);

		Publish(_qualification with { NumberId = "replacement" });
		var replacement = await ReviewAsync();
		_repository.Setup(r => r.TryAppendAsync(It.IsAny<HostedDispatchLanguageApprovalRow>(), OwnerId, "replacement", Stop))
			.ThrowsAsync(new InvalidOperationException("Audit storage unavailable."));
		(await ApproveAsync(replacement)).Error.Should().Be(ApprovalError.Unavailable);
		(await _service.GetAsync(Owner, "en", Stop)).Value.CurrentPurposes.Should().Be(Scope.None);
		_rows.Should().BeEmpty();
	}

	[Test]
	public void Delegated_identity_cannot_act_as_the_managing_member()
	{
		var identity = new ClaimsIdentity([
			new Claim(ClaimTypes.PrimarySid, OwnerId), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
		], "synthetic-cookie");
		HostedDispatchLanguageApprovalActor.FromPrincipal(new ClaimsPrincipal(identity), Owner.Surface).Should().Be(Owner);
		identity.AddClaim(new Claim("act", "{\"sub\":\"support-principal\"}"));
		HostedDispatchLanguageApprovalActor.FromPrincipal(new ClaimsPrincipal(identity), Owner.Surface).Should().BeNull();
	}

	[Test]
	public void General_Resgrid_user_claims_with_department_name_in_Actor_claim_resolve_actor_on_web_and_api()
	{
		var identity = new ClaimsIdentity("Cookies");
		ClaimsLogic.AddGeneralClaims(identity, "owner", OwnerId, "Managing Member", DepartmentId,
			"Cedar Valley Fire & Rescue", "owner@example.com", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
		identity.FindFirst(ClaimTypes.Actor)?.Value.Should().Be("Cedar Valley Fire & Rescue");

		var principal = new ClaimsPrincipal(identity);
		HostedDispatchLanguageApprovalActor.FromPrincipal(principal, HostedDispatchLanguageApprovalSurface.Web)
			.Should().Be(new HostedDispatchLanguageApprovalActor(DepartmentId, OwnerId, HostedDispatchLanguageApprovalSurface.Web));
		HostedDispatchLanguageApprovalActor.FromPrincipal(principal, HostedDispatchLanguageApprovalSurface.Api)
			.Should().Be(new HostedDispatchLanguageApprovalActor(DepartmentId, OwnerId, HostedDispatchLanguageApprovalSurface.Api));
	}

	[Test]
	public void ClaimsIdentity_Actor_impersonation_and_non_interactive_principals_are_rejected()
	{
		var delegatedIdentity = new ClaimsIdentity("Cookies")
		{
			Actor = new ClaimsIdentity([new Claim(ClaimTypes.PrimarySid, "support-user")], "Cookies")
		};
		ClaimsLogic.AddGeneralClaims(delegatedIdentity, "owner", OwnerId, "Managing Member", DepartmentId,
			"Cedar Valley Fire & Rescue", "owner@example.com", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
		HostedDispatchLanguageApprovalActor.FromPrincipal(new ClaimsPrincipal(delegatedIdentity), Owner.Surface).Should().BeNull();

		foreach (var claimType in new[] { "act", "impersonator", "impersonated" })
		{
			var impersonated = new ClaimsIdentity("Cookies");
			ClaimsLogic.AddGeneralClaims(impersonated, "owner", OwnerId, "Managing Member", DepartmentId,
				"Cedar Valley Fire & Rescue", "owner@example.com", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
			impersonated.AddClaim(new Claim(claimType, "support-user"));
			HostedDispatchLanguageApprovalActor.FromPrincipal(new ClaimsPrincipal(impersonated), Owner.Surface).Should().BeNull();
		}

		var apiKeyIdentity = DepartmentApiKeyAuthHandler.BuildIdentity(new DepartmentApiKeyAuthenticationResult
		{
			Status = DepartmentApiKeyAuthenticationStatus.Success,
			ApiKey = new DepartmentApiKey { DepartmentApiKeyId = "key-1", Name = "CAD Sync" },
			Department = new Department { DepartmentId = DepartmentId, Name = "Cedar Valley Fire & Rescue", ManagingUserId = OwnerId },
			Scopes = [DepartmentApiKeyScopes.CallsRead]
		});
		HostedDispatchLanguageApprovalActor.FromPrincipal(new ClaimsPrincipal(apiKeyIdentity), HostedDispatchLanguageApprovalSurface.Api)
			.Should().BeNull();

		var serviceAccount = new ClaimsIdentity("SystemApiKey");
		ClaimsLogic.AddGeneralClaims(serviceAccount, "owner", OwnerId, "Managing Member", DepartmentId,
			"Cedar Valley Fire & Rescue", "owner@example.com", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
		serviceAccount.AddClaim(new Claim(ResgridClaimTypes.Data.ServiceAccount, "true"));
		HostedDispatchLanguageApprovalActor.FromPrincipal(new ClaimsPrincipal(serviceAccount), HostedDispatchLanguageApprovalSurface.Api)
			.Should().BeNull();
	}

	[Test]
	public async Task HasWithdrawalSinceAsync_handles_max_revision_without_overflow()
	{
		var seenBeforeRevision = new List<int?>();
		_repository.Setup(r => r.ReadAsync(DepartmentId, It.IsAny<int?>(), It.IsAny<int>(), Stop))
			.Callback<int, int?, int, CancellationToken>((_, before, _, _) => seenBeforeRevision.Add(before))
			.ReturnsAsync([]);

		(await _service.HasWithdrawalSinceAsync(DepartmentId, int.MaxValue - 1, int.MaxValue, Stop)).Should().BeTrue();
		seenBeforeRevision.Should().Equal([null]);
	}

	private static void Publish(HostedDispatchLanguageQualification qualification) =>
		HostedDispatchLanguageConfig.ApprovedDeploymentsJson = JsonSerializer.Serialize(new[] { qualification });

	private async Task<HostedDispatchLanguageApprovalPreview> ReviewAsync()
	{
		var result = await _service.PreviewAsync(Owner, Scope.WrittenTranslation, "es-MX", Stop);
		result.Error.Should().Be(ApprovalError.None);
		return result.Value;
	}

	private Task<HostedDispatchLanguageApprovalResult<HostedDispatchLanguageReceipt>> ApproveAsync(HostedDispatchLanguageApprovalPreview preview) =>
		_service.ApproveAsync(Owner, preview.Challenge, Keys(preview), Stop);

	private static string[] Keys(HostedDispatchLanguageApprovalPreview preview) => preview.Notice.Acknowledgments.Select(item => item.Key).ToArray();

	private sealed class TestClock : TimeProvider
	{
		internal DateTimeOffset UtcNow { get; set; } = new(2026, 12, 9, 18, 0, 0, TimeSpan.Zero);
		public override DateTimeOffset GetUtcNow() => UtcNow;
	}
}
