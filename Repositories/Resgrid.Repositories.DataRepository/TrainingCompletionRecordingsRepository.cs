using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;

namespace Resgrid.Repositories.DataRepository
{
	/// <summary>
	/// Round 7B (M0400): recorded completions. Portable SQL over RmsRepositoryBase; user ids are citext on PostgreSQL, so their parameters are
	/// cast (pg-citext-text-param-equality); id lists use InList (postgres-dapper-in-list).
	/// </summary>
	public class TrainingCompletionRecordingsRepository : RmsRepositoryBase<TrainingCompletionRecording>, ITrainingCompletionRecordingsRepository
	{
		public TrainingCompletionRecordingsRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory) { }

		public Task<TrainingCompletionRecording> GetByIdForDepartmentAsync(int departmentId, int trainingCompletionRecordingId) =>
			QueryFirstOrDefaultAsync<TrainingCompletionRecording>(
				$"SELECT * FROM {Tbl("TrainingCompletionRecordings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TrainingCompletionRecordingId")} = {P}Id",
				new { DepartmentId = departmentId, Id = trainingCompletionRecordingId });

		public async Task<bool> WithLockAsync(int departmentId, int trainingCompletionRecordingId, Func<TrainingCompletionRecording, Task<bool>> update,
			CancellationToken cancellationToken)
		{
			var owns = UnitOfWork.Transaction == null;
			await UnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				var table = Tbl("TrainingCompletionRecordings") + (IsPostgres ? "" : " WITH (UPDLOCK, ROWLOCK)");
				var recording = await QueryFirstOrDefaultAsync<TrainingCompletionRecording>(
					$"SELECT * FROM {table} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TrainingCompletionRecordingId")} = {P}Id" +
					(IsPostgres ? " FOR UPDATE" : ""), new { DepartmentId = departmentId, Id = trainingCompletionRecordingId }, cancellationToken);
				var saved = await update(recording);
				if (owns)
				{
					if (saved) UnitOfWork.CommitChanges();
					else UnitOfWork.DiscardChanges();
				}
				return saved;
			}
			catch
			{
				if (owns && UnitOfWork.Transaction != null)
					UnitOfWork.DiscardChanges();
				throw;
			}
		}

		public async Task<bool> TryLinkEnrollmentAsync(int departmentId, int recordingId, int enrollmentId, int? learningRecordId, int? personnelCertificationId,
			CancellationToken cancellationToken)
		{
			return await ExecuteAsync(
				$"UPDATE {Tbl("TrainingCompletionRecordings")} SET {Col("EnrollmentId")} = {P}EnrollmentId, " +
				$"{Col("LearningRecordId")} = {P}LearningRecordId, {Col("PersonnelCertificationId")} = {P}PersonnelCertificationId " +
				$"WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TrainingCompletionRecordingId")} = {P}Id AND {Col("VoidedOn")} IS NULL " +
				$"AND ({Col("EnrollmentId")} IS NULL OR {Col("EnrollmentId")} = {P}EnrollmentId)",
				new { DepartmentId = departmentId, Id = recordingId, EnrollmentId = enrollmentId, LearningRecordId = learningRecordId,
					PersonnelCertificationId = personnelCertificationId }, cancellationToken) == 1;
		}

		public async Task<List<TrainingCompletionRecording>> GetByIdsAsync(int departmentId, IEnumerable<int> trainingCompletionRecordingIds)
		{
			var ids = InListValue((trainingCompletionRecordingIds ?? Enumerable.Empty<int>()).Where(i => i > 0).Distinct());
			if (ids.Length == 0)
				return new List<TrainingCompletionRecording>();
			return (await QueryAsync<TrainingCompletionRecording>(
				$"SELECT * FROM {Tbl("TrainingCompletionRecordings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {InList("TrainingCompletionRecordingId", "Ids")}",
				new { DepartmentId = departmentId, Ids = ids })).ToList();
		}

		public async Task<List<TrainingCompletionRecording>> GetForUserAsync(int departmentId, string userId) =>
			string.IsNullOrWhiteSpace(userId) ? new List<TrainingCompletionRecording>() :
			(await QueryAsync<TrainingCompletionRecording>(
				$"SELECT * FROM {Tbl("TrainingCompletionRecordings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("UserId")} = {CaseInsensitive("UserId")} " +
				$"ORDER BY {Col("RecordedOn")} DESC, {Col("TrainingCompletionRecordingId")} DESC", new { DepartmentId = departmentId, UserId = userId.Trim() })).ToList();

		public async Task<List<TrainingCompletionRecording>> GetForTargetAsync(int departmentId, int targetKind, int targetId) =>
			(await QueryAsync<TrainingCompletionRecording>(
				$"SELECT * FROM {Tbl("TrainingCompletionRecordings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("TargetKind")} = {P}Kind " +
				$"AND {Col("TargetId")} = {P}TargetId ORDER BY {Col("RecordedOn")} DESC, {Col("TrainingCompletionRecordingId")} DESC",
				new { DepartmentId = departmentId, Kind = targetKind, TargetId = targetId })).ToList();

		public async Task<List<TrainingCompletionRecording>> GetForSourceAsync(int departmentId, int sourceKind, string sourceRefId) =>
			string.IsNullOrWhiteSpace(sourceRefId) ? new List<TrainingCompletionRecording>() :
			(await QueryAsync<TrainingCompletionRecording>(
				$"SELECT * FROM {Tbl("TrainingCompletionRecordings")} WHERE {Col("DepartmentId")} = {P}DepartmentId AND {Col("SourceKind")} = {P}Kind " +
				$"AND {Col("SourceRefId")} = {P}Ref ORDER BY {Col("RecordedOn")} DESC, {Col("TrainingCompletionRecordingId")} DESC",
				new { DepartmentId = departmentId, Kind = sourceKind, Ref = sourceRefId.Trim() })).ToList();
	}
}
