using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	[TestFixture]
	public class DepartmentSettingsServiceShiftTradeApproversTests
	{
		private const int DepartmentId = 7;

		private Mock<IDepartmentSettingsRepository> _repository;
		private DepartmentSettingsService _service;
		private DepartmentSetting _stored;

		[SetUp]
		public void SetUp()
		{
			_stored = null;
			_repository = new Mock<IDepartmentSettingsRepository>();
			_repository
				.Setup(x => x.GetDepartmentSettingByIdTypeAsync(DepartmentId, DepartmentSettingTypes.ShiftTradeApprovers))
				.ReturnsAsync(() => _stored);
			_repository
				.Setup(x => x.SaveOrUpdateAsync(It.IsAny<DepartmentSetting>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((DepartmentSetting setting, CancellationToken _, bool __) =>
				{
					_stored = setting;
					return setting;
				});

			_service = new DepartmentSettingsService(
				_repository.Object,
				new Mock<IAddressService>().Object,
				new Mock<IGeoLocationProvider>().Object,
				new Mock<ICacheProvider>().Object);
		}

		[Test]
		public async Task Save_and_get_round_trips_disabled_flags_and_normalized_roles()
		{
			await _service.SaveShiftTradeApproverSettingsAsync(DepartmentId, new ShiftTradeApproverSettings
			{
				GroupAdmins = false,
				Requester = false,
				RoleIds = new List<int> { 7, 0, -3, 12, 7 }
			});

			var loaded = await _service.GetShiftTradeApproverSettingsAsync(DepartmentId);

			loaded.GroupAdmins.Should().BeFalse();
			loaded.Requester.Should().BeFalse();
			loaded.RoleIds.Should().Equal(7, 12);
		}

		[Test]
		public async Task Save_and_get_preserves_each_unchecked_default_true_flag_independently()
		{
			await _service.SaveShiftTradeApproverSettingsAsync(DepartmentId, new ShiftTradeApproverSettings
			{
				GroupAdmins = false,
				Requester = true,
				RoleIds = new List<int>()
			});

			var groupAdminsOff = await _service.GetShiftTradeApproverSettingsAsync(DepartmentId);
			groupAdminsOff.GroupAdmins.Should().BeFalse();
			groupAdminsOff.Requester.Should().BeTrue();
			groupAdminsOff.RoleIds.Should().BeEmpty();

			await _service.SaveShiftTradeApproverSettingsAsync(DepartmentId, new ShiftTradeApproverSettings
			{
				GroupAdmins = true,
				Requester = false,
				RoleIds = new List<int> { 42 }
			});

			var requesterOff = await _service.GetShiftTradeApproverSettingsAsync(DepartmentId);
			requesterOff.GroupAdmins.Should().BeTrue();
			requesterOff.Requester.Should().BeFalse();
			requesterOff.RoleIds.Should().Equal(42);
		}

		[Test]
		public async Task Save_and_get_round_trips_default_settings()
		{
			await _service.SaveShiftTradeApproverSettingsAsync(DepartmentId, ShiftTradeApproverSettings.Default());

			var loaded = await _service.GetShiftTradeApproverSettingsAsync(DepartmentId);
			loaded.GroupAdmins.Should().BeTrue();
			loaded.Requester.Should().BeTrue();
			loaded.RoleIds.Should().BeEmpty();

			var direct = ObjectSerialization.Deserialize<ShiftTradeApproverSettings>(
				ObjectSerialization.Serialize(ShiftTradeApproverSettings.Default()));
			direct.GroupAdmins.Should().BeTrue();
			direct.Requester.Should().BeTrue();
			direct.RoleIds.Should().BeEmpty();
		}
	}
}
