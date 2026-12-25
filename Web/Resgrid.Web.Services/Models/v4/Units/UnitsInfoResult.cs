using System;
using System.Collections.Generic;

using Newtonsoft.Json;
using Resgrid.Web.Services.Helpers;

namespace Resgrid.Web.Services.Models.v4.Units
{
	/// <summary>
	/// Multiple Unit infos Result
	/// </summary>
	public class UnitsInfoResult : StandardApiResponseV4Base
	{
		/// <summary>
		/// Response Data
		/// </summary>
		public List<UnitsInfoResultData> Data { get; set; }

		/// <summary>
		/// Default constructor
		/// </summary>
		public UnitsInfoResult()
		{
			Data = new List<UnitsInfoResultData>();
		}
	}

	/// <summary>
	/// The information about a specific unit
	/// </summary>
	public class UnitsInfoResultData
	{
		/// <summary>
		/// Id of the Unit
		/// </summary>
		public string UnitId { get; set; }

		/// <summary>
		/// The Id of the department the unit is under
		/// </summary>
		public string DepartmentId { get; set; }

		/// <summary>
		/// Name of the Unit
		/// </summary>
		public string Name { get; set; }

		/// <summary>
		/// Department assigned type for the unit
		/// </summary>
		public string Type { get; set; }

		/// <summary>
		/// Department assigned type id for the unit
		/// </summary>
		public int TypeId { get; set; }

		/// <summary>
		/// Custom Statuses Set Id
		/// </summary>
		public string CustomStatusSetId { get; set; }

		/// <summary>
		/// Absolute URL of the department's uploaded icon for the unit's type (a 128 px square PNG, anonymous GET,
		/// immutable); null when the type has no uploaded icon
		/// </summary>
		public string TypeIconUrl { get; set; }

		/// <summary>
		/// Built-in icon name the unit's type picked (e.g. "ambulance", same names as map marker ImagePath); null when none
		/// </summary>
		public string TypeMapIcon { get; set; }

		/// <summary>
		/// Station Id of the station housing the unit (0 means no station)
		/// </summary>
		public string GroupId { get; set; }

		/// <summary>
		/// Name of the station the unit is under
		/// </summary>
		public string GroupName { get; set; }

		/// <summary>
		/// The unit is in an external group (another organization's resources, listed so run cards can call on them), or in a
		/// group beneath one. Dispatch and big board overviews leave these out by default.
		/// </summary>
		public bool IsExternal { get; set; }

		/// <summary>
		/// Vehicle Identification Number for the unit
		/// </summary>
		public string Vin { get; set; }

		/// <summary>
		/// Plate Number for the Unit
		/// </summary>
		public string PlateNumber { get; set; }

		/// <summary>
		/// Is the unit 4-Wheel drive
		/// </summary>
		public bool FourWheelDrive { get; set; }

		/// <summary>
		/// Does the unit require a special permit to drive
		/// </summary>
		public bool SpecialPermit { get; set; }

		/// <summary>
		/// Id number of the units current destination (0 means no destination)
		/// </summary>
		public string CurrentDestinationId { get; set; }

		/// <summary>
		/// What <see cref="CurrentDestinationId"/> is: 1 station, 2 call, 3 POI (<see cref="Resgrid.Model.DestinationEntityTypes"/>),
		/// or null for statuses saved before destinations were typed. A station id and a call id can be the same number.
		/// </summary>
		public int? CurrentDestinationType { get; set; }

		/// <summary>
		/// The open call the unit is working, or null: the call its latest status points at unless that status cleared it,
		/// otherwise its one open dispatch. A status sent without a destination is linked to this call by the server, so a
		/// dispatcher setting the unit's next status starts on it. Null means no single working call can be told, not that the
		/// unit is unassigned: it is also null when the unit is dispatched to more than one open call and its latest status
		/// points at none of them.
		/// </summary>
		public string ActiveCallId { get; set; }

		/// <summary>
		/// Name of the units current destination (0 means no destination)
		/// </summary>
		public string CurrentDestinationName { get; set; }

		/// <summary>
		/// The current status/state of the Unit
		/// </summary>
		public string CurrentStatusId { get; set; }

		/// <summary>
		/// The current status/state of the Unit as a name
		/// </summary>
		public string CurrentStatus { get; set; }

		/// <summary>
		/// The current status/state of the Unit color, always a CSS hex colour ("#5CB85C").
		/// </summary>
		public string CurrentStatusColor { get; set; }

		/// <summary>
		/// The base type the unit's current custom status maps to (see <see cref="Resgrid.Model.ActionBaseTypes"/>),
		/// or null when the status has no base type. Clients need this to answer "is this unit
		/// available/responding/on scene" -- the status id itself is department-specific and the unit's
		/// TypeId is the unit type, not a status.
		/// </summary>
		public int? CurrentStatusBaseType { get; set; }

		/// <summary>
		/// Id of the unit's current status record, or 0 when the unit has never reported a status. A status
		/// timer acknowledgement names the status record it covers, so a board compares the two to tell
		/// whether an acknowledgement still applies.
		/// </summary>
		public int CurrentUnitStateId { get; set; }

		/// <summary>
		/// The Timestamp of the status, in the department's timezone.
		/// </summary>
		public DateTime CurrentStatusTimestamp { get; set; }

		/// <summary>
		/// The Timestamp of the status in UTC/GMT. Serialised with an explicit "Z" -- without it clients
		/// parsed the value as local time and reported unit statuses hours stale.
		/// </summary>
		[JsonConverter(typeof(UtcDateTimeConverter))]
		public DateTime CurrentStatusTimestampUtc { get; set; }

		/// <summary>
		/// The units current Latitude
		/// </summary>
		public string Latitude { get; set; }

		/// <summary>
		/// The units current Longitude
		/// </summary>
		public string Longitude { get; set; }

		/// <summary>
		/// Current user provide status note
		/// </summary>
		public string Note { get; set; }

		/// <summary>
		/// Units Roles
		/// </summary>
		public List<UnitRoleData> Roles { get; set; }
	}
}
