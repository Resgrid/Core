using Resgrid.Model;
using System.Collections.Generic;

namespace Resgrid.Web.Areas.User.Models.Mapping
{
	public class LayersView
	{
		public List<MapLayer> Layers { get; set; }

		/// <summary>For showing event layers' dates in the department's time zone.</summary>
		public Department Department { get; set; }

		/// <summary>Department setting 160: how each layer starts on the call maps.</summary>
		public CallMapLayersConfig CallMapLayers { get; set; } = new CallMapLayersConfig();

		/// <summary>The hydrants row is offered only while the hydrants module is on.</summary>
		public bool OffersHydrants { get; set; }

		public LayersView()
		{
			Layers = new List<MapLayer>();
		}
	}

	/// <summary>The "Layers on call maps" form.</summary>
	public class CallMapLayersInput
	{
		/// <summary>Null when the row was not on the form.</summary>
		public CallMapLayerChoices? Hydrants { get; set; }

		public List<CallMapLayerInput> Layers { get; set; } = new List<CallMapLayerInput>();
	}

	public class CallMapLayerInput
	{
		public string LayerId { get; set; }

		public CallMapLayerChoices Choice { get; set; }
	}
}
