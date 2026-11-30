using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Localization;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Controllers;
using Resgrid.Web.Helpers;
using IAuthorizationService = Resgrid.Model.Services.IAuthorizationService;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// A call type that a command definition (incident command board template) is keyed to can't be deleted:
	/// CommandDefinitions.CallTypeId is a foreign key to it with no cascade. The delete used to throw from the database and
	/// land on the generic error page; now the service refuses it and the Types page names the definitions in the way.
	/// </summary>
	[TestFixture]
	public class CallTypeDeleteTests
	{
		private const int DepartmentId = 13;
		private const int CallTypeId = 5;

		[Test]
		public async Task A_call_type_a_command_definition_uses_is_refused_not_deleted()
		{
			var callTypes = CallTypes(out var type);
			var icons = new Mock<ITypeIconsRepository>();
			var commands = Commands(new CommandDefinition { CommandDefinitionId = 1, DepartmentId = DepartmentId, CallTypeId = CallTypeId, Name = "Residential Fire Board" });

			(await Service(callTypes, commands, icons).DeleteCallTypeAsync(CallTypeId)).Should().BeFalse();

			callTypes.Verify(x => x.DeleteAsync(It.IsAny<CallType>(), It.IsAny<CancellationToken>()), Times.Never);
			icons.Verify(x => x.DeleteForTypeAsync(It.IsAny<int>(), It.IsAny<TypeIconKinds>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
		}

		[Test]
		public async Task A_call_type_only_other_definitions_use_is_deleted()
		{
			var callTypes = CallTypes(out var type);
			callTypes.Setup(x => x.DeleteAsync(type, It.IsAny<CancellationToken>())).ReturnsAsync(true);
			var commands = Commands(
				new CommandDefinition { CommandDefinitionId = 1, DepartmentId = DepartmentId, CallTypeId = CallTypeId + 1, Name = "Vehicle Fire Board" },
				new CommandDefinition { CommandDefinitionId = 2, DepartmentId = DepartmentId, CallTypeId = null, Name = "Any Call Type Board" });

			(await Service(callTypes, commands).DeleteCallTypeAsync(CallTypeId)).Should().BeTrue();

			callTypes.Verify(x => x.DeleteAsync(type, It.IsAny<CancellationToken>()), Times.Once);
		}

		[Test]
		public async Task Only_the_definitions_keyed_to_the_call_type_are_returned()
		{
			var commands = Commands(
				new CommandDefinition { CommandDefinitionId = 1, DepartmentId = DepartmentId, CallTypeId = CallTypeId, Name = "Residential Fire Board" },
				new CommandDefinition { CommandDefinitionId = 2, DepartmentId = DepartmentId, CallTypeId = CallTypeId + 1, Name = "Vehicle Fire Board" },
				new CommandDefinition { CommandDefinitionId = 3, DepartmentId = DepartmentId, CallTypeId = null, Name = "Any Call Type Board" });

			var found = await Service(new Mock<ICallTypesRepository>(), commands).GetCommandDefinitionsForCallTypeAsync(DepartmentId, CallTypeId);

			found.Should().ContainSingle().Which.CommandDefinitionId.Should().Be(1);
		}

		private static Mock<ICallTypesRepository> CallTypes(out CallType type)
		{
			type = new CallType { CallTypeId = CallTypeId, DepartmentId = DepartmentId, Type = "WORKING RESIDENTIAL FIRE" };
			var callTypes = new Mock<ICallTypesRepository>();
			callTypes.Setup(x => x.GetByIdAsync(CallTypeId)).ReturnsAsync(type);
			return callTypes;
		}

		private static Mock<ICommandDefinitionRepository> Commands(params CommandDefinition[] definitions)
		{
			var commands = new Mock<ICommandDefinitionRepository>();
			commands.Setup(x => x.GetAllByDepartmentIdAsync(DepartmentId)).ReturnsAsync(definitions);
			return commands;
		}

		private static CallsService Service(Mock<ICallTypesRepository> callTypes, Mock<ICommandDefinitionRepository> commands, Mock<ITypeIconsRepository> icons = null) =>
			new CallsService(null, null, null, callTypes.Object, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
				typeIconsRepository: (icons ?? new Mock<ITypeIconsRepository>()).Object, commandDefinitionRepository: commands.Object);
	}

	[TestFixture, NonParallelizable]
	public class TypesControllerCallTypeDeleteTests
	{
		private const int DepartmentId = 13;
		private const int CallTypeId = 5;
		private const string Member = "member-1";

		private Mock<ICallsService> _calls;
		private Mock<IEventAggregator> _events;
		private Mock<IProtocolsService> _protocols;
		private TypesController _controller;
		private IHttpContextAccessor _previous;

		[SetUp]
		public void SetUp()
		{
			var http = new DefaultHttpContext
			{
				User = new ClaimsPrincipal(new ClaimsIdentity(new[]
				{
					new Claim(ClaimTypes.PrimarySid, Member), new Claim(ClaimTypes.PrimaryGroupSid, DepartmentId.ToString())
				}, "Test"))
			};
			http.Connection.RemoteIpAddress = IPAddress.Loopback;
			_previous = ClaimsAuthorizationHelper._httpContextAccessor;
			ClaimsAuthorizationHelper._httpContextAccessor = new HttpContextAccessor { HttpContext = http };

			_calls = new Mock<ICallsService>();
			_calls.Setup(x => x.GetCallTypeByIdAsync(CallTypeId))
				.ReturnsAsync(new CallType { CallTypeId = CallTypeId, DepartmentId = DepartmentId, Type = "WORKING RESIDENTIAL FIRE" });

			var authorization = new Mock<IAuthorizationService>();
			authorization.Setup(x => x.CanUserModifyCallTypeAsync(Member, CallTypeId)).ReturnsAsync(true);

			_events = new Mock<IEventAggregator>();
			_protocols = new Mock<IProtocolsService>();
			_protocols.Setup(x => x.GetTriggersForCallTypeAsync(DepartmentId, CallTypeId, It.IsAny<string>())).ReturnsAsync(new List<ProtocolTriggerImpact>());

			_controller = new TypesController(Mock.Of<IUnitsService>(), Mock.Of<ICustomStateService>(), _calls.Object, Mock.Of<IDepartmentSettingsService>(),
				authorization.Object, _events.Object, Mock.Of<ICertificationService>(), Mock.Of<IDocumentsService>(), Mock.Of<INotesService>(),
				Mock.Of<IContactsService>(), Mock.Of<IBusinessOperationsAccessService>(), _protocols.Object, Mock.Of<ITemplatesService>(),
				Mock.Of<IBaseTypeAiSuggestionService>(), Mock.Of<ITypeIconsService>(),
				Mock.Of<IStringLocalizer<Resgrid.Localization.Areas.User.Icons.IconUpload>>())
			{
				ControllerContext = new ControllerContext { HttpContext = http },
				TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>())
			};
		}

		[TearDown]
		public void TearDown() => ClaimsAuthorizationHelper._httpContextAccessor = _previous;

		[Test]
		public async Task Deleting_a_call_type_command_definitions_use_names_them_and_keeps_the_type()
		{
			_calls.Setup(x => x.GetCommandDefinitionsForCallTypeAsync(DepartmentId, CallTypeId)).ReturnsAsync(new List<CommandDefinition>
			{
				new CommandDefinition { CommandDefinitionId = 2, DepartmentId = DepartmentId, CallTypeId = CallTypeId, Name = "Residential Fire Board" },
				new CommandDefinition { CommandDefinitionId = 1, DepartmentId = DepartmentId, CallTypeId = CallTypeId, Name = "Alpha Assignment" }
			});

			var result = await _controller.DeleteCallType(CallTypeId, CancellationToken.None);

			var redirect = result.Should().BeOfType<RedirectToActionResult>().Subject;
			redirect.ActionName.Should().Be("Types");
			redirect.ControllerName.Should().Be("Department");
			_controller.TempData["CallTypeInUseType"].Should().Be("WORKING RESIDENTIAL FIRE");
			_controller.TempData["CallTypeInUseCommands"].Should().Be("Alpha Assignment, Residential Fire Board");
			_calls.Verify(x => x.DeleteCallTypeAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
			_events.Verify(x => x.SendMessage(It.IsAny<AuditEvent>()), Times.Never, "nothing was removed, so nothing is audited as removed");
		}

		[Test]
		public async Task Deleting_a_call_type_no_command_definition_uses_deletes_it()
		{
			_calls.Setup(x => x.GetCommandDefinitionsForCallTypeAsync(DepartmentId, CallTypeId)).ReturnsAsync(new List<CommandDefinition>());

			var result = await _controller.DeleteCallType(CallTypeId, CancellationToken.None);

			result.Should().BeOfType<RedirectToActionResult>();
			_controller.TempData.ContainsKey("CallTypeInUseCommands").Should().BeFalse();
			_calls.Verify(x => x.DeleteCallTypeAsync(CallTypeId, It.IsAny<CancellationToken>()), Times.Once);
			_events.Verify(x => x.SendMessage(It.Is<AuditEvent>(e => e.Type == AuditLogTypes.CallTypeRemoved)), Times.Once);
		}
	}
}
