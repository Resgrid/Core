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
using Resgrid.Web.Services.Controllers.v4;

namespace Resgrid.Tests.Models
{
	/// <summary>Department setting 160: which layers the call maps start with.</summary>
	[TestFixture]
	public class CallMapLayersConfigTests
	{
		private static readonly DateTime Now = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);

		private static MapLayer Layer(string id, bool onByDefault, DateTime? starts = null, DateTime? ends = null) => new MapLayer
		{
			PgId = id,
			Name = id,
			IsOnByDefault = onByDefault,
			EventStartsOn = starts,
			EventEndsOn = ends,
			Data = new MapLayerData { Features = new List<MapLayerDataFeature>() }
		};

		private static CallMapLayersConfig Config(CallMapLayerChoices hydrants, params (string Id, CallMapLayerChoices Choice)[] layers)
		{
			var choices = new List<KeyValuePair<string, CallMapLayerChoices>>();
			foreach (var layer in layers)
				choices.Add(new KeyValuePair<string, CallMapLayerChoices>(layer.Id, layer.Choice));
			return CallMapLayersConfig.Create(hydrants, choices);
		}

		[Test]
		public void Without_choices_the_call_maps_look_like_every_other_map()
		{
			var config = Config(CallMapLayerChoices.Default, ("a", CallMapLayerChoices.Default));

			config.IsEmpty.Should().BeTrue();
			config.AreHydrantsShown.Should().BeTrue();
			config.IsShown(Layer("a", true), Now).Should().BeTrue();
			config.IsShown(Layer("a", false), Now).Should().BeFalse();
			config.IsShown(Layer("a", false, Now.AddHours(-1), Now.AddHours(1)), Now).Should().BeTrue("its event is running");
		}

		[Test]
		public void A_choice_wins_over_the_layers_own_default_and_over_a_running_event()
		{
			var config = Config(CallMapLayerChoices.Hide, ("county", CallMapLayerChoices.Hide), ("districts", CallMapLayerChoices.Show));

			config.AreHydrantsShown.Should().BeFalse();
			config.IsShown(Layer("county", true, Now.AddHours(-1), Now.AddHours(1)), Now).Should().BeFalse();
			config.IsShown(Layer("districts", false), Now).Should().BeTrue();
			config.IsShown(Layer("other", true), Now).Should().BeTrue("a layer added later follows its own default");
		}

		[Test]
		public void Unknown_values_fall_back_to_the_default()
		{
			new CallMapLayersConfig { Hydrants = 9 }.HydrantsChoice.Should().Be(CallMapLayerChoices.Default);
			Config((CallMapLayerChoices)9, ("a", (CallMapLayerChoices)9), (" ", CallMapLayerChoices.Hide)).IsEmpty.Should().BeTrue();
		}

		[Test]
		public void It_survives_storage()
		{
			var stored = ObjectSerialization.Deserialize<CallMapLayersConfig>(ObjectSerialization.Serialize(
				Config(CallMapLayerChoices.Hide, ("county", CallMapLayerChoices.Hide), ("districts", CallMapLayerChoices.Show))));

			stored.HydrantsChoice.Should().Be(CallMapLayerChoices.Hide);
			stored.ChoiceFor("county").Should().Be(CallMapLayerChoices.Hide);
			stored.ChoiceFor("DISTRICTS").Should().Be(CallMapLayerChoices.Show);
			stored.ChoiceFor("other").Should().Be(CallMapLayerChoices.Default);
		}

		[Test]
		public void The_api_sends_the_call_map_choice_beside_the_layers_default()
		{
			var hidden = MappingController.ConvertMapLayerData(Layer("county", true), Config(CallMapLayerChoices.Default, ("county", CallMapLayerChoices.Hide)));
			hidden.IsOnByDefault.Should().BeTrue();
			hidden.IsOnForCallMaps.Should().BeFalse();

			MappingController.ConvertMapLayerData(Layer("county", true)).IsOnForCallMaps.Should().BeTrue("no setting is the layer's own default");
		}

		[Test]
		public async Task The_setting_is_stored_read_back_and_removed_when_nothing_differs()
		{
			DepartmentSetting saved = null;
			var settings = new Mock<IDepartmentSettingsRepository>();
			settings.Setup(s => s.GetDepartmentSettingByIdTypeAsync(7, DepartmentSettingTypes.CallMapLayers)).ReturnsAsync(() => saved);
			settings.Setup(s => s.SaveOrUpdateAsync(It.IsAny<DepartmentSetting>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((DepartmentSetting value, CancellationToken _, bool _) => saved = value);
			settings.Setup(s => s.DeleteAsync(It.IsAny<DepartmentSetting>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(() => { saved = null; return true; });
			var service = new DepartmentSettingsService(settings.Object, Mock.Of<IAddressService>(), Mock.Of<IGeoLocationProvider>(), Mock.Of<ICacheProvider>());

			(await service.GetCallMapLayersAsync(7, true)).IsEmpty.Should().BeTrue();

			await service.SaveCallMapLayersAsync(7, Config(CallMapLayerChoices.Hide));
			saved.Should().NotBeNull();
			(await service.GetCallMapLayersAsync(7, true)).AreHydrantsShown.Should().BeFalse();

			await service.SaveCallMapLayersAsync(7, new CallMapLayersConfig());
			saved.Should().BeNull();
		}
	}
}
