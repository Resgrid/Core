using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Verifies a Workforce Pro task completion signature (SignatureSubjectKinds.DepartmentTaskCompletion, the task's GUID as SubjectId): the
	/// completion artifact (<see cref="DepartmentTasksService.CompletionArtifact"/>) recomputed from the stored task. The revision is the one the
	/// record signed; the completer is the task's now, so a reopened task (no completer) reads as changed. The photo is the file whose hash the
	/// record covers when that file is still on the task (an uploaded completion photo or an attached one), otherwise the completion photo or none.
	/// </summary>
	public sealed class DepartmentTaskCompletionArtifactSource : ISignatureArtifactSource
	{
		private readonly IWorkforceRowRepository _rows;

		public DepartmentTaskCompletionArtifactSource(IWorkforceRowRepository rows)
		{
			_rows = rows;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.DepartmentTaskCompletion;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || string.IsNullOrWhiteSpace(record.SubjectId) || record.SubjectId.Length > 64) return null;
			var task = await _rows.GetAsync<DepartmentTask>(record.DepartmentId, record.SubjectId.Trim());
			if (task == null || task.DepartmentId != record.DepartmentId) return null;
			var probe = new DepartmentTask
			{
				Id = task.Id, DepartmentId = task.DepartmentId, DisplayNumber = task.DisplayNumber, Title = task.Title,
				Revision = int.TryParse(record.RevisionId, NumberStyles.None, CultureInfo.InvariantCulture, out var signed) ? signed : task.Revision
			};
			var files = ((await _rows.FileMetadataForTaskAsync(task.DepartmentId, task.Id)) ?? new List<DepartmentTaskFile>())
				.Where(f => f != null && f.DepartmentId == task.DepartmentId && DepartmentTaskRules.IsUsableFile(f.ScanState) && !string.IsNullOrWhiteSpace(f.Sha256)).ToList();
			string Hash(string photo) => SignaturePolicy.HashArtifact(DepartmentTasksService.CompletionArtifact(probe, task.CompletedByUserId, photo));
			foreach (var photo in new string[] { null }.Concat(files.Select(f => f.Sha256)))
			{
				var hash = Hash(photo);
				if (string.Equals(hash, record.ArtifactSha256, StringComparison.OrdinalIgnoreCase)) return hash;
			}
			return Hash(files.FirstOrDefault(f => f.Purpose == (int)DepartmentTaskFilePurposes.Completion)?.Sha256);
		}
	}

	/// <summary>
	/// Verifies a checklist review approval signature (SignatureSubjectKinds.ChecklistReview, the review's GUID as SubjectId): the approval artifact
	/// (<see cref="ChecklistReviewService.ApprovalArtifact"/>) recomputed from the stored review and the run's submission hash, which never change.
	/// </summary>
	public sealed class ChecklistReviewApprovalArtifactSource : ISignatureArtifactSource
	{
		private readonly IWorkforceRowRepository _rows;
		private readonly IChecklistRepository _checklists;

		public ChecklistReviewApprovalArtifactSource(IWorkforceRowRepository rows, IChecklistRepository checklists)
		{
			_rows = rows;
			_checklists = checklists;
		}

		public SignatureSubjectKinds Kind => SignatureSubjectKinds.ChecklistReview;

		public async Task<string> CurrentHashAsync(SignatureRecord record)
		{
			if (record == null || string.IsNullOrWhiteSpace(record.SubjectId) || record.SubjectId.Length > 64) return null;
			var review = await _rows.GetAsync<ChecklistReview>(record.DepartmentId, record.SubjectId.Trim());
			if (review == null || review.DepartmentId != record.DepartmentId || !Guid.TryParseExact(review.CompletionId ?? string.Empty, "D", out _)) return null;
			var completion = await _checklists.GetAsync<ChecklistCompletion>(record.DepartmentId, review.CompletionId);
			if (completion == null || completion.DepartmentId != record.DepartmentId) return null;
			return SignaturePolicy.HashArtifact(ChecklistReviewService.ApprovalArtifact(review, completion.SubmissionHash));
		}
	}
}
