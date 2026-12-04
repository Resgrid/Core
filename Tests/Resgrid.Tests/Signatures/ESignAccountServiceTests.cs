using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services.Signatures;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Signatures
{
	/// <summary>
	/// Which e-sign token a department signs with (plan §22.3 as amended 2026-12-04): an active operator-set override, else the
	/// cluster's shared platform token; each request keeps the source it was created with.
	/// </summary>
	[TestFixture]
	public class ESignAccountServiceTests
	{
		private const int Dept = 41;
		private const int OtherDept = 42;

		private string _platformToken;
		private Mock<IESignProviderAccountsRepository> _accounts;
		private Mock<IESignProvider> _provider;
		private Mock<IEncryptionService> _encryption;
		private ESignAccountService _service;
		private ESignProviderAccount _override;

		[SetUp]
		public void SetUp()
		{
			_platformToken = ESignConfig.PlatformApiToken;
			ESignConfig.PlatformApiToken = "api_shared";

			_override = null;
			_accounts = new Mock<IESignProviderAccountsRepository>();
			_accounts.Setup(x => x.GetForDepartmentAsync(It.IsAny<int>(), (int)ESignProviderKinds.Documenso))
				.ReturnsAsync((int d, int k) => _override != null && _override.DepartmentId == d ? _override : null);
			_accounts.Setup(x => x.GetByIdAsync(It.IsAny<object>()))
				.ReturnsAsync((object id) => _override != null && _override.ESignProviderAccountId == (int)id ? _override : null);

			_provider = new Mock<IESignProvider>();
			_provider.SetupGet(x => x.IsAvailable).Returns(true);

			_encryption = new Mock<IEncryptionService>();
			_encryption.Setup(x => x.DecryptForDepartment(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>()))
				.Returns((string cipher, int d, string code) => cipher.StartsWith("enc:") ? cipher.Substring(4) : throw new InvalidOperationException("bad cipher"));

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(x => x.GetDepartmentByIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync((int d, bool b) => new Department { DepartmentId = d, Code = "C" + d });

			_service = new ESignAccountService(_accounts.Object, _encryption.Object, departments.Object, _provider.Object, Mock.Of<IEventAggregator>());
		}

		[TearDown]
		public void TearDown()
		{
			ESignConfig.PlatformApiToken = _platformToken;
		}

		private void GiveOverride(bool active = true, string cipher = "enc:api_dept", int departmentId = Dept) =>
			_override = new ESignProviderAccount { ESignProviderAccountId = 7, DepartmentId = departmentId, ProviderKind = 1, ApiTokenEncrypted = cipher, IsActive = active };

		[Test]
		public async Task Without_an_override_a_department_uses_the_shared_team()
		{
			(await _service.GetSourceAsync(Dept)).Should().Be(ESignCredentialSources.Platform);

			var credential = await _service.ResolveForNewRequestAsync(Dept);

			credential.ApiToken.Should().Be("api_shared");
			credential.AccountId.Should().BeNull();
		}

		[Test]
		public async Task An_active_override_wins_over_the_shared_team()
		{
			GiveOverride();

			(await _service.GetSourceAsync(Dept)).Should().Be(ESignCredentialSources.Override);
			var credential = await _service.ResolveForNewRequestAsync(Dept);

			credential.ApiToken.Should().Be("api_dept");
			credential.AccountId.Should().Be(7);
		}

		[Test]
		public async Task An_inactive_override_sends_new_requests_to_the_shared_team()
		{
			GiveOverride(active: false);

			(await _service.GetSourceAsync(Dept)).Should().Be(ESignCredentialSources.Platform);
			(await _service.ResolveForNewRequestAsync(Dept)).AccountId.Should().BeNull();
		}

		[Test]
		public async Task An_active_override_that_cannot_be_decrypted_refuses_rather_than_falling_back()
		{
			GiveOverride(cipher: "garbage");

			(await _service.ResolveForNewRequestAsync(Dept)).Should().BeNull("the operator chose that team for the department");
		}

		[Test]
		public async Task Without_a_shared_token_only_departments_with_their_own_team_can_sign_by_link()
		{
			ESignConfig.PlatformApiToken = " ";

			(await _service.GetSourceAsync(Dept)).Should().Be(ESignCredentialSources.None);
			(await _service.ResolveForNewRequestAsync(Dept)).Should().BeNull();

			GiveOverride();
			(await _service.GetSourceAsync(Dept)).Should().Be(ESignCredentialSources.Override);
		}

		[Test]
		public async Task Without_the_platform_nothing_is_available()
		{
			_provider.SetupGet(x => x.IsAvailable).Returns(false);
			GiveOverride();

			(await _service.GetSourceAsync(Dept)).Should().Be(ESignCredentialSources.None);
		}

		[Test]
		public async Task A_request_uses_its_pinned_account_even_after_the_override_is_switched_off()
		{
			GiveOverride(active: false);

			(await _service.GetApiTokenForRequestAsync(new SignatureRequestRecord { SignatureRequestId = 1, DepartmentId = Dept, ESignProviderAccountId = 7 }))
				.Should().Be("api_dept");
			(await _service.GetApiTokenForRequestAsync(new SignatureRequestRecord { SignatureRequestId = 2, DepartmentId = Dept, ESignProviderAccountId = null }))
				.Should().Be("api_shared");
		}

		[Test]
		public async Task A_request_never_uses_another_departments_account()
		{
			GiveOverride(departmentId: OtherDept);

			(await _service.GetApiTokenForRequestAsync(new SignatureRequestRecord { SignatureRequestId = 1, DepartmentId = Dept, ESignProviderAccountId = 7 }))
				.Should().BeNull();
		}

		[Test]
		public async Task A_request_pinned_to_a_removed_account_has_no_token()
		{
			(await _service.GetApiTokenForRequestAsync(new SignatureRequestRecord { SignatureRequestId = 1, DepartmentId = Dept, ESignProviderAccountId = 7 }))
				.Should().BeNull("falling back to the shared team would ask the wrong team for the envelope");
		}

		[Test]
		public async Task The_token_check_asks_the_platform_with_the_shared_token_only()
		{
			_provider.Setup(x => x.CheckTokenAsync("api_shared", It.IsAny<CancellationToken>())).ReturnsAsync(false);

			(await _service.CheckPlatformTokenAsync()).Should().BeFalse();

			ESignConfig.PlatformApiToken = "";
			(await _service.CheckPlatformTokenAsync()).Should().BeNull();
			_provider.Verify(x => x.CheckTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once());
		}

		[Test]
		public async Task A_platform_that_cannot_be_reached_is_not_reported_as_a_refused_token()
		{
			_provider.Setup(x => x.CheckTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));

			(await _service.CheckPlatformTokenAsync()).Should().BeNull();
		}

		[Test]
		public async Task Worker_90_checks_the_shared_token_at_most_once_an_hour()
		{
			SignaturesLogic.ResetPlatformTokenCheck();
			var accounts = new Mock<IESignAccountService>();
			accounts.Setup(x => x.CheckPlatformTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
			var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

			(await SignaturesLogic.CheckPlatformTokenAsync(accounts.Object, now)).Should().BeTrue();
			(await SignaturesLogic.CheckPlatformTokenAsync(accounts.Object, now.AddMinutes(59))).Should().BeNull();
			(await SignaturesLogic.CheckPlatformTokenAsync(accounts.Object, now.AddMinutes(61))).Should().BeTrue();

			accounts.Verify(x => x.CheckPlatformTokenAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
			SignaturesLogic.ResetPlatformTokenCheck();
		}
	}
}
