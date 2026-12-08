using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Shifts SM4 coverage look-ahead (shifts plan §4.12): whether the look-ahead runs for the department and how many open coverage alerts
	/// (shift days short of their positions or role coverage) start in the next <see cref="ShiftCoverageService.LookAheadDays"/> days. Counts
	/// only. A failed read fails the source.
	/// </summary>
	public sealed class ShiftCoverageEvidenceSource(IShiftCoverageService coverage) : IAdminAssistEvidenceSource
	{
		public string SourceId => "ShiftCoverage";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "coverageLookAheadOn", "upcomingCoverageShortfalls" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var on = await coverage.IsEnabledAsync(actor.DepartmentId);
			var shortfalls = 0;
			if (on)
			{
				var alerts = await coverage.GetOpenAlertsAsync(actor.DepartmentId, ShiftCoverageService.LookAheadDays)
					?? throw new InvalidOperationException("Coverage alerts unavailable.");
				ct.ThrowIfCancellationRequested();
				shortfalls = alerts.Count(a => a != null);
			}

			return new[]
			{
				new ConfigurationEvidence("coverageLookAheadOn", EvidenceState.Known, SourceId, "shift-coverage-v1", now, Boolean: on),
				new ConfigurationEvidence("upcomingCoverageShortfalls", EvidenceState.Known, SourceId, "shift-coverage-v1", now, Number: shortfalls)
			};
		}
	}

	/// <summary>
	/// Shifts SM4 labor rules (shifts plan §4.6): whether an active rule set is checked, and how many Block findings were overridden in the last
	/// <see cref="OverrideWindowDays"/> days (frequent overrides: the rules do not fit how the department staffs, or people work past safe
	/// limits). Counts only; never a reason or a member. A failed read fails the source.
	/// </summary>
	public sealed class LaborRulesEvidenceSource(ILaborRulesService labor) : IAdminAssistEvidenceSource
	{
		public const int OverrideWindowDays = 30;

		public string SourceId => "LaborRules";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "laborRulesActive", "laborOverrides30Days" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var active = false;
			var overrides = 0;
			if (await labor.IsEnabledAsync(actor.DepartmentId))
			{
				active = await labor.CountActiveRuleSetsAsync(actor.DepartmentId) > 0;
				ct.ThrowIfCancellationRequested();
				if (active)
					overrides = await labor.CountOverridesAsync(actor.DepartmentId, OverrideWindowDays);
			}

			return new[]
			{
				new ConfigurationEvidence("laborRulesActive", EvidenceState.Known, SourceId, "labor-rules-v1", now, Boolean: active),
				new ConfigurationEvidence("laborOverrides30Days", EvidenceState.Known, SourceId, "labor-rules-v1", now, Number: overrides)
			};
		}
	}

	/// <summary>
	/// Shifts SM5 callbacks (shifts plan §4.10): whether vacancies are on, how many open vacancies start within the delivery policy's unfilled
	/// alert lead (at least one hour) with nobody placed, and whether the department's offer log last verified broken (the hash chain no longer
	/// matches: a row was changed or removed outside Resgrid). Read department-wide from the repositories, not through a member's access. Counts
	/// and a flag only. A failed read fails the source.
	/// </summary>
	public sealed class VacanciesEvidenceSource(IVacancyService vacancies, IDepartmentSettingsService settings, IStaffingVacanciesRepository vacancyRows,
		IVacancyOfferChainCheckpointsRepository checkpoints) : IAdminAssistEvidenceSource
	{
		public string SourceId => "Vacancies";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "vacanciesOn", "vacanciesUnfilledSoon", "offerLogBroken" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var on = await vacancies.IsEnabledAsync(actor.DepartmentId);
			var unfilledSoon = 0;
			var broken = false;
			if (on)
			{
				var policy = (await settings.GetVacancyDeliveryPolicyAsync(actor.DepartmentId) ?? new VacancyDeliveryPolicy()).Normalized();
				var nowUtc = DateTime.SpecifyKind(now, DateTimeKind.Utc);
				var until = nowUtc.AddHours(Math.Max(1, policy.UnfilledAlertHours));
				var open = await vacancyRows.GetForDepartmentAsync(actor.DepartmentId, nowUtc, until, true)
					?? throw new InvalidOperationException("Vacancies unavailable.");
				ct.ThrowIfCancellationRequested();
				unfilledSoon = open.Count(v => v != null && v.IsOpen && v.StartsOnUtc >= nowUtc && v.StartsOnUtc <= until);
				broken = (await checkpoints.GetAsync(actor.DepartmentId))?.IsBroken == true;
			}

			return new[]
			{
				new ConfigurationEvidence("vacanciesOn", EvidenceState.Known, SourceId, "vacancies-v1", now, Boolean: on),
				new ConfigurationEvidence("vacanciesUnfilledSoon", EvidenceState.Known, SourceId, "vacancies-v1", now, Number: unfilledSoon),
				new ConfigurationEvidence("offerLogBroken", EvidenceState.Known, SourceId, "vacancies-v1", now, Boolean: broken)
			};
		}
	}
}
