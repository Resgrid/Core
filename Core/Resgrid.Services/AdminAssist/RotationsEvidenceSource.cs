using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Helpers;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;

namespace Resgrid.Services.AdminAssist
{
	/// <summary>
	/// Shifts SM3 rotations (shifts plan §4.3): whether any shift follows a rotation, how many patterns in use leave cycle days with no crew
	/// working (often intended for a 5-2 pattern, a gap in a 24-hour department), and how many active rotations are behind (see
	/// <see cref="BehindDays"/>: the nightly generation is not running). Counts only. A failed read, the feature flag's included, fails the
	/// source rather than reporting rotations as known to be unused.
	/// </summary>
	public sealed class RotationsEvidenceSource(IShiftRotationService rotations, IDepartmentsService departments, IFeatureToggleService flags) : IAdminAssistEvidenceSource
	{
		/// <summary>
		/// The behind threshold, capped by each rotation's configured horizon: an active rotation is behind when it is generated through fewer
		/// than min(<see cref="BehindDays"/>, its days ahead) days from today (department local). One generated through its whole horizon is
		/// never behind, even when that horizon is shorter than this (the default horizon is 400 days).
		/// </summary>
		public const int BehindDays = 30;

		public string SourceId => "Rotations";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "rotationsInUse", "rotationPatternsWithGaps", "rotationBindingsBehind" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var inUse = false;
			var gaps = 0;
			var behind = 0;
			var enabled = await rotations.IsEnabledAsync(actor.DepartmentId);
			if (!enabled)
			{
				// IsEnabledAsync fails shut: a flag-store outage reads as off. Confirm with a read that throws on a store failure, so an outage
				// fails this source (its evidence unknown) instead of reporting rotations as known to be unused (CR127).
				_ = await flags.EvaluateFreshAsync(FeatureFlagKeys.ShiftsRotations, actor.DepartmentId) ?? throw new InvalidOperationException("Rotations flag unavailable.");
			}
			else
			{
				var active = (await rotations.GetRotationsAsync(actor.DepartmentId) ?? throw new InvalidOperationException("Rotations unavailable."))
					.Where(r => r != null && r.IsActive).ToList();
				ct.ThrowIfCancellationRequested();
				inUse = active.Count > 0;
				if (inUse)
				{
					var department = await departments.GetDepartmentByIdAsync(actor.DepartmentId, true) ?? throw new InvalidOperationException("Department unavailable.");
					var localToday = now.TimeConverter(department).Date;
					var patternIds = new HashSet<int>(active.Select(r => r.RotationPatternId));
					var patterns = await rotations.GetPatternsAsync(actor.DepartmentId) ?? throw new InvalidOperationException("Patterns unavailable.");
					gaps = patterns.Where(p => p != null && patternIds.Contains(p.RotationPatternId)).Count(p => (RotationGrid.Parse(p)?.GapDays().Count ?? 0) > 0);
					behind = active.Count(r => !r.GeneratedThrough.HasValue || r.GeneratedThrough.Value.Date < localToday.AddDays(Math.Min(BehindDays, RotationGenerator.DaysAhead(r))));
				}
			}

			ConfigurationEvidence Count(string id, int value) => new(id, EvidenceState.Known, SourceId, "rotations-v1", now, Number: value);
			return new[]
			{
				new ConfigurationEvidence("rotationsInUse", EvidenceState.Known, SourceId, "rotations-v1", now, Boolean: inUse),
				Count("rotationPatternsWithGaps", gaps),
				Count("rotationBindingsBehind", behind)
			};
		}
	}
}
