using Resgrid.Model;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Extensions;

namespace Resgrid.Repositories.DataRepository.Queries.Permissions
{
	/// <summary>Sets a permission row's roles (Data) and group lock only, leaving its action as stored.</summary>
	public class UpdatePermissionDataQuery : ISelectQuery
	{
		private readonly SqlConfiguration _sqlConfiguration;
		public UpdatePermissionDataQuery(SqlConfiguration sqlConfiguration)
		{
			_sqlConfiguration = sqlConfiguration;
		}

		public string GetQuery()
		{
			var query = _sqlConfiguration.UpdatePermissionDataQuery
				.ReplaceQueryParameters(_sqlConfiguration, _sqlConfiguration.SchemaName,
					_sqlConfiguration.PermissionsTable,
					_sqlConfiguration.ParameterNotation,
					new string[] { "%DID%", "%TYPE%", "%DATA%", "%LOCK%", "%USER%", "%ON%" },
					new string[] { "DepartmentId", "Type", "Data", "LockToGroup", "UpdatedBy", "UpdatedOn" });

			return query;
		}

		public string GetQuery<TEntity>() where TEntity : class, IEntity
		{
			throw new System.NotImplementedException();
		}
	}
}
