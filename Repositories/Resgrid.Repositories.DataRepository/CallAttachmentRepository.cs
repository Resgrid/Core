using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using CommandDefinition = Dapper.CommandDefinition;
using Resgrid.Framework;
using Resgrid.Config;
using Resgrid.Model.Services;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries.Calls;

namespace Resgrid.Repositories.DataRepository
{
	public class CallAttachmentRepository : RepositoryBase<CallAttachment>, ICallAttachmentRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SqlConfiguration _sqlConfiguration;
		private readonly IQueryFactory _queryFactory;
		private readonly IUnitOfWork _unitOfWork;

		public CallAttachmentRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connectionProvider = connectionProvider;
			_sqlConfiguration = sqlConfiguration;
			_queryFactory = queryFactory;
			_unitOfWork = unitOfWork;
		}

		public override async Task<IEnumerable<CallAttachment>> GetAllAsync() =>
			(await base.GetAllAsync()).Where(Ordinary).ToList();

		public override async Task<IEnumerable<CallAttachment>> GetAllByUserIdAsync(string userId) =>
			(await base.GetAllByUserIdAsync(userId)).Where(Ordinary).ToList();

		public override async Task<CallAttachment> GetByIdAsync(object id)
		{
			var attachment = await base.GetByIdAsync(id);
			return Ordinary(attachment) ? attachment : null;
		}

		public Task<CallAttachment> ReadRecordingAttachmentAsync(int attachmentId) => base.GetByIdAsync(attachmentId);

		public override async Task<CallAttachment> SaveOrUpdateAsync(CallAttachment attachment, CancellationToken cancellationToken, bool firstLevelOnly = false)
		{
			if (attachment.CallAttachmentId > 0 && await base.GetByIdAsync(attachment.CallAttachmentId) is { IsRestrictedVoiceFile: true } stored &&
				(!attachment.IsPrivateVoiceRecording || stored.IsUnverifiedVoiceRecording || attachment.CallId != stored.CallId || attachment.IsDeleted != stored.IsDeleted))
				throw new InvalidOperationException("Private voice evidence changes require the recording workflow.");

			if (!attachment.IsPrivateVoiceRecording)
				return await base.SaveOrUpdateAsync(attachment, cancellationToken, firstLevelOnly);

			var ownsTransaction = _unitOfWork.Transaction == null;
			try
			{
				await GuardRecordingWriteAsync(attachment.CallId, cancellationToken);
				var saved = await base.SaveOrUpdateAsync(attachment, cancellationToken, firstLevelOnly);
				if (ownsTransaction)
					await _unitOfWork.CommitChangesAsync(cancellationToken);
				return saved;
			}
			catch
			{
				if (ownsTransaction)
					_unitOfWork.DiscardChanges();
				throw;
			}
		}

		private async Task GuardRecordingWriteAsync(int callId, CancellationToken token)
		{
			if (HostedDispatchLanguageConfig.EvidenceRestoreInProgress)
				throw new InvalidOperationException("Private voice recording writes are paused during retention replay.");

			var connection = await _unitOfWork.CreateOrGetConnectionAsync(token);
			var transaction = _unitOfWork.Transaction;
			var pg = DataConfig.DatabaseType == DatabaseTypes.Postgres;
			string Tbl(string name) => pg
				? $"{_sqlConfiguration.SchemaName}.{name.ToLowerInvariant()}"
				: $"{_sqlConfiguration.SchemaName}.[{name}]"; // SQL Server's SchemaName is "[dbo]", brackets included
			CommandDefinition Query(string sql, object values) => new(sql, values, transaction, cancellationToken: token);
			var departmentId = await connection.ExecuteScalarAsync<int>(Query(
				$"SELECT DepartmentId FROM {Tbl("Calls")} WHERE CallId = @CallId", new { CallId = callId }));
			if (departmentId <= 0)
				throw new InvalidOperationException("The private voice recording has no originating department.");

			var locked = await connection.ExecuteScalarAsync<int>(Query(pg
				? $"SELECT DepartmentId FROM {Tbl("Departments")} WHERE DepartmentId = @DepartmentId FOR UPDATE"
				: $"SELECT DepartmentId FROM {Tbl("Departments")} WITH (UPDLOCK, HOLDLOCK) WHERE DepartmentId = @DepartmentId",
				new { DepartmentId = departmentId }));
			if (locked != departmentId || await connection.ExecuteScalarAsync<int>(Query($"""
				SELECT CASE WHEN EXISTS (SELECT 1 FROM {Tbl("HostedDispatchEvidenceClosures")} WHERE DepartmentId = @DepartmentId)
					OR NOT EXISTS (SELECT 1 FROM {Tbl("Calls")} WHERE DepartmentId = @DepartmentId AND CallId = @CallId AND IsDeleted = @Deleted)
					OR EXISTS (SELECT 1 FROM {Tbl("HostedDispatchEvidenceControls")} c
						WHERE c.DepartmentId = @DepartmentId AND c.CallId = @CallId AND c.State = @Expired
							AND c.Revision = (SELECT MAX(h.Revision) FROM {Tbl("HostedDispatchEvidenceControls")} h
								WHERE h.DepartmentId = c.DepartmentId AND h.CallId = c.CallId))
					THEN 1 ELSE 0 END
				""", new { DepartmentId = departmentId, CallId = callId, Deleted = false, Expired = (int)HostedDispatchEvidenceCaseState.Expired })) != 0)
				throw new InvalidOperationException("The private voice recording has expired.");

			var journal = await HostedEvidenceRetentionJournal.ReadAsync(departmentId, token);
			if (journal?.ClosedOnUtc != null || journal?.Controls.Any(row => row.CallId == callId && row.State == HostedDispatchEvidenceCaseState.Expired) == true)
				throw new InvalidOperationException("The private voice recording has expired.");
		}

		public override async Task<bool> DeleteAsync(CallAttachment attachment, CancellationToken cancellationToken)
		{
			if (attachment == null || await base.GetByIdAsync(attachment.CallAttachmentId) is { IsRestrictedVoiceFile: true })
				return false;
			return await base.DeleteAsync(attachment, cancellationToken);
		}

		/// <summary>
		/// Controlled deletion exclusively for voice-recording workflow cleanup (stale lease writes, duplicate copies,
		/// and transient plaintext orphans after failed protected writes). General callers remain blocked via <see cref="DeleteAsync"/>.
		/// </summary>
		public async Task<bool> DeleteOrphanedRestrictedVoiceFileAsync(CallAttachment attachment, CancellationToken cancellationToken)
		{
			if (attachment == null || attachment.CallAttachmentId <= 0)
				return false;
			var stored = await base.GetByIdAsync(attachment.CallAttachmentId);
			if (stored == null || stored.CallId != attachment.CallId)
				return false;
			return await base.DeleteAsync(stored, cancellationToken);
		}

		private static bool Ordinary(CallAttachment attachment) => attachment is { IsRestrictedVoiceFile: false };

		public async Task<CallAttachment> GetCallAttachmentByCallIdAndTypeAsync(int callId, CallAttachmentTypes type)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<CallAttachment>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("CallId", callId);
					dynamicParameters.Add("Type", (int)type);

					var query = _queryFactory.GetQuery<SelectCallAttachmentByCallIdTypeQuery>();

					var rows = await x.QueryAsync<CallAttachment>(sql: query, param: dynamicParameters, transaction: _unitOfWork.Transaction);
					return rows.FirstOrDefault(Ordinary);
				});

				DbConnection conn = null;
				if (_unitOfWork?.Connection == null)
				{
					using (conn = _connectionProvider.Create())
					{
						await conn.OpenAsync();

						return await selectFunction(conn);
					}
				}
				else
				{
					conn = _unitOfWork.CreateOrGetConnection();

					return await selectFunction(conn);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);

				throw;
			}
		}

		public async Task<IEnumerable<CallAttachment>> GetCallDispatchesByCallIdAsync(int callId) =>
			(await ReadRecordingRecoveryFilesAsync(callId)).Where(Ordinary).ToList();

		public async Task<IEnumerable<CallAttachment>> ReadRecordingRecoveryFilesAsync(int callId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<CallAttachment>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("CallId", callId);

					var query = _queryFactory.GetQuery<SelectCallAttachmentByCallIdQuery>();

					return await x.QueryAsync<CallAttachment>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction);
				});

				DbConnection conn = null;
				if (_unitOfWork?.Connection == null)
				{
					using (conn = _connectionProvider.Create())
					{
						await conn.OpenAsync();

						return await selectFunction(conn);
					}
				}
				else
				{
					conn = _unitOfWork.CreateOrGetConnection();

					return await selectFunction(conn);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);

				throw;
			}
		}

		public async Task<IEnumerable<CallAttachment>> GetFlaggedCallImagesByDepartmentIdAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<CallAttachment>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectFlaggedCallImagesByDepartmentIdQuery>();

					return (await x.QueryAsync<CallAttachment>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction)).Where(Ordinary).ToList();
				});

				DbConnection conn = null;
				if (_unitOfWork?.Connection == null)
				{
					using (conn = _connectionProvider.Create())
					{
						await conn.OpenAsync();

						return await selectFunction(conn);
					}
				}
				else
				{
					conn = _unitOfWork.CreateOrGetConnection();

					return await selectFunction(conn);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);

				throw;
			}
		}

		public async Task<IEnumerable<CallAttachment>> GetFlaggedCallFilesByDepartmentIdAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<CallAttachment>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectFlaggedCallFilesByDepartmentIdQuery>();

					return (await x.QueryAsync<CallAttachment>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction)).Where(Ordinary).ToList();
				});

				DbConnection conn = null;
				if (_unitOfWork?.Connection == null)
				{
					using (conn = _connectionProvider.Create())
					{
						await conn.OpenAsync();

						return await selectFunction(conn);
					}
				}
				else
				{
					conn = _unitOfWork.CreateOrGetConnection();

					return await selectFunction(conn);
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);

				throw;
			}
		}
	}
}
