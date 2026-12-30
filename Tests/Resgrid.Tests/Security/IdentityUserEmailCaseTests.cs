using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Stores;
using IdentityUser = Resgrid.Model.Identity.IdentityUser;

namespace Resgrid.Tests.Security
{
	/// <summary>UserManager normalizes the address on every save; the address people see must keep the case they typed.</summary>
	[TestFixture]
	public class IdentityUserEmailCaseTests
	{
		private const string Typed = "Jane.Doe@Example.com";
		private const string Normalized = "JANE.DOE@EXAMPLE.COM";

		private string _savedEmail, _savedNormalizedEmail;
		private IdentityUserStore _store;
		private UserManager<IdentityUser> _users;

		[SetUp]
		public void SetUp()
		{
			_savedEmail = _savedNormalizedEmail = null;
			var repository = new Mock<IIdentityUserRepository>();
			repository.Setup(r => r.InsertAsync(It.IsAny<IdentityUser>(), It.IsAny<CancellationToken>()))
				.Callback((IdentityUser user, CancellationToken _) => Save(user)).ReturnsAsync((IdentityUser user, CancellationToken _) => user.Id);
			repository.Setup(r => r.UpdateAsync(It.IsAny<IdentityUser>(), It.IsAny<CancellationToken>()))
				.Callback((IdentityUser user, CancellationToken _) => Save(user)).ReturnsAsync(true);

			_store = new IdentityUserStore(Mock.Of<IConnectionProvider>(), repository.Object, Mock.Of<IUnitOfWork>(), new InMemoryUserMfaStateRepository());
			_users = new UserManager<IdentityUser>(_store, Options.Create(new IdentityOptions()), new PasswordHasher<IdentityUser>(),
				Array.Empty<IUserValidator<IdentityUser>>(), Array.Empty<IPasswordValidator<IdentityUser>>(), new UpperInvariantLookupNormalizer(),
				new IdentityErrorDescriber(), null, NullLogger<UserManager<IdentityUser>>.Instance);
		}

		[TearDown]
		public void TearDown() => _users.Dispose();

		private void Save(IdentityUser user)
		{
			_savedEmail = user.Email;
			_savedNormalizedEmail = user.NormalizedEmail;
		}

		[Test]
		public async Task A_new_account_keeps_the_address_as_typed()
		{
			(await _users.CreateAsync(new IdentityUser("jane") { Email = Typed })).Succeeded.Should().BeTrue();

			_savedEmail.Should().Be(Typed);
			_savedNormalizedEmail.Should().Be(Normalized);
		}

		[Test]
		public async Task A_changed_address_is_saved_as_typed()
		{
			var user = new IdentityUser("jane") { Email = "old@example.com", NormalizedEmail = "OLD@EXAMPLE.COM" };

			(await _users.SetEmailAsync(user, Typed)).Succeeded.Should().BeTrue();

			_savedEmail.Should().Be(Typed);
			_savedNormalizedEmail.Should().Be(Normalized);
		}

		[Test]
		public async Task Any_other_save_leaves_the_address_alone()
		{
			// Every save goes through the same normalization, a failed sign-in count included.
			var user = new IdentityUser("jane") { Email = Typed, SecurityStamp = "stamp" };

			(await _users.UpdateAsync(user)).Succeeded.Should().BeTrue();

			_savedEmail.Should().Be(Typed);
			_savedNormalizedEmail.Should().Be(Normalized);
		}

		[Test]
		public async Task An_account_without_an_address_still_saves()
		{
			(await _users.UpdateAsync(new IdentityUser("jane") { SecurityStamp = "stamp" })).Succeeded.Should().BeTrue();

			_savedEmail.Should().BeNull();
			_savedNormalizedEmail.Should().BeNull();
		}

		[Test]
		public async Task The_normalized_address_follows_the_address_when_the_stored_one_is_missing_or_old()
		{
			var user = new IdentityUser("jane") { Email = Typed, NormalizedEmail = "OLD@EXAMPLE.COM" };

			(await _store.GetNormalizedEmailAsync(user, CancellationToken.None)).Should().Be(Normalized);
			(await _store.GetNormalizedEmailAsync(new IdentityUser("jane"), CancellationToken.None)).Should().BeNull();
		}
	}
}
