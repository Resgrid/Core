using System;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Localization;
using Resgrid.Localization.Areas.User.ScreenText;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Web.Helpers;

namespace Resgrid.Tests.Web
{
	[TestFixture]
	public class BuiltInNamesTests
	{
		private CultureInfo _before;

		[SetUp]
		public void SetUp()
		{
			_before = CultureInfo.CurrentUICulture;
			CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("nl");
		}

		[TearDown]
		public void TearDown() => CultureInfo.CurrentUICulture = _before;

		[Test]
		public void Built_in_names_show_in_the_viewers_language()
		{
			new CustomStateDetail { ButtonText = "On Scene" }.DisplayText().Should().Be("Ter plaatse");
			new DepartmentCallPriority { IsSystemPriority = true, Name = "High" }.DisplayText().Should().Be("Hoog");
			BuiltInNames.Translate("Out Of Service").Should().Be(BuiltInNames.Translate("Out of Service")).And.Be("Buiten dienst");
			BuiltInNames.ForEnum(EventTypes.UnitStatusChanged).Should().Be("Status van eenheid gewijzigd");
		}

		[Test]
		public void Names_a_department_chose_are_left_as_written()
		{
			new CustomStateDetail { CustomStateId = 7, ButtonText = "On Scene" }.DisplayText().Should().Be("On Scene");
			new DepartmentCallPriority { DepartmentId = 5, Name = "High" }.DisplayText().Should().Be("High");
			BuiltInNames.Translate("Team Noord").Should().Be("Team Noord");
			BuiltInNames.Translate(null).Should().BeNull();
		}

		[Test]
		public void The_map_legend_translates_only_built_in_names()
		{
			new MapIconLegendState { IsBuiltIn = true, Name = "High" }.DisplayText().Should().Be("Hoog");
			new MapIconLegendState { Name = "High" }.DisplayText().Should().Be("High");
		}

		[Test]
		public void Every_alert_sound_has_a_dutch_name() =>
			Enum.GetValues<CustomAudioTypes>().Should().OnlyContain(sound => ScreenTexts.Find($"Enum.CustomAudioTypes.{sound}") != null);

		[Test]
		public void Dropdowns_keep_the_values_they_post()
		{
			var options = MessageTypes.Normal.ToSelectList().ToList();

			options.Select(x => x.Value).Should().Equal(Enum.GetNames(typeof(MessageTypes)));
			options.Single(x => x.Value == nameof(MessageTypes.Poll)).Text.Should().Be("Peiling");
			MobileCarriers.Verizon.ToSelectList().Should().Contain(x => x.Text == "Verizon");
		}

		[Test]
		public void Every_offered_type_has_a_name_in_every_language()
		{
			var offered = new[]
				{
					UserStateTypes.Available.ToSelectList(), ClosedOnlyCallStates.Closed.ToSelectList(), CallPriority.Low.ToSelectList(),
					MessageTypes.Normal.ToSelectList(), EventTypes.UnitAdded.ToSelectList()
				}.SelectMany(x => x).ToList();

			var names = Enum.GetNames(typeof(UnitStateTypes)).Concat(Enum.GetNames(typeof(ActionTypes))).Concat(offered.Select(x => x.Value)).Distinct().ToList();
			foreach (var culture in SupportedLocales.GetSupportedCultures())
			{
				CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
				names.Where(x => ScreenTexts.Find("BuiltIn." + x) == null && ScreenTexts.Find("Enum.MessageTypes." + x) == null && ScreenTexts.Find("Enum.EventTypes." + x) == null)
					.Should().BeEmpty(culture);
			}
		}
	}
}
