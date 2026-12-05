namespace Resgrid.Model
{
	public enum ReportTypes
	{
		Staffing = 0,
		Personnel = 1,
		Certifications = 2,
		ShiftReadiness = 3,
		ChecklistCompliance = 4,
		ChecklistMissed = 5,
		InventoryOnHand = 6,
		InventoryUsage = 7,
		InventoryExpiration = 8,
		InventoryLowStock = 9,
		InventoryTransferHistory = 10,
		InventoryIssuance = 11,
		InventoryValuation = 12,
		ControlledSubstanceLog = 13,
		/// <summary>Workforce &amp; Business Operations plan Phase D (registry 14): person × type and unit × type certification compliance.</summary>
		CertificationCompliance = 14,
		/// <summary>Incident Back Office (registry 15, plan §9.29): the scheduled situation report of each open activation.</summary>
		IncidentSituationReport = 15,
		/// <summary>Incident Back Office (registry 16, plan §9.29): the daily cost report of each open activation (LI-C).</summary>
		IncidentDailyCost = 16,
		/// <summary>Industrial ERT G11 MR2 (Readiness Pro, registry 17): the ERT management report: checks done and missed, work orders,
		/// impairments and fire watches, equipment service due. Counts only, so the scheduled PDF carries no names or protected values.</summary>
		ErtManagement = 17,
		/// <summary>Workforce Pro SM10b (registry 18): task completion and overdue by owner or category for a date range, CSV and Excel from
		/// the Tasks module's Reports tab. Operational fields only (no description, notes or comments).</summary>
		DepartmentTaskCompletion = 18,
		/// <summary>Lifeguard use case G4 (registry 19): the annual statistics in the USLA categories from the lifeguard daily logs, counts only.
		/// A delivery in January covers the year just ended, any other month the current year to date.</summary>
		UslaAnnualStatistics = 19
	}
}
