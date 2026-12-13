// From https://github.com/grandchamp/Identity.Dapper

using Autofac;
using Resgrid.Model.Repositories.Queries.Contracts;
using Microsoft.Extensions.DependencyModel;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Resgrid.Repositories.DataRepository.Queries
{
	public class QueryList : IQueryList
	{
		private readonly ILifetimeScope _lifetimeScope;
		private readonly object _sync = new object();
		private volatile ConcurrentDictionary<Type, IQuery> _dictionary;

		public QueryList(ILifetimeScope lifetimeScope)
		{
			_lifetimeScope = lifetimeScope ?? throw new ArgumentNullException(nameof(lifetimeScope));
		}

		public ConcurrentDictionary<Type, IQuery> RetrieveQueryList()
		{
			var existing = _dictionary;
			if (existing != null)
				return existing;

			lock (_sync)
			{
				if (_dictionary != null)
					return _dictionary;

				var built = new ConcurrentDictionary<Type, IQuery>();
				var assemblies = new HashSet<Assembly> { typeof(QueryList).Assembly };

				if (DependencyContext.Default != null)
				{
					var platform = Environment.OSVersion.Platform.ToString();
					foreach (var assemblyName in DependencyContext.Default.GetRuntimeAssemblyNames(platform))
					{
						if (assemblyName.Name != null && assemblyName.Name.StartsWith("Resgrid.Repositories.", StringComparison.Ordinal))
							assemblies.Add(Assembly.Load(assemblyName));
					}
				}

				foreach (var type in assemblies.SelectMany(x => x.ExportedTypes))
				{
					if (type.IsAbstract || !typeof(IQuery).IsAssignableFrom(type))
						continue;

					try
					{
						var constructorParameters = type.GetTypeInfo()
							.DeclaredConstructors
							.FirstOrDefault(y => y.IsPublic)
							?.GetParameters();

						var parameterList = constructorParameters == null || constructorParameters.Length == 0
							? Array.Empty<object>()
							: constructorParameters.Select(p => _lifetimeScope.Resolve(p.ParameterType)).ToArray();

						if (typeof(IInsertQuery).IsAssignableFrom(type))
							built.TryAdd(type, Activator.CreateInstance(type, parameterList) as IInsertQuery);
						else if (typeof(IDeleteQuery).IsAssignableFrom(type))
							built.TryAdd(type, Activator.CreateInstance(type, parameterList) as IDeleteQuery);
						else if (typeof(ISelectQuery).IsAssignableFrom(type))
							built.TryAdd(type, Activator.CreateInstance(type, parameterList) as ISelectQuery);
						else if (typeof(IUpdateQuery).IsAssignableFrom(type))
							built.TryAdd(type, Activator.CreateInstance(type, parameterList) as IUpdateQuery);
					}
					catch (Exception ex)
					{
						System.Diagnostics.Debug.WriteLine($"[QueryList] Failed to register query type {type.FullName}: {ex.Message}");
					}
				}

				_dictionary = built;
				return _dictionary;
			}
		}
	}
}
