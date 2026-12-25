using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// What a department gets when the Billing API answers and when it does not: an outage must neither cut a paying department down to
	/// the free plan for days nor hold back a dispatch, and a department billing says has no plan gets no paid texts.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class PlanAccessWithoutBillingTests
	{
		private const int Dept = 52;

		private bool _cacheEnabled, _doNotBroadcast, _redirectHomeToLogin;
		private Mock<ISubscriptionsService> _subscriptions;
		private Mock<ICacheProvider> _cache;
		private Dictionary<string, DepartmentLimits> _cachedLimits;
		private Dictionary<string, string> _cachedStrings;
		private LimitsService _limits;

		[SetUp]
		public void SetUp()
		{
			_cacheEnabled = Resgrid.Config.SystemBehaviorConfig.CacheEnabled;
			_doNotBroadcast = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			_redirectHomeToLogin = Resgrid.Config.SystemBehaviorConfig.RedirectHomeToLogin;
			Resgrid.Config.SystemBehaviorConfig.RedirectHomeToLogin = false; // true (self-hosted) means no plan limits at all
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;

			_subscriptions = new Mock<ISubscriptionsService>();
			_cachedLimits = new Dictionary<string, DepartmentLimits>();
			_cachedStrings = new Dictionary<string, string>();

			// As the Redis provider: a value is kept, a null is not.
			_cache = new Mock<ICacheProvider>();
			_cache.Setup(c => c.RetrieveAsync(It.IsAny<string>(), It.IsAny<Func<Task<DepartmentLimits>>>(), It.IsAny<TimeSpan>()))
				.Returns(async (string key, Func<Task<DepartmentLimits>> read, TimeSpan _) =>
				{
					if (_cachedLimits.TryGetValue(key, out var cached))
						return cached;

					var value = await read();
					if (value != null)
						_cachedLimits[key] = value;

					return value;
				});
			_cache.Setup(c => c.GetStringAsync(It.IsAny<string>())).ReturnsAsync((string key) => _cachedStrings.TryGetValue(key, out var value) ? value : null);
			_cache.Setup(c => c.SetStringAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>()))
				.ReturnsAsync((string key, string value, TimeSpan _) => { _cachedStrings[key] = value; return true; });

			_limits = new LimitsService(_subscriptions.Object, _cache.Object);
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = _cacheEnabled;
			Resgrid.Config.SystemBehaviorConfig.RedirectHomeToLogin = _redirectHomeToLogin;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = _doNotBroadcast;
		}

		private void BillingAnswers(int entities, int users, int units)
		{
			_subscriptions.Setup(s => s.GetPlanCountsForDepartmentAsync(Dept)).ReturnsAsync(new DepartmentPlanCount { UsersCount = users, UnitsCount = units });
			_subscriptions.Setup(s => s.GetCurrentPlanForDepartmentIfKnownAsync(Dept)).ReturnsAsync(new Plan
			{
				PlanId = 36,
				PlanLimits = new List<PlanLimit> { new PlanLimit { LimitType = (int)PlanLimitTypes.Entities, LimitValue = entities } }
			});
		}

		[Test]
		public async Task An_outage_gives_stand_in_limits_that_are_never_cached()
		{
			var during = await _limits.GetLimitsForEntityPlanWithFallbackAsync(Dept);

			during.IsUnknown.Should().BeTrue();
			during.IsOverLimit().Should().BeFalse("a stand-in never cuts a list short");
			_cachedLimits.Should().BeEmpty();

			BillingAnswers(entities: 200, users: 90, units: 20);
			_cachedStrings.Clear(); // the one-minute marker ran out

			var after = await _limits.GetLimitsForEntityPlanWithFallbackAsync(Dept);
			after.IsUnknown.Should().BeFalse();
			after.PersonnelLimit.Should().Be(200);
		}

		[Test]
		public async Task Limits_cached_under_the_old_key_are_not_read()
		{
			_cachedLimits["DepartmentPlanLimits_" + Dept] = new DepartmentLimits { PersonnelLimit = 10, UnitsLimit = 10, PersonnelCount = 10, UnitsCount = 10 };
			BillingAnswers(entities: 200, users: 90, units: 20);

			(await _limits.GetLimitsForEntityPlanWithFallbackAsync(Dept)).PersonnelLimit.Should().Be(200);
		}

		[TestCase(40, 9, true)]
		[TestCase(40, 10, false)]
		[TestCase(48, 2, false)]
		public async Task On_an_entity_plan_a_new_unit_counts_against_the_total_shared_with_members(int users, int units, bool allowed)
		{
			BillingAnswers(entities: 50, users, units);

			(await _limits.CanDepartmentAddNewUnit(Dept)).Should().Be(allowed);
		}

		[Test]
		public async Task A_unit_is_not_added_while_billing_cannot_be_asked()
		{
			(await _limits.CanDepartmentAddNewUnit(Dept)).Should().BeFalse();
		}

		[Test]
		public async Task Without_a_billing_api_texts_and_calls_are_included()
		{
			var url = Resgrid.Config.SystemBehaviorConfig.BillingApiBaseUrl;
			try
			{
				Resgrid.Config.SystemBehaviorConfig.BillingApiBaseUrl = "";
				var service = new SubscriptionsService(null, null, null, null, null, null, null, null);

				(await service.GetTextAndVoiceAccessAsync(Dept)).Should().Be(TextAndVoiceAccess.Included);
			}
			finally
			{
				Resgrid.Config.SystemBehaviorConfig.BillingApiBaseUrl = url;
			}
		}

		[TestCase(TextAndVoiceAccess.NotIncluded, false)]
		[TestCase(TextAndVoiceAccess.Included, true)]
		[TestCase(TextAndVoiceAccess.Unknown, true)]
		public async Task A_text_goes_out_unless_billing_says_the_plan_has_none(TextAndVoiceAccess access, bool sent)
		{
			var texts = new Mock<ITextMessageProvider>();
			var emails = new Mock<IEmailSender>();
			_subscriptions.Setup(s => s.GetTextAndVoiceAccessAsync(Dept)).ReturnsAsync(access);
			var sms = new SmsService(Mock.Of<IUserProfileService>(), Mock.Of<IGeoLocationProvider>(), texts.Object, Mock.Of<IDepartmentSettingsService>(),
				emails.Object, _subscriptions.Object, _cache.Object, Mock.Of<IPhoneNumberProcesserProvider>());
			var profile = new UserProfile
			{
				UserId = "user-1", MobileNumber = "+12705550101", MobileCarrier = (int)MobileCarriers.Verizon, MobileNumberVerified = true,
				SendSms = true, SendMessageSms = true, SendNotificationSms = true
			};

			// The flags are the member's own and stay on after a downgrade: the plan has to be asked on every kind of text.
			await sms.SendTextAsync("user-1", "Title", "Body", Dept, "+15555550100", profile);
			await sms.SendNotificationAsync("user-1", Dept, "Body", "+15555550100", profile);
			await sms.SendCallAsync(new Call { Name = "Fire", NatureOfCall = "Smoke", Address = "1 Main St" }, new CallDispatch { UserId = "user-1" },
				"+15555550100", Dept, profile, "1 Main St");

			var handedOver = texts.Invocations.Count(x => x.Method.Name == nameof(ITextMessageProvider.SendTextMessage)) + emails.Invocations.Count;
			if (sent)
				handedOver.Should().BeGreaterThanOrEqualTo(3);
			else
				handedOver.Should().Be(0);
		}
	}

	[TestFixture, NonParallelizable]
	public class DispatchChannelIsolationTests : CommunicationServiceTests.with_the_communication_service
	{
		private const string UserId = "user-1";
		private bool _doNotBroadcast;

		[SetUp]
		public void AllowBroadcast()
		{
			_doNotBroadcast = Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast;
			Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = false;
		}

		[TearDown]
		public void RestoreBroadcast() => Resgrid.Config.SystemBehaviorConfig.DoNotBroadcast = _doNotBroadcast;

		private static UserProfile Member() => new UserProfile
		{
			UserId = UserId, SendSms = true, SendEmail = true, VoiceForCall = true, VoiceCallMobile = true, MobileNumberVerified = true, EmailVerified = true,
			MobileNumber = "+12705550101"
		};

		private Task DispatchAsync() => _communicationService.SendCallAsync(new Call { CallId = 9, DepartmentId = 1, Name = "Fire", NatureOfCall = "Smoke", Address = "1 Main St" },
			new CallDispatch { UserId = UserId }, "+15555550100", 1, Member(), "1 Main St");

		[Test]
		public async Task A_failed_text_and_email_do_not_cost_the_member_the_phone_call()
		{
			_smsServiceMock.Setup(x => x.SendCallAsync(It.IsAny<Call>(), It.IsAny<CallDispatch>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<UserProfile>(),
				It.IsAny<string>(), It.IsAny<Payment>())).ThrowsAsync(new InvalidOperationException("provider down"));
			_emailServiceMock.Setup(x => x.SendCallAsync(It.IsAny<Call>(), It.IsAny<CallDispatch>(), It.IsAny<UserProfile>())).ThrowsAsync(new InvalidOperationException("provider down"));

			await DispatchAsync();

			_emailServiceMock.Verify(x => x.SendCallAsync(It.IsAny<Call>(), It.IsAny<CallDispatch>(), It.IsAny<UserProfile>()), Times.Once);
			_outboundVoiceProviderMock.Verify(x => x.CommunicateCallAsync(It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<Call>()), Times.Once);
		}

		[TestCase(TextAndVoiceAccess.NotIncluded, 0)]
		[TestCase(TextAndVoiceAccess.Unknown, 1)]
		public async Task A_phone_call_is_placed_unless_billing_says_the_plan_has_none(TextAndVoiceAccess access, int calls)
		{
			_subscriptionsServiceMock.Setup(x => x.GetTextAndVoiceAccessAsync(1)).ReturnsAsync(access);

			await DispatchAsync();

			_outboundVoiceProviderMock.Verify(x => x.CommunicateCallAsync(It.IsAny<string>(), It.IsAny<UserProfile>(), It.IsAny<Call>()), Times.Exactly(calls));
			_emailServiceMock.Verify(x => x.SendCallAsync(It.IsAny<Call>(), It.IsAny<CallDispatch>(), It.IsAny<UserProfile>()), Times.Once);
		}
	}
}
