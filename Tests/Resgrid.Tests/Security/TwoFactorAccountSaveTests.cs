using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Stores;
using Resgrid.Workers.Framework;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// Identity validates the username and email on every save. An account whose address another account shares (or that has none)
	/// must still be able to use its recovery codes and change its two-factor settings; the rules apply when either is changed.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class TwoFactorAccountSaveTests
	{
		private const string Shared = "shared@example.com";
		private string _key, _salt;
		private Dictionary<string, IdentityUser> _rows;
		private InMemoryUserMfaStateRepository _state;
		private UserManager<IdentityUser> _users;

		[SetUp]
		public void SetUp()
		{
			(_key, _salt) = (SecurityConfig.EncryptionKey, SecurityConfig.EncryptionSaltValue);
			SecurityConfig.EncryptionKey = "unit-test-master-key-0123456789ab";
			SecurityConfig.EncryptionSaltValue = "unit-test-salt";

			_rows = new Dictionary<string, IdentityUser>();
			Save(User("first", "first.member", Shared));
			Save(User("second", "second.member", Shared));

			var rows = new Mock<IIdentityUserRepository>();
			rows.Setup(r => r.GetByIdAsync(It.IsAny<string>())).ReturnsAsync((string id) => _rows.TryGetValue(id, out var row) ? Copy(row) : null);
			rows.Setup(r => r.GetByEmailAsync(It.IsAny<string>())).ReturnsAsync((string email) => Find(row => row.Email, email));
			rows.Setup(r => r.GetByUserNameAsync(It.IsAny<string>())).ReturnsAsync((string name) => Find(row => row.UserName, name));
			rows.Setup(r => r.UpdateAsync(It.IsAny<IdentityUser>(), It.IsAny<CancellationToken>()))
				.Callback((IdentityUser user, CancellationToken _) => Save(user)).ReturnsAsync(true);

			_state = new InMemoryUserMfaStateRepository();
			_users = Manager(rows.Object, new ResgridUserValidator());
		}

		[TearDown]
		public void TearDown()
		{
			_users.Dispose();
			(SecurityConfig.EncryptionKey, SecurityConfig.EncryptionSaltValue) = (_key, _salt);
		}

		private UserManager<IdentityUser> Manager(IIdentityUserRepository rows, IUserValidator<IdentityUser> validator) =>
			new(new IdentityUserStore(Mock.Of<IConnectionProvider>(), rows, Mock.Of<IUnitOfWork>(), _state), Options.Create(WorkerIdentityModule.Create()),
				new PasswordHasher<IdentityUser>(), new[] { validator }, Array.Empty<IPasswordValidator<IdentityUser>>(), new UpperInvariantLookupNormalizer(),
				new IdentityErrorDescriber(), null, NullLogger<UserManager<IdentityUser>>.Instance);

		private static IdentityUser User(string id, string name, string email) => new() { Id = id, UserName = name, Email = email, SecurityStamp = "stamp" };

		private static IdentityUser Copy(IdentityUser user) => new()
		{
			Id = user.Id, UserName = user.UserName, Email = user.Email, SecurityStamp = user.SecurityStamp, TwoFactorEnabled = user.TwoFactorEnabled,
			AccessFailedCount = user.AccessFailedCount
		};

		private void Save(IdentityUser user) => _rows[user.Id] = Copy(user);

		private IdentityUser Find(Func<IdentityUser, string> field, string value) =>
			_rows.Values.Where(row => string.Equals(field(row), value, StringComparison.OrdinalIgnoreCase)).Select(Copy).FirstOrDefault();

		[TestCase(Shared, "second.member", TestName = "An_account_that_shares_its_address_uses_its_recovery_codes")]
		[TestCase(null, "second.member", TestName = "An_account_without_an_address_uses_its_recovery_codes")]
		[TestCase("not an address", "second.member", TestName = "An_account_with_a_malformed_address_uses_its_recovery_codes")]
		[TestCase("second@example.com", "second+member", TestName = "An_account_with_an_older_username_uses_its_recovery_codes")]
		public async Task Recovery_codes_work_whatever_the_stored_profile_holds(string email, string username)
		{
			Save(User("second", username, email));
			var user = await _users.FindByIdAsync("second");

			(await _users.SetTwoFactorEnabledAsync(user, true)).Succeeded.Should().BeTrue();
			var codes = await AuthenticatorSetup.NewRecoveryCodesAsync(_users, user);
			codes.Should().HaveCount(TwoFactorConfig.DefaultRecoveryCodeCount);

			(await _users.RedeemTwoFactorRecoveryCodeAsync(user, codes[0])).Succeeded.Should().BeTrue();
			(await _users.RedeemTwoFactorRecoveryCodeAsync(user, codes[0])).Succeeded.Should().BeFalse("a code is single-use");
			(await _users.AccessFailedAsync(user)).Succeeded.Should().BeTrue("failed codes must count toward the lockout");
			_rows["second"].AccessFailedCount.Should().Be(1);

			(await _users.SetTwoFactorEnabledAsync(user, false)).Succeeded.Should().BeTrue();
			_rows["second"].TwoFactorEnabled.Should().BeFalse();
		}

		[Test]
		public async Task A_changed_address_or_username_still_follows_the_rules()
		{
			Save(User("second", "second.member", "second@example.com"));

			(await _users.SetEmailAsync(await _users.FindByIdAsync("second"), Shared)).Errors.Select(e => e.Code).Should().Equal("DuplicateEmail");
			(await _users.SetUserNameAsync(await _users.FindByIdAsync("second"), "first.member")).Errors.Select(e => e.Code).Should().Equal("DuplicateUserName");
			(await _users.SetUserNameAsync(await _users.FindByIdAsync("second"), "bad/name")).Errors.Select(e => e.Code).Should().Equal("InvalidUserName");
			(await _users.UpdateAsync(User("new", "brand.new", Shared))).Errors.Select(e => e.Code).Should().Equal("DuplicateEmail");
			(await _users.SetEmailAsync(await _users.FindByIdAsync("second"), "other@example.com")).Succeeded.Should().BeTrue();
		}

		[Test]
		public async Task Codes_that_could_not_be_saved_are_a_fault_not_an_empty_list()
		{
			var rows = new Mock<IIdentityUserRepository>();
			rows.Setup(r => r.UpdateAsync(It.IsAny<IdentityUser>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
			rows.Setup(r => r.GetByIdAsync("second")).ReturnsAsync(() => Copy(_rows["second"]));
			using var users = Manager(rows.Object, new ResgridUserValidator());

			await FluentActions.Awaiting(() => AuthenticatorSetup.NewRecoveryCodesAsync(users, Copy(_rows["second"]))).Should().ThrowAsync<InvalidOperationException>();
		}

		[TestCase("Web/Resgrid.Web/Startup.cs")]
		[TestCase("Web/Resgrid.Web.Services/Startup.cs")]
		[TestCase("Web/Resgrid.Web.Eventing/Startup.cs")]
		[TestCase("Tools/Resgrid.Console/Program.cs")]
		[TestCase("Workers/Resgrid.Workers.Framework/WorkerIdentityModule.cs")]
		public void Every_host_uses_only_this_validator(string file)
		{
			var source = File.ReadAllText(Path.Combine(RepositoryRoot(), file));

			source.Should().NotContain("<UserValidator<").And.Contain("ResgridUserValidator");
			var identity = source.IndexOf("services.AddIdentity<Model", StringComparison.Ordinal);
			if (identity >= 0)
				source.IndexOf("ResgridUserValidator>()", StringComparison.Ordinal).Should().BeInRange(0, identity, "AddIdentity adds its own validator when there is none yet");
		}

		private static string RepositoryRoot([CallerFilePath] string path = "") =>
			Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "..", ".."));
	}
}
