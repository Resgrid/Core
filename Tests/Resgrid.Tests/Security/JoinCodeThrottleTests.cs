using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Config;
using Resgrid.Model.Providers;
using Resgrid.Services;
using Resgrid.Tests.Security.Live;

namespace Resgrid.Tests.Security
{
	/// <summary>
	/// A department's join code is four characters: wrong codes are limited per account, per address and per target department.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class JoinCodeThrottleTests
	{
		private (int User, int Ip, int Department) _saved;
		private JoinCodeThrottle _throttle;

		[SetUp]
		public void SetUp()
		{
			_saved = (SessionSecurityConfig.JoinCodeFailuresPerUserPerHour, SessionSecurityConfig.JoinCodeFailuresPerIpPerHour, SessionSecurityConfig.JoinCodeFailuresPerDepartmentPerDay);
			(SessionSecurityConfig.JoinCodeFailuresPerUserPerHour, SessionSecurityConfig.JoinCodeFailuresPerIpPerHour, SessionSecurityConfig.JoinCodeFailuresPerDepartmentPerDay) = (2, 3, 4);
			_throttle = new JoinCodeThrottle(new InMemoryCacheProvider());
		}

		[TearDown]
		public void TearDown() =>
			(SessionSecurityConfig.JoinCodeFailuresPerUserPerHour, SessionSecurityConfig.JoinCodeFailuresPerIpPerHour, SessionSecurityConfig.JoinCodeFailuresPerDepartmentPerDay) = _saved;

		[Test]
		public async Task One_account_is_stopped_whichever_department_and_address_it_tries()
		{
			(await _throttle.TryAcquireAsync("user", "10.0.0.1", 1)).Should().BeTrue();
			(await _throttle.TryAcquireAsync("user", "10.0.0.2", 2)).Should().BeTrue();
			(await _throttle.TryAcquireAsync("user", "10.0.0.3", 3)).Should().BeFalse();
			(await _throttle.TryAcquireAsync("someone-else", "10.0.0.4", 3)).Should().BeTrue();
		}

		[Test]
		public async Task One_address_is_stopped_whichever_account_it_uses()
		{
			for (var i = 0; i < 3; i++)
				(await _throttle.TryAcquireAsync($"user-{i}", "10.0.0.1", i)).Should().BeTrue();

			(await _throttle.TryAcquireAsync("user-9", "10.0.0.1", 9)).Should().BeFalse();
		}

		[Test]
		public async Task One_department_is_closed_to_guesses_from_many_accounts()
		{
			for (var i = 0; i < 4; i++)
				(await _throttle.TryAcquireAsync($"user-{i}", $"10.0.0.{i}", 7)).Should().BeTrue();

			(await _throttle.TryAcquireAsync("user-9", "10.0.0.9", 7)).Should().BeFalse();
			(await _throttle.TryAcquireAsync("user-9", "10.0.0.9", 8)).Should().BeTrue("other departments are not affected");
		}

		[Test]
		public async Task A_blocked_account_cannot_use_up_a_departments_allowance()
		{
			for (var i = 0; i < 10; i++)
				await _throttle.TryAcquireAsync("attacker", "10.0.0.1", 7);

			(await _throttle.TryAcquireAsync("member", "10.0.0.2", 7)).Should().BeTrue();
		}

		[Test]
		public async Task Right_codes_cost_nothing()
		{
			for (var i = 0; i < 10; i++)
			{
				(await _throttle.TryAcquireAsync("user", "10.0.0.1", 7)).Should().BeTrue();
				await _throttle.ReleaseAsync("user", "10.0.0.1", 7);
			}
		}

		[Test]
		public async Task A_cache_failure_does_not_stop_people_joining()
		{
			var broken = new Mock<ICacheProvider>();
			broken.Setup(c => c.IncrementAsync(It.IsAny<string>(), It.IsAny<System.TimeSpan>())).ThrowsAsync(new System.InvalidOperationException("down"));

			(await new JoinCodeThrottle(broken.Object).TryAcquireAsync("user", "10.0.0.1", 7)).Should().BeTrue();
		}
	}
}
