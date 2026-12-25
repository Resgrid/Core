using Resgrid.Model;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Extensions;

namespace Resgrid.Repositories.DataRepository.Queries.Calls
{
	/// <summary>
	/// The ids of a department's active calls dispatched to a member: the calls <see cref="SelectActiveCallsCountDispatchedToUserQuery"/>
	/// counts, by the same rule.
	/// </summary>
	public class SelectActiveCallIdsDispatchedToUserQuery : ISelectQuery
	{
		private readonly SqlConfiguration _sqlConfiguration;
		public SelectActiveCallIdsDispatchedToUserQuery(SqlConfiguration sqlConfiguration)
		{
			_sqlConfiguration = sqlConfiguration;
		}

		public string GetQuery()
		{
			var query = _sqlConfiguration.SelectActiveCallIdsDispatchedToUserQuery
				.ReplaceQueryParameters(_sqlConfiguration, _sqlConfiguration.SchemaName,
					_sqlConfiguration.CallsTable,
					_sqlConfiguration.ParameterNotation,
					new string[] { "%DID%", "%USERID%", "%NOW%", "%STATUSCALLID%" },
					new string[] { "DepartmentId", "UserId", "Now", "StatusCallId" },
					new string[] { "%CALLDISPATCHESTABLE%", "%CALLDISPATCHGROUPSTABLE%", "%CALLDISPATCHROLESTABLE%", "%CALLDISPATCHUNITSTABLE%", "%GROUPMEMBERSTABLE%", "%ROLEUSERSTABLE%", "%UNITACTIVEROLESTABLE%" },
					new string[] { _sqlConfiguration.CallDispatchesTable, _sqlConfiguration.CallDispatchGroupsTable, _sqlConfiguration.CallDispatchRolesTable, _sqlConfiguration.CallDispatchUnitsTable, _sqlConfiguration.DepartmentGroupMembersTable, _sqlConfiguration.PersonnelRoleUsersTable, _sqlConfiguration.UnitActiveRolesTable });

			return query;
		}

		public string GetQuery<TEntity>() where TEntity : class, IEntity
		{
			throw new System.NotImplementedException();
		}
	}
}
