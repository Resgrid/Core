using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Services;

public enum HostedDispatchUsageKind { InboundSms = 1, OutboundSms, TranslatorCharacters, SynthesisCharacters, RecognitionMilliseconds, UnattributedInboundSms,
	GuidedRecognitionMilliseconds, CaptionRecognitionMilliseconds, GuidedTranslationCharacters, CaptionTranslationCharacters,
	ReplyTranslationCharacters, GuidedReadbackCharacters }
public sealed record HostedDispatchRatedUsage(HostedDispatchUsageKind Purpose, string RateRevision, long Requests, long KnownUnits, long UnknownUnits);
public sealed record HostedDispatchOperations(int SmsReports, int LanguageMatchedOffers, int LanguageFallbackOffers,
	int ConnectedReports, long SecondsToFirstHuman, int HandoffsConfirmed, int HandoffsEnded, int ReportsAwaitingReview,
	long OldestUnresolvedSeconds, DateTime? SmsCoverageStartedOnUtc);
public sealed record HostedDispatchUsageTotal(HostedDispatchUsageKind Kind, long Requests, long KnownUnits, long PendingUnits);
public sealed record HostedDispatchUsageCheck(int DepartmentId, string AccountSid, string MessageSid);
public sealed record HostedDispatchPilotThresholdMetric(string Metric, long UsedUnits, long ThresholdUnits, double PercentUsed,
	long ProjectedMonthEndUnits, string Status);
public sealed record HostedDispatchUsageSummary(string MonthUtc, DateTime ResetOnUtc, long GuidedVoiceStarts,
	IReadOnlyList<HostedDispatchUsageTotal> Totals, IReadOnlyList<HostedDispatchPilotThresholdMetric> Thresholds);

public static class HostedDispatchUsageThresholds
{
	public static HostedDispatchUsageSummary Evaluate(DateTime monthUtc, DateTime nowUtc, IReadOnlyList<HostedDispatchUsageTotal> totals,
		int guidedVoiceMinutesLimit, int liveCaptionMinutesLimit, int translationCharactersLimit, int synthesisCharactersLimit)
	{
		var start = new DateTime(monthUtc.Year, monthUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
		var reset = start.AddMonths(1);
		var list = totals ?? Array.Empty<HostedDispatchUsageTotal>();

		long Units(params HostedDispatchUsageKind[] kinds)
		{
			long sum = 0;
			foreach (var row in list)
				if (Array.IndexOf(kinds, row.Kind) >= 0)
					sum += Math.Max(0, row.KnownUnits);
			return sum;
		}

		long Requests(HostedDispatchUsageKind kind)
		{
			long sum = 0;
			foreach (var row in list)
				if (row.Kind == kind)
					sum += Math.Max(0, row.Requests);
			return sum;
		}

		var daysInMonth = DateTime.DaysInMonth(start.Year, start.Month);
		var clampedNow = nowUtc < start ? start : (nowUtc > reset ? reset : nowUtc);
		var elapsedDays = Math.Max(1.0, (clampedNow - start).TotalDays);
		var isPastMonth = nowUtc >= reset;

		HostedDispatchPilotThresholdMetric Metric(string name, long used, int limit)
		{
			var threshold = Math.Max(1L, limit);
			var pct = Math.Round(used * 100.0 / threshold, 1, MidpointRounding.AwayFromZero);
			var projected = isPastMonth ? used : (long)Math.Ceiling(used * daysInMonth / elapsedDays);
			var status = pct >= 100.0 ? "Exceeded100" : pct >= 80.0 ? "Warning80" : "Ok";
			return new HostedDispatchPilotThresholdMetric(name, used, threshold, pct, projected, status);
		}

		var guidedMs = Units(HostedDispatchUsageKind.GuidedRecognitionMilliseconds, HostedDispatchUsageKind.RecognitionMilliseconds);
		var guidedMinutes = guidedMs <= 0 ? 0 : (long)Math.Ceiling(guidedMs / 60000.0);
		var captionMs = Units(HostedDispatchUsageKind.CaptionRecognitionMilliseconds);
		var captionMinutes = captionMs <= 0 ? 0 : (long)Math.Ceiling(captionMs / 60000.0);
		var translationChars = Units(HostedDispatchUsageKind.TranslatorCharacters, HostedDispatchUsageKind.GuidedTranslationCharacters,
			HostedDispatchUsageKind.CaptionTranslationCharacters, HostedDispatchUsageKind.ReplyTranslationCharacters);
		var synthesisChars = Units(HostedDispatchUsageKind.SynthesisCharacters, HostedDispatchUsageKind.GuidedReadbackCharacters);

		var metrics = new[]
		{
			Metric("guided_voice_minutes", guidedMinutes, guidedVoiceMinutesLimit),
			Metric("live_caption_minutes", captionMinutes, liveCaptionMinutesLimit),
			Metric("translation_characters", translationChars, translationCharactersLimit),
			Metric("synthesis_characters", synthesisChars, synthesisCharactersLimit)
		};

		var guidedStarts = Requests(HostedDispatchUsageKind.GuidedRecognitionMilliseconds);
		return new HostedDispatchUsageSummary(start.ToString("yyyy-MM"), reset, guidedStarts, list, metrics);
	}
}

public interface IHostedDispatchUsage
{
	Task RecordAsync(int departmentId, HostedDispatchUsageKind kind, string requestId, int? units);
	Task RecordAtAsync(int departmentId, HostedDispatchUsageKind kind, string requestId, int? units, DateTime observedOnUtc);
	Task<IReadOnlyList<HostedDispatchUsageTotal>> ReadMonthAsync(int departmentId, DateTime monthUtc, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchRatedUsage>> ReadRatedMonthAsync(int departmentId, DateTime monthUtc, CancellationToken token);
	Task<HostedDispatchOperations> ReadOperationsAsync(int departmentId, DateTime monthUtc, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchUsageCheck>> ClaimCarrierChecksAsync(DateTime nowUtc, CancellationToken token);
	Task<IReadOnlyList<HostedDispatchPilotThresholdMetric>> CheckPilotThresholdsAsync(int departmentId, DateTime nowUtc, CancellationToken token) =>
		Task.FromResult<IReadOnlyList<HostedDispatchPilotThresholdMetric>>(Array.Empty<HostedDispatchPilotThresholdMetric>());
}
