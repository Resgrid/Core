using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Resgrid.Model.Repositories
{
	/// <summary>Round 7B (M0400): recorded completions (permission 135). Every read starts at the department.</summary>
	public interface ITrainingCompletionRecordingsRepository : IRepository<TrainingCompletionRecording>
	{
		Task<TrainingCompletionRecording> GetByIdForDepartmentAsync(int departmentId, int trainingCompletionRecordingId);
		Task<bool> WithLockAsync(int departmentId, int trainingCompletionRecordingId, Func<TrainingCompletionRecording, Task<bool>> update,
			CancellationToken cancellationToken);
		Task<bool> TryLinkEnrollmentAsync(int departmentId, int recordingId, int enrollmentId, int? learningRecordId, int? personnelCertificationId,
			CancellationToken cancellationToken);
		Task<List<TrainingCompletionRecording>> GetByIdsAsync(int departmentId, IEnumerable<int> trainingCompletionRecordingIds);
		Task<List<TrainingCompletionRecording>> GetForUserAsync(int departmentId, string userId);
		Task<List<TrainingCompletionRecording>> GetForTargetAsync(int departmentId, int targetKind, int targetId);
		Task<List<TrainingCompletionRecording>> GetForSourceAsync(int departmentId, int sourceKind, string sourceRefId);
	}
}
