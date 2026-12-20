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
	/// Every child table the repository cascade deletes from has an index leading with the parent key.
	/// <para>
	/// RepositoryBase.SyncChildArrayUpdates walks every public <c>ICollection&lt;T&gt;</c> of an entity that is not
	/// [NotMapped] (IgnoredProperties does not stop it) and, for int-keyed children, runs
	/// <c>DELETE FROM [Child] WHERE [ParentIdName] = @ParentId AND [ChildIdName] NOT IN (...)</c>. Without the index that
	/// is a table scan, which deadlocked MessageRecipients in production (SQL 1205, M0504). A new cascaded collection fails
	/// here until a migration indexes its parent key.
	/// </para>
	/// </summary>
	[TestFixture]
	public class CascadeParentKeyIndexTests
	{
		/// <summary>Parent-key indexes created by migrations other than M0504.</summary>
		private static readonly Dictionary<(string Table, string Column), string> IndexedElsewhere = new()
		{
			[("ShiftDays", "ShiftId")] = "M0312 IX_ShiftDays_ShiftId_Day",
			[("ShiftSignups", "ShiftId")] = "M0312 IX_ShiftSignups_ShiftId_ShiftDay_UserId",
			[("TrainingUsers", "TrainingId")] = "M0338 UX_TrainingUsers_TrainingId_UserId",
			[("CallProtocols", "CallId")] = "M0337 UX_CallProtocols_CallId_DispatchProtocolId",
			[("RunCardTriggers", "RunCardId")] = "M0115 IX_RunCardTriggers_RunCardId",
			[("RunCardAlarmLevels", "RunCardId")] = "M0115 IX_RunCardAlarmLevels_RunCardId",
			[("RunCardAvailabilitySelections", "RunCardId")] = "M0115 IX_RunCardAvailabilitySelections_RunCardId",
			[("RunCardUnitRequirements", "RunCardAlarmLevelId")] = "M0115 IX_RunCardUnitRequirements_LevelId",
			[("RunCardRoleRequirements", "RunCardAlarmLevelId")] = "M0115 IX_RunCardRoleRequirements_LevelId",
			[("RunCardDecisionNodes", "RunCardAlarmLevelId")] = "M0287 IX_RunCardDecisionNodes_RunCardAlarmLevelId"
		};

		/// <summary>Cascaded collections with no parent-key column to index. Each is a latent cascade fault of its own.</summary>
		private static readonly Dictionary<(string Table, string Column), string> NoParentKeyColumn = new()
		{
			// Inventory carries its type as TypeId, so re-saving an InventoryType with Inventories loaded would fail on an
			// invalid column; nothing does today (Inventories is only listed in IgnoredProperties, which the cascade ignores).
			[("Inventories", "InventoryTypeId")] = "InventoryType.Inventories"
		};

		private sealed record CascadePair(string Parent, string Property, string ChildTable, string ParentKey, string ChildKey, int ChildIdType);

		private static List<CascadePair> CascadePairs()
		{
			var pairs = new List<CascadePair>();
			var entityTypes = typeof(Message).Assembly.GetTypes()
				.Where(t => t.IsClass && !t.IsAbstract && typeof(IEntity).IsAssignableFrom(t));

			foreach (var parent in entityTypes)
			{
				foreach (var property in parent.GetProperties(BindingFlags.Public | BindingFlags.Instance))
				{
					// The same three tests as RepositoryBase.SyncChildArrayUpdates.
					if (Attribute.IsDefined(property, typeof(NotMappedAttribute)))
						continue;
					if (!property.PropertyType.IsGenericType || property.PropertyType.GetGenericTypeDefinition() != typeof(ICollection<>))
						continue;
					var child = property.PropertyType.GetGenericArguments()[0];
					if (child == parent || !typeof(IEntity).IsAssignableFrom(child))
						continue;

					var parentEntity = (IEntity)Activator.CreateInstance(parent);
					var childEntity = (IEntity)Activator.CreateInstance(child);
					pairs.Add(new CascadePair(parent.Name, property.Name, childEntity.TableName, parentEntity.IdName, childEntity.IdName, childEntity.IdType));
				}
			}

			return pairs;
		}

		[Test]
		public void Every_cascaded_int_keyed_child_table_has_an_index_leading_with_the_parent_key()
		{
			var m0504 = M0504_AddCascadeParentKeyIndexes.Indexes.Select(i => (i.Table, i.Columns[0])).ToHashSet();
			var pairs = CascadePairs();
			pairs.Should().Contain(p => p.ChildTable == "MessageRecipients", "the reflection walk must find the cascade the deadlock came from");

			var missing = pairs
				// String-keyed (IdType 1) children never parse as int ids, so their delete never runs.
				.Where(p => p.ChildIdType == 0)
				// A parent key that is the child's own key (the identity tables) is the primary key.
				.Where(p => p.ParentKey != p.ChildKey)
				.Where(p => !m0504.Contains((p.ChildTable, p.ParentKey))
					&& !IndexedElsewhere.ContainsKey((p.ChildTable, p.ParentKey))
					&& !NoParentKeyColumn.ContainsKey((p.ChildTable, p.ParentKey)))
				.Select(p => $"{p.Parent}.{p.Property} -> {p.ChildTable}({p.ParentKey})")
				.ToList();

			missing.Should().BeEmpty("re-saving the parent deletes from the child table by the parent key; without an index that " +
				"delete scans the table and deadlocks under load. Add the index in a migration (both dialects) and list it here");
		}

		[Test]
		public void M0504_lists_only_cascaded_parent_keys()
		{
			var cascaded = CascadePairs().Select(p => (p.ChildTable, p.ParentKey)).ToHashSet();

			M0504_AddCascadeParentKeyIndexes.Indexes.Select(i => (i.Table, i.Columns[0]))
				.Where(i => !cascaded.Contains(i))
				.Should().BeEmpty("every M0504 index exists for a cascade delete; a stale entry means a model changed");

			IndexedElsewhere.Keys.Where(k => !cascaded.Contains(k)).Should().BeEmpty();
			IndexedElsewhere.Keys.Should().NotIntersectWith(M0504_AddCascadeParentKeyIndexes.Indexes.Select(i => (i.Table, i.Columns[0])));
		}

		[Test]
		public void Both_dialects_list_the_same_indexes()
		{
			M0504_AddCascadeParentKeyIndexesPg.Indexes
				.Select(i => (i.Table, string.Join(",", i.Columns)))
				.Should().Equal(M0504_AddCascadeParentKeyIndexes.Indexes
					.Select(i => (i.Table.ToLowerInvariant(), string.Join(",", i.Columns).ToLowerInvariant())));
		}

		[Test]
		public void Index_names_fit_each_dialect_and_are_unique()
		{
			var pg = M0504_AddCascadeParentKeyIndexesPg.Indexes.Select(M0504_AddCascadeParentKeyIndexesPg.IndexName).ToList();
			pg.Should().OnlyHaveUniqueItems("PostgreSQL index names are unique per schema");
			pg.Should().OnlyContain(n => n.Length <= 63, "PostgreSQL truncates identifiers past 63 bytes, which breaks IF NOT EXISTS");

			M0504_AddCascadeParentKeyIndexes.Indexes.Select(M0504_AddCascadeParentKeyIndexes.IndexName)
				.Should().OnlyContain(n => n.Length <= 128);
		}

		[Test]
		public void Sql_server_guard_skips_a_table_whose_parent_key_is_already_indexed_under_any_name()
		{
			var sql = M0504_AddCascadeParentKeyIndexes.CreateUnlessLeadingColumnIndexed(("CallDispatches", new[] { "CallId" }));

			sql.Should().Contain("ic.key_ordinal = 1")
				.And.Contain("COLUMNPROPERTY(OBJECT_ID(N'[dbo].[CallDispatches]'), N'CallId', 'ColumnId')")
				.And.Contain("CREATE INDEX [IX_CallDispatches_CallId] ON [CallDispatches] ([CallId] ASC)");
		}

		[Test]
		public void Sql_server_guard_counts_only_an_index_the_cascade_can_use()
		{
			// A filtered, disabled or hypothetical index on the parent key cannot serve the cascade's unfiltered lookup (M0506's rule).
			var sql = M0504_AddCascadeParentKeyIndexes.CreateUnlessLeadingColumnIndexed(("CallDispatches", new[] { "CallId" }));

			sql.Should().Contain("FROM sys.indexes i")
				.And.Contain("i.[type] IN (1, 2)")
				.And.Contain("i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0")
				.And.Contain("ic.index_id = i.index_id");
		}
	}
}
