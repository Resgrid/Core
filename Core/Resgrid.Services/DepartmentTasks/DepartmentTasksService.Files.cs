using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Services.Records;

namespace Resgrid.Services
{
	/// <summary>
	/// SM10b files and the completion policy (§11.4 "DepartmentTaskFile", "complete dialog"). A file is wholly private like a work order's: its
	/// name in Content and its bytes in Data, both ADP-sealed for protected departments. Uploads are bounded and typed (PNG, JPEG, PDF up to
	/// 10 MB), images are decoded and re-encoded (no EXIF, location or device data reaches storage), then scanned. ERT-D13: scanning off stores
	/// the file marked "Not scanned" (Skipped); scanning on with the engine unavailable (Pending) or a hit (Rejected) refuses it.
	/// </summary>
	public sealed partial class DepartmentTasksService
	{
		public const string CompletionStatementKey = "CompletionStatement";
		public const string DefaultCompletionStatement = "I completed this task as recorded.";

		/// <summary>A file that passed the type, size, hygiene and scan checks, ready to store.</summary>
		private sealed class PreparedFile
		{
			public string FileName { get; init; }
			public string ContentType { get; init; }
			public byte[] Data { get; init; }
			public string Sha256 { get; init; }
			public int ScanState { get; init; }
		}

		/// <summary>Bounds, decodes and re-encodes, then scans an upload (before any transaction or lock: the scanner is a network call).</summary>
		private async Task<PreparedFile> PrepareFileAsync(DepartmentTaskFileUpload upload, CancellationToken cancellationToken)
		{
			if (upload?.Data == null || upload.Data.Length == 0) throw Fail(400, "InvalidFile");
			var name = Text(upload.FileName, DepartmentTaskRules.FileNameMaxLength, true);
			var contentType = string.IsNullOrWhiteSpace(upload.ContentType) ? null : upload.ContentType.Trim().ToLowerInvariant();
			if (upload.Data.Length > DepartmentTaskRules.MaxFileBytes || !DepartmentTaskRules.IsAllowedFileType(contentType)) throw Fail(400, "InvalidFile");
			AttachmentHygieneResult clean;
			try
			{
				if (DepartmentTaskRules.IsImage(contentType))
				{
					var info = SixLabors.ImageSharp.Image.Identify(upload.Data);
					if (info == null || (long)info.Width * info.Height > RecordAttachmentHygiene.MaxPixels) throw Fail(400, "InvalidFile");
				}
				else if (upload.Data.Length < 5 || System.Text.Encoding.ASCII.GetString(upload.Data, 0, 5) != "%PDF-") throw Fail(400, "InvalidFile");
				clean = RecordAttachmentHygiene.Sanitize(name, contentType, upload.Data);
			}
			catch (Exception ex) when (ex is ArgumentException or SixLabors.ImageSharp.UnknownImageFormatException or SixLabors.ImageSharp.InvalidImageContentException or NotSupportedException)
			{
				throw Fail(400, "InvalidFile");
			}
			if (clean?.Data == null || clean.Data.Length == 0 || clean.Data.Length > DepartmentTaskRules.MaxFileBytes || clean.ContentType != contentType) throw Fail(400, "InvalidFile");

			// No scanner registered reads as scanning off (the default registration is a null scanner reporting Skipped).
			var scan = _scanner == null ? new Model.Providers.RecordAttachmentScanResult { State = RmsAttachmentScanState.Skipped }
				: await _scanner.ScanAsync(clean.FileName, clean.ContentType, clean.Data, cancellationToken);
			if (scan == null || !DepartmentTaskRules.IsUsableFile((int)scan.State))
				throw Fail(409, scan?.State == RmsAttachmentScanState.Rejected ? "FileRejected" : "ScanUnavailable");
			return new PreparedFile
			{
				FileName = string.IsNullOrWhiteSpace(clean.FileName) ? name : clean.FileName, ContentType = clean.ContentType, Data = clean.Data,
				Sha256 = Convert.ToHexString(SHA256.HashData(clean.Data)), ScanState = (int)scan.State
			};
		}

