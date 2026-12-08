using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model.ShiftPacks;

namespace Resgrid.Model.Services
{
	/// <summary>
	/// Shifts SM9 volunteer activity points (free, shifts plan §4.15, R15): the department's points program (the "activity-points" pack settings,
	/// started from <see cref="ActivityPointsPresets"/>), the append-only credit ledger with credits synced from data Resgrid already has (calls
	/// the member responded to or was on scene at, verified training, calendar check-ins of the category's types, shift days worked), manual
	/// credits and reversals, members' correction requests, and the annual service-credit report. Every refusal is a
	/// <see cref="ShiftPackException"/>: 404 PackDisabled, 403 PermissionRequired / MembershipRequired, 400 with codes, 409 Conflict.
	/// Managers hold Manage Activity Points (154) or are department admins; members see their own points while the program allows it.
	/// </summary>
	public interface IActivityPointsService
	{
		Task<ActivityPointsContext> GetContextAsync(int departmentId, string userId);

		/// <summary>A preset program with its names in <paramref name="culture"/> (the department edits every value before or after saving).</summary>
		ActivityPointsProgram BuildPreset(string presetKey, string name, System.Globalization.CultureInfo culture = null);

		/// <summary>Validates and saves the program (managers). Returns the new revision.</summary>
		Task<int> SaveProgramAsync(int departmentId, string userId, ActivityPointsProgram program, int? expectedRevision, string ipAddress = null, string userAgent = null);

		/// <summary>
		/// Writes the credits the program's categories derive for <paramref name="year"/> up to now (managers), idempotently (one credit per
		/// member, category and source reference) and bounded per run. Flat, Office and Other categories and categories without calendar types are
		/// manual only.
		/// </summary>
		Task<ActivityPointsSyncResult> SyncAsync(int departmentId, string userId, int year, CancellationToken cancellationToken = default);

		/// <summary>The ledger for a program year: managers any member (or all), members their own.</summary>
		Task<ActivityCreditPage> GetCreditsAsync(int departmentId, string userId, int year, string memberUserId, string categoryKey, int skip, int take);

		/// <summary>A manager's manual credit (audited ActivityPointsManualCredit, ids only).</summary>
		Task<ActivityCreditEntry> AddManualCreditAsync(int departmentId, string userId, ActivityManualCreditInput input, string ipAddress = null, string userAgent = null);

		/// <summary>A manager reverses an entry: a reversing entry with the negative quantity (append-only; audited).</summary>
		Task<ActivityCreditEntry> ReverseEntryAsync(int departmentId, string userId, string entryId, string ipAddress = null, string userAgent = null);

		/// <summary>A member asks for a correction of their own credits (reason up to 500 characters).</summary>
		Task<ActivityCreditCorrection> RequestCorrectionAsync(int departmentId, string userId, ActivityCorrectionInput input);

		/// <summary>The member withdraws their own pending request.</summary>
		Task<ActivityCreditCorrection> WithdrawCorrectionAsync(int departmentId, string userId, string correctionId, int expectedRevision);

		/// <summary>A manager approves (writes the reversal and/or the new credit) or denies a pending request (audited ActivityPointsCorrectionDecided).</summary>
		Task<ActivityCreditCorrection> DecideCorrectionAsync(int departmentId, string userId, string correctionId, bool approve, int expectedRevision,
			string ipAddress = null, string userAgent = null);

		/// <summary>Correction requests: managers every member's (or one member's), members their own; pending first, newest first.</summary>
		Task<List<ActivityCorrectionView>> GetCorrectionsAsync(int departmentId, string userId, bool pendingOnly, string memberUserId = null);

		/// <summary>
		/// The annual service-credit report for a program year: managers every member (a bounded sync runs first unless <paramref name="sync"/> is
		/// false or one ran moments ago), members their own row.
		/// </summary>
		Task<ActivityPointsReport> GetReportAsync(int departmentId, string userId, int year, bool sync = true, CancellationToken cancellationToken = default);

		/// <summary>The report for the scheduled delivery (ReportTypes 22): a system read after a bounded sync, every member.</summary>
		Task<ActivityPointsReport> GetReportForDeliveryAsync(int departmentId, int year, CancellationToken cancellationToken = default);
	}
}
