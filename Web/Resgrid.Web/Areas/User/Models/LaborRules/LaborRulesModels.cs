using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Resgrid.Localization.Areas.User.LaborRules;
using Resgrid.Model;
using Resgrid.Model.LaborRules;
using Resgrid.Model.Services;

namespace Resgrid.Web.Areas.User.Models.LaborRules
{
	/// <summary>Banners and section tabs of the labor rule pages (Shifts SM4).</summary>
	public sealed class LaborRulesShellView
	{
		public bool CanManage { get; set; }

		public bool CanViewOverrides { get; set; }

		public string Message { get; set; }

		public string Error { get; set; }
	}

	public sealed class LaborRuleSetRow
	{
		public LaborRuleSet Set { get; set; }

		public int RuleCount { get; set; }

		public string PackName { get; set; }

		public string AppliesTo { get; set; }
	}

	public sealed class LaborRulePackOption
	{
		public string Key { get; set; }

		public string Name { get; set; }

		public string Description { get; set; }

		public int RuleCount { get; set; }
	}

	public sealed class LaborRuleSetsIndexView
	{
		public List<LaborRuleSetRow> Sets { get; set; } = new List<LaborRuleSetRow>();

		public List<LaborRulePackOption> Packs { get; set; } = new List<LaborRulePackOption>();

		/// <summary>The department's today (the add form's default effective date).</summary>
		public DateTime Today { get; set; }
	}

	/// <summary>One rule on the set page: its kind's fields with the current (or default) values.</summary>
	public sealed class LaborRuleRowView
	{
		public LaborRule Rule { get; set; }

		public LaborRuleKinds Kind { get; set; }

		public LaborRuleParameters Parameters { get; set; }

		public IReadOnlyList<LaborRuleParameterFields> Fields { get; set; } = Array.Empty<LaborRuleParameterFields>();

		/// <summary>The form field id prefix (unique per row).</summary>
		public string Prefix { get; set; }
	}

	public sealed class LaborRuleSetEditView
	{
		public LaborRuleSet Set { get; set; }

		public List<LaborRuleRowView> Rules { get; set; } = new List<LaborRuleRowView>();

		/// <summary>A new rule's form (after its kind was chosen), or null.</summary>
		public LaborRuleRowView NewRule { get; set; }

		public HashSet<int> Classes { get; set; } = new HashSet<int>();

		public string PackName { get; set; }
	}

	/// <summary>The set details form (strings for dates: no culture in binding).</summary>
	public sealed class LaborRuleSetForm
	{
		public int LaborRuleSetId { get; set; }

		public string Name { get; set; }

		public string EffectiveFrom { get; set; }

		public List<int> Classes { get; set; } = new List<int>();
	}

	/// <summary>
	/// One rule's form. Numbers bind as strings and are read invariant ('.' or ','): MVC binds form decimals with the request culture
	/// (mvc-decimal-culture-binding). Night start and end are "HH:mm".
	/// </summary>
	public sealed class LaborRuleForm
	{
		public int LaborRuleSetId { get; set; }

		public int LaborRuleId { get; set; }

		public int Kind { get; set; }

		public int Severity { get; set; }

		public List<int> Points { get; set; } = new List<int>();

		public bool IsActive { get; set; }

		public string Hours { get; set; }

		public string Ratio { get; set; }

		public string WindowHours { get; set; }

		public string Days { get; set; }

		public string DaysOff { get; set; }

		public string WindowDays { get; set; }

		public string ReferenceWeeks { get; set; }

		public string JoinGapMinutes { get; set; }

		public string NightStart { get; set; }

		public string NightEnd { get; set; }

		public string MinNightHours { get; set; }

		/// <summary>The parameters typed (null when a value could not be read).</summary>
		public LaborRuleParameters ToParameters()
		{
			var p = new LaborRuleParameters();
			var ok = true;
			void Number(LaborRuleParameterFields field, string text)
			{
				if (string.IsNullOrWhiteSpace(text))
					return;
				if (decimal.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
					p.Set(field, value);
				else
					ok = false;
			}
			void Time(LaborRuleParameterFields field, string text)
			{
				if (string.IsNullOrWhiteSpace(text))
					return;
				var minute = LaborRuleFormat.ParseMinute(text);
				if (minute.HasValue)
					p.Set(field, minute.Value);
				else
					ok = false;
			}
			Number(LaborRuleParameterFields.Hours, Hours);
			Number(LaborRuleParameterFields.Ratio, Ratio);
			Number(LaborRuleParameterFields.WindowHours, WindowHours);
			Number(LaborRuleParameterFields.Days, Days);
			Number(LaborRuleParameterFields.DaysOff, DaysOff);
			Number(LaborRuleParameterFields.WindowDays, WindowDays);
			Number(LaborRuleParameterFields.ReferenceWeeks, ReferenceWeeks);
			Number(LaborRuleParameterFields.JoinGapMinutes, JoinGapMinutes);
			Time(LaborRuleParameterFields.NightStartMinute, NightStart);
			Time(LaborRuleParameterFields.NightEndMinute, NightEnd);
			Number(LaborRuleParameterFields.MinNightHours, MinNightHours);
			return ok ? p : null;
		}
	}

