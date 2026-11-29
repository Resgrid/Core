using Resgrid.Model;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Extensions;

namespace Resgrid.Repositories.DataRepository.Queries.Permissions
{
	/// <summary>Sets a permission row's action and group lock only, leaving its roles (Data) as stored.</summary>
	public class UpdatePermissionActionQuery : ISelectQuery
	{
		private readonly SqlConfiguration _sqlConfiguration;
		public UpdatePermissionActionQuery(SqlConfiguration sqlConfiguration)
		{
			_sqlConfiguration = sqlConfiguration;
		}

		public string GetQuery()
		{
			var query = _sqlConfiguration.UpdatePermissionActionQuery
				.ReplaceQueryParameters(_sqlConfiguration, _sqlConfiguration.SchemaName,
					_sqlConfiguration.PermissionsTable,
					_sqlConfiguration.ParameterNotation,
					new string[] { "%DID%", "%TYPE%", "%ACTION%", "%LOCK%", "%USER%", "%ON%" },
					new string[] { "DepartmentId", "Type", "Action", "LockToGroup", "UpdatedBy", "UpdatedOn" });

			return query;
		}

		public string GetQuery<TEntity>() where TEntity : class, IEntity
		{
			throw new System.NotImplementedException();
		}
	}
}
