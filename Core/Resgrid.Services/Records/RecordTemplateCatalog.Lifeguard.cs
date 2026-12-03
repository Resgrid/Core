using System;
using System.Collections.Generic;
using Resgrid.Model;

namespace Resgrid.Services.Records
{
	/// <summary>
	/// The Lifeguard and Aquatic Safety pack: beach, open-water, waterfront and pool lifeguard agencies.
	///
	/// The daily activity log is the tally. Its count fields carry the categories the United States Lifesaving Association
	/// publishes in its national lifesaving statistics (beach attendance, rescues, preventive actions, medical aids, boat
	/// rescues, passengers and vessel value, drownings guarded and unguarded, lost and found persons, public safety
	/// lectures and students attending), plus the rescue-cause split many agencies keep. A year of logs summed is the
	/// agency's annual statistics return (<see cref="LifeguardUslaCountFields"/>). The per-incident reports carry the
	/// detail behind those numbers and are never summed into the return a second time.
	///
	/// Nothing in this pack is an official USLA form, and nothing here submits to USLA: the agency enters its totals in the
	/// USLA reporting system or sends them to its chapter.
	/// </summary>
	public static partial class RecordTemplateCatalog
	{
		public const string LifeguardPackKey = "pack.lifeguard";
		public const string LifeguardDailyLogKey = LifeguardPackKey + ".daily-activity";

		/// <summary>
		/// The daily-log count fields in USLA statistics order (field key, USLA category label). A saved report that sums these
		/// over a calendar year is the annual return; tests pin that every key exists on the daily log and is aggregatable.
		/// </summary>
		public static readonly IReadOnlyList<KeyValuePair<string, string>> LifeguardUslaCountFields = new List<KeyValuePair<string, string>>
		{
			new KeyValuePair<string, string>("beach_attendance", "Beach Attendance"),
			new KeyValuePair<string, string>("rescues_rip_current", "Rescues - Rip Current"),
			new KeyValuePair<string, string>("rescues_surf", "Rescues - Surf"),
			new KeyValuePair<string, string>("rescues_swiftwater", "Rescues - Swiftwater"),
			new KeyValuePair<string, string>("rescues_scuba", "Rescues - Scuba"),
			new KeyValuePair<string, string>("rescues_other", "Rescues - Other"),
			new KeyValuePair<string, string>("preventive_actions", "Preventive Actions"),
			new KeyValuePair<string, string>("medical_aids_minor", "Medical Aids - Minor"),
			new KeyValuePair<string, string>("medical_aids_major", "Medical Aids - Major"),
			new KeyValuePair<string, string>("boat_rescues", "Boat - Rescues"),
			new KeyValuePair<string, string>("boat_passengers", "Boat - Passengers"),
			new KeyValuePair<string, string>("boat_vessel_value", "Boat - Vessel Value"),
			new KeyValuePair<string, string>("drownings_unguarded", "Drowning - Unguarded"),
			new KeyValuePair<string, string>("drownings_guarded", "Drowning - Guarded"),
			new KeyValuePair<string, string>("lost_found_persons", "Lost and Found Persons"),
			new KeyValuePair<string, string>("enforcement_actions", "Ordinance / Law Enforcement Actions"),
			new KeyValuePair<string, string>("public_safety_lectures", "Public Safety Lectures"),
			new KeyValuePair<string, string>("students_attending", "Students Attending")
		};

		// A property, not a static field: the packs are built from RecordTemplateCatalog's static constructor, and static fields
		// declared in this partial file may not be initialized yet when that runs.
		private static string[] BeachFlags => new[] { "Green", "Yellow", "Red", "Double red", "Purple", "No flag flown" };

