using System;
using System.Collections.Generic;
using System.Linq;
using ProtoBuf;

namespace Resgrid.Model
{
	/// <summary>How a layer starts on the call maps. Values are persisted, so never renumber.</summary>
	public enum CallMapLayerChoices
	{
		/// <summary>As on every other map: a map layer's "on by default" (or its event running now), hydrants on.</summary>
		Default = 0,
		Show = 1,
		Hide = 2
	}

	/// <summary>
	/// Department setting 160 (CallMapLayers): which layers the maps for entering and viewing calls start with (New, Update,
	/// Archived and Scheduled Call on the website, the call form's map picker in the apps), so a county's hydrants do not
	/// bury the call's pin. Missing = every layer as on the other maps. Whoever has the map open can still switch a layer
	/// there; that choice ends with the page.
	/// </summary>
	[ProtoContract]
	public class CallMapLayersConfig
	{
		/// <summary><see cref="CallMapLayerChoices"/> for the hydrants recorded under Records.</summary>
		[ProtoMember(1)]
		public int Hydrants { get; set; }

		[ProtoMember(2)]
		public List<string> ShownLayerIds { get; set; } = new List<string>();

		[ProtoMember(3)]
		public List<string> HiddenLayerIds { get; set; } = new List<string>();

		public CallMapLayerChoices HydrantsChoice => Normalize((CallMapLayerChoices)Hydrants);

		public bool AreHydrantsShown => HydrantsChoice != CallMapLayerChoices.Hide;

		/// <summary>Nothing differs from the other maps, so there is nothing to store.</summary>
		public bool IsEmpty => HydrantsChoice == CallMapLayerChoices.Default && !(ShownLayerIds?.Count > 0) && !(HiddenLayerIds?.Count > 0);

		public CallMapLayerChoices ChoiceFor(string layerId)
		{
			if (Contains(HiddenLayerIds, layerId))
				return CallMapLayerChoices.Hide;

			return Contains(ShownLayerIds, layerId) ? CallMapLayerChoices.Show : CallMapLayerChoices.Default;
		}

		/// <summary>Whether the call maps start with the layer switched on.</summary>
		public bool IsShown(MapLayer layer, DateTime utcNow)
		{
			if (layer == null)
				return false;

			var choice = ChoiceFor(layer.GetId());
			return choice == CallMapLayerChoices.Default ? MapLayerEvents.IsShownByDefault(layer, utcNow) : choice == CallMapLayerChoices.Show;
		}

		public static CallMapLayersConfig Create(CallMapLayerChoices hydrants, IEnumerable<KeyValuePair<string, CallMapLayerChoices>> layers)
		{
			var choices = (layers ?? Enumerable.Empty<KeyValuePair<string, CallMapLayerChoices>>())
				.Where(l => !String.IsNullOrWhiteSpace(l.Key))
				.GroupBy(l => l.Key, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.OrdinalIgnoreCase);

			return new CallMapLayersConfig
			{
				Hydrants = (int)Normalize(hydrants),
				ShownLayerIds = choices.Where(l => l.Value == CallMapLayerChoices.Show).Select(l => l.Key).ToList(),
				HiddenLayerIds = choices.Where(l => l.Value == CallMapLayerChoices.Hide).Select(l => l.Key).ToList()
			};
		}

		private static bool Contains(List<string> ids, string layerId) =>
			ids != null && !String.IsNullOrWhiteSpace(layerId) && ids.Contains(layerId, StringComparer.OrdinalIgnoreCase);

		private static CallMapLayerChoices Normalize(CallMapLayerChoices choice) =>
			Enum.IsDefined(choice) ? choice : CallMapLayerChoices.Default;
	}
}
