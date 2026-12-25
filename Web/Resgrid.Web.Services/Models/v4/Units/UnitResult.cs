using System;
using System.Collections.Generic;
using Resgrid.Web.Services.Models.v4.UserDefinedFields;

namespace Resgrid.Web.Services.Models.v4.Units
{
	/// <summary>
	/// A unit in the Resgrid system
	/// </summary>
	public class UnitResult : StandardApiResponseV4Base
	{
		/// <summary>
		/// Response Data
		/// </summary>
		public UnitResultData Data { get; set; }
	}

	/// <summary>
	/// The information about a specific unit
	/// </summary>
	public class UnitResultData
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
		/// Id number of the units current destionation (0 means no destination)
		/// </summary>
		public string CurrentDestinationId { get; set; }

		/// <summary>
		/// What <see cref="CurrentDestinationId"/> is: 1 station, 2 call, 3 POI (<see cref="Resgrid.Model.DestinationEntityTypes"/>),
		/// or null for statuses saved before destinations were typed. A station id and a call id can be the same number.
		/// </summary>
		public int? CurrentDestinationType { get; set; }

		/// <summary>
		/// The current status/state of the Unit
		/// </summary>
		public string CurrentStatusId { get; set; }

		/// <summary>
		/// The Timestamp of the status
		/// </summary>
		public DateTime CurrentStatusTimestamp { get; set; }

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
		/// User Defined Field values for this unit
		/// </summary>
		public List<UdfFieldValueResultData> UdfValues { get; set; }
	}
}
