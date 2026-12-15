using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Resgrid.Model.Identity;
using System.Linq;
using ProtoBuf;
using Newtonsoft.Json;

namespace Resgrid.Model
{
	[ProtoContract]
	[Table("Calls")]
	public class Call : IEntity
	{
		[Key]
		[Required]
		[DatabaseGenerated(DatabaseGeneratedOption.Identity)]
		[ProtoMember(1)]
		public int CallId { get; set; }

		[ProtoMember(2)]
		public string Number { get; set; }

		[Required]
		[ProtoMember(3)]
		public int DepartmentId { get; set; }

		[Required]
		[ProtoMember(4)]
		public string ReportingUserId { get; set; }

		[ProtoMember(5)]
		public int Priority { get; set; }

		[ProtoMember(45)]
		public bool IsCritical { get; set; }

		//[MaxLength(100)]
		[ProtoMember(6)]
		public string Type { get; set; }

		//[MaxLength(250)]
		[ProtoMember(7)]
		public string IncidentNumber { get; set; }

		[Required]
		//[MaxLength(100)]
		[ProtoMember(8)]
		public string Name { get; set; }

		[Required]
		//[MaxLength(500)]
		[ProtoMember(9)]
		public string NatureOfCall { get; set; }

		//[MaxLength(100)]
		[ProtoMember(10)]
		public string MapPage { get; set; }

		//[MaxLength(4000)]
		[ProtoMember(11)]
		public string Notes { get; set; }

		//[MaxLength(4000)]
		//[ProtoMember(12)]
		[ProtoMember(46)]
		public string CompletedNotes { get; set; }

		//[MaxLength(500)]
		[ProtoMember(13)]
		public string Address { get; set; }

		//[MaxLength(4000)]
		[ProtoMember(14)]
		public string GeoLocationData { get; set; }

		[ProtoMember(34)]
		public int? DestinationPoiId { get; set; }

		[ProtoMember(15)]
		public DateTime LoggedOn { get; set; }

		[ForeignKey("ClosedByUser"), DatabaseGenerated(DatabaseGeneratedOption.None)]
		[ProtoMember(16)]
		public string ClosedByUserId { get; set; }

		[ProtoMember(17)]
		public DateTime? ClosedOn { get; set; }

		[ProtoMember(18)]
		public int State { get; set; }

		[ProtoMember(19)]
		public bool IsDeleted { get; set; }

