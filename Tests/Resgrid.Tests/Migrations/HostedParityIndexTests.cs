using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Providers.Migrations.Migrations;
using Resgrid.Providers.MigrationsPg.Migrations;

namespace Resgrid.Tests.Migrations
{
	/// <summary>
	/// M0506 brings the hosted database's Entity Framework-era secondary indexes to databases built from the migrations.
	/// These hold the list together: both dialects alike, names that fit, every key column one the model actually maps
	/// (not an EF shadow foreign key such as Message_MessageId), and the SQL Server guard matching on the whole key prefix.
	/// HostedParityIndexDatabaseTests runs the migration itself.
	/// </summary>
	[TestFixture]
	public class HostedParityIndexTests
	{
		[Test]
		public void Both_dialects_list_the_same_indexes()
		{
			M0506_AddHostedParityIndexesPg.Indexes
				.Select(i => (i.Table, string.Join(",", i.Columns)))
				.Should().Equal(M0506_AddHostedParityIndexes.Indexes
					.Select(i => (i.Table.ToLowerInvariant(), string.Join(",", i.Columns).ToLowerInvariant())));
		}

		[Test]
		public void Each_index_is_listed_once()
		{
			M0506_AddHostedParityIndexes.Indexes.Select(i => (i.Table, string.Join(",", i.Columns)))
				.Should().OnlyHaveUniqueItems();
		}

		[Test]
		public void Index_names_fit_each_dialect_and_are_unique()
		{
			var pg = M0506_AddHostedParityIndexesPg.Indexes.Select(M0506_AddHostedParityIndexesPg.IndexName).ToList();
			pg.Should().OnlyHaveUniqueItems("PostgreSQL index names are unique per schema");
			pg.Should().OnlyContain(n => n.Length <= 63, "PostgreSQL truncates identifiers past 63 bytes, which breaks IF NOT EXISTS");

			var sqlServer = M0506_AddHostedParityIndexes.Indexes.Select(M0506_AddHostedParityIndexes.IndexName).ToList();
			sqlServer.Should().OnlyContain(n => n.Length <= 128);
			sqlServer.Should().Contain(M0506_AddHostedParityIndexes.SharedWithHosted,
				"Down keeps only names this migration also creates");
		}

		[Test]
		public void Every_key_column_is_one_the_model_maps()
		{
			var mapped = new HashSet<(string Table, string Column)>();
			var entityTypes = typeof(Call).Assembly.GetTypes()
				.Where(t => t.IsClass && !t.IsAbstract && !t.ContainsGenericParameters && typeof(IEntity).IsAssignableFrom(t)
					&& t.GetConstructor(Type.EmptyTypes) != null);
			foreach (var type in entityTypes)
			{
				var entity = (IEntity)Activator.CreateInstance(type);
				var ignored = new HashSet<string>(entity.IgnoredProperties ?? Enumerable.Empty<string>());
				foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
				{
					if (!ignored.Contains(property.Name) && !Attribute.IsDefined(property, typeof(NotMappedAttribute)))
						mapped.Add((entity.TableName, property.Name));
				}
			}

			M0506_AddHostedParityIndexes.Indexes
				.SelectMany(i => i.Columns.Select(c => (i.Table, Column: c)))
				.Where(k => !mapped.Contains(k))
				.Select(k => $"{k.Table}.{k.Column}")
				.Should().BeEmpty("an index on a column no entity writes or reads only costs writes; the hosted database's EF " +
					"shadow foreign keys (Message_MessageId, IdentityUser_Id, ...) were left out for that reason");
		}

		[Test]
		public void Sql_server_guard_matches_the_whole_key_prefix_under_any_name()
		{
			var sql = M0506_AddHostedParityIndexes.CreateUnlessKeyPrefixIndexed(("Calls", new[] { "DepartmentId", "State", "IsDeleted" }));

			sql.Should().StartWith("IF NOT EXISTS (SELECT 1 FROM sys.indexes i")
				.And.Contain("i.[type] IN (1, 2)")
				.And.Contain("i.has_filter = 0")
				.And.Contain("(ic.key_ordinal = 1 AND ic.column_id = COLUMNPROPERTY(OBJECT_ID(N'[dbo].[Calls]'), N'DepartmentId', 'ColumnId'))")
				.And.Contain("(ic.key_ordinal = 2 AND ic.column_id = COLUMNPROPERTY(OBJECT_ID(N'[dbo].[Calls]'), N'State', 'ColumnId'))")
				.And.Contain("(ic.key_ordinal = 3 AND ic.column_id = COLUMNPROPERTY(OBJECT_ID(N'[dbo].[Calls]'), N'IsDeleted', 'ColumnId'))")
				.And.Contain(")) = 3)")
				.And.Contain("CREATE INDEX [IX_Calls_DepartmentId_State_IsDeleted] ON [Calls] ([DepartmentId] ASC, [State] ASC, [IsDeleted] ASC)");
		}
	}
}
