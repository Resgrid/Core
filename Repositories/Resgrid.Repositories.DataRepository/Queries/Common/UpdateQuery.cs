using Resgrid.Model;
using Resgrid.Model.Repositories.Queries.Contracts;
using Resgrid.Repositories.DataRepository.Configs;
using Resgrid.Repositories.DataRepository.Extensions;
using System.Collections.Generic;

namespace Resgrid.Repositories.DataRepository.Queries.Common
{
    public class UpdateQuery : IUpdateQuery
    {
        private readonly SqlConfiguration _sqlConfiguration;
        public UpdateQuery(SqlConfiguration sqlConfiguration)
        {
            _sqlConfiguration = sqlConfiguration;
        }
    
        public string GetQuery<TEntity>(TEntity entity)
        {

			List<string> ignoredProperties = new List<string>(((IEntity)entity).IgnoredProperties);
			ignoredProperties.Add(((IEntity)entity).IdName);

			if (entity is Call)
			{
				ignoredProperties.Add(nameof(Call.DepartmentId));
				ignoredProperties.Add(nameof(Call.Number));
			}
            var roleProperties = entity.GetColumns(_sqlConfiguration, ignoreIdProperty: true, ignoreProperties: ignoredProperties);

            var setFragment = roleProperties.UpdateQuerySetFragment(_sqlConfiguration.ParameterNotation);
			var tableName = ((IEntity)entity).TableName;
			var idName = ((IEntity)entity).IdName;

            var query = _sqlConfiguration.UpdateQuery
                                         .ReplaceUpdateQueryParameters(_sqlConfiguration, _sqlConfiguration.SchemaName,
	                                         tableName,
	                                         setFragment,
	                                         idName,
	                                         $"{_sqlConfiguration.ParameterNotation}{idName}");

			if (entity is Call)
			{
				var sqlServer = _sqlConfiguration is Servers.SqlServer.SqlServerConfiguration;
				query += $" AND {(sqlServer ? "[DepartmentId]" : "DepartmentId")} = {_sqlConfiguration.ParameterNotation}DepartmentId";
				if (sqlServer)
					query = "DECLARE @UpdatedCall TABLE (Number nvarchar(max)); "
						+ query.Insert(query.LastIndexOf(" WHERE ", System.StringComparison.Ordinal), " OUTPUT inserted.[Number] INTO @UpdatedCall")
						+ "; SELECT Number FROM @UpdatedCall;";
				else
					query += " RETURNING number AS \"Number\"";
			}

            return query;
        }
    }
}