	public sealed class LaborRuleMemberFindings
	{
		public string MemberName { get; set; }

		public List<LaborRuleFindingLine> Lines { get; set; } = new List<LaborRuleFindingLine>();
	}

	public sealed class LaborRulePreviewView
	{
		public LaborRuleSet Set { get; set; }

		public LaborRuleActivationPreview Preview { get; set; }

		public List<LaborRuleMemberFindings> Members { get; set; } = new List<LaborRuleMemberFindings>();
	}

	public sealed class LaborRuleOptOutRow
	{
		public LaborRuleOptOut OptOut { get; set; }

		public string MemberName { get; set; }

		public string RecordedByName { get; set; }

		public bool InForce { get; set; }
	}

	public sealed class LaborRuleOptOutsView
	{
		public List<LaborRuleOptOutRow> Rows { get; set; } = new List<LaborRuleOptOutRow>();

		/// <summary>Members a new opt-out can be recorded for (user id, name).</summary>
		public List<KeyValuePair<string, string>> Members { get; set; } = new List<KeyValuePair<string, string>>();

		public DateTime Today { get; set; }
	}

	public sealed class LaborRuleOverrideRow
	{
		public LaborRuleOverrideView View { get; set; }

		public string When { get; set; }

		public string MemberName { get; set; }

		public string ByName { get; set; }

		public string KindName { get; set; }

		public string SeverityName { get; set; }

		public string PointName { get; set; }

		public string Subject { get; set; }
	}

	public sealed class LaborRuleOverridesView
	{
		public List<LaborRuleOverrideRow> Rows { get; set; } = new List<LaborRuleOverrideRow>();

		public int Days { get; set; }

		/// <summary>A reason is sealed for this page load (the ADP banner offers the reveal).</summary>
		public bool AnyWithheld { get; set; }

		/// <summary>Rendered by OverridesRevealed with a grant: the page holds plain-text reasons.</summary>
		public bool Revealed { get; set; }

		public DateTime? GrantExpiresOnUtc { get; set; }
	}

	/// <summary>One finding as a member reads it.</summary>
	public sealed class LaborRuleFindingLine
	{
		public string MemberName { get; set; }

		public string KindName { get; set; }

		public string SeverityName { get; set; }

		/// <summary>The bootstrap label class of the severity.</summary>
		public string SeverityClass { get; set; }

		public string Text { get; set; }

		/// <summary>"from – to" in department time, or empty.</summary>
		public string Window { get; set; }
	}

	/// <summary>The model of the shared findings partial.</summary>
	public sealed class LaborRuleFindingsView
	{
		public List<LaborRuleFindingLine> Lines { get; set; } = new List<LaborRuleFindingLine>();
	}

	/// <summary>The labor rule check page in front of a sign-up, assignment or trade: findings, the reason box and the same post again.</summary>
	public sealed class LaborRuleConfirmView
	{
		public string Controller { get; set; } = "Shifts";

		public string Action { get; set; }

		/// <summary>The posted fields to send again (names and values).</summary>
		public List<KeyValuePair<string, string>> Fields { get; set; } = new List<KeyValuePair<string, string>>();

		public LaborRuleFindingsView Findings { get; set; } = new LaborRuleFindingsView();

		public LaborRuleGateOutcomes Outcome { get; set; }

		/// <summary>Going ahead overrides a Block finding (the actor holds 149 for the member).</summary>
		public bool IsOverride { get; set; }

		public string CancelUrl { get; set; }

		public string Reason { get; set; }
	}

	/// <summary>Formatting shared by the labor rule pages, the Shifts check and the v4 API.</summary>
	public static class LaborRuleFormat
	{
		public const string ReasonField = "LaborRuleReason";

		/// <summary>"HH:mm" (or "H:mm") to a minute of the day.</summary>
		public static int? ParseMinute(string text)
		{
			if (string.IsNullOrWhiteSpace(text))
				return null;
			var parts = text.Trim().Split(':');
			if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ||
			    !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) || h < 0 || h > 23 || m < 0 || m > 59)
				return null;
			return h * 60 + m;
		}

