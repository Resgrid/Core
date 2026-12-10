using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Resgrid.Web.Services.Models.v4.UserDefinedFields;

namespace Resgrid.Web.Services.Models.v4.Calls
{
	/// <summary>
	/// Data needed to add an archived call: one that already happened and was closed, entered after the fact (for example
	/// from a paper log). Nobody is notified; the dispatch list only records who was sent.
	/// </summary>
	public class NewArchivedCallInput
	{
		/// <summary>
		/// Name of the call
		/// </summary>
		[Required]
		public string Name { get; set; }

		/// <summary>
		/// Nature of the call
		/// </summary>
		[Required]
		public string Nature { get; set; }

		/// <summary>
		/// Dispatch note
		/// </summary>
		public string Note { get; set; }

		/// <summary>
		/// Address. When no Geolocation is given the address is located on save; when only a Geolocation is given its
		/// approximate address is looked up.
		/// </summary>
		public string Address { get; set; }

		/// <summary>
		/// Geolocation data "lat,lon" in decimal format
		/// </summary>
		public string Geolocation { get; set; }

		/// <summary>
		/// Priority of the call
		/// </summary>
		public int Priority { get; set; }

		/// <summary>
		/// Type of the call (one of the department's call types; "No Type" or blank for none)
		/// </summary>
		public string Type { get; set; }

		/// <summary>
		/// What 3 Words location
		/// </summary>
		public string What3Words { get; set; }

		/// <summary>
		/// Contact Name
		/// </summary>
		public string ContactName { get; set; }

		/// <summary>
		/// Contact Info (phone number, email, etc)
		/// </summary>
		public string ContactInfo { get; set; }

		/// <summary>
		/// Id of the primary Contact (the premises/customer record) to link to the call. Optional; the contact must belong
		/// to the department. Leave it out (null) when the client has no contact picker: the department's primary contact
		/// requirement is then not enforced.
		/// </summary>
		public string ContactId { get; set; }

		/// <summary>
		/// Ids of additional Contacts to link to the call. Optional; each must belong to the department.
		/// </summary>
		public List<string> AdditionalContactIds { get; set; }

		/// <summary>
		/// External Call Id
		/// </summary>
		public string ExternalId { get; set; }

		/// <summary>
		/// Incident Id
		/// </summary>
		public string IncidentId { get; set; }

		/// <summary>
		/// Reference Id
		/// </summary>
		public string ReferenceId { get; set; }

		/// <summary>
		/// External subject and record identifiers, for example { "ehr_client_id": "123456" }. Keys match ^[a-z0-9_]{1,64}$,
		/// values are at most 256 characters, at most 20 keys. Protected: encrypted at rest in an Advanced Data Protection
		/// department.
		/// </summary>
		public Dictionary<string, string> SubjectIdentifiers { get; set; }

		/// <summary>
		/// The department has 42 CFR Part 2 consent (or another Part 2 basis) on file for this call.
		/// </summary>
		public bool? Part2ConsentOnFile { get; set; }

		/// <summary>
		/// Optional destination POI id for transfers, transports, and relocations.
		/// </summary>
		public int? DestinationPoiId { get; set; }

		/// <summary>
		/// The POI (any type) the call location was picked from. A blank Address / Geolocation is filled from it.
		/// </summary>
		public int? LocationPoiId { get; set; }

		/// <summary>
		/// Free destination address, for a destination that is not a POI. Ignored when DestinationPoiId is set.
		/// </summary>
		public string DestinationAddress { get; set; }

		/// <summary>
		/// Free destination point "lat,lon" in decimal format. Ignored when DestinationPoiId is set.
		/// </summary>
		public string DestinationGeolocation { get; set; }

		/// <summary>
		/// Free destination what3words address. Ignored when DestinationPoiId is set.
		/// </summary>
		public string DestinationWhat3Words { get; set; }

		/// <summary>
		/// Optional. Id of an existing call in the department to link this call to. Leave it out (null) when the client has
		/// no way to pick one: the department's linked-call requirement is then not enforced; sent blank, it is.
		/// </summary>
		public string LinkedCallId { get; set; }

		/// <summary>
		/// Optional. Ids of the department's dispatch protocols to attach to the call. Leave it out (null) when the client
		/// has no protocol picker: the department's protocols requirement is then not enforced; sent empty, it is.
		/// </summary>
		public List<int> ProtocolIds { get; set; }

		/// <summary>
		/// Who was dispatched, recorded on the call only: nobody is notified. Pipe separated users, units, roles and groups,
		/// prefixed "P:", "U:", "R:" and "G:" (e.g. P:c0a0f71a-0758-434c-868b-c77d245db78a|U:1995012|G:991031|R:893139), or "0"
		/// for everyone. Leave it empty to record nobody.
		/// </summary>
		public string DispatchList { get; set; }

		/// <summary>
		/// User Defined Field values for this call. Leave it out (null) when the client shows no custom fields: the
		/// department's required custom fields are then not enforced; sent (even empty), every required one the caller can
		/// see must have a value.
		/// </summary>
		public List<UdfFieldValueInput> UdfValues { get; set; }

		/// <summary>
		/// When the call happened, in UTC (ISO 8601, e.g. "2026-03-14T18:05:00Z"). Must not be in the future.
		/// </summary>
		[Required]
		public DateTime LoggedOnUtc { get; set; }

		/// <summary>
		/// Optional. When the call was closed, in UTC. Leave it out (null) to close it now. Must not be before LoggedOnUtc or
		/// in the future.
		/// </summary>
		public DateTime? ClosedOnUtc { get; set; }

		/// <summary>
		/// The state the call was closed with (Closed = 1, Cancelled = 2, Unfounded = 3, Founded = 4, Minor = 5,
		/// Transferred = 6, False Alarm = 7). Active (0) and Pending (8) are refused.
		/// </summary>
		public int State { get; set; }

		/// <summary>
		/// Closing notes for the call
		/// </summary>
		public string ClosedNotes { get; set; }

		/// <summary>
		/// Deprecated. Omit this flag or send false. A new archived-call request with true receives HTTP 403 before a call is saved.
		/// Use Preview historical number reassignment in Department Call Settings to restore logged order within each
		/// rendered scope. Numbers are never exchanged across scopes.
		/// Reassignment requires a date-based call number pattern, active call number ownership, enabled renumbering
		/// and reassignment, and a department without Protected Data. Only eligible calls in the selected year can be reassigned.
		/// </summary>
		public bool RecalculateCallNumbers { get; set; }

		/// <summary>
		/// Optional idempotency key for a request that may be sent again (an app's offline outbox sends its event id). The same
		/// key in the same department returns the first archived call instead of adding a second one. The
		/// <c>Idempotency-Key</c> header, when sent, takes precedence over this field.
		/// </summary>
		public string IdempotencyKey { get; set; }
	}
}
