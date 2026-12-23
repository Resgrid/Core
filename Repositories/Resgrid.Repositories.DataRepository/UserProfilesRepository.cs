using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.Identity;
using Resgrid.Model.Repositories.Connection;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Queries.UserProfiles;

namespace Resgrid.Repositories.DataRepository
{
	public class UserProfilesRepository : RepositoryBase<UserProfile>, IUserProfilesRepository
	{
		private readonly IConnectionProvider _connectionProvider;
		private readonly SqlConfiguration _sqlConfiguration;
		private readonly IQueryFactory _queryFactory;
		private readonly IUnitOfWork _unitOfWork;

		public UserProfilesRepository(IConnectionProvider connectionProvider, SqlConfiguration sqlConfiguration, IUnitOfWork unitOfWork, IQueryFactory queryFactory)
			: base(connectionProvider, sqlConfiguration, unitOfWork, queryFactory)
		{
			_connectionProvider = connectionProvider;
			_sqlConfiguration = sqlConfiguration;
			_queryFactory = queryFactory;
			_unitOfWork = unitOfWork;
		}

		public async Task<UserProfile> GetProfileByUserIdAsync(string userId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<UserProfile>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("UserId", userId);

					var query = _queryFactory.GetQuery<SelectProfileByUserIdQuery>();

					var result = await x.QueryAsync<UserProfile, IdentityUser, UserProfile>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction,
						map: (up, u) => { up.User = u; return up; }/*,
						splitOn: "Id"*/);

					return result.FirstOrDefault();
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

