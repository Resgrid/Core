using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Driving directions for a call printed at a station (<see cref="ICallPrintDirectionsService"/>), through the same routing
	/// service as every other server route: the department's own provider first, the fallbacks, the cache, the usage record and
	/// the department's road closures.
	/// </summary>
	public class CallPrintDirectionsService : ICallPrintDirectionsService
	{
		/// <summary>The most a printout waits for a route before it goes out without one.</summary>
		public TimeSpan RouteTimeout { get; set; } = TimeSpan.FromSeconds(10);

		/// <summary>The most turns a printout lists; a longer list is cut and the totals still show the whole trip.</summary>
		public const int MaximumSteps = 150;

		private const int MaximumTextLength = 300;

		// Countries whose road signs are in miles; every other one prints kilometres. A department with no country prints miles,
		// as the app does for its default (US English) culture.
		private static readonly HashSet<string> MilesCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"US", "USA", "U.S.", "U.S.A.", "United States", "United States of America", "America",
			"GB", "UK", "U.K.", "United Kingdom", "Great Britain", "England", "Scotland", "Wales", "Northern Ireland",
			"LR", "Liberia", "MM", "Myanmar", "Burma"
		};

		private readonly IRoutingService _routingService;
		private readonly IRoadClosureService _roadClosureService;
		private readonly IAddressService _addressService;
		private readonly IGeoLocationProvider _geoLocationProvider;

		public CallPrintDirectionsService(IRoutingService routingService, IRoadClosureService roadClosureService, IAddressService addressService,
			IGeoLocationProvider geoLocationProvider)
		{
			_routingService = routingService;
			_roadClosureService = roadClosureService;
			_addressService = addressService;
			_geoLocationProvider = geoLocationProvider;
		}

		public async Task<PrintedDirections> GetStationDirectionsAsync(Call call, DepartmentGroup station, Department department, CancellationToken cancellationToken = default)
		{
			if (call == null || station == null)
				return null;

			try
			{
				// An encrypted (protected) call position is never sent to a routing provider.
				if (ProtectedDataEnvelope.HasEnvelopePrefix(call.GeoLocationData))
					return null;

				var destination = GeoMath.ParseLatLonString(call.GeoLocationData);
				if (!destination.HasValue)
					return null;

				var origin = await StationPositionAsync(station);
				if (!origin.HasValue)
					return null;

				var metric = UsesKilometres(await CountryOfAsync(department));
				var profile = Config.MappingConfig.RoutingTrafficAware ? RoutingProfile.DrivingTraffic : RoutingProfile.Driving;

				var request = new RouteRequest
				{
					DepartmentId = call.DepartmentId,
					Waypoints = new List<RoutingWaypoint>
					{
						new RoutingWaypoint(origin.Value.Latitude, origin.Value.Longitude),
						new RoutingWaypoint(destination.Value.Latitude, destination.Value.Longitude)
					},
					Profile = profile,
					Steps = true,
					Language = "en",
					Units = metric ? RoutingUnits.Metric : RoutingUnits.Imperial,
					Closures = await ClosuresAsync(call.DepartmentId, profile)
				};

				using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				timeout.CancelAfter(RouteTimeout);

				var route = await _routingService.GetRouteAsync(request, timeout.Token);
				return BuildDirections(route, metric);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				Logging.LogInfo($"Driving directions for the printout of call {call.CallId} took longer than {RouteTimeout.TotalSeconds:0} s; printing without them.");
				return null;
			}
			catch (Exception ex) when (!(ex is OperationCanceledException))
			{
				Logging.LogException(ex, $"Driving directions for the printout of call {call.CallId} could not be worked out; printing without them.");
				return null;
			}
		}

		/// <summary>
		/// The printed directions for a route: null for a failed route or a straight-line estimate (no roads to follow). Steps come
		/// from the route's OSRM-shape legs; very short steps that are not the start or the arrival are dropped, as on the route page.
		/// </summary>
		public static PrintedDirections BuildDirections(RouteResult route, bool metric)
		{
			if (route == null || !route.Successful || route.Provider == RoutingProviderNames.Estimate)
				return null;

			var directions = new PrintedDirections
			{
				Metric = metric,
				DistanceMeters = route.DistanceMeters,
				DurationSeconds = route.DurationSeconds,
				Attribution = Clip(route.Attribution)
			};

			if (string.IsNullOrWhiteSpace(route.NormalizedJson))
				return directions;

			using var document = JsonDocument.Parse(route.NormalizedJson);
			if (!document.RootElement.TryGetProperty("legs", out var legs) || legs.ValueKind != JsonValueKind.Array)
				return directions;

			foreach (var leg in legs.EnumerateArray())
			{
				if (!leg.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array)
					continue;

				foreach (var step in steps.EnumerateArray())
				{
					if (directions.Steps.Count >= MaximumSteps)
						return directions;

					var distance = step.TryGetProperty("distance", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
					string type = null;
					string instruction = null;
					if (step.TryGetProperty("maneuver", out var maneuver) && maneuver.ValueKind == JsonValueKind.Object)
					{
						type = Text(maneuver, "type");
						instruction = Text(maneuver, "instruction");
					}

					if (distance < 5 && type != "depart" && type != "arrive")
						continue;

					directions.Steps.Add(new PrintedDirectionStep
					{
						Instruction = Clip(instruction),
						Name = Clip(Text(step, "name")),
						ManeuverType = type,
						DistanceMeters = distance
					});
				}
			}

			return directions;
		}

		/// <summary>True to print kilometres: every country but the few that sign roads in miles; no country prints miles.</summary>
		public static bool UsesKilometres(string country)
		{
			if (string.IsNullOrWhiteSpace(country))
				return false;

			return !MilesCountries.Contains(country.Trim());
		}

		/// <summary>A distance as printed: kilometres or miles to one decimal place, never shown as zero.</summary>
		public static string FormatDistance(double meters, bool metric)
		{
			var value = metric ? meters / 1000d : meters / 1609.344d;
			return Math.Max(0.1, Math.Round(value, 1)).ToString("0.0", System.Globalization.CultureInfo.CurrentCulture);
		}

		/// <summary>A duration as printed: whole minutes, at least one.</summary>
		public static int FormatMinutes(double seconds) => Math.Max(1, (int)Math.Round(seconds / 60d));

		private async Task<GeoMath.GeoPoint?> StationPositionAsync(DepartmentGroup station)
		{
			var position = GeoMath.ParseCoordinatePair(station.Latitude, station.Longitude);
			if (position.HasValue)
				return position;

			if (station.Address == null)
				return null;

			var located = await _geoLocationProvider.GetLatLonFromAddress(station.Address.FormatAddress());
			return GeoMath.ParseLatLonString(located);
		}

		private async Task<string> CountryOfAsync(Department department)
		{
			if (department == null)
				return null;

			if (department.Address != null)
				return department.Address.Country;

			if (!department.AddressId.HasValue)
				return null;

			return (await _addressService.GetAddressByIdAsync(department.AddressId.Value))?.Country;
		}

		private async Task<List<RoutingClosure>> ClosuresAsync(int departmentId, RoutingProfile profile)
		{
			try
			{
				return await _roadClosureService.GetRoutingClosuresAsync(departmentId, RoadClosureRouting.ModeFor(profile), DateTime.UtcNow) ?? new List<RoutingClosure>();
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Reading road closures for department {departmentId} failed; routing the printout without them.");
				return new List<RoutingClosure>();
			}
		}

		private static string Text(JsonElement element, string property) =>
			element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

		private static string Clip(string value)
		{
			if (string.IsNullOrWhiteSpace(value))
				return null;

			value = value.Trim();
			return value.Length > MaximumTextLength ? value.Substring(0, MaximumTextLength) : value;
		}
	}
}
