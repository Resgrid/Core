using System;
using System.Collections.Generic;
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

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review CR049, positions service side: a seat inserted from a pack preset stores the preset key trimmed and lowercase (the M0464 index
	/// compares it as stored on both engines); an edit, which the web editor and v4 send without a key, keeps the key the seat was added with; a
	/// seat without a key stays keyless; a key past the column is refused; the store's unique violation is not swallowed here (the pack reads it).
	/// </summary>
	[TestFixture]
	public class ShiftPositionPresetKeyTests
	{
		private const int Dept = 9649;
		private const int ShiftId = 49;
		private const string Admin = "ADMIN-CR049";

		private Mock<IShiftPositionsRepository> _positions;
		private List<ShiftPosition> _inserted;
		private List<ShiftPosition> _updated;
		private ShiftPositionsService _service;

		[SetUp]
		public void SetUp()
		{
			_inserted = new List<ShiftPosition>();
			_updated = new List<ShiftPosition>();
			_positions = new Mock<IShiftPositionsRepository>();
			_positions.Setup(p => p.InsertAsync(It.IsAny<ShiftPosition>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftPosition p, CancellationToken _, bool _) =>
				{
					p.ShiftPositionId = 100 + _inserted.Count;
					_inserted.Add(p);
					return p;
				});
			_positions.Setup(p => p.UpdateAsync(It.IsAny<ShiftPosition>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftPosition p, CancellationToken _, bool _) =>
				{
					_updated.Add(p);
					return p;
				});

			var rotations = new Mock<IShiftRotationService>();
			rotations.Setup(r => r.GetAccessAsync(Dept, Admin)).ReturnsAsync(new RotationAccess { Enabled = true, IsMember = true, IsDepartmentAdmin = true });
			var shifts = new Mock<IShiftsService>();
			shifts.Setup(s => s.GetShiftByIdAsync(ShiftId)).ReturnsAsync(new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "Console", Groups = new List<ShiftGroup>() });

			_service = new ShiftPositionsService(_positions.Object, Mock.Of<IPersonnelRoleCoveragesRepository>(), Mock.Of<IShiftSeatOverridesRepository>(),
				rotations.Object, shifts.Object, Mock.Of<IPersonnelRolesService>(), Mock.Of<IUnitsService>(), new Lazy<IRosterService>(() => Mock.Of<IRosterService>()),
				new Lazy<ICertificationService>(() => Mock.Of<ICertificationService>()), Mock.Of<IEventAggregator>(), Mock.Of<IDepartmentsService>(),
				Mock.Of<IDepartmentGroupsService>(), Mock.Of<IMemberLeaveService>(), new Lazy<IMemberAvailabilityService>(() => Mock.Of<IMemberAvailabilityService>()));
		}

		private static ShiftPosition Seat(string name, string presetKey = null, int id = 0) => new ShiftPosition
		{
			ShiftPositionId = id, DepartmentId = Dept, ShiftId = ShiftId, Name = name, MinimumCount = 1, IsRequired = true, PresetKey = presetKey
		};

		[Test]
		public async Task A_preset_seat_is_inserted_with_its_key_trimmed_and_lowercase()
		{
			var outcome = await _service.SavePositionAsync(Seat("Call taker", "  Call-Taker "), Admin);

			outcome.Succeeded.Should().BeTrue();
			_inserted.Should().ContainSingle().Which.PresetKey.Should().Be("call-taker");
		}

		[Test]
		public async Task A_seat_without_a_key_is_inserted_without_one()
		{
			(await _service.SavePositionAsync(Seat("Driver", "   "), Admin)).Succeeded.Should().BeTrue();
			(await _service.SavePositionAsync(Seat("Driver"), Admin)).Succeeded.Should().BeTrue();

			_inserted.Should().HaveCount(2).And.OnlyContain(p => p.PresetKey == null);
		}

		[Test]
		public async Task An_edit_keeps_the_key_the_seat_was_added_with()
		{
			_positions.Setup(p => p.GetByIdForDepartmentAsync(Dept, 7)).ReturnsAsync(Seat("Call taker", "call-taker", 7));

			// The editor sends the renamed seat without a key; a key it might send is ignored too.
			(await _service.SavePositionAsync(Seat("Intake", null, 7), Admin)).Succeeded.Should().BeTrue();
			(await _service.SavePositionAsync(Seat("Intake", "supervisor", 7), Admin)).Succeeded.Should().BeTrue();

			_updated.Should().HaveCount(2).And.OnlyContain(p => p.PresetKey == "call-taker" && p.Name == "Intake");
			_inserted.Should().BeEmpty();
		}

		[Test]
		public async Task A_key_longer_than_the_column_is_refused()
		{
			var outcome = await _service.SavePositionAsync(Seat("Call taker", new string('k', ShiftPosition.MaxPresetKeyLength + 1)), Admin);

			outcome.Succeeded.Should().BeFalse();
			outcome.Error.Should().Be(RotationErrors.InvalidRule);
			_inserted.Should().BeEmpty();
		}

		[Test]
		public async Task The_stores_unique_violation_reaches_the_caller()
		{
			_positions.Setup(p => p.InsertAsync(It.IsAny<ShiftPosition>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new Npgsql.PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", "23505"));

			Func<Task> save = () => _service.SavePositionAsync(Seat("Call taker", "call-taker"), Admin);

			(await save.Should().ThrowAsync<Npgsql.PostgresException>()).Which.Should().Match<Exception>(ex => ShiftPackStoreErrors.IsUniqueViolation(ex));
		}
	}
}