		public static string Minute(int? minute) => minute.HasValue ? $"{minute.Value / 60:00}:{minute.Value % 60:00}" : string.Empty;

		public static string Number(decimal? value) => value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty;

		public static string SeverityClass(int severity) => severity switch
		{
			(int)LaborRuleSeverities.Block => "label-danger",
			(int)LaborRuleSeverities.RequireReason => "label-warning",
			(int)LaborRuleSeverities.Warn => "label-warning",
			_ => "label-info"
		};

		public static string KindName(int kind) => Enum.IsDefined(typeof(LaborRuleKinds), kind) ? LaborRulesText.KindName(((LaborRuleKinds)kind).ToString())
			: kind == LaborRuleBuiltInKinds.OverlappingShift ? LaborRulesText.OverlapName()
			: kind.ToString(CultureInfo.InvariantCulture);

		public static string SeverityName(int severity) => Enum.IsDefined(typeof(LaborRuleSeverities), severity)
			? LaborRulesText.SeverityName(((LaborRuleSeverities)severity).ToString())
			: severity.ToString(CultureInfo.InvariantCulture);

		/// <summary>The points of a rule in words ("Sign-up, Assignment").</summary>
		public static string Points(int appliesAt) => string.Join(", ", Enum.GetValues(typeof(LaborRulePoints)).Cast<LaborRulePoints>()
			.Where(p => p != LaborRulePoints.None && p != LaborRulePoints.All && (appliesAt & (int)p) != 0)
			.Select(p => LaborRulesText.PointName(p.ToString())));

		/// <summary>A finding in words.</summary>
		public static string Explain(LaborRuleFinding finding) => finding == null
			? string.Empty
			: Enum.IsDefined(typeof(LaborRuleKinds), finding.Kind)
				? LaborRulesText.Explain(((LaborRuleKinds)finding.Kind).ToString(), finding.Measured, finding.Limit)
				: finding.Kind == LaborRuleBuiltInKinds.OverlappingShift
					? LaborRulesText.ExplainOverlap(finding.Detail, finding.Measured)
					: finding.Measure;

		/// <summary>The findings as lines, most severe first; names via <paramref name="name"/>, windows in department time via <paramref name="clock"/>.</summary>
		public static List<LaborRuleFindingLine> Lines(IEnumerable<(string UserId, LaborRuleFinding Finding)> findings, Func<string, string> name, LaborRuleClock clock)
		{
			var lines = new List<LaborRuleFindingLine>();
			foreach (var (userId, finding) in (findings ?? Enumerable.Empty<(string, LaborRuleFinding)>())
				         .Where(f => f.Item2 != null).OrderByDescending(f => LaborRuleEvaluator.Rank(f.Item2.Severity)))
			{
				lines.Add(new LaborRuleFindingLine
				{
					MemberName = userId == null ? null : name?.Invoke(userId) ?? userId,
					KindName = KindName(finding.Kind),
					SeverityName = SeverityName(finding.Severity),
					SeverityClass = SeverityClass(finding.Severity),
					Text = Explain(finding),
					Window = Window(finding.WindowStartUtc, finding.WindowEndUtc, clock)
				});
			}
			return lines;
		}

		public static string Window(DateTime? fromUtc, DateTime? toUtc, LaborRuleClock clock)
		{
			if (!fromUtc.HasValue || !toUtc.HasValue)
				return string.Empty;
			var c = clock ?? LaborRuleClock.Utc;
			var culture = CultureInfo.CurrentCulture;
			return c.ToLocal(fromUtc.Value).ToString("g", culture) + " – " + c.ToLocal(toUtc.Value).ToString("g", culture);
		}

		/// <summary>The findings of a gate, one line per member and finding.</summary>
		public static LaborRuleFindingsView Findings(LaborRuleGate gate, Func<string, string> name, LaborRuleClock clock) => new LaborRuleFindingsView
		{
			Lines = Lines((gate?.Items ?? new List<LaborRuleGateItem>())
				.SelectMany(i => (i.Result?.Findings ?? new List<LaborRuleFinding>()).Select(f => (i.Input?.UserId, f))), name, clock)
		};

		/// <summary>The Warn/Info (and overridden) findings of a gate that went ahead, as one flash line.</summary>
		public static string Flash(LaborRuleGate gate)
		{
			if (gate == null || !gate.HasFindings)
				return null;
			var text = string.Join(" ", gate.Findings.OrderByDescending(f => LaborRuleEvaluator.Rank(f.Severity)).Select(Explain).Distinct());
			return string.Format(CultureInfo.CurrentCulture, LaborRulesText.Get("FlashWarnings"), text);
		}
	}
}
