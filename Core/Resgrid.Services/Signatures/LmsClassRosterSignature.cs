using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Lms;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services.Signatures
{
	/// <summary>
	/// e-Sign S3: an instructor's sign-off of an LMS class roster is an L2 signature (<see cref="SignatureUse.LmsClassRosterSignOff"/>) bound to
	/// the roster as signed: the class, its time, every enrolled attendee's attendance and hours, and the instructors. LmsClassService signs it
	/// inside SignOffAsync once the attendance is final and before any learning record is written, so a refused signature writes nothing.
	/// </summary>
	public static class LmsClassRosterSignature
	{
		public const string StepUpRequired = "lms_class_signoff_step_up_required";

		/// <summary>The canonical roster text (pure; the stored rows after sign-off give the same text, so verification recomputes it).</summary>
		public static string Artifact(LmsClassSession session, IEnumerable<LmsClassEnrollment> roster, IEnumerable<LmsClassInstructor> instructors)
		{
			var parts = new List<(string, object)>
			{
				("kind", "lms-class-roster/1"),
				("class", session?.LmsClassSessionId),
				("title", session?.Title),
				("starts", session?.StartsOn),
				("ends", session?.EndsOn)
			};
			foreach (var e in (roster ?? Enumerable.Empty<LmsClassEnrollment>())
				.Where(e => e != null && e.Status == (int)LmsClassEnrollmentStatuses.Enrolled).OrderBy(e => e.LmsClassEnrollmentId))
				parts.Add(("attendee", (e.UserId ?? string.Empty).ToLowerInvariant() + "|" + e.Attendance.ToString(CultureInfo.InvariantCulture) + "|" +
					(e.Hours ?? 0m).ToString("0.00", CultureInfo.InvariantCulture)));
			foreach (var i in (instructors ?? Enumerable.Empty<LmsClassInstructor>()).Where(i => i != null).OrderBy(i => i.LmsClassInstructorId))
				parts.Add(("instructor", string.IsNullOrWhiteSpace(i.UserId) ? "name:" + (i.Name ?? string.Empty).Trim() : i.UserId.ToLowerInvariant()));
			return SignaturePointSourceBase.Artifact(parts.ToArray());
		}

		public static string Hash(LmsClassSession session, IEnumerable<LmsClassEnrollment> roster, IEnumerable<LmsClassInstructor> instructors) =>
			SignaturePolicy.HashArtifact(Artifact(session, roster, instructors));
	}

	/// <summary>Verifies an LMS class roster sign-off: recomputes the roster artifact from the stored class, enrollments and instructors.</summary>
	public sealed class LmsClassRosterArtifactSource : ISignatureArtifactSource
	{
		private readonly ILmsClassSessionsRepository _sessions;
		private readonly ILmsClassEnrollmentsRepository _enrollments;
		private readonly ILmsClassInstructorsRepository _instructors;

		public LmsClassRosterArtifactSource(ILmsClassSessionsRepository sessions, ILmsClassEnrollmentsRepository enrollments, ILmsClassInstructorsRepository instructors)
		{
			_sessions = sessions;
			_enrollments = enrollments;
			_instructors = instructors;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.LmsClassRosterSignOff;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || !int.TryParse(record.SubjectId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
				return null;
			var session = await _sessions.GetByIdForDepartmentAsync(record.DepartmentId, id);
			if (session == null || session.DepartmentId != record.DepartmentId || session.IsDeleted)
				return null;
			var roster = await _enrollments.GetForSessionAsync(record.DepartmentId, id) ?? new List<LmsClassEnrollment>();
			var instructors = await _instructors.GetForSessionAsync(record.DepartmentId, id) ?? new List<LmsClassInstructor>();
			return LmsClassRosterSignature.Hash(session, roster, instructors);
		}
	}
}
