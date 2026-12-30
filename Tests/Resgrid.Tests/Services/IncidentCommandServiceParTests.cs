using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Covers the PAR (personnel accountability) firing point: <see cref="IncidentCommandService.EvaluateCriticalParAsync"/>
	/// raises <see cref="CriticalParDetectedEvent"/> once per member each time they transition into Critical, deduped
	/// via a <see cref="CommandLogEntryType.ParCritical"/> timeline marker, and re-fires after a fresh check-in.
	/// </summary>
	[TestFixture]
	public class IncidentCommandServiceParTests
	{
		private const int Dept = 10;
		private const int CallId = 1;

		private Mock<IIncidentCommandRepository> _commandRepo;
		private Mock<ICommandStructureNodeRepository> _nodeRepo;
		private Mock<IResourceAssignmentRepository> _assignmentRepo;
		private Mock<ITacticalObjectiveRepository> _objectiveRepo;
		private Mock<IIncidentTimerRepository> _timerRepo;
		private Mock<IIncidentMapAnnotationRepository> _annotationRepo;
		private Mock<ICommandLogEntryRepository> _logRepo;
		private Mock<ICommandTransferRepository> _transferRepo;
		private Mock<ICommandsService> _commandsService;
		private Mock<ICallsService> _callsService;
		private Mock<ICheckInTimerService> _checkInTimerService;
		private Mock<IIncidentVoiceService> _voiceService;
		private Mock<IIncidentRoleAssignmentRepository> _roleRepo;
		private Mock<IEventAggregator> _eventAggregator;
		private Mock<ICoreEventService> _coreEventService;
		private Mock<IUnitsService> _unitsService;
		private Mock<IPersonnelRolesService> _personnelRolesService;
		private Mock<IIncidentNoteRepository> _noteRepo;
		private Mock<IIncidentAttachmentRepository> _attachmentRepo;
		private Mock<IIncidentWeatherProvider> _weatherProvider;
		private Mock<IIncidentNeedRepository> _needRepo;
		private Mock<IUserProfileService> _userProfileService;
		private Mock<IIncidentCommandNotificationService> _commandNotificationService;
		private IncidentCommandService _service;

		private Mock<IDepartmentsService> _departments;
		private Mock<IDepartmentLinksService> _links;
		private readonly HashSet<string> _foreignUsers = new HashSet<string>();
		private readonly List<DepartmentLink> _linkRows = new List<DepartmentLink>();

		[SetUp]
		public void SetUp()
		{
			_commandRepo = new Mock<IIncidentCommandRepository>();
			_nodeRepo = new Mock<ICommandStructureNodeRepository>();
			_assignmentRepo = new Mock<IResourceAssignmentRepository>();
			_objectiveRepo = new Mock<ITacticalObjectiveRepository>();
			_timerRepo = new Mock<IIncidentTimerRepository>();
			_annotationRepo = new Mock<IIncidentMapAnnotationRepository>();
			_logRepo = new Mock<ICommandLogEntryRepository>();
			_transferRepo = new Mock<ICommandTransferRepository>();
			_commandsService = new Mock<ICommandsService>();
			_callsService = new Mock<ICallsService>();
			_checkInTimerService = new Mock<ICheckInTimerService>();
			_voiceService = new Mock<IIncidentVoiceService>();
			_roleRepo = new Mock<IIncidentRoleAssignmentRepository>();
			_eventAggregator = new Mock<IEventAggregator>();
			_coreEventService = new Mock<ICoreEventService>();
			_unitsService = new Mock<IUnitsService>();
			_personnelRolesService = new Mock<IPersonnelRolesService>();
			_noteRepo = new Mock<IIncidentNoteRepository>();
			_attachmentRepo = new Mock<IIncidentAttachmentRepository>();
			_weatherProvider = new Mock<IIncidentWeatherProvider>();
			_needRepo = new Mock<IIncidentNeedRepository>();
			_userProfileService = new Mock<IUserProfileService>();
			_commandNotificationService = new Mock<IIncidentCommandNotificationService>();

			// Timeline entries are append-only inserts; echo back the entry so WriteLogAsync resolves a non-null result.
			_logRepo.Setup(x => x.InsertAsync(It.IsAny<CommandLogEntry>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((CommandLogEntry e, CancellationToken ct, bool b) => e);

			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(x => x.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>()))
				.ReturnsAsync((string userId, int departmentId, bool bypass) => _foreignUsers.Contains(userId) ? null : new DepartmentMember { UserId = userId, DepartmentId = departmentId });
			_links = new Mock<IDepartmentLinksService>();
			_links.Setup(x => x.GetAllLinksForDepartmentAsync(Dept)).ReturnsAsync(() => _linkRows);
			_foreignUsers.Clear();
			_linkRows.Clear();

			_service = new IncidentCommandService(_commandRepo.Object, _nodeRepo.Object, _assignmentRepo.Object,
				_objectiveRepo.Object, _timerRepo.Object, _annotationRepo.Object, _logRepo.Object, _transferRepo.Object,
				_commandsService.Object, _callsService.Object, _checkInTimerService.Object, _voiceService.Object,
				_roleRepo.Object, _eventAggregator.Object, _coreEventService.Object,
				_unitsService.Object, _personnelRolesService.Object, _noteRepo.Object, _attachmentRepo.Object, _weatherProvider.Object,
				_needRepo.Object, _userProfileService.Object, _commandNotificationService.Object,
				new Mock<IGeoLocationProvider>().Object, new Mock<IDepartmentGroupsService>().Object,
				new Mock<IIncidentAdHocUnitRepository>().Object, new Mock<IIncidentAdHocPersonnelRepository>().Object,
				new Mock<IIncidentNeedUpdateRepository>().Object,
				new Mock<IIncidentMapRepository>().Object,
				new Mock<IIncidentNeedEntityRepository>().Object, new Mock<ICallDispatchStatusService>().Object, new Mock<IQueueService>().Object,
				departmentsService: new Lazy<IDepartmentsService>(() => _departments.Object), departmentLinksService: new Lazy<IDepartmentLinksService>(() => _links.Object));
		}

		private void ArrangeCall(bool checkInTimersEnabled = true, int departmentId = Dept)
		{
			_callsService.Setup(x => x.GetCallByIdAsync(CallId, It.IsAny<bool>()))
				.ReturnsAsync(new Call { CallId = CallId, DepartmentId = departmentId, CheckInTimersEnabled = checkInTimersEnabled, State = (int)CallStates.Active });
		}

		private void ArrangeActiveCommand(DateTime? establishedOn = null)
		{
			_commandRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<IncidentCommand>
			{
				new IncidentCommand
				{
					IncidentCommandId = "ic1",
					DepartmentId = Dept,
					CallId = CallId,
					Status = (int)IncidentCommandStatus.Active,
					EstablishedOn = establishedOn ?? DateTime.UtcNow.AddMinutes(-30)
				}
			});
		}

		private void ArrangeStatuses(params PersonnelCallCheckInStatus[] statuses)
		{
			_checkInTimerService.Setup(x => x.GetCallPersonnelCheckInStatusesAsync(It.IsAny<Call>()))
				.ReturnsAsync(new List<PersonnelCallCheckInStatus>(statuses));
		}

		private void ArrangeTimeline(params CommandLogEntry[] entries)
		{
			_logRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<CommandLogEntry>(entries));
		}

		private static PersonnelCallCheckInStatus Critical(string userId, DateTime? lastCheckIn = null) => new PersonnelCallCheckInStatus
		{
			UserId = userId,
			FullName = "Firefighter " + userId,
			Status = "Critical",
			NeedsCheckIn = true,
			MinutesRemaining = -3,
			LastCheckIn = lastCheckIn
		};

		[Test]
		public async Task GetActiveCommandsForDepartmentAsync_ReturnsOnlyActiveCommands()
		{
			_commandRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<IncidentCommand>
			{
				new IncidentCommand { IncidentCommandId = "ic1", DepartmentId = Dept, CallId = 1, Status = (int)IncidentCommandStatus.Active },
				new IncidentCommand { IncidentCommandId = "ic2", DepartmentId = Dept, CallId = 2, Status = (int)IncidentCommandStatus.Closed },
				new IncidentCommand { IncidentCommandId = "ic3", DepartmentId = Dept, CallId = 3, Status = (int)IncidentCommandStatus.Active }
			});

			var active = await _service.GetActiveCommandsForDepartmentAsync(Dept);

			active.Should().HaveCount(2);
			active.Select(c => c.IncidentCommandId).Should().BeEquivalentTo(new[] { "ic1", "ic3" });
		}

		[Test]
		public async Task GetBundleForDepartmentAsync_IncludesABoardPerActiveCommand_AndSetsCursor()
		{
			ArrangeCall();          // call on CallId=1, check-in timers enabled, owned by Dept
			ArrangeActiveCommand(); // one active command on CallId=1

			var bundle = await _service.GetBundleForDepartmentAsync(Dept);

			bundle.ServerTimestampMs.Should().BeGreaterThan(0);
			bundle.Boards.Should().ContainSingle();
			bundle.Boards[0].Command.CallId.Should().Be(CallId);
		}

		[Test]
		public async Task GetBundleForDepartmentAsync_ReturnsEmptyBoards_WhenNoActiveCommands()
		{
			_commandRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<IncidentCommand>
			{
				new IncidentCommand { IncidentCommandId = "ic9", DepartmentId = Dept, CallId = 9, Status = (int)IncidentCommandStatus.Closed }
			});

			var bundle = await _service.GetBundleForDepartmentAsync(Dept);

			bundle.Boards.Should().BeEmpty();
			bundle.ServerTimestampMs.Should().BeGreaterThan(0);
		}

		[Test]
		public async Task GetBundleForDepartmentAsync_AssemblesBoardContent_AndAppliesTombstoneFilters()
		{
			ArrangeCall();
			ArrangeActiveCommand(); // one active command on CallId=1

			_nodeRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<CommandStructureNode>
			{
				new CommandStructureNode { CommandStructureNodeId = "n1", DepartmentId = Dept, CallId = CallId, Name = "Division A", SortOrder = 0 },
				new CommandStructureNode { CommandStructureNodeId = "n2", DepartmentId = Dept, CallId = CallId, Name = "Removed lane", DeletedOn = DateTime.UtcNow },
				new CommandStructureNode { CommandStructureNodeId = "n3", DepartmentId = Dept, CallId = 999, Name = "Other call lane" }
			});
			_assignmentRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<ResourceAssignment>
			{
				new ResourceAssignment { ResourceAssignmentId = "a1", DepartmentId = Dept, CallId = CallId },
				new ResourceAssignment { ResourceAssignmentId = "a2", DepartmentId = Dept, CallId = CallId, ReleasedOn = DateTime.UtcNow }
			});

			var bundle = await _service.GetBundleForDepartmentAsync(Dept);

			bundle.Boards.Should().ContainSingle();
			var board = bundle.Boards[0];
			board.Nodes.Should().ContainSingle().Which.Name.Should().Be("Division A");        // deleted + other-call excluded
			board.Assignments.Should().ContainSingle().Which.ResourceAssignmentId.Should().Be("a1"); // released excluded
		}

		[Test]
		public async Task GetBundleForDepartmentAsync_IsReadOnly_AndHonorsIncludeAccountabilityFlag()
		{
			ArrangeCall();
			ArrangeActiveCommand();
			ArrangeStatuses(Critical("user1")); // would be flagged PAR-critical if the write-side sweep ran

			var without = await _service.GetBundleForDepartmentAsync(Dept, includeAccountability: false);
			without.Boards.Should().ContainSingle();
			without.Boards[0].Accountability.Should().BeEmpty();

			var with = await _service.GetBundleForDepartmentAsync(Dept, includeAccountability: true);
			with.Boards[0].Accountability.Should().ContainSingle().Which.UserId.Should().Be("user1");

			// The bundle must NOT run the write-side PAR sweep (no ParCritical marker writes / SignalR storm).
			_logRepo.Verify(x => x.InsertAsync(
				It.Is<CommandLogEntry>(e => e.EntryType == (int)CommandLogEntryType.ParCritical),
				It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<CriticalParDetectedEvent>()), Times.Never);
		}

		[Test]
		public async Task EvaluateCriticalParAsync_RaisesEventAndWritesMarker_OnFirstTransitionToCritical()
		{
			ArrangeCall();
			ArrangeActiveCommand();
			ArrangeStatuses(Critical("user1"));
			ArrangeTimeline(); // no prior markers

			var result = await _service.EvaluateCriticalParAsync(Dept, CallId);

			result.Should().ContainSingle().Which.Should().Be("user1");
			_eventAggregator.Verify(x => x.SendMessage(It.Is<CriticalParDetectedEvent>(
				e => e.UserId == "user1" && e.CallId == CallId && e.DepartmentId == Dept)), Times.Once);
			_logRepo.Verify(x => x.InsertAsync(
				It.Is<CommandLogEntry>(e => e.EntryType == (int)CommandLogEntryType.ParCritical && e.UserId == "user1"),
				It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
		}

		[TestCase(-12.4, "overdue for check-in by 12 min")]
		[TestCase(-185, "overdue for check-in by 3 h 5 min")]
		[TestCase(-22985.8, "overdue for check-in by 15 d 23 h")]
		public async Task EvaluateCriticalParAsync_WritesHowLongOverdue_InReadableUnits(double minutesRemaining, string expected)
		{
			ArrangeCall();
			ArrangeActiveCommand();
			var status = Critical("user1");
			status.MinutesRemaining = minutesRemaining;
			ArrangeStatuses(status);
			ArrangeTimeline();

			await _service.EvaluateCriticalParAsync(Dept, CallId);

			_logRepo.Verify(x => x.InsertAsync(
				It.Is<CommandLogEntry>(e => e.EntryType == (int)CommandLogEntryType.ParCritical && e.Description.EndsWith(expected)),
				It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
		}

		[Test]
		public async Task EvaluateCriticalParAsync_Deduped_WhenMarkerAlreadyExistsForEpisode()
		{
			ArrangeCall();
			ArrangeActiveCommand(establishedOn: DateTime.UtcNow.AddMinutes(-30));
			ArrangeStatuses(Critical("user1")); // never checked in -> baseline is EstablishedOn
			// A marker newer than the baseline means this episode was already alerted.
			ArrangeTimeline(new CommandLogEntry
			{
				EntryType = (int)CommandLogEntryType.ParCritical,
				UserId = "user1",
				CallId = CallId,
				OccurredOn = DateTime.UtcNow.AddMinutes(-5)
			});

			var result = await _service.EvaluateCriticalParAsync(Dept, CallId);

			result.Should().BeEmpty();
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<CriticalParDetectedEvent>()), Times.Never);
			_logRepo.Verify(x => x.InsertAsync(It.IsAny<CommandLogEntry>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task EvaluateCriticalParAsync_Refires_AfterMemberChecksInAgain()
		{
			ArrangeCall();
			ArrangeActiveCommand();
			// The member checked in 1 min ago (newer than the old marker) and has lapsed Critical again.
			ArrangeStatuses(Critical("user1", lastCheckIn: DateTime.UtcNow.AddMinutes(-1)));
			ArrangeTimeline(new CommandLogEntry
			{
				EntryType = (int)CommandLogEntryType.ParCritical,
				UserId = "user1",
				CallId = CallId,
				OccurredOn = DateTime.UtcNow.AddMinutes(-10) // older than the latest check-in
			});

			var result = await _service.EvaluateCriticalParAsync(Dept, CallId);

			result.Should().ContainSingle().Which.Should().Be("user1");
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<CriticalParDetectedEvent>()), Times.Once);
		}

		[Test]
		public async Task EvaluateCriticalParAsync_NoEvent_WhenNobodyIsCritical()
		{
			ArrangeCall();
			ArrangeActiveCommand();
			ArrangeStatuses(new PersonnelCallCheckInStatus { UserId = "user1", Status = "Green", MinutesRemaining = 12 });
			ArrangeTimeline();

			var result = await _service.EvaluateCriticalParAsync(Dept, CallId);

			result.Should().BeEmpty();
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<CriticalParDetectedEvent>()), Times.Never);
		}

		[Test]
		public async Task EvaluateCriticalParAsync_OnlyFlagsCriticalMembers_WhenMixed()
		{
			ArrangeCall();
			ArrangeActiveCommand();
			ArrangeStatuses(
				Critical("user1"),
				new PersonnelCallCheckInStatus { UserId = "user2", Status = "Warning", MinutesRemaining = 2 },
				Critical("user3"));
			ArrangeTimeline();

			var result = await _service.EvaluateCriticalParAsync(Dept, CallId);

			result.Should().BeEquivalentTo(new[] { "user1", "user3" });
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<CriticalParDetectedEvent>()), Times.Exactly(2));
		}

		[Test]
		public async Task EvaluateCriticalParAsync_ReturnsEmpty_WhenNoActiveCommand()
		{
			ArrangeCall();
			_commandRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<IncidentCommand>());
			ArrangeStatuses(Critical("user1"));

			var result = await _service.EvaluateCriticalParAsync(Dept, CallId);

			result.Should().BeEmpty();
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<CriticalParDetectedEvent>()), Times.Never);
		}

		[Test]
		public async Task EvaluateCriticalParAsync_ReturnsEmpty_WhenCallNotOwnedByDepartment()
		{
			ArrangeCall(departmentId: 99); // belongs to another department
			ArrangeActiveCommand();
			ArrangeStatuses(Critical("user1"));

			var result = await _service.EvaluateCriticalParAsync(Dept, CallId);

			result.Should().BeEmpty();
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<CriticalParDetectedEvent>()), Times.Never);
		}

		[Test]
		public async Task EvaluateCriticalParAsync_ReturnsEmpty_WhenCheckInTimersDisabled()
		{
			ArrangeCall(checkInTimersEnabled: false);
			ArrangeActiveCommand();
			ArrangeStatuses(Critical("user1"));

			var result = await _service.EvaluateCriticalParAsync(Dept, CallId);

			result.Should().BeEmpty();
			_eventAggregator.Verify(x => x.SendMessage(It.IsAny<CriticalParDetectedEvent>()), Times.Never);
		}

		// Child-mutation CallId stamping: the authoritative CallId comes from the parent command, never the caller.

		[Test]
		public async Task SaveNodeAsync_StampsCallId_FromParentCommand_NotCallerSupplied()
		{
			// Parent command 'ic1' lives on CallId; the caller supplies a mismatched CallId (999).
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});
			_nodeRepo.Setup(x => x.InsertAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((CommandStructureNode n, CancellationToken ct, bool b) => n);

			var node = new CommandStructureNode { IncidentCommandId = "ic1", DepartmentId = Dept, CallId = 999, Name = "Staging" };
			var saved = await _service.SaveNodeAsync(node, "user1");

			saved.Should().NotBeNull();
			saved.CallId.Should().Be(CallId); // stamped from the parent command, not the caller-supplied 999
		}

		[Test]
		public async Task SaveNodeAsync_ReturnsNull_WhenParentCommandBelongsToAnotherDepartment()
		{
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = 99, CallId = CallId // another department's command
			});

			var node = new CommandStructureNode { IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Name = "Staging" };
			var saved = await _service.SaveNodeAsync(node, "user1");

			saved.Should().BeNull();
		}

		[Test]
		public async Task MoveResourceAsync_Moves_WhenTargetNodeOnSameDeptAndCall()
		{
			// The parent command must be ACTIVE — ended commands are read-only and reject mutations.
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});
			_assignmentRepo.Setup(x => x.GetByIdAsync("ra1")).ReturnsAsync(new ResourceAssignment
			{
				ResourceAssignmentId = "ra1", DepartmentId = Dept, CallId = CallId, IncidentCommandId = "ic1"
			});
			_nodeRepo.Setup(x => x.GetByIdAsync("node-1")).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = "node-1", DepartmentId = Dept, CallId = CallId
			});
			_assignmentRepo.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ResourceAssignment a, CancellationToken ct, bool b) => a);

			var result = await _service.MoveResourceAsync(Dept, "ra1", "node-1", "user1");

			result.Should().NotBeNull();
			result.CommandStructureNodeId.Should().Be("node-1");
		}

		[Test]
		public async Task MoveResourceAsync_ReturnsNull_WhenTargetNodeOnDifferentCall()
		{
			_assignmentRepo.Setup(x => x.GetByIdAsync("ra1")).ReturnsAsync(new ResourceAssignment
			{
				ResourceAssignmentId = "ra1", DepartmentId = Dept, CallId = CallId, IncidentCommandId = "ic1"
			});
			// Same department, but the lane lives on a different call — must be rejected.
			_nodeRepo.Setup(x => x.GetByIdAsync("node-other")).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = "node-other", DepartmentId = Dept, CallId = 999
			});

			var result = await _service.MoveResourceAsync(Dept, "ra1", "node-other", "user1");

			result.Should().BeNull();
			_assignmentRepo.Verify(x => x.SaveOrUpdateAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task MoveResourceAsync_ReturnsNull_WhenTargetNodeMissing()
		{
			_assignmentRepo.Setup(x => x.GetByIdAsync("ra1")).ReturnsAsync(new ResourceAssignment
			{
				ResourceAssignmentId = "ra1", DepartmentId = Dept, CallId = CallId, IncidentCommandId = "ic1"
			});
			_nodeRepo.Setup(x => x.GetByIdAsync("ghost")).ReturnsAsync((CommandStructureNode)null);

			var result = await _service.MoveResourceAsync(Dept, "ra1", "ghost", "user1");

			result.Should().BeNull();
		}

		// Forced lane requirements (§ command board templates): when a lane's source role has
		// ForceRequirements, own-department units must match a required unit type and personnel must
		// hold a required personnel role; violations throw CommandRequirementsNotMetException.

		private void ArrangeForcedLane(string nodeId = "node-1", int sourceRoleId = 50,
			List<int> requiredUnitTypes = null, List<int> requiredRoles = null, bool force = true)
		{
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});

			_nodeRepo.Setup(x => x.GetByIdAsync(nodeId)).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = nodeId, DepartmentId = Dept, CallId = CallId, Name = "RIT", SourceRoleId = sourceRoleId
			});

			_commandsService.Setup(x => x.GetRoleWithRequirementsAsync(sourceRoleId)).ReturnsAsync(new CommandDefinitionRole
			{
				CommandDefinitionRoleId = sourceRoleId,
				Name = "RIT",
				ForceRequirements = force,
				RequiredUnitTypes = (requiredUnitTypes ?? new List<int>())
					.Select(id => new CommandDefinitionRoleUnitType { CommandDefinitionRoleId = sourceRoleId, UnitTypeId = id }).ToList(),
				RequiredRoles = (requiredRoles ?? new List<int>())
					.Select(id => new CommandDefinitionRolePersonnelRole { CommandDefinitionRoleId = sourceRoleId, PersonnelRoleId = id }).ToList()
			});

			_assignmentRepo.Setup(x => x.InsertAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ResourceAssignment a, CancellationToken ct, bool b) => a);
			_assignmentRepo.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ResourceAssignment a, CancellationToken ct, bool b) => a);
		}

		private static ResourceAssignment NewAssignment(int kind, string resourceId) => new ResourceAssignment
		{
			IncidentCommandId = "ic1",
			DepartmentId = Dept,
			CommandStructureNodeId = "node-1",
			ResourceKind = kind,
			ResourceId = resourceId
		};

		[Test]
		public async Task AssignResourceAsync_Rejects_UnitNotMatchingForcedLaneUnitTypes()
		{
			ArrangeForcedLane(requiredUnitTypes: new List<int> { 7 });
			_unitsService.Setup(x => x.GetUnitByIdAsync(5)).ReturnsAsync(new Unit { UnitId = 5, DepartmentId = Dept, Name = "Engine 1", Type = "Engine" });
			_unitsService.Setup(x => x.GetUnitTypesForDepartmentAsync(Dept)).ReturnsAsync(new List<UnitType>
			{
				new UnitType { UnitTypeId = 8, Type = "Engine" } // maps to type 8, lane requires 7
			});

			Func<Task> act = () => _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.RealUnit, "5"), "user1");

			await act.Should().ThrowAsync<CommandRequirementsNotMetException>();
			_assignmentRepo.Verify(x => x.InsertAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task AssignResourceAsync_Allows_UnitMatchingForcedLaneUnitTypes()
		{
			ArrangeForcedLane(requiredUnitTypes: new List<int> { 7 });
			_unitsService.Setup(x => x.GetUnitByIdAsync(5)).ReturnsAsync(new Unit { UnitId = 5, DepartmentId = Dept, Name = "Engine 1", Type = "Engine" });
			_unitsService.Setup(x => x.GetUnitTypesForDepartmentAsync(Dept)).ReturnsAsync(new List<UnitType>
			{
				new UnitType { UnitTypeId = 7, Type = "Engine" }
			});

			var saved = await _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.RealUnit, "5"), "user1");

			saved.Should().NotBeNull();
		}

		[Test]
		public async Task AssignResourceAsync_Rejects_PersonnelWithoutRequiredRole()
		{
			ArrangeForcedLane(requiredRoles: new List<int> { 3 });
			_personnelRolesService.Setup(x => x.GetRolesForUserAsync("u1", Dept)).ReturnsAsync(new List<PersonnelRole>
			{
				new PersonnelRole { PersonnelRoleId = 4, Name = "EMT" } // lane requires role 3
			});

			Func<Task> act = () => _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.RealPersonnel, "u1"), "user1");

			await act.Should().ThrowAsync<CommandRequirementsNotMetException>();
		}

		[Test]
		public async Task AssignResourceAsync_StampsWarning_WhenAdvisoryRequirementsNotMet()
		{
			// Requirements exist but ForceRequirements is off — the assignment succeeds and the violation
			// is stamped as an advisory warning for the IC app to render on the resource chip.
			ArrangeForcedLane(requiredUnitTypes: new List<int> { 7 }, force: false);
			_unitsService.Setup(x => x.GetUnitByIdAsync(5)).ReturnsAsync(new Unit { UnitId = 5, DepartmentId = Dept, Name = "Engine 1", Type = "Engine" });
			_unitsService.Setup(x => x.GetUnitTypesForDepartmentAsync(Dept)).ReturnsAsync(new List<UnitType>
			{
				new UnitType { UnitTypeId = 8, Type = "Engine" } // maps to type 8, lane wants 7
			});

			var saved = await _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.RealUnit, "5"), "user1");

			saved.Should().NotBeNull();
			saved.RequirementsWarning.Should().BeTrue();
			saved.RequirementsWarningMessage.Should().Contain("Engine 1");
		}

		[Test]
		public async Task AssignResourceAsync_ClearsWarning_WhenAdvisoryRequirementsMet()
		{
			ArrangeForcedLane(requiredUnitTypes: new List<int> { 7 }, force: false);
			_unitsService.Setup(x => x.GetUnitByIdAsync(5)).ReturnsAsync(new Unit { UnitId = 5, DepartmentId = Dept, Name = "Engine 1", Type = "Engine" });
			_unitsService.Setup(x => x.GetUnitTypesForDepartmentAsync(Dept)).ReturnsAsync(new List<UnitType>
			{
				new UnitType { UnitTypeId = 7, Type = "Engine" }
			});

			// A stale warning from a previous lane must be recomputed away.
			var assignment = NewAssignment((int)ResourceAssignmentKind.RealUnit, "5");
			assignment.RequirementsWarning = true;
			assignment.RequirementsWarningMessage = "stale";

			var saved = await _service.AssignResourceAsync(assignment, "user1");

			saved.Should().NotBeNull();
			saved.RequirementsWarning.Should().BeFalse();
			saved.RequirementsWarningMessage.Should().BeNull();
		}

		[Test]
		public async Task MoveResourceAsync_StampsWarning_ForAdvisoryViolation()
		{
			ArrangeForcedLane(requiredRoles: new List<int> { 3 }, force: false);
			_assignmentRepo.Setup(x => x.GetByIdAsync("ra1")).ReturnsAsync(new ResourceAssignment
			{
				ResourceAssignmentId = "ra1", DepartmentId = Dept, CallId = CallId, IncidentCommandId = "ic1",
				ResourceKind = (int)ResourceAssignmentKind.RealPersonnel, ResourceId = "u1"
			});
			_personnelRolesService.Setup(x => x.GetRolesForUserAsync("u1", Dept)).ReturnsAsync(new List<PersonnelRole>());

			var moved = await _service.MoveResourceAsync(Dept, "ra1", "node-1", "user1");

			moved.Should().NotBeNull();
			moved.CommandStructureNodeId.Should().Be("node-1");
			moved.RequirementsWarning.Should().BeTrue();
			moved.RequirementsWarningMessage.Should().Contain("RIT");
		}

		[Test]
		public async Task AssignResourceAsync_DoesNotGate_MutualAidResources()
		{
			// Linked-department resources carry no own-department type metadata to validate.
			ArrangeForcedLane(requiredUnitTypes: new List<int> { 7 });

			var saved = await _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.LinkedDeptUnit, "77"), "user1");

			saved.Should().NotBeNull();
		}

		// Tenant scope: a posted unit or user id must be the department's own or shared through an accepted, enabled link; an unchanged
		// stored id is always accepted, so an offline replay is never refused.

		private void ArrangeLink(int other, bool enabled = true, bool accepted = true, bool shares = true) => _linkRows.Add(new DepartmentLink
		{
			DepartmentId = Dept, LinkedDepartmentId = other, LinkEnabled = enabled, LinkAccepted = accepted ? DateTime.UtcNow : (DateTime?)null,
			LinkedDepartmentShareUnits = shares, LinkedDepartmentSharePersonnel = shares
		});

		[TestCase(false, false, false, false)]
		[TestCase(true, false, true, false)]
		[TestCase(true, true, false, false)]
		[TestCase(true, true, true, true)]
		public async Task AssignResourceAsync_ForeignUnit_NeedsAnAcceptedSharingLink(bool enabled, bool accepted, bool shares, bool allowed)
		{
			ArrangeForcedLane();
			_unitsService.Setup(x => x.GetUnitByIdAsync(77)).ReturnsAsync(new Unit { UnitId = 77, DepartmentId = Dept + 1, Name = "Foreign 77" });
			ArrangeLink(Dept + 1, enabled, accepted, shares);

			var saved = await _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.LinkedDeptUnit, "77"), "user1");

			(saved != null).Should().Be(allowed);
			_logRepo.Verify(x => x.InsertAsync(It.Is<CommandLogEntry>(e => e.Description.Contains("Foreign 77")), It.IsAny<CancellationToken>(), It.IsAny<bool>()),
				allowed ? Times.Once() : Times.Never());
		}

		[Test]
		public async Task AssignResourceAsync_ReplayOfAStoredAssignment_IsAcceptedAfterTheLinkIsGone()
		{
			ArrangeForcedLane();
			_unitsService.Setup(x => x.GetUnitByIdAsync(77)).ReturnsAsync(new Unit { UnitId = 77, DepartmentId = Dept + 1, Name = "Foreign 77" });
			var replay = NewAssignment((int)ResourceAssignmentKind.LinkedDeptUnit, "77");
			replay.ResourceAssignmentId = "ra-1";
			_assignmentRepo.Setup(x => x.GetByIdAsync("ra-1")).ReturnsAsync(new ResourceAssignment
			{
				ResourceAssignmentId = "ra-1", DepartmentId = Dept, CallId = CallId, IncidentCommandId = "ic1",
				ResourceKind = (int)ResourceAssignmentKind.LinkedDeptUnit, ResourceId = "77"
			});

			(await _service.AssignResourceAsync(replay, "user1")).Should().NotBeNull();
		}

		[TestCase(true)]
		[TestCase(false)]
		public async Task SaveNodeAsync_LeadFromAnotherDepartment_NeedsASharingLink(bool linked)
		{
			ArrangeForcedLane();
			_nodeRepo.Setup(x => x.InsertAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((CommandStructureNode n, CancellationToken ct, bool b) => n);
			_foreignUsers.Add("victim");
			_departments.Setup(x => x.GetDepartmentMemberAsync("victim", Dept + 1, It.IsAny<bool>()))
				.ReturnsAsync(new DepartmentMember { UserId = "victim", DepartmentId = Dept + 1 });
			if (linked)
				ArrangeLink(Dept + 1);

			var saved = await _service.SaveNodeAsync(new CommandStructureNode { IncidentCommandId = "ic1", DepartmentId = Dept, Name = "Staging", PrimaryLeadUserId = "victim" }, "user1");

			(saved != null).Should().Be(linked);
		}

		[Test]
		public async Task SaveNodeAsync_ExternalLeadAndUnchangedStoredLead_AreAccepted()
		{
			ArrangeForcedLane();
			_foreignUsers.Add("left-since");
			_nodeRepo.Setup(x => x.GetByIdAsync("node-9")).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = "node-9", IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Name = "Staging", PrimaryLeadUserId = "left-since"
			});
			_nodeRepo.Setup(x => x.SaveOrUpdateAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((CommandStructureNode n, CancellationToken ct, bool b) => n);

			var saved = await _service.SaveNodeAsync(new CommandStructureNode
			{
				CommandStructureNodeId = "node-9", IncidentCommandId = "ic1", DepartmentId = Dept, Name = "Staging 2",
				PrimaryLeadUserId = "left-since", SecondaryLeadName = "Jane External", SecondaryLeadPhone = "555-0100"
			}, "user1");

			saved.Should().NotBeNull();
		}

		[Test]
		public async Task TransferCommandAndAssignRole_ToAStranger_AreRefused()
		{
			ArrangeForcedLane();
			_foreignUsers.Add("victim");

			(await _service.TransferCommandAsync(Dept, "ic1", "user1", "victim", null)).Should().BeNull();
			(await _service.AssignIncidentRoleAsync(new IncidentRoleAssignment { IncidentCommandId = "ic1", DepartmentId = Dept, UserId = "victim" }, "user1")).Should().BeNull();

			_transferRepo.Verify(x => x.InsertAsync(It.IsAny<CommandTransfer>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_roleRepo.Verify(x => x.InsertAsync(It.IsAny<IncidentRoleAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task AssignResourceAsync_IgnoresLaneRequirements_WhenLaneOnDifferentCall()
		{
			// A lane from another call (same department) is a foreign-incident lane: its requirements must
			// not gate an assignment on this incident, so a forced violation there cannot block the assign.
			ArrangeForcedLane(requiredUnitTypes: new List<int> { 7 });
			_nodeRepo.Setup(x => x.GetByIdAsync("node-1")).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = "node-1", DepartmentId = Dept, CallId = 999, Name = "Other call lane", SourceRoleId = 50
			});
			_unitsService.Setup(x => x.GetUnitByIdAsync(5)).ReturnsAsync(new Unit { UnitId = 5, DepartmentId = Dept, Name = "Engine 1", Type = "Engine" });
			_unitsService.Setup(x => x.GetUnitTypesForDepartmentAsync(Dept)).ReturnsAsync(new List<UnitType>
			{
				new UnitType { UnitTypeId = 8, Type = "Engine" } // would violate the foreign lane's required type 7
			});

			var saved = await _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.RealUnit, "5"), "user1");

			saved.Should().NotBeNull();
			saved.RequirementsWarning.Should().BeFalse();
			saved.RequirementsWarningMessage.Should().BeNull();
		}

		[Test]
		public async Task MoveResourceAsync_Rejects_WhenTargetLaneForcesRequirements()
		{
			ArrangeForcedLane(requiredRoles: new List<int> { 3 });
			_assignmentRepo.Setup(x => x.GetByIdAsync("ra1")).ReturnsAsync(new ResourceAssignment
			{
				ResourceAssignmentId = "ra1", DepartmentId = Dept, CallId = CallId, IncidentCommandId = "ic1",
				ResourceKind = (int)ResourceAssignmentKind.RealPersonnel, ResourceId = "u1"
			});
			_personnelRolesService.Setup(x => x.GetRolesForUserAsync("u1", Dept)).ReturnsAsync(new List<PersonnelRole>());

			Func<Task> act = () => _service.MoveResourceAsync(Dept, "ra1", "node-1", "user1");

			await act.Should().ThrowAsync<CommandRequirementsNotMetException>();
			_assignmentRepo.Verify(x => x.SaveOrUpdateAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		// Offline-first change tracking: every mutation stamps ModifiedOn (the delta "changed since" cursor) and a
		// lane removal is a soft-delete tombstone (DeletedOn), so removals propagate to offline clients on delta sync.

		[Test]
		public async Task SaveNodeAsync_StampsModifiedOn_OnSave()
		{
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});
			_nodeRepo.Setup(x => x.InsertAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((CommandStructureNode n, CancellationToken ct, bool b) => n);

			var node = new CommandStructureNode { IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Name = "Staging" };
			var saved = await _service.SaveNodeAsync(node, "user1");

			saved.Should().NotBeNull();
			saved.ModifiedOn.Should().NotBeNull();
		}

		// Idempotent creates (offline replay): the client generates the GUID PK offline. A brand-new client id must
		// INSERT (not be rejected as a missing-row update); a replayed id must UPDATE the same row (no duplicate);
		// an id owned by another department must be rejected.

		[Test]
		public async Task SaveNodeAsync_WithClientSuppliedId_NotYetPersisted_InsertsWithThatId()
		{
			const string clientId = "client-guid-1";
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});
			_nodeRepo.Setup(x => x.GetByIdAsync(clientId)).ReturnsAsync((CommandStructureNode)null); // not persisted yet
			_nodeRepo.Setup(x => x.InsertAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((CommandStructureNode n, CancellationToken ct, bool b) => n);

			var node = new CommandStructureNode { CommandStructureNodeId = clientId, IncidentCommandId = "ic1", DepartmentId = Dept, Name = "Staging" };
			var saved = await _service.SaveNodeAsync(node, "user1");

			saved.Should().NotBeNull();
			saved.CommandStructureNodeId.Should().Be(clientId); // honored the client GUID, did not generate a new one
			_nodeRepo.Verify(x => x.InsertAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
			_nodeRepo.Verify(x => x.SaveOrUpdateAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task SaveNodeAsync_WithClientSuppliedId_AlreadyPersisted_Updates_WithoutDuplicateInsert()
		{
			const string clientId = "client-guid-1";
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});
			// Replay: the row already exists for this department.
			_nodeRepo.Setup(x => x.GetByIdAsync(clientId)).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = clientId, IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Name = "Staging"
			});
			_nodeRepo.Setup(x => x.SaveOrUpdateAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((CommandStructureNode n, CancellationToken ct, bool b) => n);

			var node = new CommandStructureNode { CommandStructureNodeId = clientId, IncidentCommandId = "ic1", DepartmentId = Dept, Name = "Staging (edited)" };
			var saved = await _service.SaveNodeAsync(node, "user1");

			saved.Should().NotBeNull();
			_nodeRepo.Verify(x => x.SaveOrUpdateAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
			_nodeRepo.Verify(x => x.InsertAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task SaveNodeAsync_WithClientSuppliedId_OwnedByAnotherDepartment_ReturnsNull()
		{
			const string clientId = "client-guid-1";
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});
			// A row with that id exists but belongs to another department — reject, never take it over.
			_nodeRepo.Setup(x => x.GetByIdAsync(clientId)).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = clientId, DepartmentId = 99, CallId = CallId
			});

			var node = new CommandStructureNode { CommandStructureNodeId = clientId, IncidentCommandId = "ic1", DepartmentId = Dept, Name = "Staging" };
			var saved = await _service.SaveNodeAsync(node, "user1");

			saved.Should().BeNull();
			_nodeRepo.Verify(x => x.InsertAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_nodeRepo.Verify(x => x.SaveOrUpdateAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task DeleteNodeAsync_SoftDeletes_SetsDeletedOnAndModifiedOn_AndPersistsInsteadOfHardDeleting()
		{
			// The parent command must be ACTIVE — ended commands are read-only and reject mutations.
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});
			CommandStructureNode persisted = null;
			_nodeRepo.Setup(x => x.GetByIdAsync("node-1")).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = "node-1", DepartmentId = Dept, CallId = CallId, IncidentCommandId = "ic1", Name = "Staging"
			});
			// A hard delete would never call SaveOrUpdate; capturing it here proves the removal is a soft-delete.
			_nodeRepo.Setup(x => x.SaveOrUpdateAsync(It.IsAny<CommandStructureNode>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback((CommandStructureNode n, CancellationToken ct, bool b) => persisted = n)
				.ReturnsAsync((CommandStructureNode n, CancellationToken ct, bool b) => n);

			var result = await _service.DeleteNodeAsync(Dept, "node-1", "user1");

			result.Should().BeTrue();
			persisted.Should().NotBeNull();
			persisted.DeletedOn.Should().NotBeNull();
			persisted.ModifiedOn.Should().NotBeNull();
		}

		[Test]
		public async Task GetNodesForCallAsync_ExcludesSoftDeletedNodes()
		{
			_nodeRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<CommandStructureNode>
			{
				new CommandStructureNode { CommandStructureNodeId = "n1", DepartmentId = Dept, CallId = CallId, Name = "Live", SortOrder = 1 },
				new CommandStructureNode { CommandStructureNodeId = "n2", DepartmentId = Dept, CallId = CallId, Name = "Removed", SortOrder = 2, DeletedOn = DateTime.UtcNow }
			});

			var nodes = await _service.GetNodesForCallAsync(Dept, CallId);

			nodes.Should().ContainSingle().Which.CommandStructureNodeId.Should().Be("n1");
		}

		// Delta pull (offline reconnect): returns only rows changed after the cursor — INCLUDING soft-deleted rows so
		// the client can remove them locally; rows with no ModifiedOn or an older ModifiedOn are excluded.

		[Test]
		public async Task GetChangesSinceAsync_ReturnsOnlyRowsChangedAfterCursor_IncludingSoftDeleted()
		{
			var since = DateTime.UtcNow.AddMinutes(-10);

			_commandRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<IncidentCommand>
			{
				new IncidentCommand { IncidentCommandId = "c-new", DepartmentId = Dept, CallId = CallId, ModifiedOn = DateTime.UtcNow },
				new IncidentCommand { IncidentCommandId = "c-old", DepartmentId = Dept, CallId = CallId, ModifiedOn = since.AddMinutes(-5) },
				new IncidentCommand { IncidentCommandId = "c-null", DepartmentId = Dept, CallId = CallId, ModifiedOn = null }
			});
			_nodeRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<CommandStructureNode>
			{
				// A lane soft-deleted after the cursor must be INCLUDED (with DeletedOn) so the client removes it.
				new CommandStructureNode { CommandStructureNodeId = "n-del", DepartmentId = Dept, CallId = CallId, DeletedOn = DateTime.UtcNow, ModifiedOn = DateTime.UtcNow }
			});

			var changes = await _service.GetChangesSinceAsync(Dept, since);

			changes.ServerTimestampMs.Should().BeGreaterThan(0);
			changes.Commands.Should().ContainSingle().Which.IncidentCommandId.Should().Be("c-new");
			changes.Nodes.Should().ContainSingle().Which.DeletedOn.Should().NotBeNull();
		}

		[Test]
		public async Task GetChangesSinceAsync_FullSync_ReturnsAllRowsIncludingNullModifiedOn()
		{
			_commandRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<IncidentCommand>
			{
				new IncidentCommand { IncidentCommandId = "c-tracked", DepartmentId = Dept, CallId = CallId, ModifiedOn = DateTime.UtcNow },
				new IncidentCommand { IncidentCommandId = "c-legacy", DepartmentId = Dept, CallId = CallId, ModifiedOn = null } // never stamped
			});

			// since=0 maps to DateTime.MinValue in the controller — the full pull must include the legacy null row.
			var changes = await _service.GetChangesSinceAsync(Dept, DateTime.MinValue);

			changes.Commands.Should().HaveCount(2);
			changes.Commands.Should().Contain(c => c.IncidentCommandId == "c-legacy");
		}
		// Lane capacity / staffing / rotation constraints (MaxUnits, MinUnitPersonnel, MinTimeInRole) —
		// denormalized onto the node at seeding and enforced with the same Force semantics.

		private void ArrangeConstrainedLane(string nodeId = "node-1", int maxUnits = 0, int minUnitPersonnel = 0, int minTimeInRole = 0, bool force = true)
		{
			_commandRepo.Setup(x => x.GetByIdAsync("ic1")).ReturnsAsync(new IncidentCommand
			{
				IncidentCommandId = "ic1", DepartmentId = Dept, CallId = CallId, Status = (int)IncidentCommandStatus.Active
			});

			_nodeRepo.Setup(x => x.GetByIdAsync(nodeId)).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = nodeId, DepartmentId = Dept, CallId = CallId, Name = "Fire Attack",
				MaxUnits = maxUnits, MinUnitPersonnel = minUnitPersonnel, MinTimeInRole = minTimeInRole, ForceRequirements = force
			});

			_assignmentRepo.Setup(x => x.InsertAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ResourceAssignment a, CancellationToken ct, bool b) => a);
			_assignmentRepo.Setup(x => x.SaveOrUpdateAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ResourceAssignment a, CancellationToken ct, bool b) => a);
		}

		[Test]
		public async Task AssignResourceAsync_Rejects_UnitOverForcedLaneCapacity()
		{
			ArrangeConstrainedLane(maxUnits: 1);
			// One active unit already fills the lane's single slot.
			_assignmentRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<ResourceAssignment>
			{
				new ResourceAssignment { ResourceAssignmentId = "existing", DepartmentId = Dept, CallId = CallId, CommandStructureNodeId = "node-1", ResourceKind = (int)ResourceAssignmentKind.RealUnit, ResourceId = "77" }
			});

			Func<Task> act = () => _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.RealUnit, "5"), "user1");

			await act.Should().ThrowAsync<CommandRequirementsNotMetException>();
			_assignmentRepo.Verify(x => x.InsertAsync(It.IsAny<ResourceAssignment>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
		}

		[Test]
		public async Task AssignResourceAsync_AllowsAdHocUnit_EvenWhenForcedLaneIsFull()
		{
			// Ad-hoc (mutual aid) resources bypass every lane check — the IC vouches for them.
			ArrangeConstrainedLane(maxUnits: 1);
			_assignmentRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<ResourceAssignment>
			{
				new ResourceAssignment { ResourceAssignmentId = "existing", DepartmentId = Dept, CallId = CallId, CommandStructureNodeId = "node-1", ResourceKind = (int)ResourceAssignmentKind.RealUnit, ResourceId = "77" }
			});

			var saved = await _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.AdHocUnit, "adhoc-1"), "user1");

			saved.Should().NotBeNull();
			saved.RequirementsWarning.Should().BeFalse();
		}

		[Test]
		public async Task AssignResourceAsync_Rejects_UnderstaffedUnit_WhenLaneForcesMinPersonnel()
		{
			ArrangeConstrainedLane(minUnitPersonnel: 2);
			_assignmentRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<ResourceAssignment>());
			_unitsService.Setup(x => x.GetActiveRolesForUnitAsync(5)).ReturnsAsync(new List<UnitActiveRole>
			{
				new UnitActiveRole { UnitId = 5, Role = "Driver", UserId = "u1" } // 1 rider, lane needs 2
			});

			Func<Task> act = () => _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.RealUnit, "5"), "user1");

			await act.Should().ThrowAsync<CommandRequirementsNotMetException>();
		}

		[Test]
		public async Task AssignResourceAsync_Warns_UnderstaffedUnit_WhenAdvisory()
		{
			ArrangeConstrainedLane(minUnitPersonnel: 2, force: false);
			_assignmentRepo.Setup(x => x.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<ResourceAssignment>());
			_unitsService.Setup(x => x.GetActiveRolesForUnitAsync(5)).ReturnsAsync(new List<UnitActiveRole>());

			var saved = await _service.AssignResourceAsync(NewAssignment((int)ResourceAssignmentKind.RealUnit, "5"), "user1");

			saved.Should().NotBeNull();
			saved.RequirementsWarning.Should().BeTrue();
			saved.RequirementsWarningMessage.Should().Contain("at least 2 personnel");
		}

		[Test]
		public async Task MoveResourceAsync_FlagsEarlyRotation_AsAdvisoryOnly()
		{
			// Source lane wants a 30-minute minimum stint; moving out after 5 minutes succeeds but is flagged.
			ArrangeConstrainedLane(nodeId: "node-target", force: true);
			_nodeRepo.Setup(x => x.GetByIdAsync("node-source")).ReturnsAsync(new CommandStructureNode
			{
				CommandStructureNodeId = "node-source", DepartmentId = Dept, CallId = CallId, Name = "Fire Attack", MinTimeInRole = 30
			});
			_assignmentRepo.Setup(x => x.GetByIdAsync("ra1")).ReturnsAsync(new ResourceAssignment
			{
				ResourceAssignmentId = "ra1", DepartmentId = Dept, CallId = CallId, IncidentCommandId = "ic1",
				CommandStructureNodeId = "node-source", ResourceKind = (int)ResourceAssignmentKind.RealUnit, ResourceId = "5",
				AssignedOn = DateTime.UtcNow.AddMinutes(-5)
			});

			var moved = await _service.MoveResourceAsync(Dept, "ra1", "node-target", "user1");

			moved.Should().NotBeNull();
			moved.CommandStructureNodeId.Should().Be("node-target");
			moved.RequirementsWarning.Should().BeTrue();
			moved.RequirementsWarningMessage.Should().Contain("minimum 30 minutes");
		}

	}
}