		[Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
		[ProtoMember(47)]
		public bool IsPrivateDispatchIntake { get; set; }

		[ProtoMember(20)]
		public int CallSource { get; set; }

		[ProtoMember(25)]
		public int DispatchCount { get; set; }

		[ProtoMember(48)]
		public DateTime? LastDispatchedOn { get; set; }

		//[MaxLength(500)]
		[ProtoMember(21)]
		public string SourceIdentifier { get; set; }

		/// <summary>Private intake creation claim, written on insert only.</summary>
		[JsonIgnore]
		[System.Text.Json.Serialization.JsonIgnore]
		[ProtoMember(49)]
		public string IntakeClaimId { get; set; }

		[ForeignKey("ReportingUserId")]
		public virtual IdentityUser ReportingUser { get; set; }

		public virtual IdentityUser ClosedByUser { get; set; }

		//[ForeignKey("DepartmentId")]
		public virtual Department Department { get; set; }

		[ProtoMember(22)]
		public virtual ICollection<CallDispatch> Dispatches { get; set; }

		[ProtoMember(23)]
		public virtual ICollection<CallAttachment> Attachments { get; set; }

		[ProtoMember(24)]
		public virtual ICollection<CallNote> CallNotes { get; set; }

		[ProtoMember(26)]
		public string W3W { get; set; }

		[ProtoMember(27)]
		public virtual ICollection<CallDispatchGroup> GroupDispatches { get; set; }

		[ProtoMember(28)]
		public virtual ICollection<CallDispatchUnit> UnitDispatches { get; set; }

		[ProtoMember(29)]
		public virtual ICollection<CallDispatchRole> RoleDispatches { get; set; }

		[ProtoMember(30)]
		public virtual ICollection<CallProtocol> Protocols { get; set; }

		[ProtoMember(31)]
		public virtual ICollection<CallReference> References { get; set; }

		[ProtoMember(32)]
		public virtual ICollection<CallContact> Contacts { get; set; }

		[ProtoMember(33)]
		public virtual ICollection<CallVideoFeed> VideoFeeds { get; set; }

		[ProtoMember(50)]
		public string ContactName { get; set; }

		[ProtoMember(51)]
		public string ContactNumber { get; set; }

		[ProtoMember(52)]
		public bool Public { get; set; }

		[ProtoMember(53)]
		public string ExternalIdentifier { get; set; }

		[ProtoMember(54)]
		public string ReferenceNumber { get; set; }

		[NotMapped]
		public string ShortenedAudioUrl { get; set; }

		[NotMapped]
		public string ShortenedCallUrl { get; set; }

		[NotMapped]
		public DepartmentCallPriority CallPriority { get; set; }

		[NotMapped]
		public int PreviousDispatchCount { get; set; }

		[ProtoMember(55)]
		public string CallFormData { get; set; }

		[ProtoMember(56)]
		public DateTime? DispatchOn { get; set; }

		[ProtoMember(57)]
		public bool? HasBeenDispatched { get; set; }

		/// <summary>
		/// When a dispatch of this waiting call was claimed and has not finished yet (M0266, see <see cref="CallDispatchClaims"/>).
		/// Written only by the claim statements, never by a call save, so it is in <see cref="IgnoredProperties"/>.
		/// </summary>
		[ProtoMember(58)]
		public DateTime? DispatchClaimedOn { get; set; }

		[ProtoMember(59)]
		public int? LinkedCallId { get; set; }

		[ProtoMember(60)]
		public string DeletedReason { get; set; }

		[ProtoMember(61)]
		public string DeletedByUserId { get; set; }

		[ProtoMember(62)]
		public DateTime? DeletedOn { get; set; }

		[ProtoMember(63)]
		public string IndoorMapZoneId { get; set; }

		[ProtoMember(64)]
		public string IndoorMapFloorId { get; set; }

		/// <summary>
		/// Current alarm level (1-based). Only advanced by explicit escalation
		/// ("Strike Next Alarm") when a run card with multiple alarm levels is active.
		/// </summary>
		[ProtoMember(35)]
		[System.ComponentModel.DefaultValue(1)] // matches the initializer, or a cached 0 reads back as 1
		public int AlarmLevel { get; set; } = 1;

		/// <summary>
		/// Run card that matched this call at creation/escalation time; drives
		/// escalation lookups and the dispatch audit trail.
		/// </summary>
		[ProtoMember(36)]
		public int? ActiveRunCardId { get; set; }

		/// <summary>
		/// The call type the call was logged with (<see cref="Type"/> keeps its name). Null when the type name matches none
		/// of the department's call types, or for a call from before the column existed whose name matched none. Survives a
		/// type rename, which the name does not.
		/// </summary>
		[ProtoMember(37)]
		public int? CallTypeId { get; set; }

		/// <summary>
		/// Members released (stood down) from this call while it stays open (<see cref="CallPersonnelRelease"/>, M0316), loaded with
		/// the personnel dispatches by <c>PopulateCallData</c>; null when not loaded. Not a mapped child collection: the rows are
		/// written by the release service only, never by a call save. Carried on the broadcast queue item so a rebroadcast skips them.
		/// </summary>
		[NotMapped]
		[ProtoMember(38)]
		public List<CallPersonnelRelease> PersonnelReleases { get; set; }

		[ProtoMember(65)]
		public bool CheckInTimersEnabled { get; set; }

		/// <summary>
		/// The <see cref="RecurringCall"/> schedule that created this call (M0319); null for a call entered by hand. Set once when the
		/// call is created and never changed, so the schedule can find the calls it made. No foreign key: a deleted schedule is kept
		/// (soft deleted) and the department purge removes both.
		/// </summary>
		[ProtoMember(39)]
		public int? RecurringCallId { get; set; }

		/// <summary>
		/// The POI the call location (its start point) was picked from (M0322); null when the location was typed, geocoded or placed on
		/// the map. <see cref="Address"/> and <see cref="GeoLocationData"/> stay the location every reader uses; a blank one is filled
		/// from the POI on save. Any POI type, not only destinations. No foreign key: a deleted POI leaves the call as it was.
		/// </summary>
		[ProtoMember(40)]
		public int? LocationPoiId { get; set; }

		/// <summary>
		/// Free destination address for a call whose destination is not a POI (M0322). Only one destination is kept: a
		/// <see cref="DestinationPoiId"/> clears the free destination (see <see cref="CallLocations.NormalizeDestination"/>).
		/// </summary>
		[ProtoMember(41)]
		public string DestinationAddress { get; set; }

		/// <summary>Free destination point as "lat,lon" (invariant), the same format as <see cref="GeoLocationData"/> (M0322).</summary>
		[ProtoMember(42)]
		public string DestinationGeoLocationData { get; set; }

		/// <summary>Free destination what3words address (M0322).</summary>
		[ProtoMember(43)]
		public string DestinationW3W { get; set; }

		/// <summary>
		/// The pre-defined route (<see cref="RoutePlan"/>) the call follows (M0322); null when none. The unit working the call runs it
		/// as a route instance linked back by <see cref="RouteInstance.CallId"/>. No foreign key: a deleted or archived plan stays named
		/// here but can no longer be started.
		/// </summary>
		[ProtoMember(44)]
		public string RoutePlanId { get; set; }

		/// <summary>
		/// External subject and record identifiers as a JSON object of string keys to string values, for example
		/// {"ehr_client_id":"123456","ehr_encounter_id":"E-9"}. Protected (catalog calls.subjectidentifiers): an
		/// envelope in an ADP department. Kept apart from ExternalIdentifier, which integrations already use for their
		/// own case id. See <see cref="CallSubjectIdentifiers"/> for the rules.
		/// </summary>
		[ProtoMember(66)]
		public string SubjectIdentifiers { get; set; }

		/// <summary>
		/// The department has 42 CFR Part 2 consent (or another Part 2 basis) on file for this call's redisclosure.
		/// Structural, never protected: a workflow condition may read it, and a Protected Workflow releasing a Part 2
		/// field refuses to send unless it is true.
		/// </summary>
		[ProtoMember(67)]
		public bool Part2ConsentOnFile { get; set; }

		[NotMapped]
		[JsonIgnore]
		public object IdValue
		{
			get { return CallId; }
			set { CallId = (int)value; }
		}

		[NotMapped]
		public string TableName => "Calls";

		[NotMapped]
		public string IdName => "CallId";

		[NotMapped]
		public int IdType => 0;

		[NotMapped]
		public IEnumerable<string> IgnoredProperties => new string[] { "IdValue", "IdType", "TableName", "IdName", "ReportingUser", "ClosedByUser", "Department", "Dispatches", "Attachments", "CallNotes", "GroupDispatches", "UnitDispatches", "RoleDispatches", "Protocols", "ShortenedAudioUrl", "ShortenedCallUrl", "CallPriority", "PreviousDispatchCount", "References", "Contacts", "VideoFeeds", "DispatchClaimedOn", "PersonnelReleases" }
			.Concat(CallId > 0 || string.IsNullOrWhiteSpace(IntakeClaimId) ? [nameof(IntakeClaimId)] : Enumerable.Empty<string>());

		public string GetIdentifier()
		{
			if (!String.IsNullOrWhiteSpace(ExternalIdentifier))
				return ExternalIdentifier;

			return Number;
		}

		/// <summary>
		/// The human-readable label for this call: the call number prefixed onto the call name, i.e.
		/// "26-45 Structure Fire". Either half can be missing on a partially-populated call, so this
		/// degrades to whichever one is set rather than emitting a stray separator.
		/// </summary>
		public string GetDisplayName()
		{
			var number = Number?.Trim();
			var name = Name?.Trim();

			// Calls.Name is cataloged; Calls.Number is deliberately not (plan 5.1). Every caller of
			// this helper names a chat channel, and that name is PERSISTED and shown to the whole
			// department — so a protected department must fall back to the number rather than carry
			// an envelope, or the placeholder, into a durable label.
			if (ProtectedDataEnvelope.HasEnvelopePrefix(name) || name == ProtectedDataEnvelope.RedactionValue)
				name = null;

			if (String.IsNullOrWhiteSpace(name))
				return String.IsNullOrWhiteSpace(number) ? String.Empty : number;

			if (String.IsNullOrWhiteSpace(number))
				return name;

			// Departments that already fold the number into the name shouldn't get it twice.
			if (name.StartsWith(number, StringComparison.OrdinalIgnoreCase))
				return name;

			return $"{number} {name}";
		}

		/// <summary>True when the member was released from this call (<see cref="PersonnelReleases"/>, which must be loaded).</summary>
		public bool IsUserReleased(string userId)
		{
			return !String.IsNullOrWhiteSpace(userId) && PersonnelReleases != null &&
				PersonnelReleases.Any(x => x != null && String.Equals(x.UserId, userId, StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>The members released from this call (empty when none, or when <see cref="PersonnelReleases"/> was not loaded).</summary>
		public HashSet<string> GetReleasedUserIds()
		{
			return new HashSet<string>((PersonnelReleases ?? new List<CallPersonnelRelease>()).Where(x => x != null && !String.IsNullOrWhiteSpace(x.UserId)).Select(x => x.UserId),
				StringComparer.OrdinalIgnoreCase);
		}

		public bool HasUserBeenDispatched(string userId)
		{
			if (Dispatches != null && Dispatches.Any())
			{
				var dispatch = from d in Dispatches
							   where d.UserId == userId
							   select d;

				if (dispatch != null && dispatch.Any())
					return true;
			}

			return false;
		}

		public bool HasUnitBeenDispatched(int unitId)
		{
			if (UnitDispatches != null && UnitDispatches.Any())
			{
				var dispatch = from d in UnitDispatches
							   where d.UnitId == unitId
							   select d;

				if (dispatch != null && dispatch.Any())
					return true;
			}

			return false;
		}

		/// <summary>
		/// True when the unit is dispatched to the call and has not been released from it (<see cref="CallDispatchUnit.ReleasedOn"/>).
		/// <see cref="HasUnitBeenDispatched"/> reads the record, which keeps released units.
		/// </summary>
		public bool IsUnitOnCall(int unitId)
		{
			return UnitDispatches != null && UnitDispatches.Any(d => d != null && d.UnitId == unitId && !d.IsReleased);
		}

		/// <summary>
		/// The unit dispatches still live on the call: every dispatch except units released (stood down) from it. Readers that
		/// mean "who is working this call now" (notifications, re-pages, check-ins, requirements, close-time releases) use
		/// this; readers of the record (reports, exports, incident prefill) use <see cref="UnitDispatches"/>.
		/// </summary>
		public List<CallDispatchUnit> GetActiveUnitDispatches()
		{
			return CallDispatchUnitReleases.Active(UnitDispatches);
		}

		public bool HasGroupBeenDispatched(int groupId)
		{
			if (GroupDispatches != null && GroupDispatches.Any())
			{
				var dispatch = from d in GroupDispatches
					where d.DepartmentGroupId == groupId
					select d;

				if (dispatch != null && dispatch.Any())
					return true;
			}

			return false;
		}

		public string GetPriorityText()
		{
			if (CallPriority != null)
				return CallPriority.Name;
			else
			{
				if (Priority <= 3)
				{
					switch (((Resgrid.Model.CallPriority)Priority))
					{
						case Resgrid.Model.CallPriority.Low:
							return "Low";
						case Resgrid.Model.CallPriority.Medium:
							return "Medium";
						case Resgrid.Model.CallPriority.High:
							return "High";
						case Resgrid.Model.CallPriority.Emergency:
							return "Emergency";
						default:
							throw new ArgumentOutOfRangeException();
					}
				}
			}

			return "Unknown";
		}

		/// <summary>
		/// The short priority tag used in notification subjects: "P0".."P3" for the built-in priorities (the long-standing
		/// format), the priority's name for a department's own priority. A department priority id means nothing to a
		/// reader ("P57"), so it is only the fallback when the priority could not be resolved.
		/// </summary>
		public string GetPriorityTag()
		{
			// A department's own priority (a custom id, or one of the oldest departments' own ids 0 to 3) by name.
			if (CallPriority != null && (Priority > 3 || CallPriority.DepartmentId > 0) && !String.IsNullOrWhiteSpace(CallPriority.Name))
				return CallPriority.Name;

			return $"P{Priority}";
		}

		/// <summary>
		/// The priority's display name, falling back to the stored id only when neither the department's priority nor a
		/// built-in priority matches it.
		/// </summary>
		public string GetPriorityDisplayText()
		{
			if (CallPriority == null && Priority < 0)
				return Priority.ToString();

			var text = GetPriorityText();

			return text == "Unknown" ? Priority.ToString() : text;
		}

		public string GetStateText()
		{
			switch (State)
			{
				case (int)CallStates.Active:
					return "Active";
				case (int)CallStates.Cancelled:
					return "Cancelled";
				case (int)CallStates.Closed:
					return "Closed";
				case (int)CallStates.Unfounded:
					return "Unfounded";
			}

			return "Unknown";
		}

		public bool HasAnyDispatches()
		{
			if (Dispatches != null && Dispatches.Any())
				return true;

			if (GroupDispatches != null && GroupDispatches.Any())
				return true;

			if (UnitDispatches != null && UnitDispatches.Any())
				return true;

			if (RoleDispatches != null && RoleDispatches.Any())
				return true;

			return false;
		}

		public void IncreaseDispatchCount()
		{
			PreviousDispatchCount = DispatchCount;
			DispatchCount++;
		}

		public bool DidDispatchCountChange()
		{
			if (PreviousDispatchCount == 0)
				return false;

			return PreviousDispatchCount != DispatchCount;
		}

		public bool HasValidGeolocationData()
		{
			if (!String.IsNullOrWhiteSpace(GeoLocationData) && GeoLocationData.Length > 3)
			{
				var geo = GeoLocationData.Split(char.Parse(","));
				if (geo.Length == 2)
				{
					double r1 = 0;
					double r2 = 0;

					if (double.TryParse(geo[0], out r1) && double.TryParse(geo[1], out r2))
						return true;
				}
			}

			return false;
		}
	}
}
