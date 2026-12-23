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
	/// M0508's index list: both dialects alike, names that fit, key columns the model maps, and nothing M0506 already
	/// builds. FrequentReadIndexDatabaseTests runs the migration itself.
	/// </summary>
	[TestFixture]
	public class FrequentReadIndexTests
	{
		[Test]
		public void Both_dialects_list_the_same_indexes()
		{
			M0508_AddFrequentReadIndexesPg.Indexes
				.Select(i => (i.Table, string.Join(",", i.Columns)))
				.Should().Equal(M0508_AddFrequentReadIndexes.Indexes
					.Select(i => (i.Table.ToLowerInvariant(), string.Join(",", i.Columns).ToLowerInvariant())));
		}

		[Test]
		public void No_index_repeats_another_or_one_M0506_builds()
		{
			M0508_AddFrequentReadIndexes.Indexes.Concat(M0506_AddHostedParityIndexes.Indexes)
				.Select(i => (i.Table, string.Join(",", i.Columns)))
				.Should().OnlyHaveUniqueItems();
		}

		[Test]
		public void Index_names_are_unique_and_fit_PostgreSQL()
		{
			var names = M0508_AddFrequentReadIndexesPg.Indexes.Select(M0506_AddHostedParityIndexesPg.IndexName).ToList();

			names.Should().OnlyHaveUniqueItems();
			names.Should().OnlyContain(n => n.Length <= 63);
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

			M0508_AddFrequentReadIndexes.Indexes
				.SelectMany(i => i.Columns.Select(c => (i.Table, Column: c)))
				.Where(k => !mapped.Contains(k))
				.Select(k => $"{k.Table}.{k.Column}")
				.Should().BeEmpty();
		}
	}
}
