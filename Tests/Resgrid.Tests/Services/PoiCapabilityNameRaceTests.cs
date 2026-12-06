using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Services;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Two creates of one new POI capability name at once (M0439): the in-memory name check passes for both, the
	/// (DepartmentId, Name) unique index refuses the second insert, and MappingService rolls back any open unit of work
	/// (PostgreSQL refuses reads in a failed transaction), reads the department's capabilities again and uses the row that won.
	/// A create gets that row; a rename, or a name the database matches that ordinal case-folding does not, keeps the
	/// "already exists" ArgumentException; the POI import fails loudly when there is no row to use.
	/// </summary>
	[TestFixture]
	public class PoiCapabilityNameRaceTests
	{
		private const int DeptId = 7;

		private Mock<IPoiCapabilitiesRepository> _capabilities;
		private Mock<IUnitOfWork> _unitOfWork;
		private MappingService _service;

		// What the department read returns before the losing insert, and after it.
		private List<PoiCapability> _before;
		private List<PoiCapability> _after;
		private bool _discarded;
		private bool _readAfterDiscard;
		private readonly List<string> _inserted = new List<string>();

		[SetUp]
		public void SetUp()
		{
			_before = new List<PoiCapability>
			{
				new PoiCapability { PoiCapabilityId = "cath", DepartmentId = DeptId, Name = "Cath Lab", Sort = 1 },
				new PoiCapability { PoiCapabilityId = "stroke", DepartmentId = DeptId, Name = "Stroke Center", Sort = 2 }
			};
			_after = _before.ToList();
			_discarded = false;
			_readAfterDiscard = false;
			_inserted.Clear();

			_unitOfWork = new Mock<IUnitOfWork>();
			_unitOfWork.Setup(x => x.DiscardChanges()).Callback(() => _discarded = true);

			_capabilities = new Mock<IPoiCapabilitiesRepository>();
			_capabilities.Setup(x => x.GetAllByDepartmentIdAsync(DeptId)).ReturnsAsync(() =>
			{
				if (_discarded)
					_readAfterDiscard = true;

				return (_discarded ? _after : _before).ToList();
			});

			_service = new MappingService(Mock.Of<IPoiTypesRepository>(), Mock.Of<IPoisRepository>(), null, null, null, null,
				_capabilities.Object, Mock.Of<IPoiAvailabilitiesRepository>(), unitOfWork: _unitOfWork.Object);
		}

		private static Npgsql.PostgresException UniqueViolation() =>
			new Npgsql.PostgresException("duplicate key value violates unique constraint \"ux_poicapabilities_department_name\"", "ERROR", "ERROR", "23505");

		/// <summary>Inserts succeed except for the named ones, which another save got in first.</summary>
		private void GivenTheseNamesWereJustAddedElsewhere(params PoiCapability[] winners)
		{
			_after.AddRange(winners);
			var lost = new HashSet<string>(winners.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);

			_capabilities.Setup(x => x.SaveOrUpdateAsync(It.IsAny<PoiCapability>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Returns((PoiCapability c, CancellationToken _, bool __) =>
				{
					c.PoiCapabilityId ??= Guid.NewGuid().ToString();
					if (lost.Contains(c.Name))
						return Task.FromException<PoiCapability>(UniqueViolation());

					_inserted.Add(c.Name);
					return Task.FromResult(c);
				});
		}

		[Test]
		public async Task A_create_that_loses_the_race_gets_the_capability_that_won()
		{
			var winner = new PoiCapability { PoiCapabilityId = "burn-theirs", DepartmentId = DeptId, Name = "Burn Center", Sort = 3 };
			GivenTheseNamesWereJustAddedElsewhere(winner);
			var mine = new PoiCapability { DepartmentId = DeptId, Name = "  burn center " };

			var saved = await _service.SavePoiCapabilityAsync(mine);

			saved.Should().BeSameAs(winner);
			mine.PoiCapabilityId.Should().BeNull("the id the insert gave it was never stored");
			_discarded.Should().BeTrue();
			_readAfterDiscard.Should().BeTrue("PostgreSQL refuses a read in the failed transaction, so the rollback comes first");
		}

		[Test]
		public async Task A_rename_that_loses_the_race_keeps_the_already_exists_message()
		{
			GivenTheseNamesWereJustAddedElsewhere(new PoiCapability { PoiCapabilityId = "burn-theirs", DepartmentId = DeptId, Name = "Burn Center", Sort = 3 });

			Func<Task> act = () => _service.SavePoiCapabilityAsync(new PoiCapability { PoiCapabilityId = "stroke", DepartmentId = DeptId, Name = "Burn Center", Sort = 2 });

			(await act.Should().ThrowAsync<ArgumentException>()).WithMessage("A capability named \"Burn Center\" already exists.");
		}

		[Test]
		public async Task A_create_the_database_matches_but_case_folding_does_not_keeps_the_already_exists_message()
		{
			// SQL Server's collation, not ordinal case-folding, decides what the index calls equal (ß and ss, for one).
			GivenTheseNamesWereJustAddedElsewhere(new PoiCapability { PoiCapabilityId = "strasse", DepartmentId = DeptId, Name = "Großraum", Sort = 3 });
			_after.RemoveAll(x => x.PoiCapabilityId == "strasse");
			_after.Add(new PoiCapability { PoiCapabilityId = "strasse", DepartmentId = DeptId, Name = "Grossraum", Sort = 3 });

			Func<Task> act = () => _service.SavePoiCapabilityAsync(new PoiCapability { DepartmentId = DeptId, Name = "Großraum" });

			(await act.Should().ThrowAsync<ArgumentException>()).WithMessage("A capability named \"Großraum\" already exists.");
		}

		[Test]
		public async Task A_duplicate_seen_before_the_insert_keeps_the_already_exists_message_and_writes_nothing()
		{
			GivenTheseNamesWereJustAddedElsewhere();

			Func<Task> act = () => _service.SavePoiCapabilityAsync(new PoiCapability { DepartmentId = DeptId, Name = "CATH LAB" });

			(await act.Should().ThrowAsync<ArgumentException>()).WithMessage("A capability named \"CATH LAB\" already exists.");
			_capabilities.Verify(x => x.SaveOrUpdateAsync(It.IsAny<PoiCapability>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
			_discarded.Should().BeFalse();
		}

		[Test]
		public async Task A_failure_that_is_not_a_unique_violation_is_not_absorbed()
		{
			_capabilities.Setup(x => x.SaveOrUpdateAsync(It.IsAny<PoiCapability>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new Npgsql.PostgresException("deadlock detected", "ERROR", "ERROR", "40P01"));

			Func<Task> create = () => _service.SavePoiCapabilityAsync(new PoiCapability { DepartmentId = DeptId, Name = "Helipad" });
			Func<Task> import = () => _service.GetOrAddPoiCapabilitiesByNameAsync(DeptId, new[] { "Helipad" });

			await create.Should().ThrowAsync<Npgsql.PostgresException>();
			await import.Should().ThrowAsync<Npgsql.PostgresException>();
			_discarded.Should().BeFalse();
		}

		[Test]
		public async Task An_import_name_added_meanwhile_uses_the_row_that_won_and_later_names_see_the_fresh_list()
		{
			// Between the import's read and its inserts, an admin added "Burn Center" and someone else "Helipad" (Sort 8).
			var burn = new PoiCapability { PoiCapabilityId = "burn-theirs", DepartmentId = DeptId, Name = "Burn Center", Sort = 3 };
			var helipad = new PoiCapability { PoiCapabilityId = "helipad-theirs", DepartmentId = DeptId, Name = "Helipad", Sort = 8 };
			GivenTheseNamesWereJustAddedElsewhere(burn, helipad);

			var result = await _service.GetOrAddPoiCapabilitiesByNameAsync(DeptId, new[] { "cath lab", "BURN CENTER", "Helipad", "Neurosurgery" });

			result.Select(x => x.PoiCapabilityId).Take(3).Should().Equal("cath", "burn-theirs", "helipad-theirs");
			result[3].Name.Should().Be("Neurosurgery");
			_inserted.Should().Equal(new[] { "Neurosurgery" }, "Helipad was in the list read after the first refused insert");
			_capabilities.Verify(x => x.SaveOrUpdateAsync(It.Is<PoiCapability>(c => c.Name == "Neurosurgery" && c.Sort == 9), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
			_readAfterDiscard.Should().BeTrue();
		}

		[Test]
		public async Task An_import_name_with_no_row_to_use_after_the_violation_fails_loudly()
		{
			GivenTheseNamesWereJustAddedElsewhere(new PoiCapability { PoiCapabilityId = "strasse", DepartmentId = DeptId, Name = "Großraum", Sort = 3 });
			_after.RemoveAll(x => x.PoiCapabilityId == "strasse");
			_after.Add(new PoiCapability { PoiCapabilityId = "strasse", DepartmentId = DeptId, Name = "Grossraum", Sort = 3 });

			Func<Task> act = () => _service.GetOrAddPoiCapabilitiesByNameAsync(DeptId, new[] { "Großraum" });

			(await act.Should().ThrowAsync<Npgsql.PostgresException>()).Which.SqlState.Should().Be("23505");
		}

		[Test]
		public void Merging_rewrites_unavailable_capability_lists_the_same_way_on_both_engines()
		{
			var winners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["b-cath"] = "a-cath", ["c-cath"] = "a-cath" };

			foreach (var rewrite in new Func<string, IReadOnlyDictionary<string, string>, (bool Changed, string Ids)>[]
			{
				Resgrid.Providers.Migrations.Migrations.M0439_AddPoiCapabilityNameUniqueIndex.RewriteIds,
				Resgrid.Providers.MigrationsPg.Migrations.M0439_AddPoiCapabilityNameUniqueIndexPg.RewriteIds
			})
			{
				rewrite("stroke, B-CATH", winners).Should().Be((true, "stroke,a-cath"));
				rewrite("c-cath, b-cath ,a-cath", winners).Should().Be((true, "a-cath"), "two losers and the winner are one capability");
				rewrite("stroke,,trauma", winners).Should().Be((false, "stroke,,trauma"), "a list without a merged id is left as it was");
				rewrite(null, winners).Should().Be((false, (string)null));
			}
		}

		[Test]
		public void Merging_rewrites_a_rules_required_and_preferred_lists_together_the_same_way_on_both_engines()
		{
			var winners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["b-cath"] = "a-cath", ["c-cath"] = "a-cath" };

			foreach (var rewrite in new Func<IReadOnlyList<string>, IReadOnlyDictionary<string, string>, (bool Changed, string[] Ids)>[]
			{
				Resgrid.Providers.Migrations.Migrations.M0439_AddPoiCapabilityNameUniqueIndex.RewriteIdLists,
				Resgrid.Providers.MigrationsPg.Migrations.M0439_AddPoiCapabilityNameUniqueIndexPg.RewriteIdLists
			})
			{
				// "STEMI requires Cath Lab": a required loser becomes the winner, and is no longer also preferred.
				var stemi = rewrite(new[] { "b-cath", "a-cath,helipad" }, winners);
				stemi.Changed.Should().BeTrue();
				stemi.Ids.Should().Equal("a-cath", "helipad");

				var onlyPreferred = rewrite(new[] { "a-cath", "C-CATH" }, winners);
				onlyPreferred.Changed.Should().BeTrue();
				onlyPreferred.Ids.Should().Equal("a-cath", null);

				var preferredLoser = rewrite(new[] { null, "stroke, c-cath" }, winners);
				preferredLoser.Changed.Should().BeTrue();
				preferredLoser.Ids.Should().Equal(new[] { null, "stroke,a-cath" });

				var untouched = rewrite(new[] { "a-cath", "a-cath, helipad" }, winners);
				untouched.Changed.Should().BeFalse("no list named a merged id");
				untouched.Ids.Should().Equal("a-cath", "a-cath, helipad");
			}
		}

		[Test]
		public void Both_engines_rewrite_the_same_capability_id_lists()
		{
			var sqlServer = Resgrid.Providers.Migrations.Migrations.M0439_AddPoiCapabilityNameUniqueIndex.IdLists
				.Select(x => x.Table.ToLowerInvariant() + "." + x.Key.ToLowerInvariant() + ":" + string.Join(",", x.Columns).ToLowerInvariant());
			var postgres = Resgrid.Providers.MigrationsPg.Migrations.M0439_AddPoiCapabilityNameUniqueIndexPg.IdLists
				.Select(x => x.Table + "." + x.Key + ":" + string.Join(",", x.Columns));

			postgres.Should().Equal(sqlServer);
			sqlServer.Should().Contain(new[]
			{
				"poiavailabilities.poiavailabilityid:unavailablecapabilityids",
				"destinationrules.destinationruleid:requiredcapabilityids,preferredcapabilityids",
				"aidestinationadvices.aidestinationadviceid:requiredcapabilityids"
			});
		}
	}
}
