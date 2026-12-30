using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Services;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// e-Sign §20: the shared signing path for every registered <see cref="ISignaturePointSource"/>. The source says what is signed and who may
	/// sign; the shared layer (<see cref="ISignatureService"/>) applies the level rule and stores the record; the source's own step runs after.
	/// A member signs a revision once: signing the same revision again is refused (the panel shows "Signed").
	/// </summary>
	public class SignaturePointService : ISignaturePointService
	{
		private readonly ISignatureService _signatures;
		private readonly Dictionary<SignatureSubjectKinds, ISignaturePointSource> _sources;

		public SignaturePointService(ISignatureService signatures, IEnumerable<ISignaturePointSource> sources)
		{
			_signatures = signatures;
			_sources = new Dictionary<SignatureSubjectKinds, ISignaturePointSource>();
			foreach (var source in sources ?? Enumerable.Empty<ISignaturePointSource>())
			{
				if (source?.Use == null)
					continue;
				if (_sources.ContainsKey(source.Use.SubjectKind))
					throw new InvalidOperationException($"Two signature point sources serve {source.Use.SubjectKind}.");
				_sources[source.Use.SubjectKind] = source;
			}
		}

		public bool IsRegistered(SignatureSubjectKinds kind) => _sources.ContainsKey(kind);

		public async Task<SignaturePointView> GetAsync(int departmentId, string userId, SignatureSubjectKinds kind, string subjectId)
		{
			if (!_sources.TryGetValue(kind, out var source) || departmentId <= 0 || !ValidSubjectId(subjectId))
				return null;

			var subject = await source.DescribeAsync(departmentId, userId, subjectId.Trim());
			if (subject == null)
				return null;

			var verified = await _signatures.GetVerifiedForSubjectAsync(departmentId, kind, subjectId.Trim()) ?? new List<SignatureVerification>();
			var onRevision = verified.Where(v => v?.Record != null && string.Equals(v.Record.RevisionId ?? string.Empty, subject.RevisionId ?? string.Empty, StringComparison.Ordinal))
				.OrderBy(v => v.State == SignatureVerificationStates.Valid ? 0 : 1).ThenBy(v => v.Record.SignedOn).ToList();
			return new SignaturePointView
			{
				Kind = kind,
				SubjectId = subjectId.Trim(),
				Use = source.Use,
				Subject = subject,
				RequiredLevel = SignaturePolicy.RequiredLevel(source.Use, subject.DepartmentLevel),
				Signatures = onRevision,
				SignedByMember = !string.IsNullOrWhiteSpace(userId) && onRevision.Any(v => v.State == SignatureVerificationStates.Valid &&
					string.Equals(v.Record.SignerUserId, userId, StringComparison.OrdinalIgnoreCase))
			};
		}

		public async Task<SignaturePointResult> SignAsync(int departmentId, string userId, SignatureSubjectKinds kind, string subjectId, SignatureProof proof,
			CancellationToken cancellationToken = default)
		{
			if (!_sources.TryGetValue(kind, out var source))
				return new SignaturePointResult { Refusal = SignaturePointRefusals.UnknownPoint };

			var point = await GetAsync(departmentId, userId, kind, subjectId);
			if (point == null)
				return new SignaturePointResult { Refusal = SignaturePointRefusals.NotFound };
			if (point.SignedByMember)
				return new SignaturePointResult { Refusal = SignaturePointRefusals.AlreadySigned };
			if (string.IsNullOrWhiteSpace(userId) || !point.Subject.CanSign)
				return new SignaturePointResult { Refusal = SignaturePointRefusals.NotAllowed };

			var statement = (point.Subject.Statement ?? string.Empty).Trim();
			if (statement.Length > SignatureRecord.StatementMaxLength)
				statement = statement.Substring(0, SignatureRecord.StatementMaxLength);

			var signed = await _signatures.SignAsync(new SignatureRequest
			{
				DepartmentId = departmentId,
				Use = source.Use,
				SubjectId = point.SubjectId,
				RevisionId = point.Subject.RevisionId,
				ArtifactSha256 = point.Subject.ArtifactSha256,
				StatementText = statement,
				DepartmentLevel = point.Subject.DepartmentLevel
			}, proof, cancellationToken);

			if (signed?.Succeeded != true)
				return new SignaturePointResult { Refusal = SignaturePointRefusals.Refused, Signature = signed };

			try
			{
				// The module's own step runs to completion once the signature exists, even if the member's request is cancelled.
				await source.OnSignedAsync(departmentId, userId, point.SubjectId, signed.Record, CancellationToken.None);
			}
			catch (Exception ex)
			{
				// The module refused the decision the signature makes (a rule it checks only when it records it): the signature is voided
				// with the reason, so no signature stands for a decision that was never recorded.
				Logging.LogException(ex, $"Signature {signed.Record.SignatureRecordId} ({kind}) was voided: the module did not record the decision.");
				try
				{
					await _signatures.VoidAsync(departmentId, signed.Record.SignatureRecordId, userId, "module_refused: " + Trim(ex.Message, 400), CancellationToken.None);
				}
				catch (Exception voidEx)
				{
					Logging.LogException(voidEx, $"Signature {signed.Record.SignatureRecordId} could not be voided after its module refused.");
				}
				return new SignaturePointResult { Refusal = SignaturePointRefusals.ModuleRefused, Signature = signed, Error = ex.Message };
			}

			return new SignaturePointResult { Signature = signed };
		}

		private static string Trim(string value, int max) => string.IsNullOrEmpty(value) || value.Length <= max ? value : value.Substring(0, max);

		private static bool ValidSubjectId(string subjectId) =>
			!string.IsNullOrWhiteSpace(subjectId) && subjectId.Trim().Length <= SignatureRecord.SubjectIdMaxLength;
	}

	/// <summary>The base of a signature point source: verification recomputes the artifact from the stored subject.</summary>
	public abstract class SignaturePointSourceBase : ISignaturePointSource
	{
		public abstract SignatureUse Use { get; }

		public SignatureSubjectKinds Kind => Use.SubjectKind;

		/// <summary>The point's text in the member's language: Signatures resx key "Point{SubjectKind}{suffix}" (Title, Statement, ...).</summary>
		protected string Text(string suffix, params object[] arguments) =>
			Resgrid.Localization.Areas.User.Signatures.SignatureTexts.Get("Point" + Use.SubjectKind + suffix, System.Globalization.CultureInfo.CurrentUICulture.Name, arguments);

		/// <summary>A shared reason (Signatures resx): "NotReady", "NotAllowed", "Separation" or "Decided".</summary>
		protected static string Reason(string reason) =>
			Resgrid.Localization.Areas.User.Signatures.SignatureTexts.Get("PointReason" + reason, System.Globalization.CultureInfo.CurrentUICulture.Name);

		/// <summary>The panel's title and statement for <paramref name="label"/> (the subject's number or name) and the artifact's content code.</summary>
		protected SignaturePointSubject Subject(string revisionId, string artifact, string label, bool canSign, string cannotSignReason = null, bool hidden = false)
		{
			var code = SignaturePolicy.ShortCode(SignaturePolicy.HashArtifact(artifact ?? string.Empty));
			return new SignaturePointSubject
			{
				RevisionId = revisionId,
				Artifact = artifact,
				Title = Text("Title", label),
				Statement = Text("Statement", label, code),
				CanSign = canSign,
				CannotSignReason = canSign ? null : cannotSignReason,
				Hidden = hidden
			};
		}

		public abstract Task<SignaturePointSubject> DescribeAsync(int departmentId, string userId, string subjectId);

		public virtual Task OnSignedAsync(int departmentId, string userId, string subjectId, SignatureRecord record, CancellationToken cancellationToken = default) =>
			Task.CompletedTask;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || string.IsNullOrWhiteSpace(record.SubjectId) || record.SubjectId.Length > SignatureRecord.SubjectIdMaxLength)
				return null;
			var subject = await DescribeAsync(record.DepartmentId, null, record.SubjectId.Trim());
			return subject == null ? null : subject.ArtifactSha256;
		}

		/// <summary>The canonical artifact text: one "name=value" line per part, in the order given (values trimmed, line breaks folded).</summary>
		public static string Artifact(params (string Name, object Value)[] parts)
		{
			return string.Join("\n", (parts ?? Array.Empty<(string, object)>()).Select(p =>
				p.Name + "=" + Convert.ToString(p.Value is DateTime d ? d.ToString("o", System.Globalization.CultureInfo.InvariantCulture) : p.Value,
					System.Globalization.CultureInfo.InvariantCulture)?.Replace("\r", " ").Replace("\n", " ").Trim()));
		}
	}
}
