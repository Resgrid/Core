using System.Collections.Generic;

namespace Resgrid.Model
{
	/// <summary>Driving directions from a station to a call, worked out on the server for a printout (ICallPrintDirectionsService).</summary>
	public class PrintedDirections
	{
		/// <summary>Distances in kilometres; otherwise miles (by the department's country).</summary>
		public bool Metric { get; set; }

		public double DistanceMeters { get; set; }

		public double DurationSeconds { get; set; }

		/// <summary>The routing data's attribution, which a printed route must carry.</summary>
		public string Attribution { get; set; }

		/// <summary>The turns in order; empty when the provider returned only the totals.</summary>
		public List<PrintedDirectionStep> Steps { get; set; } = new List<PrintedDirectionStep>();
	}

	/// <summary>One turn of printed directions.</summary>
	public class PrintedDirectionStep
	{
		/// <summary>The provider's own wording (Valhalla, Mapbox, Google); null for providers that give none (OSRM).</summary>
		public string Instruction { get; set; }

		/// <summary>The road the step follows, when the provider names it.</summary>
		public string Name { get; set; }

		/// <summary>The OSRM maneuver type (depart, turn, arrive, ...).</summary>
		public string ManeuverType { get; set; }

		public double DistanceMeters { get; set; }
	}
}
