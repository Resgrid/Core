using System;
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
	/// <summary>
	/// Shift-driven staffing's setting is changed against what is stored, under the department lock (the repository's locked
	/// read-modify-write), so two changes made at once (two shifts' checkboxes, a shift and the settings page) both keep.
	/// </summary>
	[TestFixture]
	[NonParallelizable]
	public class DepartmentSettingsServiceShiftStaffingAutomationTests
	{
		private const int DepartmentId = 7;

		private Mock<IDepartmentSettingsRepository> _repository;
		private Mock<ICacheProvider> _cache;
		private DepartmentSettingsService _service;
		private string _stored;
		private bool _originalCacheEnabled;

		[SetUp]
		public void SetUp()
		{
			_originalCacheEnabled = Resgrid.Config.SystemBehaviorConfig.CacheEnabled;
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = false;

			_stored = ObjectSerialization.Serialize(new ShiftStaffingAutomationConfig { Enabled = true, SelectedShiftsOnly = true, ShiftIds = new List<int> { 1 } });

			_repository = new Mock<IDepartmentSettingsRepository>();
			_repository.Setup(x => x.GetDepartmentSettingByIdTypeAsync(DepartmentId, DepartmentSettingTypes.ShiftStaffingAutomation))
				.ReturnsAsync(() => _stored == null ? null : new DepartmentSetting { DepartmentId = DepartmentId, Setting = _stored });
			_repository.Setup(x => x.UpdateSettingLockedAsync(DepartmentId, DepartmentSettingTypes.ShiftStaffingAutomation, It.IsAny<Func<string, string>>(),
					It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, DepartmentSettingTypes _, Func<string, string> change, CancellationToken _) =>
				{
					var next = change(_stored);
					if (next != null)
						_stored = next;
					return _stored == null ? null : new DepartmentSetting { DepartmentId = DepartmentId, Setting = _stored };
				});

			_cache = new Mock<ICacheProvider>();
			_service = new DepartmentSettingsService(_repository.Object, new Mock<IAddressService>().Object, new Mock<IGeoLocationProvider>().Object, _cache.Object);
		}

		[TearDown]
		public void TearDown()
		{
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = _originalCacheEnabled;
		}

		private ShiftStaffingAutomationConfig Stored() => ObjectSerialization.Deserialize<ShiftStaffingAutomationConfig>(_stored);

		[Test]
		public async Task Two_shifts_changed_one_after_the_other_both_keep()
		{
			await _service.UpdateShiftStaffingAutomationConfigAsync(DepartmentId, (config, _) => config.SetShiftCovered(2, true) ? config : null);
			await _service.UpdateShiftStaffingAutomationConfigAsync(DepartmentId, (config, _) => config.SetShiftCovered(3, true) ? config : null);

			Stored().ShiftIds.Should().BeEquivalentTo(new[] { 1, 2, 3 });
			_cache.Verify(x => x.RemoveAsync(It.Is<string>(k => k.Contains("ShiftStaffingAutomation"))), Times.Exactly(2));
		}

		[Test]
		public async Task A_change_that_stores_nothing_leaves_the_setting_and_the_cache_alone()
		{
			var before = _stored;

			var result = await _service.UpdateShiftStaffingAutomationConfigAsync(DepartmentId, (config, _) => null);

			_stored.Should().Be(before);
			result.ShiftIds.Should().Equal(1);
			_cache.Verify(x => x.RemoveAsync(It.IsAny<string>()), Times.Never);
		}

		[Test]
		public async Task The_revision_follows_the_stored_value_and_is_null_when_none_is_stored()
		{
			var (config, revision) = await _service.GetShiftStaffingAutomationConfigWithRevisionAsync(DepartmentId);
			config.Enabled.Should().BeTrue();
			revision.Should().Be(ShiftStaffingAutomationConfig.RevisionOf(_stored)).And.NotBeNullOrEmpty();

			string seen = null;
			await _service.UpdateShiftStaffingAutomationConfigAsync(DepartmentId, (current, rev) => { seen = rev; return null; });
			seen.Should().Be(revision, "the change sees the stored value's revision");

			await _service.UpdateShiftStaffingAutomationConfigAsync(DepartmentId, (current, _) => { current.Enabled = false; return current; });
			(await _service.GetShiftStaffingAutomationConfigWithRevisionAsync(DepartmentId)).Revision.Should().NotBe(revision);

			_stored = null;
			(await _service.GetShiftStaffingAutomationConfigWithRevisionAsync(DepartmentId)).Revision.Should().BeNull();
		}
	}
}
