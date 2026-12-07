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
	/// working (often intended for a 5-2 pattern, a gap in a 24-hour department), and how many active rotations have generated fewer than
	/// <see cref="BehindDays"/> days ahead (the nightly generation is not running). Counts only. A failed read fails the source.
	/// </summary>
	public sealed class RotationsEvidenceSource(IShiftRotationService rotations, IDepartmentsService departments) : IAdminAssistEvidenceSource
	{
		/// <summary>An active rotation generated through fewer days ahead than this is behind (the horizon is 400 days by default).</summary>
		public const int BehindDays = 30;

		public string SourceId => "Rotations";

		public IReadOnlyList<string> EvidenceIds { get; } = new[] { "rotationsInUse", "rotationPatternsWithGaps", "rotationBindingsBehind" };

		public async Task<IReadOnlyList<ConfigurationEvidence>> ReadAsync(AdminAssistActor actor, DateTime now, CancellationToken ct)
		{
			var inUse = false;
			var gaps = 0;
			var behind = 0;
			if (await rotations.IsEnabledAsync(actor.DepartmentId))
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
					behind = active.Count(r => !r.GeneratedThrough.HasValue || r.GeneratedThrough.Value.Date < localToday.AddDays(Math.Min(BehindDays, Math.Max(1, r.GenerateDaysAhead))));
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
