using System;
using System.ComponentModel.DataAnnotations;
using Resgrid.Model;

namespace Resgrid.Web.Areas.User.Models.Calls
{
	public sealed class NewCallFields
	{
		[Required]
		public string Name { get; set; }
		public string Type { get; set; }
		public string ContactName { get; set; }
		public string ContactNumber { get; set; }
		public string ExternalIdentifier { get; set; }
		public string IncidentNumber { get; set; }
		public string ReferenceNumber { get; set; }
		[Required]
		public string NatureOfCall { get; set; }
		public string Notes { get; set; }
		public string MapPage { get; set; }
		public string Address { get; set; }
		public string RoutePlanId { get; set; }
		public string DestinationAddress { get; set; }
		public string DestinationW3W { get; set; }
		public int? DestinationPoiId { get; set; }
		public int? LocationPoiId { get; set; }
		public DateTime LoggedOn { get; set; }
		public bool CheckInTimersEnabled { get; set; }

		public Call CreateCall() => new Call
		{
			Name = Name,
			Type = Type,
			ContactName = ContactName,
			ContactNumber = ContactNumber,
			ExternalIdentifier = ExternalIdentifier,
			IncidentNumber = IncidentNumber,
			ReferenceNumber = ReferenceNumber,
			NatureOfCall = NatureOfCall,
			Notes = Notes,
			MapPage = MapPage,
			Address = Address,
			RoutePlanId = RoutePlanId,
			DestinationAddress = DestinationAddress,
			DestinationW3W = DestinationW3W,
			DestinationPoiId = DestinationPoiId,
			LocationPoiId = LocationPoiId,
			LoggedOn = LoggedOn,
			CheckInTimersEnabled = CheckInTimersEnabled,
		};
	}
}
