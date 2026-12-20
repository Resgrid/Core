using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;
using Resgrid.Web.Services.Controllers.v4;
using Resgrid.Web.Services.Models.v4.Messages;
using Resgrid.Web.ServicesCore.Helpers;

namespace Resgrid.Tests.Web.Services
{
	[TestFixture]
	[NonParallelizable]
	public class MessagesControllerTests
	{
		private const int DepartmentId = 10;
		private const int RoleId = 6727;
		private const string SenderUserId = "sender-user";
		private const string RecipientUserId = "recipient-user";

		private Mock<IDepartmentsService> _departmentsService;
		private Mock<IDepartmentGroupsService> _departmentGroupsService;
		private Mock<IPersonnelRolesService> _personnelRolesService;
		private Mock<IMessageService> _messageService;
		private Mock<IShiftRotationService> _rotations;
		private Mock<IDepartmentAbuseLimiter> _abuseLimiter;
		private MessagesController _controller;
		private Activity _activity;

		[SetUp]
		public void SetUp()
		{
			_departmentsService = new Mock<IDepartmentsService>();
			_departmentGroupsService = new Mock<IDepartmentGroupsService>();
			_personnelRolesService = new Mock<IPersonnelRolesService>();
			_messageService = new Mock<IMessageService>();
			_rotations = new Mock<IShiftRotationService>();
			_rotations.Setup(r => r.GetCrewsAsync(It.IsAny<int>(), It.IsAny<System.DateTime>())).ReturnsAsync(new List<CrewSummary>());
			_rotations.Setup(r => r.ResolveCrewAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<System.DateTime>())).ReturnsAsync(new List<string>());
			_abuseLimiter = new Mock<IDepartmentAbuseLimiter>();
			_abuseLimiter.Setup(l => l.TryAcquireMessageSendAsync(It.IsAny<Department>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

			_departmentsService
				.Setup(service => service.GetAllMembersForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentMember>
				{
					new DepartmentMember { DepartmentId = DepartmentId, UserId = RecipientUserId }
				});
			_departmentGroupsService
				.Setup(service => service.GetAllGroupsForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentGroup>());
			_personnelRolesService
				.Setup(service => service.GetAllRolesForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<PersonnelRole>
				{
					new PersonnelRole { PersonnelRoleId = RoleId, DepartmentId = DepartmentId, Name = "Test role" }
				});
			_personnelRolesService
				.Setup(service => service.GetAllMembersOfRoleAsync(RoleId))
				.ReturnsAsync(new List<PersonnelRoleUser>
				{
					new PersonnelRoleUser { PersonnelRoleId = RoleId, DepartmentId = DepartmentId, UserId = RecipientUserId }
				});

			var httpContext = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, SenderUserId),
					new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "test"))
			};
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = httpContext };
			_activity = new Activity("MessagesControllerTests").Start();

			_controller = new MessagesController(
				Mock.Of<ICallsService>(),
				_departmentsService.Object,
				Mock.Of<IUserProfileService>(),
				Mock.Of<IGeoLocationProvider>(),
				Mock.Of<IAuthorizationService>(),
				_messageService.Object,
				Mock.Of<IUsersService>(),
				_departmentGroupsService.Object,
				_personnelRolesService.Object,
				Mock.Of<IUnitsService>(),
				Mock.Of<ICalendarService>(),
				PassThroughProtectedReads(),
				_rotations.Object,
				_abuseLimiter.Object)
			{
				ControllerContext = new ControllerContext { HttpContext = httpContext }
			};
		}

		/// <summary>
		/// These tests exercise an unprotected department, where resolution is a no-op. A loose mock
		/// would return a null Task from the resolve call and NRE at the await.
		/// </summary>
		private static IProtectedReadService PassThroughProtectedReads()
		{
			var stub = new Mock<IProtectedReadService>();
			stub.Setup(x => x.ResolveMessagesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<Message>>(),
					It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());
			stub.Setup(x => x.ResolveMessageRecipientsForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<MessageRecipient>>(),
					It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new ProtectedReadResult());

			return stub.Object;
		}

		[TearDown]
		public void TearDown()
		{
			ClaimsAuthorizationHelper._httpContextAccessor = null;
			_activity?.Stop();
		}

		[Test]
		public async Task GetRecipients_role_rows_carry_the_roles_map_icon()
		{
			const string iconKey = "0123456789abcdef0123456789abcdef";
			var previousApiBaseUrl = Resgrid.Config.SystemBehaviorConfig.ResgridApiBaseUrl;
			Resgrid.Config.SystemBehaviorConfig.ResgridApiBaseUrl = "https://api.example.test";
			try
			{
				_personnelRolesService
					.Setup(service => service.GetRolesForDepartmentAsync(DepartmentId))
					.ReturnsAsync(new List<PersonnelRole>
					{
						new PersonnelRole { PersonnelRoleId = RoleId, DepartmentId = DepartmentId, Name = "Paramedic", IconKey = iconKey },
						new PersonnelRole { PersonnelRoleId = RoleId + 1, DepartmentId = DepartmentId, Name = "Driver" }
					});

				var result = (await _controller.GetRecipients(disallowNoone: true, includeUnits: false)).Value;

				result.Data.Should().ContainSingle(r => r.Id == "R:" + RoleId).Which.TypeIconUrl.Should().Be("https://api.example.test/api/v4/TypeIcons/" + iconKey);
				result.Data.Should().ContainSingle(r => r.Id == "R:" + (RoleId + 1)).Which.TypeIconUrl.Should().BeNull();
			}
			finally
			{
				Resgrid.Config.SystemBehaviorConfig.ResgridApiBaseUrl = previousApiBaseUrl;
			}
		}

		[Test]
		public async Task SendMessage_UsesParsedRoleId_ForPrefixedRoleRecipient()
		{
			Message messageToSave = null;
			_messageService
				.Setup(service => service.SaveMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
				.Callback<Message, CancellationToken>((message, _) => messageToSave = message)
				.ReturnsAsync(new Message { MessageId = 123 });

			var response = await _controller.SendMessage(new NewMessageInput
			{
				Title = "Test message",
				Body = "Test body",
				Recipients = new List<MessageRecipientInput>
				{
					new MessageRecipientInput { Id = $"R:{RoleId}", Type = 3, Name = "Test role" }
				}
			}, CancellationToken.None);

			response.Value.Should().NotBeNull();
			messageToSave.Should().NotBeNull();
			messageToSave.GetRecipients().Should().ContainSingle().Which.Should().Be(RecipientUserId);
			messageToSave.DepartmentId.Should().Be(DepartmentId,
				"owned from the first save, so SendMessageAsync does not re-save the message and its recipients to stamp it");
			_personnelRolesService.Verify(service => service.GetAllMembersOfRoleAsync(RoleId), Times.Once);
		}

		[Test]
		public async Task SendMessage_past_the_departments_send_cap_is_refused_and_nothing_is_saved_or_sent()
		{
			var department = new Department { DepartmentId = DepartmentId };
			_departmentsService.Setup(service => service.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(department);
			_abuseLimiter.Setup(l => l.TryAcquireMessageSendAsync(department, It.IsAny<CancellationToken>())).ReturnsAsync(false);

			var response = await _controller.SendMessage(new NewMessageInput
			{
				Title = "Test message",
				Body = "Test body",
				Recipients = new List<MessageRecipientInput>
				{
					new MessageRecipientInput { Id = RecipientUserId, Type = 1, Name = "Recipient" }
				}
			}, CancellationToken.None);

			response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status429TooManyRequests);
			_messageService.Verify(service => service.SaveMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()), Times.Never);
			_messageService.Verify(service => service.SendMessageAsync(It.IsAny<Message>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		// ---------------------------------------------------------------- Shifts SM3 crew audiences

		[Test]
		public async Task GetRecipients_lists_crews_only_when_asked_for()
		{
			_rotations.Setup(r => r.GetCrewsAsync(DepartmentId, It.IsAny<System.DateTime>())).ReturnsAsync(new List<CrewSummary>
			{
				new CrewSummary { Crew = "B platoon", ShiftId = 2 }, new CrewSummary { Crew = "A platoon", ShiftId = 1 }, new CrewSummary { Crew = "a platoon", ShiftId = 3 }
			});

			var withoutCrews = (await _controller.GetRecipients(disallowNoone: true, includeUnits: false)).Value;
			withoutCrews.Data.Should().NotContain(r => r.Id.StartsWith("C:"), "existing clients keep the list they always had");

			var withCrews = (await _controller.GetRecipients(disallowNoone: true, includeUnits: false, includeCrews: true)).Value;
			withCrews.Data.Where(r => r.Type == "Crews").Select(r => r.Id).Should().Equal("C:*", "C:A platoon", "C:B platoon");
		}

		[Test]
		public async Task GetRecipients_lists_no_crews_while_rotations_are_off()
		{
			var result = (await _controller.GetRecipients(disallowNoone: true, includeUnits: false, includeCrews: true)).Value;
			result.Data.Should().NotContain(r => r.Type == "Crews");
		}

		[Test]
		public async Task SendMessage_expands_a_crew_and_the_on_duty_crew_on_the_id_prefix_to_current_members_only()
		{
			_departmentsService
				.Setup(service => service.GetAllMembersForDepartmentAsync(DepartmentId))
				.ReturnsAsync(new List<DepartmentMember>
				{
					new DepartmentMember { DepartmentId = DepartmentId, UserId = RecipientUserId },
					new DepartmentMember { DepartmentId = DepartmentId, UserId = "on-duty-user" },
					new DepartmentMember { DepartmentId = DepartmentId, UserId = "disabled-user", IsDisabled = true },
					new DepartmentMember { DepartmentId = DepartmentId, UserId = SenderUserId }
				});
			_rotations.Setup(r => r.ResolveCrewAsync(DepartmentId, "A platoon", false, It.IsAny<System.DateTime>()))
				.ReturnsAsync(new List<string> { RecipientUserId, "disabled-user", SenderUserId, "foreign-user" });
			_rotations.Setup(r => r.ResolveCrewAsync(DepartmentId, null, true, It.IsAny<System.DateTime>()))
				.ReturnsAsync(new List<string> { "on-duty-user", RecipientUserId });
			Message messageToSave = null;
			_messageService
				.Setup(service => service.SaveMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
				.Callback<Message, CancellationToken>((message, _) => messageToSave = message)
				.ReturnsAsync(new Message { MessageId = 124 });

			await _controller.SendMessage(new NewMessageInput
			{
				Title = "Crew message",
				Body = "Body",
				Recipients = new List<MessageRecipientInput>
				{
					// A client that knows no crew type sends one it has (the prefix decides); the person branch never matches a "C:" id.
					new MessageRecipientInput { Id = "C:A platoon", Type = 1, Name = "A platoon" },
					new MessageRecipientInput { Id = "C:*", Type = 2, Name = "On-duty crew" }
				}
			}, CancellationToken.None);

			messageToSave.Should().NotBeNull();
			messageToSave.GetRecipients().Should().BeEquivalentTo(new[] { RecipientUserId, "on-duty-user" },
				"a crew is its current members, the on-duty crew whoever is on duty, never the sender, disabled or foreign members");
		}
	}
}