		private static RecordTemplatePack LifeguardPack()
		{
			var pack = new RecordTemplatePack
			{
				Key = LifeguardPackKey, Name = "Lifeguard and Aquatic Safety Pack", Category = "Aquatic safety",
				Description = "Daily tower/beach activity log with conditions, hourly attendance counts and the USLA statistics categories; water rescue, medical aid, lost and found person, boat rescue and drowning reports. Victim and patient details are restricted or protected.",
				ReleaseNotes = "Initial release (lifeguard use case).",
				Sources =
				{
					Source("USLA National Lifesaving Statistics", "United States Lifesaving Association national lifesaving statistics categories", "USLA", "2023", "https://www.usla.org/page/Statistics"),
					Source("Lifeguard Rescue Reporting System", "Lifeguard rescue reporting template (Water Rescue USA)", "UNC Charlotte", "2023", "https://aphcs.charlotte.edu/student-resources/water-rescue-usa")
				}
			};

			// ---- daily activity log: the tally ----------------------------------------------------------------
			var daily = Template(LifeguardDailyLogKey, pack.Key, "Daily Tower / Beach Activity Log", "Lifeguard", "One log per tower or beach per day: hours guarded, conditions and flags, hourly attendance counts and the day's USLA activity counts.", RmsLifecyclePreset.QuickEntry, "DAL", "unit,group",
				Section("log", "Log",
					F("log_date", "Date", RmsFieldType.Date, true, true, true), F("tower", "Tower / unit", RmsFieldType.Unit, false, true, true), F("beach", "Beach / station", RmsFieldType.Group, true, true, true),
					F("lifeguard_in_charge", "Lifeguard in charge", RmsFieldType.Person, true, true), F("guarded_from", "Guarded from", RmsFieldType.DateTime), F("guarded_to", "Guarded to", RmsFieldType.DateTime), Count("lifeguards_on_duty", "Lifeguards on duty")),
				Section("conditions", "Conditions",
					Select("flag", "Flag flown", false, true, BeachFlags), Multi("hazards", "Hazards", "Rip currents", "High surf", "Shore break", "Dangerous marine life", "Lightning", "Water quality advisory", "Debris", "Strong wind"),
					Quantity("water_temperature", "Water temperature", "temperature", "C"), Quantity("air_temperature", "Air temperature", "temperature", "C"), Quantity("surf_height", "Surf height", "length", "m"),
					Select("wind", "Wind", false, false, "Calm", "Light", "Moderate", "Strong"), Select("water_quality", "Water quality", false, true, "Good", "Advisory", "Closed"), F("closures", "Closures / flag changes", RmsFieldType.LongText)),
				Rows("attendance", "Attendance counts", null, 48, F("counted_at", "Counted at", RmsFieldType.DateTime, true), Count("in_water", "In the water"), Count("on_beach", "On the beach"), F("area", "Area / zone", RmsFieldType.ShortText)),
				Section("usla", "Activity counts (USLA categories)",
					Count("beach_attendance", "Beach attendance (day estimate)"),
					Count("rescues_rip_current", "Rescues - rip current"), Count("rescues_surf", "Rescues - surf"), Count("rescues_swiftwater", "Rescues - swiftwater"), Count("rescues_scuba", "Rescues - scuba"), Count("rescues_other", "Rescues - other"),
					Count("preventive_actions", "Preventive actions"), Count("medical_aids_minor", "Medical aids - minor"), Count("medical_aids_major", "Medical aids - major"),
					Count("boat_rescues", "Boat rescues"), Count("boat_passengers", "Boat passengers"), Money("boat_vessel_value", "Vessel value"),
					Count("drownings_unguarded", "Drownings - unguarded"), Count("drownings_guarded", "Drownings - guarded"),
					Count("lost_found_persons", "Lost and found persons"), Count("enforcement_actions", "Ordinance / law enforcement actions"),
					Count("public_safety_lectures", "Public safety lectures"), Count("students_attending", "Students attending")),
				Section("notes", "Notes", F("notable_events", "Notable events", RmsFieldType.LongText), F("equipment_issues", "Equipment issues", RmsFieldType.LongText), F("signature", "Lifeguard in charge signature", RmsFieldType.Signature)));
			daily.Schema.FindField("beach_attendance").Help = "Peak-hour count or the agency's estimating method (for example peak count × turnover). Use the same method all season.";
			daily.Schema.FindField("preventive_actions").Help = "Contacts that moved someone out of danger before a rescue was needed.";
			daily.Schema.FindField("medical_aids_major").Help = "Aids needing advanced care or transport; minor aids are first aid on the beach.";
			daily.Schema.FindField("drownings_guarded").Help = "Deaths in the water of a guarded area during guarded hours.";
			pack.Definitions.Add(WithOverlays(daily,
				Fr("log_date", "Date", "tower", "Tour / unité", "beach", "Plage / poste", "lifeguard_in_charge", "Sauveteur responsable", "flag", "Drapeau", "water_temperature", "Température de l'eau", "surf_height", "Hauteur des vagues", "beach_attendance", "Achalandage de la plage", "preventive_actions", "Actions préventives"),
				Units(("water_temperature", "F"), ("air_temperature", "F"), ("surf_height", "ft")),
				Units(("water_temperature", "C"), ("air_temperature", "C"), ("surf_height", "m"))));

			// ---- water rescue ---------------------------------------------------------------------------------
			var rescue = Template(LifeguardPackKey + ".water-rescue", pack.Key, "Water Rescue Report", "Lifeguard", "One rescue: cause, how the victim was recognized, rescue method and equipment, distances, and each victim's outcome.", RmsLifecyclePreset.ReviewRequired, "RES", "call,unit,group",
				Section("incident", "Incident",
					F("occurred_at", "Occurred at", RmsFieldType.DateTime, true, true), F("location", "Location", RmsFieldType.Address, true, true), F("beach", "Beach / station", RmsFieldType.Group, false, true, true), F("tower", "Tower / unit", RmsFieldType.Unit, false, true, true),
					F("primary_rescuer", "Primary rescuer", RmsFieldType.Person, true, true)),
				Rows("assisting", "Assisting members", null, 20, F("member", "Member", RmsFieldType.Person, true), F("unit", "Unit", RmsFieldType.Unit)),
				Section("circumstances", "Circumstances",
					Select("cause", "Cause", true, true, "Rip current", "Surf", "Swiftwater", "Scuba", "Other"),
					Select("victim_activity", "Activity before rescue", false, true, "Swimming", "Wading", "Surfing", "Bodyboarding", "Paddleboarding", "Boating", "Fishing", "Snorkeling or diving", "Other"),
					Select("recognized_by", "How recognized", false, true, "Tower scan", "Roving patrol", "Reported by public", "Self-reported", "Other"),
					Select("flag", "Flag flown", false, true, BeachFlags), Select("attendance_level", "Attendance at the time", false, false, "Light", "Moderate", "Heavy"), Quantity("water_depth", "Water depth", "length", "m")),
				Section("response", "Response",
					Select("rescue_method", "Rescue method", true, true, "Swim", "Rescue board", "Rescue watercraft", "Boat", "Vehicle", "Combination"),
					Multi("equipment", "Equipment used", "Rescue tube", "Rescue can", "Fins", "Rescue board", "Rescue watercraft", "Boat", "Spinal board", "AED", "Oxygen"),
					Quantity("distance_land", "Distance on land", "length", "m"), Quantity("distance_water", "Distance in water", "length", "m"), Count("victims", "Victims")),
				Rows("victims_detail", "Victims", null, 20,
					F("victim_name", "Name", RmsFieldType.ShortText, false, false, false, RmsFieldClassification.Restricted), F("victim_age", "Approximate age", RmsFieldType.Integer, false, false, false, RmsFieldClassification.Restricted),
					Select("flotation", "Flotation worn", false, false, "None", "Life jacket", "Other device"),
					Select("outcome", "Outcome", true, true, "Returned uninjured", "First aid", "Transported", "CPR performed", "Fatal"),
					F("injuries", "Injuries / care given", RmsFieldType.LongText, false, false, false, RmsFieldClassification.Protected)),
				Section("narrative", "Narrative", F("narrative", "Narrative", RmsFieldType.LongText, true)),
				Section("review", "Review", F("reviewer", "Reviewer", RmsFieldType.Person), F("review_notes", "Review notes", RmsFieldType.LongText), F("rescuer_signature", "Rescuer signature", RmsFieldType.Signature, true)));
			Policy(rescue, "subject-clue-recovery", RmsFieldClassification.Restricted, "Victims are identifiable members of the public.", "victim_name", "victim_age");
			Policy(rescue, "treatment-casualty", RmsFieldClassification.Protected, "Injuries and care given are health information; sealed under ADP where enrolled.", "injuries");
			pack.Definitions.Add(WithOverlays(rescue,
				Fr("occurred_at", "Survenu le", "cause", "Cause", "primary_rescuer", "Sauveteur principal", "rescue_method", "Méthode de sauvetage", "outcome", "Résultat", "narrative", "Récit"),
				Units(("water_depth", "ft"), ("distance_land", "ft"), ("distance_water", "ft")),
				Units(("water_depth", "m"), ("distance_land", "m"), ("distance_water", "m")),
				"victim_name", "victim_age", "injuries"));

			// ---- medical aid ----------------------------------------------------------------------------------
			var medical = Template(LifeguardPackKey + ".medical-aid", pack.Key, "Lifeguard Medical Aid", "Lifeguard", "First aid or medical care given by lifeguards: minor or major (USLA), complaint, care, and disposition including EMS hand-off.", RmsLifecyclePreset.ReviewRequired, "MED", "call,unit,group",
				Section("incident", "Incident", F("occurred_at", "Occurred at", RmsFieldType.DateTime, true, true), F("location", "Location", RmsFieldType.Address, false, true), F("beach", "Beach / station", RmsFieldType.Group, false, true, true), F("provider", "Lifeguard / provider", RmsFieldType.Person, true, true)),
				Section("aid", "Aid",
					Select("severity", "Severity (USLA)", true, true, "Minor", "Major"),
					Select("complaint", "Chief complaint", true, true, "Marine life sting or bite", "Laceration or abrasion", "Heat illness", "Possible spinal injury", "Cardiac", "Breathing difficulty or near drowning", "Fracture or dislocation", "Allergic reaction", "Other"),
					F("patient_name", "Patient name", RmsFieldType.ShortText, false, false, false, RmsFieldClassification.Restricted), F("patient_age", "Approximate age", RmsFieldType.Integer, false, false, false, RmsFieldClassification.Restricted),
					F("assessment", "Assessment and care", RmsFieldType.LongText, false, false, false, RmsFieldClassification.Protected)),
				Section("disposition", "Disposition",
					Select("disposition", "Disposition", true, true, "Released", "Refused care", "Transported by EMS", "Left by private vehicle"),
					F("ems_called", "EMS called", RmsFieldType.Boolean, false, false, true), F("ems_agency", "EMS agency / unit", RmsFieldType.ShortText), F("refusal_signature", "Refusal signature", RmsFieldType.Signature, false, false, false, RmsFieldClassification.Restricted)),
				Section("review", "Review", F("reviewer", "Reviewer", RmsFieldType.Person), F("provider_signature", "Provider signature", RmsFieldType.Signature, true)));
			medical.Schema.FindField("ems_agency").Rules.Add(ShowWhen("ems_called", "true"));
			medical.Schema.FindField("refusal_signature").Rules.Add(ShowWhen("disposition", "refused-care"));
			// The refusal signature is the patient's own mark: it identifies them as surely as their name.
			Policy(medical, "subject-clue-recovery", RmsFieldClassification.Restricted, "Patients are identifiable members of the public, and a care refusal carries the patient's signature.", "patient_name", "patient_age", "refusal_signature");
			Policy(medical, "treatment-casualty", RmsFieldClassification.Protected, "Assessment and care are health information; sealed under ADP where enrolled.", "assessment");
			pack.Definitions.Add(WithOverlays(medical, Fr("occurred_at", "Survenu le", "severity", "Gravité", "complaint", "Plainte principale", "disposition", "Décision"), null, null, "patient_name", "patient_age", "assessment", "refusal_signature"));

			// ---- lost and found person ------------------------------------------------------------------------
			var lost = Template(LifeguardPackKey + ".lost-found-person", pack.Key, "Lost / Found Person", "Lifeguard", "A lost child or adult reported to lifeguards: description, last seen, search actions and reunification.", RmsLifecyclePreset.QuickEntry, "LFP", "call,group",
				Section("report", "Report", F("reported_at", "Reported at", RmsFieldType.DateTime, true, true), F("beach", "Beach / station", RmsFieldType.Group, false, true, true), F("taken_by", "Taken by", RmsFieldType.Person, true, true), Select("person_type", "Person", true, true, "Child", "Adult", "Vulnerable adult")),
				Section("person", "Missing person",
					F("person_name", "Name", RmsFieldType.ShortText, false, false, false, RmsFieldClassification.Restricted), F("person_age", "Age", RmsFieldType.Integer, false, false, false, RmsFieldClassification.Restricted),
					F("description", "Description and clothing", RmsFieldType.LongText, true, false, false, RmsFieldClassification.Restricted), F("last_seen", "Last seen", RmsFieldType.ShortText, false, false, false, RmsFieldClassification.Restricted),
					F("reporting_party", "Reporting party and phone", RmsFieldType.ShortText, false, false, false, RmsFieldClassification.Restricted)),
				Section("search", "Search", F("search_actions", "Search actions", RmsFieldType.LongText), F("water_search", "Water search started", RmsFieldType.Boolean, false, false, true), F("police_notified", "Police notified", RmsFieldType.Boolean, false, false, true)),
				Section("outcome", "Outcome", Select("outcome", "Outcome", true, true, "Reunited", "Handed to police", "Escalated"), F("found_at", "Found at", RmsFieldType.DateTime), Quantity("minutes_missing", "Time missing", "time", "min")));
			Policy(lost, "subject-clue-recovery", RmsFieldClassification.Restricted, "The missing person, often a child, and the reporting party are identifiable; only the restricted grant discloses them.", "person_name", "person_age", "description", "last_seen", "reporting_party");
			pack.Definitions.Add(WithOverlays(lost, Fr("reported_at", "Signalé le", "person_type", "Personne", "outcome", "Résultat"), null, null, "person_name", "person_age", "description", "last_seen", "reporting_party"));

			// ---- boat rescue / vessel assist ------------------------------------------------------------------
			var boat = Template(LifeguardPackKey + ".boat-rescue", pack.Key, "Boat Rescue / Vessel Assist", "Lifeguard", "A vessel rescued or assisted: vessel, persons aboard and estimated vessel value (USLA boat categories).", RmsLifecyclePreset.QuickEntry, "BOAT", "call,unit,group",
				Section("incident", "Incident", F("occurred_at", "Occurred at", RmsFieldType.DateTime, true, true), F("location", "Location", RmsFieldType.Address, false, true), F("responding_unit", "Responding unit", RmsFieldType.Unit, false, true, true), F("operator", "Operator", RmsFieldType.Person, true, true)),
				Section("vessel", "Vessel",
					Select("vessel_type", "Vessel type", true, true, "Powerboat", "Sailboat", "Personal watercraft", "Kayak or canoe", "Paddleboard", "Other"),
					F("registration", "Registration / hull number", RmsFieldType.ShortText, false, true), Count("passengers", "Persons aboard"), Money("vessel_value", "Estimated vessel value")),
				Section("assist", "Assist", Select("assist_type", "Type", true, true, "Rescue", "Assist or tow", "Recovery"), Select("cause", "Cause", false, true, "Mechanical", "Capsized", "Grounded", "Taking on water", "Out of fuel", "Weather", "Other"), F("narrative", "Narrative", RmsFieldType.LongText)));
			pack.Definitions.Add(WithOverlays(boat, Fr("occurred_at", "Survenu le", "vessel_type", "Type d'embarcation", "passengers", "Personnes à bord", "vessel_value", "Valeur estimée")));

			// ---- drowning / fatal or near-fatal ---------------------------------------------------------------
			var drowning = Template(LifeguardPackKey + ".drowning", pack.Key, "Drowning / Fatal or Near-Fatal Incident", "Lifeguard", "A fatal or near-fatal drowning: guarded or unguarded (USLA), timeline, resuscitation, recovery and notifications. Approval and acknowledgement required.", RmsLifecyclePreset.ApprovalAcknowledgement, "DRN", "call,unit,group",
				Section("incident", "Incident",
					F("occurred_at", "Occurred at", RmsFieldType.DateTime, true, true), F("location", "Location", RmsFieldType.Address, true, true), F("beach", "Beach / station", RmsFieldType.Group, false, true, true),
					Select("guarded", "Guarded status (USLA)", true, true, "Guarded area in guarded hours", "Guarded area outside guarded hours", "Unguarded area"),
					Select("outcome", "Outcome", true, true, "Fatal", "Survived"), Select("flag", "Flag flown", false, true, BeachFlags)),
				Section("timeline", "Timeline", F("reported_at", "Reported", RmsFieldType.DateTime), F("located_at", "Victim located", RmsFieldType.DateTime), F("removed_at", "Removed from water", RmsFieldType.DateTime), F("cpr_started_at", "CPR started", RmsFieldType.DateTime), F("ems_arrived_at", "EMS arrived", RmsFieldType.DateTime)),
				Section("victim", "Victim",
					F("victim_name", "Name", RmsFieldType.ShortText, false, false, false, RmsFieldClassification.Restricted), F("victim_age", "Age", RmsFieldType.Integer, false, false, false, RmsFieldClassification.Restricted),
					F("submersion", "Submersion and search details", RmsFieldType.LongText, false, false, false, RmsFieldClassification.Restricted), F("resuscitation", "Resuscitation and care", RmsFieldType.LongText, false, false, false, RmsFieldClassification.Protected),
					F("aed_used", "AED used", RmsFieldType.Boolean, false, false, true)),
				Section("notifications", "Notifications", F("police_notified", "Police notified", RmsFieldType.Boolean, false, false, true), F("police_reference", "Police reference", RmsFieldType.ShortText), F("medical_examiner", "Medical examiner / coroner reference", RmsFieldType.ShortText, false, false, false, RmsFieldClassification.Restricted), F("family_liaison", "Family liaison", RmsFieldType.Person)),
				Section("narrative", "Narrative", F("narrative", "Narrative", RmsFieldType.LongText, true)),
				Section("approval", "Approval", F("supervisor", "Supervisor", RmsFieldType.Person, true), F("supervisor_signature", "Supervisor signature", RmsFieldType.Signature, true)));
			Policy(drowning, "subject-clue-recovery", RmsFieldClassification.Restricted, "The victim and the circumstances of recovery are disclosed only under the restricted grant.", "victim_name", "victim_age", "submersion", "medical_examiner");
			Policy(drowning, "treatment-casualty", RmsFieldClassification.Protected, "Resuscitation and care are health information; sealed under ADP where enrolled.", "resuscitation");
			drowning.RetentionYears = 10;
			pack.Definitions.Add(WithOverlays(drowning, Fr("occurred_at", "Survenu le", "guarded", "Zone surveillée", "outcome", "Résultat", "narrative", "Récit"), null, null, "victim_name", "victim_age", "submersion", "resuscitation", "medical_examiner"));

			return pack;
		}

		private static Dictionary<string, string> Units(params (string Field, string Unit)[] pairs)
		{
			var units = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			foreach (var (field, unit) in pairs) units[field] = unit;
			return units;
		}
	}
}