		/// <summary>Stores a prepared file on a task (inside the caller's transaction): the name sealed with the row's Content, the bytes through
		/// the binary ADP field. A protected department without a grant refuses (403 ProtectedDataRequired).</summary>
		private async Task<DepartmentTaskFile> InsertFileAsync(DepartmentTaskActor actor, DepartmentTask task, PreparedFile prepared, string eventId, DepartmentTaskFilePurposes purpose)
		{
			var file = new DepartmentTaskFile
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = task.DepartmentId, CreatedOn = Now, CreatedBy = actor?.UserId, TaskId = task.Id, EventId = eventId,
				Purpose = (int)purpose, ContentType = prepared.ContentType, Size = prepared.Data.Length, Sha256 = prepared.Sha256, ScanState = prepared.ScanState,
				Data = prepared.Data, Content = JsonConvert.SerializeObject(new DepartmentTaskFileContent { FileName = prepared.FileName })
			};
			await SealAsync(actor, file);
			ProtectedWriteResult protection;
			try
			{
				protection = await _write.Value.PrepareRecordsBinaryWriteAsync(task.DepartmentId, WorkforceTables.FileDataFieldId, file.Id, file.Data, bytes => file.Data = bytes,
					() => file.IsProtected = true, actor?.GrantToken, actor?.UserId, false);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex);
				throw Fail(403, "ProtectedDataRequired");
			}
			if (protection?.Success != true || protection.IsProtected && !ProtectedReadService.IsBinaryEnveloped(file.Data)) throw Fail(403, "ProtectedDataRequired");
			await _rows.InsertAsync(file);
			return file;
		}

		private static DepartmentTaskFileView FileView(DepartmentTaskFile file, string fileName, bool redacted) => new DepartmentTaskFileView
		{
			Id = file.Id, TaskId = file.TaskId, EventId = file.EventId, Purpose = file.Purpose, ContentType = file.ContentType, Size = file.Size, ScanState = file.ScanState,
			NotScanned = file.ScanState == (int)RmsAttachmentScanState.Skipped, FileName = redacted ? ProtectedDataEnvelope.RedactionValue : fileName, NameRedacted = redacted,
			CreatedBy = file.CreatedBy, CreatedOn = file.CreatedOn
		};

		/// <summary>The task's usable files for the detail page; names through the display reveal (REDACTED without a grant), bytes never loaded.</summary>
		private async Task<List<DepartmentTaskFileView>> FileViewsAsync(DepartmentTaskActor actor, DepartmentTask task)
		{
			var files = ((await _rows.FileMetadataForTaskAsync(task.DepartmentId, task.Id)) ?? new List<DepartmentTaskFile>())
				.Where(f => f != null && f.DepartmentId == task.DepartmentId && f.TaskId == task.Id && DepartmentTaskRules.IsUsableFile(f.ScanState)).ToList();
			if (files.Count == 0) return new List<DepartmentTaskFileView>();
			var redacted = await RevealForDisplayAsync(actor, files);
			return files.Select(f => FileView(f, redacted.Contains(f) ? null : Decode<DepartmentTaskFileContent>(f.Content)?.FileName, redacted.Contains(f))).ToList();
		}

		public async Task<DepartmentTaskFileView> AttachFileAsync(DepartmentTaskActor actor, string taskId, DepartmentTaskFileUpload upload, string note, CancellationToken cancellationToken = default)
		{
			var text = Text(note, DepartmentTaskRules.TextMaxLength);
			var ctx = await WriteGateAsync(actor);
			await TaskRowAsync(ctx, taskId); // visible before the upload is decoded or scanned
			var prepared = await PrepareFileAsync(upload, cancellationToken);
			return await WriteAsync(ctx.DepartmentId, async after =>
			{
				var task = await TaskRowAsync(ctx, taskId);
				if (await _rows.CountAsync<DepartmentTaskFile>(ctx.DepartmentId, new { TaskId = task.Id }) >= DepartmentTaskRules.MaxFilesPerTask) throw Fail(400, "FileLimit");
				var added = await AppendEventAsync(ctx.Actor, task, DepartmentTaskEventKinds.FileAdded, task.State, task.State, text);
				var file = await InsertFileAsync(ctx.Actor, task, prepared, added.Id, DepartmentTaskFilePurposes.Attachment);
				return FileView(file, prepared.FileName, false);
			});
		}

		public async Task<DepartmentTaskFileDownload> GetFileAsync(DepartmentTaskActor actor, string fileId)
		{
			var ctx = await ReadGateAsync(actor);
			if (string.IsNullOrWhiteSpace(fileId) || fileId.Length > 64) throw Fail(404, "FileNotFound");
			var file = await _rows.GetAsync<DepartmentTaskFile>(ctx.DepartmentId, fileId);
			if (file == null || file.DepartmentId != ctx.DepartmentId) throw Fail(404, "FileNotFound");
			try { await TaskRowAsync(ctx, file.TaskId); }
			catch (DepartmentTaskException) { throw Fail(404, "FileNotFound"); }
			if (!DepartmentTaskRules.IsUsableFile(file.ScanState) || file.Data == null) throw Fail(404, "FileNotFound");

			// The reveal path: the name and the bytes each through the grant; nothing is served redacted or still sealed.
			string name = null;
			if (!string.IsNullOrEmpty(file.Content))
			{
				ProtectedReadResult names;
				try { names = await _read.Value.ResolveRecordsEntitiesForReadAsync(ctx.DepartmentId, new[] { (file, file.Id) }, WorkforceTables.Fields<DepartmentTaskFile>(), ctx.Actor.GrantToken, ctx.UserId); }
				catch (Exception ex) { Framework.Logging.LogException(ex); throw Fail(403, "ProtectedDataRequired"); }
				if (names == null || names.RedactedFields.Count > 0 || ProtectedDataEnvelope.HasEnvelopePrefix(file.Content) || file.Content == ProtectedDataEnvelope.RedactionValue)
					throw Fail(403, "ProtectedDataRequired");
				name = Decode<DepartmentTaskFileContent>(file.Content)?.FileName;
			}
			var enveloped = ProtectedReadService.IsBinaryEnveloped(file.Data);
			ProtectedReadResult bytes;
			try { bytes = await _read.Value.ResolveRecordsBinaryForReadAsync(ctx.DepartmentId, WorkforceTables.FileDataFieldId, file.Id, file.Data, data => file.Data = data, ctx.Actor.GrantToken, ctx.UserId); }
			catch (Exception ex) { Framework.Logging.LogException(ex); throw Fail(403, "ProtectedDataRequired"); }
			if (bytes == null || bytes.RedactedFields.Count > 0 || bytes.IsProtected && !enveloped || file.Data == null || ProtectedReadService.IsBinaryEnveloped(file.Data))
				throw Fail(403, "ProtectedDataRequired");
			if (!string.Equals(Convert.ToHexString(SHA256.HashData(file.Data)), file.Sha256, StringComparison.OrdinalIgnoreCase)) throw Fail(409, "IntegrityFailed");
			return new DepartmentTaskFileDownload { FileName = string.IsNullOrWhiteSpace(name) ? "task-file" : name, ContentType = file.ContentType, Data = file.Data };
		}

		// ---------------------------------------------------------------- completion policy

		/// <summary>What a completion signature covers: the task, its number and title, the revision completed, the completer and the photo's hash.</summary>
		public static string CompletionArtifact(DepartmentTask task, string completerUserId, string photoSha256) => JsonConvert.SerializeObject(new
		{
			kind = "department-task-completion/1", task = task.Id, department = task.DepartmentId, number = task.DisplayNumber, title = task.Title,
			revision = task.Revision, completer = (completerUserId ?? string.Empty).ToLowerInvariant(), photo = photoSha256?.ToLowerInvariant()
		});

		/// <summary>The signer's proof must be the acting member's (400 SignatureRequired) and the signing layer present (503).</summary>
		private void RequireSignatureProof(Ctx ctx, DepartmentTaskCompletionInput input)
		{
			if (input.Proof == null || !Same(input.Proof.UserId, ctx.UserId)) throw Fail(400, "SignatureRequired");
			if (_signatures == null) throw Fail(503, "SignatureUnavailable");
		}

		/// <summary>400 FileLimit when the task already holds the most files it may.</summary>
		private async Task RequireFileRoomAsync(int departmentId, string taskId)
		{
			if (await _rows.CountAsync<DepartmentTaskFile>(departmentId, new { TaskId = taskId }) >= DepartmentTaskRules.MaxFilesPerTask) throw Fail(400, "FileLimit");
		}

		/// <summary>
		/// Completes open work under the category's policy (note, photo, signature). The policy is read first so a refusal comes before the photo
		/// is scanned; the locked step re-checks all of it and only then signs: at the category's level as it is under the lock (a level raised
		/// after the first read is the one demanded), inside the step's transaction (the signature record commits or rolls back with the
		/// completion), and after every check that can refuse it (revision, worker or manager, note, photo, the file limit).
		/// </summary>
		public async Task<DepartmentTaskSummary> CompleteAsync(DepartmentTaskActor actor, string taskId, int revision, DepartmentTaskCompletionInput input, CancellationToken cancellationToken = default)
		{
			input ??= new DepartmentTaskCompletionInput();
			var text = Text(input.Note, DepartmentTaskRules.TextMaxLength);
			var ctx = await WriteGateAsync(actor);

			// The policy is checked before the photo is scanned; the step re-checks it under the lock and signs there.
			var current = await TaskRowAsync(ctx, taskId);
			if (current.Revision != revision) throw Fail(409, "Conflict");
			var policy = await CategoryAsync(ctx.DepartmentId, current.CategoryId);
			Transition(current, DepartmentTaskStates.Done, policy);
			await RequireWorkerOrManagerAsync(ctx, current);
			if (policy?.CompletionNoteRequired == true && text == null) throw Fail(400, "NoteRequired");
			if (policy?.CompletionSignatureLevel != null) RequireSignatureProof(ctx, input);
			var newPhoto = input.File?.Data != null && input.File.Data.Length > 0;
			if (newPhoto) await RequireFileRoomAsync(ctx.DepartmentId, current.Id);

			PreparedFile photo = null;
			DepartmentTaskFile attached = null;
			if (newPhoto)
				photo = await PrepareFileAsync(input.File, cancellationToken);
			else if (!string.IsNullOrWhiteSpace(input.FileId))
			{
				// A photo attached earlier (Omni's outbox uploads it first): one of this task's usable files.
				attached = ((await _rows.FileMetadataForTaskAsync(ctx.DepartmentId, current.Id)) ?? new List<DepartmentTaskFile>())
					.FirstOrDefault(f => f != null && string.Equals(f.Id, input.FileId.Trim(), StringComparison.OrdinalIgnoreCase) && DepartmentTaskRules.IsUsableFile(f.ScanState));
				if (attached == null) throw Fail(400, "PhotoRequired");
			}
			if (policy?.CompletionPhotoRequired == true && !DepartmentTaskRules.IsImage(photo?.ContentType ?? attached?.ContentType)) throw Fail(400, "PhotoRequired");
			var statement = string.IsNullOrWhiteSpace(input.Statement)
				? Localized(CompletionStatementKey, DefaultCompletionStatement, CultureInfo.CurrentUICulture)
				: input.Statement.Trim();
			if (statement.Length > SignatureRecord.StatementMaxLength) statement = statement.Substring(0, SignatureRecord.StatementMaxLength);

			return await StepAsync(actor, taskId, revision, async (ctx2, task, category, after) =>
			{
				Transition(task, DepartmentTaskStates.Done, category);
				await RequireWorkerOrManagerAsync(ctx2, task);
				if (category?.CompletionNoteRequired == true && text == null) throw Fail(400, "NoteRequired");
				if (category?.CompletionPhotoRequired == true && !DepartmentTaskRules.IsImage(photo?.ContentType ?? attached?.ContentType)) throw Fail(400, "PhotoRequired");
				// The backstop for an upload that filled the task after the early check; before the signature, so a refusal signs nothing.
				if (photo != null) await RequireFileRoomAsync(ctx2.DepartmentId, task.Id);
				SignatureRecord signature = null;
				if (category?.CompletionSignatureLevel is int level)
				{
					RequireSignatureProof(ctx2, input);
					var result = await _signatures.Value.SignAsync(new SignatureRequest
					{
						DepartmentId = ctx2.DepartmentId, Use = SignatureUse.DepartmentTaskCompletion, SubjectId = task.Id,
						RevisionId = revision.ToString(CultureInfo.InvariantCulture),
						ArtifactSha256 = SignaturePolicy.HashArtifact(CompletionArtifact(task, ctx2.UserId, photo?.Sha256 ?? attached?.Sha256)),
						StatementText = statement, DepartmentLevel = level
					}, input.Proof, cancellationToken);
					if (result?.Succeeded != true || result.Record == null)
						throw Fail(403, result?.Outcome is SignatureOutcomes.StepUpRequired or SignatureOutcomes.PasskeyRequired ? "SignatureStepUpRequired" : "SignatureRefused");
					signature = result.Record;
				}
				var from = task.State;
				var changed = false;
				if (text != null)
				{
					var content = await OpenContentForWriteAsync(ctx2.Actor, task);
					content.CompletionNote = text; task.Content = Encode(content); changed = true;
				}
				if (IsShared(task) && string.IsNullOrWhiteSpace(task.ClaimedByUserId) && ctx2.InAudience(task.AudienceKind, task.AudienceId)) task.ClaimedByUserId = ctx2.UserId;
				if (task.AudienceKind == (int)DepartmentTaskAudienceKinds.Person) task.ClaimedByUserId ??= task.AudienceId;
				var now = Now;
				task.StartedOn ??= now; task.CompletedByUserId = ctx2.UserId; task.CompletedOn = now; task.State = (int)DepartmentTaskStates.Done;
				if (signature != null) task.CompletionSignatureId = signature.SignatureRecordId.ToString(CultureInfo.InvariantCulture);
				await SaveTaskAsync(ctx2.Actor, task, changed);
				var completed = await AppendEventAsync(ctx2.Actor, task, DepartmentTaskEventKinds.Completed, from, task.State, text);
				if (photo != null) await InsertFileAsync(ctx2.Actor, task, photo, completed.Id, DepartmentTaskFilePurposes.Completion);
				AfterPublish(after, ctx2, task, category, DepartmentTaskWorkflowChanges.Completed);
			});
		}
	}
}
