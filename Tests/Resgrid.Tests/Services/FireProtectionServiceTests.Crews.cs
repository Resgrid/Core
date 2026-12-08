using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.FireProtection;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Shifts SM3 crews as a fire watch audience: "watchers from a crew" resolves when the watch starts to the crew's members on duty then
	/// (a label, or "*" for every crew), joins the picked watchers, and leaves the hot work operator out.
	/// </summary>
	public partial class FireProtectionServiceTests
	{
		private Mock<IShiftRotationService> CrewRotations(params string[] labels)
		{
			var rotations = new Mock<IShiftRotationService>();
			rotations.Setup(r => r.GetCrewsAsync(Department, It.IsAny<DateTime>()))
				.ReturnsAsync(labels.Select((label, i) => new CrewSummary { Crew = label, ShiftId = i + 1 }).ToList());
			rotations.Setup(r => r.ResolveCrewAsync(Department, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<DateTime>())).ReturnsAsync(new List<string>());
			return rotations;
		}

		private FireProtectionService CrewService(Mock<IShiftRotationService> rotations) => new FireProtectionService(_rows, _access.Object, _flags.Object, _permissions.Object,
			_departments.Object, _groups.Object, _roles.Object, _profiles.Object, _settings.Object, _communication.Object, _uow.Object, _audit.Object, _outbox.Object,
			_permits.Object, _clock, rotations == null ? null : new Lazy<IShiftRotationService>(() => rotations.Object));

		[Test]
		public async Task Watchers_from_a_crew_are_its_members_on_duty_at_the_start_joined_to_the_picked_watchers()
		{
			var rotations = CrewRotations("A platoon", "B platoon");
			rotations.Setup(r => r.ResolveCrewAsync(Department, "A platoon", true, _now.UtcDateTime))
				.ReturnsAsync(new List<string> { Member, Operator, "removed-user", Watcher });
			var service = CrewService(rotations);
			var type = await TypeAsync(service);

			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput
			{
				FireWatchTypeId = type.Id, Title = "Weld bay", OperatorUserId = Operator, WatcherUserIds = new List<string> { Watcher }, WatcherCrew = " a platoon "
			});

			_rows.Rows.OfType<FireWatchWatcher>().Where(w => w.FireWatchId == watchId).Select(w => w.UserId).Should().BeEquivalentTo(new[] { Watcher, Member },
				"the operator never watches the job and a member who left the department is not assigned; the picked watcher is not added twice");
			rotations.Verify(r => r.ResolveCrewAsync(Department, It.IsAny<string>(), false, It.IsAny<DateTime>()), Times.Never, "a fire watch crew is the crew on duty now");
		}

		[Test]
		public async Task The_on_duty_crew_of_any_crew_gives_everyone_on_duty()
		{
			var rotations = CrewRotations("A platoon");
			rotations.Setup(r => r.ResolveCrewAsync(Department, null, true, _now.UtcDateTime)).ReturnsAsync(new List<string> { Watcher, Member });
			var service = CrewService(rotations);
			var type = await TypeAsync(service);

			var watchId = await service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherCrew = CrewAudience.OnDutyCrew });

			_rows.Rows.OfType<FireWatchWatcher>().Where(w => w.FireWatchId == watchId).Select(w => w.UserId).Should().BeEquivalentTo(new[] { Watcher, Member });
		}

		[Test]
		public async Task A_crew_that_is_unknown_or_has_nobody_on_duty_refuses_the_start()
		{
			var rotations = CrewRotations("A platoon");
			rotations.Setup(r => r.ResolveCrewAsync(Department, "A platoon", true, It.IsAny<DateTime>())).ReturnsAsync(new List<string> { Operator });
			var service = CrewService(rotations);
			var type = await TypeAsync(service);

			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherCrew = "C platoon" }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("CrewNotFound");
			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", OperatorUserId = Operator, WatcherCrew = "A platoon" }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("CrewNoneOnDuty", "the operator is the only one on duty and never watches");
			_rows.Rows.OfType<FireWatch>().Should().BeEmpty();
		}

		[Test]
		public async Task Watchers_from_a_crew_need_rotations()
		{
			var off = CrewRotations(); // Shifts.Rotations off: the rotation service reports no crews
			var type = await TypeAsync(CrewService(off));
			(await FluentActions.Awaiting(() => CrewService(off).StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherCrew = "*" }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("CrewNotFound");
			(await FluentActions.Awaiting(() => CrewService(null).StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherCrew = "A platoon" }))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("CrewNotFound");

			// No crew asked for: a start without the rotation service is unchanged.
			var watchId = await CrewService(null).StartWatchAsync(As(Admin), new FireWatchStartInput { FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher } });
			_rows.Rows.OfType<FireWatchWatcher>().Where(w => w.FireWatchId == watchId).Select(w => w.UserId).Should().Equal(Watcher);
		}

		[Test]
		public async Task A_crew_that_would_pass_the_watcher_limit_is_refused()
		{
			var rotations = CrewRotations("A platoon");
			rotations.Setup(r => r.ResolveCrewAsync(Department, "A platoon", true, It.IsAny<DateTime>()))
				.ReturnsAsync(Enumerable.Range(1, FireProtectionService.MaxWatchers).Select(i => "crew-member-" + i).ToList());
			var service = CrewService(rotations);
			var type = await TypeAsync(service);

			(await FluentActions.Awaiting(() => service.StartWatchAsync(As(Admin), new FireWatchStartInput
				{
					FireWatchTypeId = type.Id, Title = "Weld bay", WatcherUserIds = new List<string> { Watcher }, WatcherCrew = "A platoon"
				}))
				.Should().ThrowAsync<FireProtectionException>()).Which.Code.Should().Be("TooMany");
		}
	}
}
