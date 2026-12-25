using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// Plan §20, Shifts: a supervisor's approval of a shift trade is an L1 signature (<see cref="SignatureUse.ShiftTradeApproval"/>) taken by
	/// the controller that approves it, after its own authority and labor-rule checks and before the trade is marked approved, so the decision
	/// still runs through those checks (the generic signature point would bypass them). The artifact holds only what the approval does not
	/// change: the trade, both signups, both people, the day and the request time. When the approval then fails, the signature is voided.
	/// </summary>
	public static class ShiftTradeApprovalSignature
	{
		public const string Refused = "shift_trade_signature_refused";

		/// <summary>The canonical trade text (pure; approving the trade changes none of these fields, so verification recomputes it).</summary>
		public static string Artifact(ShiftSignupTrade trade) =>
			SignaturePointSourceBase.Artifact(
				("kind", "shift-trade/1"),
				("trade", trade?.ShiftSignupTradeId),
				("source", trade?.SourceShiftSignupId),
				("target", trade?.TargetShiftSignupId),
				("from", (trade?.SourceUserId ?? string.Empty).ToLowerInvariant()),
				("to", (trade?.UserId ?? string.Empty).ToLowerInvariant()),
				("day", Stamp(trade?.SourceDay)),
				("workshiftDay", trade?.WorkshiftDayId),
				("requested", Stamp(trade?.RequestedOn)));

		// Without the DateTime kind, which a cached read may not keep.
		private static string Stamp(DateTime? value) => value?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

		public static string Hash(ShiftSignupTrade trade) => SignaturePolicy.HashArtifact(Artifact(trade));

		/// <summary>The trade as the statement names it.</summary>
		public static string Label(ShiftSignupTrade trade) => "#" + (trade?.ShiftSignupTradeId ?? 0).ToString(CultureInfo.InvariantCulture);

		/// <summary>True when an approval of <paramref name="trade"/> would be recorded (pending and not denied), so a signature is taken.</summary>
		public static bool NeedsSignature(ShiftSignupTrade trade, bool approve) => approve && trade != null && trade.ApprovalPending && !trade.Denied;

		/// <summary>Signs the approval (L1, the signed-in session). The caller checks <see cref="SignatureResult.Succeeded"/>.</summary>
		public static Task<SignatureResult> SignAsync(ISignatureService signatures, int departmentId, ShiftSignupTrade trade, SignatureProof proof,
			CancellationToken cancellationToken = default)
		{
			var hash = Hash(trade);
			var statement = Resgrid.Localization.Areas.User.Signatures.SignatureTexts.Get("PointShiftTradeApprovalStatement", CultureInfo.CurrentUICulture.Name,
				Label(trade), SignaturePolicy.ShortCode(hash));
			return signatures.SignAsync(new SignatureRequest
			{
				DepartmentId = departmentId,
				Use = SignatureUse.ShiftTradeApproval,
				SubjectId = trade.ShiftSignupTradeId.ToString(CultureInfo.InvariantCulture),
				RevisionId = (trade.RequestedOn ?? DateTime.MinValue).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
				ArtifactSha256 = hash,
				StatementText = statement
			}, proof, cancellationToken);
		}
	}

	/// <summary>Shared by the signatures a module takes before it records its own decision (shift trades, the dispatcher desk).</summary>
	public static class OperationalSignatures
	{
		/// <summary>Why the signature was refused, in the member's language (the Signatures "Outcome..." text).</summary>
		public static string RefusalText(SignatureResult signed) =>
			Resgrid.Localization.Areas.User.Signatures.SignatureTexts.Get("Outcome" + (signed == null || signed.Outcome == SignatureOutcomes.Signed
				? SignatureOutcomes.InvalidRequest : signed.Outcome), CultureInfo.CurrentUICulture.Name);

		/// <summary>Voids a signature whose decision was not recorded (never throws).</summary>
		public static async Task VoidQuietlyAsync(ISignatureService signatures, int departmentId, SignatureResult signed, string userId, string reason)
		{
			if (signatures == null || signed?.Record == null)
				return;
			try
			{
				await signatures.VoidAsync(departmentId, signed.Record.SignatureRecordId, userId, reason, CancellationToken.None);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Signature {signed.Record.SignatureRecordId} could not be voided after its decision was not recorded.");
			}
		}
	}

	/// <summary>Verifies a shift trade approval: recomputes the trade artifact from the stored trade.</summary>
	public sealed class ShiftTradeApprovalArtifactSource : ISignatureArtifactSource
	{
		private readonly Lazy<IShiftsService> _shifts;

		public ShiftTradeApprovalArtifactSource(Lazy<IShiftsService> shifts)
		{
			_shifts = shifts;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.ShiftTradeApproval;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || !int.TryParse(record.SubjectId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
				return null;
			var trade = await _shifts.Value.GetShiftTradeByIdAsync(id);
			return trade == null || trade.GetDepartmentId() != record.DepartmentId ? null : ShiftTradeApprovalSignature.Hash(trade);
		}
	}

	/// <summary>
	/// Plan §20, dispatcher desk: a dispatcher who signs themself off the desk attests the hand-over with an L1 signature
	/// (<see cref="SignatureUse.DispatcherDeskSignOff"/>) bound to that desk session (the presence row and the time it signed in). The v4 SignOff
	/// endpoint takes it before the sign-off and voids it when nothing was signed off. The automatic sign-off at shift end
	/// (DispatcherDeskConfig.SignOffAtShiftEnd, the presence sweep) is not a person's decision and is not signed.
	/// </summary>
	public static class DispatcherDeskSignOffSignature
	{
		public const string Refused = "dispatcher_desk_signature_refused";

		/// <summary>"{presence id}.{signed-in ticks}": one subject per desk session, so a later session never changes an earlier signature.</summary>
		public static string SubjectId(DispatcherPresence presence) =>
			presence?.SignedInOn == null || string.IsNullOrWhiteSpace(presence.DispatcherPresenceId)
				? null
				: presence.DispatcherPresenceId.Trim() + "." + presence.SignedInOn.Value.Ticks.ToString(CultureInfo.InvariantCulture);

		public static bool TryParse(string subjectId, out string presenceId, out DateTime signedInOn)
		{
			presenceId = null;
			signedInOn = default;
			var dot = subjectId?.LastIndexOf('.') ?? -1;
			if (dot <= 0 || !long.TryParse(subjectId.Substring(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
				ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
				return false;
			presenceId = subjectId.Substring(0, dot);
			signedInOn = new DateTime(ticks, DateTimeKind.Utc);
			return true;
		}

		/// <summary>The canonical session text (the presence row's id and person never change; the session start comes from the subject id).</summary>
		public static string Artifact(string presenceId, string userId, DateTime signedInOn) =>
			SignaturePointSourceBase.Artifact(
				("kind", "dispatcher-desk-session/1"),
				("presence", (presenceId ?? string.Empty).ToLowerInvariant()),
				("user", (userId ?? string.Empty).ToLowerInvariant()),
				("signedIn", signedInOn.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture)));

		public static string Label(DateTime signedInOn) => signedInOn.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

		/// <summary>Signs the dispatcher's own sign-off of <paramref name="presence"/>'s session (L1). Null when the session cannot be named.</summary>
		public static async Task<SignatureResult> SignAsync(ISignatureService signatures, int departmentId, DispatcherPresence presence, SignatureProof proof,
			CancellationToken cancellationToken = default)
		{
			var subjectId = SubjectId(presence);
			if (subjectId == null || subjectId.Length > SignatureRecord.SubjectIdMaxLength)
				return null;
			var hash = SignaturePolicy.HashArtifact(Artifact(presence.DispatcherPresenceId, presence.UserId, presence.SignedInOn.Value));
			var statement = Resgrid.Localization.Areas.User.Signatures.SignatureTexts.Get("PointDispatcherDeskSignOffStatement", CultureInfo.CurrentUICulture.Name,
				Label(presence.SignedInOn.Value), SignaturePolicy.ShortCode(hash));
			return await signatures.SignAsync(new SignatureRequest
			{
				DepartmentId = departmentId,
				Use = SignatureUse.DispatcherDeskSignOff,
				SubjectId = subjectId,
				RevisionId = presence.SignedInOn.Value.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
				ArtifactSha256 = hash,
				StatementText = statement
			}, proof, cancellationToken);
		}
	}

	/// <summary>Verifies a dispatcher desk sign-off: recomputes the session artifact from the stored presence row and the subject id.</summary>
	public sealed class DispatcherDeskSignOffArtifactSource : ISignatureArtifactSource
	{
		private readonly IDispatcherPresencesRepository _presences;

		public DispatcherDeskSignOffArtifactSource(IDispatcherPresencesRepository presences)
		{
			_presences = presences;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.DispatcherDeskSignOff;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || !DispatcherDeskSignOffSignature.TryParse(record.SubjectId, out var presenceId, out var signedInOn))
				return null;
			var presence = await _presences.GetByIdAsync(presenceId);
			return presence == null || presence.DepartmentId != record.DepartmentId
				? null
				: SignaturePolicy.HashArtifact(DispatcherDeskSignOffSignature.Artifact(presence.DispatcherPresenceId, presence.UserId, signedInOn));
		}
	}
}
