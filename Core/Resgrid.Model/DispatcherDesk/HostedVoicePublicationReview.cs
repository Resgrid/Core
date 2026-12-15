using System;
using System.Collections.Generic;
using System.Linq;

namespace Resgrid.Model;

public sealed record HostedVoiceGlossaryTerm(string Id, string Language, string Canonical, string[] Aliases,
	int Priority, DateTimeOffset? BeginsOnUtc, DateTimeOffset? ExpiresOnUtc, bool Approved, string ReviewedBy = null)
{
	public bool Required { get; init; }
	public HostedVoiceSiteScope Site { get; init; }
	public string QuestionKey { get; init; }
}
public sealed record HostedVoiceGlossary(int Revision, HostedVoiceGlossaryTerm[] Terms);
public sealed record HostedVoicePublicationReview(string Language, string Digest, string ReviewerId, DateTimeOffset ReviewedOnUtc);
public sealed record HostedVoiceSimulationStep(string Profile, string Question, string Input, string Destination, int Retries, int TimeoutSeconds,
	string Field = null, string Outcome = null);
public sealed record HostedVoiceProfileDifference(string Profile, string Language, string Change);
public sealed record HostedVoicePublicationPreview(IReadOnlyList<HostedVoiceSimulationStep> Routes,
	IReadOnlyList<HostedVoiceProfileDifference> Differences, IReadOnlyList<HostedVoicePublicationReview> Reviews);

public static class HostedVoiceProfileSimulation
{
	public static IEnumerable<HostedVoiceSimulationStep> Routes(HostedVoiceProfile profile)
	{
		for (var turn = 0; turn < profile.Questions.Length; turn++)
		{
			var question = profile.Questions[turn];
			var configured = question.Settings?.Branches ?? [];
			var outcome = question.Settings?.ConfirmAnswer == true ? HostedVoiceOutcomes.Confirmed : HostedVoiceOutcomes.Answered;
			var answers = (question.Choices ?? []).Select(choice => new HostedVoiceAnswer(question.Key, question.Label,
				choice.Digit, null, Value: question.Settings == null ? choice.Value ?? choice.Digit :
					HostedVoiceValues.Normalize(choice.Value ?? choice.Digit, question.Settings.AnswerKind, profile.Language), Outcome: outcome)).ToList();
			if (!question.UsesKeypad)
			{
				answers.Add(new(question.Key, question.Label, null, null, Outcome: outcome));
				answers.AddRange(configured.Where(rule => rule.Value != null)
					.Select(rule => new HostedVoiceAnswer(question.Key, question.Label, rule.Value, null, Value: rule.Value, Outcome: outcome)));
			}
			answers.AddRange(HostedVoiceOutcomes.Available(question).Where(value => value != outcome)
				.Select(value => new HostedVoiceAnswer(question.Key, question.Label, null, null, Outcome: value)));
			foreach (var answer in answers)
				yield return new(HostedVoiceProfiles.EditorId(profile), question.Key,
					question.UsesKeypad ? answer.Original ?? answer.Outcome : answer.Value ?? answer.Original ?? answer.Outcome,
					HostedVoiceBranches.Destination(profile, turn, answer), question.ResponseRetries, question.ResponseSeconds,
					question.Settings?.Field ?? question.Key, answer.Outcome);
			yield return new(HostedVoiceProfiles.EditorId(profile), question.Key, "0", HostedVoiceBranches.Dispatcher,
				question.ResponseRetries, question.ResponseSeconds);
		}
	}
}