				return null;
			}
		}

		public async Task<UserProfile> GetProfileByMobileNumberAsync(string mobileNumber)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<UserProfile>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("MobileNumber", mobileNumber);

					var query = _queryFactory.GetQuery<SelectProfileByMobileQuery>();

					var result = await x.QueryAsync<UserProfile, IdentityUser, UserProfile>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction,
						map: (up, u) => { up.User = u; return up; }//,
						/*splitOn: "Id"*/);

					return result.FirstOrDefault();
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

				return null;
			}
		}

		public async Task<UserProfile> GetProfileByHomeNumberAsync(string homeNumber)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<UserProfile>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("HomeNumber", homeNumber);

					var query = _queryFactory.GetQuery<SelectProfileByHomeQuery>();

					var result = await x.QueryAsync<UserProfile, IdentityUser, UserProfile>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction,
						map: (up, u) => { up.User = u; return up; }/*,
						splitOn: "Id"*/);

					return result.FirstOrDefault();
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

				return null;
			}
		}

		public async Task<IEnumerable<UserProfile>> GetAllUserProfilesForDepartmentAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<UserProfile>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectAllNonDeletedProfilesByDIdQuery>();

					var dictionary = new Dictionary<int, UserProfile>();
					var result = await x.QueryAsync<UserProfile, IdentityUser, UserProfile>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction,
						map: UserProfileMapping(dictionary)/*,
						splitOn: "Id"*/);

					if (dictionary.Count > 0)
						return dictionary.Select(y => y.Value);

					return result;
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

				return null;
			}
		}



		public async Task<IEnumerable<UserProfile>> GetAllUserProfilesForDepartmentIncDisabledDeletedAsync(int departmentId)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<UserProfile>>>(async x =>
				{
					var dynamicParameters = new DynamicParametersExtension();
					dynamicParameters.Add("DepartmentId", departmentId);

					var query = _queryFactory.GetQuery<SelectAllProfilesByDIdQuery>();

					var dictionary = new Dictionary<int, UserProfile>();
					var result = await x.QueryAsync<UserProfile, IdentityUser, UserProfile>(sql: query,
						param: dynamicParameters,
						transaction: _unitOfWork.Transaction,
						map: UserProfileMapping(dictionary)/*,
						splitOn: "Id"*/);

					if (dictionary.Count > 0)
						return dictionary.Select(y => y.Value);

					return result;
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

				return null;
			}
		}

		public async Task<IEnumerable<UserProfile>> GetSelectedUserProfilesAsync(List<string> userIds)
		{
			try
			{
				var selectFunction = new Func<DbConnection, Task<IEnumerable<UserProfile>>>(async x =>
				{
					var query = _queryFactory.GetQuery<SelectProfilesByIdsQuery>();
					var dictionary = new Dictionary<int, UserProfile>();

					// The ids are always parameters, never text in the statement: some are values a caller sent and only stored.
					// Chunked because SQL Server takes at most 2,100 parameters.
					foreach (var chunk in userIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().Chunk(1000))
					{
						var dynamicParameters = new DynamicParametersExtension();
						dynamicParameters.Add("UserIds", chunk);

						await x.QueryAsync<UserProfile, IdentityUser, UserProfile>(sql: query,
							param: dynamicParameters,
							transaction: _unitOfWork.Transaction,
							map: UserProfileMapping(dictionary)/*,
							splitOn: "Id"*/);
					}

					return dictionary.Values.ToList();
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

				return null;
			}
		}

		public async Task UpdatePhoneNumbersAsync(IEnumerable<UserProfile> profiles, CancellationToken cancellationToken = default)
		{
			try
			{
				var items = profiles?
					.Where(p => p != null)
					.Select(p => new { p.MobileNumber, p.HomeNumber, p.LastUpdated, p.UserProfileId })
					.ToList();

				if (items == null || items.Count == 0)
					return;

				var pn = _sqlConfiguration.ParameterNotation;
				var sql = DataConfig.DatabaseType == DatabaseTypes.Postgres
					? $"UPDATE {_sqlConfiguration.SchemaName}.userprofiles SET mobilenumber = {pn}MobileNumber, homenumber = {pn}HomeNumber, lastupdated = {pn}LastUpdated WHERE userprofileid = {pn}UserProfileId"
					: $"UPDATE {_sqlConfiguration.SchemaName}.[UserProfiles] SET [MobileNumber] = {pn}MobileNumber, [HomeNumber] = {pn}HomeNumber, [LastUpdated] = {pn}LastUpdated WHERE [UserProfileId] = {pn}UserProfileId";

				// Dapper executes the statement once per item over a single prepared command/connection.
				if (_unitOfWork?.Connection == null)
				{
					using (var conn = _connectionProvider.Create())
					{
						await conn.OpenAsync(cancellationToken);

						// No ambient unit-of-work: run the batch atomically so a mid-batch failure rolls
						// back rather than leaving the sweep half-applied.
						using (var transaction = await conn.BeginTransactionAsync(cancellationToken))
						{
							await conn.ExecuteAsync(sql, items, transaction);
							await transaction.CommitAsync(cancellationToken);
						}
					}
				}
				else
				{
					// Ambient unit-of-work: participate in the caller's transaction.
					var connection = _unitOfWork.CreateOrGetConnection();
					await connection.ExecuteAsync(sql, items, _unitOfWork.Transaction);
				}
			}
			catch (Exception ex)
			{
				// Rethrow (unlike the read paths): the sweep reports what it wrote, so a silent failure
				// would be reported as a successful normalization.
				Logging.LogException(ex);
				throw;
			}
		}

		public async Task UpdateSecurityPinsAsync(IEnumerable<UserProfile> profiles, CancellationToken cancellationToken = default)
		{
			try
			{
				var items = profiles?
					.Where(p => p != null)
					.Select(p => new { p.SecurityPin, p.LastUpdated, p.UserProfileId })
					.ToList();

				if (items == null || items.Count == 0)
					return;

				var pn = _sqlConfiguration.ParameterNotation;
				var sql = DataConfig.DatabaseType == DatabaseTypes.Postgres
					? $"UPDATE {_sqlConfiguration.SchemaName}.userprofiles SET securitypin = {pn}SecurityPin, lastupdated = {pn}LastUpdated WHERE userprofileid = {pn}UserProfileId"
					: $"UPDATE {_sqlConfiguration.SchemaName}.[UserProfiles] SET [SecurityPin] = {pn}SecurityPin, [LastUpdated] = {pn}LastUpdated WHERE [UserProfileId] = {pn}UserProfileId";

				// Dapper executes the statement once per item over a single prepared command/connection.
				if (_unitOfWork?.Connection == null)
				{
					using (var conn = _connectionProvider.Create())
					{
						await conn.OpenAsync(cancellationToken);

						// No ambient unit-of-work: run the batch atomically so a mid-batch failure
						// rolls back rather than leaving some members with PINs and others without.
						using (var transaction = await conn.BeginTransactionAsync(cancellationToken))
						{
							await conn.ExecuteAsync(sql, items, transaction);
							await transaction.CommitAsync(cancellationToken);
						}
					}
				}
				else
				{
					// Ambient unit-of-work: participate in the caller's transaction.
					var connection = _unitOfWork.CreateOrGetConnection();
					await connection.ExecuteAsync(sql, items, _unitOfWork.Transaction);
				}
			}
			catch (Exception ex)
			{
				// Rethrow (unlike the read paths): callers gate follow-on writes — e.g. persisting the
				// department force-PIN setting — on this batch succeeding.
				Logging.LogException(ex);
				throw;
			}
		}

		private static Func<UserProfile, IdentityUser, UserProfile> UserProfileMapping(Dictionary<int, UserProfile> dictionary)
		{
			return new Func<UserProfile, IdentityUser, UserProfile>((userProfile, identityUser) =>
			{
				var dictionaryProfile = default(UserProfile);

				if (identityUser != null)
				{
					if (dictionary.TryGetValue(userProfile.UserProfileId, out dictionaryProfile))
					{
						if (dictionaryProfile.UserId == identityUser.Id)
							dictionaryProfile.User = identityUser;
					}
					else
					{
						if (userProfile.UserId == identityUser.Id)
							userProfile.User = identityUser;

						dictionary.Add(userProfile.UserProfileId, userProfile);

						dictionaryProfile = userProfile;
					}
				}
				else
				{
					dictionaryProfile = userProfile;
					dictionary.Add(userProfile.UserProfileId, userProfile);
				}

				return dictionaryProfile;
			});
		}
	}
}
