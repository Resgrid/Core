using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.PeopleCounts;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Tests.Security.Live;

namespace Resgrid.Tests.PeopleCounts
{
	/// <summary>
	/// People Counts (lifeguard use case G2b, generic for venues and events): checking each count on its own, storing it under its area and
	/// minute, recomputing the hours it touches, capacity levels with one workflow event per crossing, who may enter head counts, the live
	/// page, the report and its CSV, pruning and the menu rule. The repository is an in-memory fake with the stored procedures' semantics.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class PeopleCountsServiceTests
	{
		private const int DepartmentId = 7;
		private const int NorthBeach = 11;
		private const int ConventionHall = 12;
		private const int OtherDepartmentGroup = 99;

		private static readonly MethodInfo CloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance);

		private static PeopleCountArea Clone(PeopleCountArea area) => (PeopleCountArea)CloneMethod.Invoke(area, null);

		private sealed class Harness
		{
			public readonly List<PeopleCountArea> Areas = new List<PeopleCountArea>();
			public readonly Dictionary<(int Area, DateTime Minute), PeopleCountReading> Readings = new Dictionary<(int, DateTime), PeopleCountReading>();
			public readonly Dictionary<(int Area, DateTime Hour), PeopleCountHour> Hours = new Dictionary<(int, DateTime), PeopleCountHour>();
			public readonly List<PeopleCountWorkflowEvent> Events = new List<PeopleCountWorkflowEvent>();
			public readonly List<DateTime> Prunes = new List<DateTime>();
			public readonly List<string> Writes = new List<string>();
			public readonly Dictionary<string, DepartmentMember> Members = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
			public readonly Dictionary<string, DepartmentGroup> UserGroups = new Dictionary<string, DepartmentGroup>(StringComparer.OrdinalIgnoreCase);
			public readonly Dictionary<string, List<PersonnelRole>> Roles = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
			public readonly List<DepartmentGroup> Groups;
			public readonly InMemoryCacheProvider Cache = new InMemoryCacheProvider();
			public Permission Permission;
			public bool AnotherNodeWins;
			public bool PruneFails;
			public bool GroupsFail;
			/// <summary>Runs once, inside the next level write, before its check (a request that wrote to the area meanwhile).</summary>
			public Action<PeopleCountArea> BeforeLevelWrite;
			/// <summary>Runs once, right after the next area list is read (a settings save that lands after the request loaded its areas).</summary>
			public Action AfterAreasRead;
			public Action BeforeSettingsWrite;
			public Action BeforeDelete;
			public DateTime Now = new DateTime(2026, 7, 4, 15, 7, 30, DateTimeKind.Utc);
			public readonly Department Department = new Department { DepartmentId = DepartmentId, Name = "Bay Lifeguards", ManagingUserId = "admin", TimeZone = "UTC" };
			public readonly PeopleCountsService Service;

			public Harness()
			{
				Groups = new List<DepartmentGroup>
				{
					new DepartmentGroup { DepartmentGroupId = NorthBeach, DepartmentId = DepartmentId, Name = "North Beach", Type = 2, Members = new List<DepartmentGroupMember>() },
					new DepartmentGroup { DepartmentGroupId = ConventionHall, DepartmentId = DepartmentId, Name = "Convention Center", Type = 2, Members = new List<DepartmentGroupMember>() },
					new DepartmentGroup { DepartmentGroupId = OtherDepartmentGroup, DepartmentId = 8, Name = "Elsewhere", Type = 2, Members = new List<DepartmentGroupMember>() }
				};
				AddMember("admin", null);
				AddMember("captain", NorthBeach, groupAdmin: true);
				AddMember("guard", NorthBeach);
				AddMember("usher", ConventionHall);

				var repository = new Mock<IPeopleCountsRepository>();
				repository.Setup(r => r.GetAreasForDepartmentAsync(It.IsAny<int>()))
					.ReturnsAsync((int d) =>
					{
						var loaded = Areas.Where(a => a.DepartmentId == d).Select(Clone).ToList();
						var meanwhile = AfterAreasRead;
						AfterAreasRead = null;
						meanwhile?.Invoke();
						return loaded;
					});
				repository.Setup(r => r.InsertAsync(It.IsAny<PeopleCountArea>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((PeopleCountArea a, CancellationToken _, bool __) => { a.PeopleCountAreaId = Areas.Count + 100; Areas.Add(Clone(a)); Writes.Add("insert " + a.Code); return a; });
				repository.Setup(r => r.UpdateAsync(It.IsAny<PeopleCountArea>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((PeopleCountArea a, CancellationToken _, bool __) =>
					{
						Areas.RemoveAll(x => x.PeopleCountAreaId == a.PeopleCountAreaId);
						Areas.Add(Clone(a));
						Writes.Add("update " + a.Code);
						return a;
					});
				repository.Setup(r => r.DeleteAsync(It.IsAny<PeopleCountArea>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((PeopleCountArea a, CancellationToken _) => { Areas.RemoveAll(x => x.PeopleCountAreaId == a.PeopleCountAreaId); Writes.Add("delete " + a.Code); return true; });
				repository.Setup(r => r.GetAreaAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int d, int id, CancellationToken _) => Areas.Where(a => a.DepartmentId == d && a.PeopleCountAreaId == id).Select(Clone).FirstOrDefault());
				// Settings only, with the level from the occupancy stored at the write (the SQL's CASE on LastOccupancy).
				repository.Setup(r => r.UpdateAreaSettingsAsync(It.IsAny<PeopleCountArea>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((PeopleCountArea a, CancellationToken _) =>
					{
						BeforeSettingsWrite?.Invoke();
						var stored = Areas.FirstOrDefault(x => x.DepartmentId == a.DepartmentId && x.PeopleCountAreaId == a.PeopleCountAreaId);
						if (stored == null) return (int?)null;
						stored.Name = a.Name;
						stored.Code = a.Code;
						stored.DepartmentGroupId = a.DepartmentGroupId;
						stored.Capacity = a.Capacity;
						stored.WarningPercent = a.WarningPercent;
						stored.SortOrder = a.SortOrder;
						stored.IsActive = a.IsActive;
						stored.UpdatedOn = a.UpdatedOn;
						stored.UpdatedByUserId = a.UpdatedByUserId;
						stored.AlertLevel = !stored.Capacity.HasValue || !stored.LastOccupancy.HasValue ? (int)PeopleCountLevels.Normal
							: (int)PeopleCountMath.Level(stored.LastOccupancy.Value, stored.Capacity, stored.WarningPercent);
						Writes.Add("update " + a.Code);
						return stored.AlertLevel;
					});
				repository.Setup(r => r.DeleteAreaAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int d, int id, CancellationToken _) =>
					{
						BeforeDelete?.Invoke();
						if (!Areas.Any(a => a.DepartmentId == d && a.PeopleCountAreaId == id)) return false;
						foreach (var key in Readings.Keys.Where(k => k.Area == id).ToList()) Readings.Remove(key);
						foreach (var key in Hours.Keys.Where(k => k.Area == id).ToList()) Hours.Remove(key);
						Areas.RemoveAll(a => a.PeopleCountAreaId == id);
						Writes.Add("delete " + id);
						return true;
					});
				repository.Setup(r => r.UpsertReadingAsync(It.IsAny<PeopleCountReading>(), It.IsAny<CancellationToken>()))
					.Returns((PeopleCountReading reading, CancellationToken _) =>
					{
						// As the repository: nothing is stored for an area that is gone (or another department's).
						if (!Areas.Any(a => a.DepartmentId == reading.DepartmentId && a.PeopleCountAreaId == reading.PeopleCountAreaId)) return Task.FromResult(false);
						var key = (reading.PeopleCountAreaId, reading.ObservedOn);
						if (!Readings.TryGetValue(key, out var stored))
							Readings[key] = stored = new PeopleCountReading { PeopleCountAreaId = reading.PeopleCountAreaId, DepartmentId = reading.DepartmentId, ObservedOn = reading.ObservedOn };
						if (reading.Occupancy.HasValue) stored.Occupancy = reading.Occupancy;
						if (reading.Entries.HasValue || reading.Exits.HasValue)
						{
							stored.Entries = reading.Entries;
							stored.Exits = reading.Exits;
							stored.IntervalMinutes = reading.IntervalMinutes;
						}
						stored.Source = reading.Source;
						stored.ReceivedOn = reading.ReceivedOn;
						stored.EnteredByUserId = reading.EnteredByUserId;
						return Task.FromResult(true);
					});
				repository.Setup(r => r.GetReadingsAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int id, DateTime from, DateTime before, CancellationToken _) =>
						Readings.Values.Where(r => r.PeopleCountAreaId == id && r.ObservedOn >= from && r.ObservedOn < before).OrderBy(r => r.ObservedOn).ToList());
				repository.Setup(r => r.RecomputeHourAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<Func<List<PeopleCountReading>, PeopleCountHour>>(),
						It.IsAny<CancellationToken>()))
					.Returns((int d, int id, DateTime hourStart, Func<List<PeopleCountReading>, PeopleCountHour> build, CancellationToken _) =>
					{
						if (!Areas.Any(a => a.DepartmentId == d && a.PeopleCountAreaId == id)) return Task.CompletedTask;
						var inHour = Readings.Values.Where(r => r.PeopleCountAreaId == id && r.ObservedOn >= hourStart && r.ObservedOn < hourStart.AddHours(1))
							.OrderBy(r => r.ObservedOn).ToList();
						var hour = build(inHour);
						Hours[(hour.PeopleCountAreaId, hour.HourStart)] = hour;
						return Task.CompletedTask;
					});
				repository.Setup(r => r.GetHoursAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int d, DateTime from, DateTime before, CancellationToken _) =>
						Hours.Values.Where(h => h.DepartmentId == d && h.HourStart >= from && h.HourStart < before).OrderBy(h => h.HourStart).ToList());
				repository.Setup(r => r.UpdateLatestAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
					.Returns((int id, DateTime on, int? occupancy, CancellationToken _) =>
					{
						var area = Areas.Single(a => a.PeopleCountAreaId == id);
						if (!area.LastReadingOn.HasValue || area.LastReadingOn < on) area.LastReadingOn = on;
						if (occupancy.HasValue && (!area.LastOccupancyOn.HasValue || area.LastOccupancyOn <= on))
						{
							area.LastOccupancy = occupancy;
							area.LastOccupancyOn = on;
						}
						return Task.CompletedTask;
					});
				repository.Setup(r => r.TrySetAlertLevelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(),
						It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int id, int expected, int next, DateTime on, DateTime occupancyOn, int occupancy, int capacity, int warningPercent, CancellationToken _) =>
					{
						var area = Areas.Single(a => a.PeopleCountAreaId == id);
						// Another request wrote to the area between this request's read and its update.
						var meanwhile = BeforeLevelWrite;
						BeforeLevelWrite = null;
						meanwhile?.Invoke(area);
						// Another node stored the same crossing between this request's load and its update.
						if (AnotherNodeWins) area.AlertLevel = next;
						if (area.AlertLevel != expected || area.LastOccupancyOn != occupancyOn || area.LastOccupancy != occupancy
							|| area.Capacity != capacity || area.WarningPercent != warningPercent) return false;
						area.AlertLevel = next;
						area.AlertLevelChangedOn = on;
						return true;
					});
				repository.Setup(r => r.DeleteReadingsBeforeAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int d, DateTime cutoff, CancellationToken _) =>
					{
						Prunes.Add(cutoff);
						if (PruneFails) throw new InvalidOperationException("The database is unavailable.");
						var old =Readings.Where(r => r.Value.DepartmentId == d && r.Value.ObservedOn < cutoff).Select(r => r.Key).ToList();
						foreach (var key in old) Readings.Remove(key);
						return old.Count;
					});

				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(Department);
				departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), DepartmentId, It.IsAny<bool>()))
					.ReturnsAsync((string u, int d, bool _) => Members.TryGetValue(u, out var m) ? m : null);

				var groups = new Mock<IDepartmentGroupsService>();
				// The stray group of another department proves the service filters by department as well.
				groups.Setup(g => g.GetAllGroupsForDepartmentAsync(It.IsAny<int>()))
					.ReturnsAsync(() => GroupsFail ? throw new InvalidOperationException("The groups could not be read.") : Groups.ToList());
				groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), DepartmentId)).ReturnsAsync((string u, int d) => UserGroups.TryGetValue(u, out var g) ? g : null);

				var permissions = new Mock<IPermissionsService>();
				permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.RecordPeopleCounts)).ReturnsAsync(() => Permission);

				var roles = new Mock<IPersonnelRolesService>();
				roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), DepartmentId)).ReturnsAsync((string u, int d) => Roles.TryGetValue(u, out var list) ? list : new List<PersonnelRole>());

				var events = new Mock<IEventAggregator>();
				events.Setup(e => e.SendMessage(It.IsAny<PeopleCountWorkflowEvent>())).Callback((PeopleCountWorkflowEvent e) => Events.Add(e));

				var clock = new Mock<TimeProvider>();
				clock.Setup(c => c.GetUtcNow()).Returns(() => new DateTimeOffset(Now));

				Service = new PeopleCountsService(repository.Object, departments.Object, groups.Object, permissions.Object, roles.Object, Cache, events.Object, clock.Object);
			}

			public void AddMember(string userId, int? groupId, bool groupAdmin = false)
			{
				Members[userId] = new DepartmentMember { DepartmentId = DepartmentId, UserId = userId, IsAdmin = userId == "admin" };
				if (groupId.HasValue)
				{
					var group = Groups.First(s => s.DepartmentGroupId == groupId.Value);
					group.Members.Add(new DepartmentGroupMember { DepartmentGroupId = groupId.Value, DepartmentId = DepartmentId, UserId = userId, IsAdmin = groupAdmin });
					UserGroups[userId] = group;
				}
			}

			public PeopleCountArea Add(string code, int? groupId = null, int? capacity = null, int warning = 85, bool active = true, int sortOrder = 0)
			{
				var area = new PeopleCountArea
				{
					PeopleCountAreaId = Areas.Count + 1, DepartmentId = DepartmentId, DepartmentGroupId = groupId, Name = code.ToUpperInvariant(), Code = code,
					Capacity = capacity, WarningPercent = warning, IsActive = active, SortOrder = sortOrder
				};
				Areas.Add(area);
				return area;
			}

			public PeopleCountArea Stored(int id) => Areas.Single(a => a.PeopleCountAreaId == id);

			public Task<PeopleCountSubmitResult> Send(params PeopleCountInput[] counts) =>
				Service.SubmitAsync(DepartmentId, counts.ToList(), PeopleCountSources.Api, null);

			public Task<PeopleCountSubmitResult> Occupancy(string code, int occupancy, DateTime? at = null) =>
				Send(new PeopleCountInput { Area = code, Time = at ?? Now, Occupancy = occupancy });
		}

		private bool _cacheEnabled;

		[SetUp]
		public void SetUp()
		{
			PeopleCountsService.ResetPruneMarks();
			_cacheEnabled = Resgrid.Config.SystemBehaviorConfig.CacheEnabled;
			Resgrid.Config.SystemBehaviorConfig.CacheEnabled = true;
		}

		[TearDown]
		public void TearDown() => Resgrid.Config.SystemBehaviorConfig.CacheEnabled = _cacheEnabled;

		#region Checking and storing counts

		[Test]
		public async Task Each_count_is_checked_on_its_own_and_refused_with_a_reason()
		{
			var h = new Harness();
			h.Add("hall-a", ConventionHall, capacity: 1000);
			h.Add("closed", ConventionHall, active: false);

			var result = await h.Send(
				new PeopleCountInput { Area = "Hall-A ", Time = h.Now, Occupancy = 400 },
				new PeopleCountInput { Area = "nowhere", Time = h.Now, Occupancy = 1 },
				new PeopleCountInput { Area = "closed", Time = h.Now, Occupancy = 1 },
				new PeopleCountInput { Area = "hall-a", Occupancy = 1 },
				new PeopleCountInput { Area = "hall-a", Time = h.Now.AddDays(-31), Occupancy = 1 },
				new PeopleCountInput { Area = "hall-a", Time = h.Now.AddMinutes(6), Occupancy = 1 },
				new PeopleCountInput { Area = "hall-a", Time = h.Now },
				new PeopleCountInput { Area = "hall-a", Time = h.Now, Occupancy = -1 },
				new PeopleCountInput { Area = "hall-a", Time = h.Now, Entries = 1_000_001, Minutes = 5 },
				new PeopleCountInput { Area = "hall-a", Time = h.Now, Entries = 4 },
				new PeopleCountInput { Area = "hall-a", Time = h.Now, Entries = 4, Minutes = 7 },
				new PeopleCountInput { Area = "hall-a", Time = new DateTime(2026, 7, 4, 15, 5, 0, DateTimeKind.Utc), Entries = 4, Exits = 2, Minutes = 15 },
				null);

			result.Accepted.Should().Be(1);
			result.Rejected.Select(r => (r.Index, r.Code)).Should().Equal(
				(1, PeopleCountRejectionCodes.UnknownArea),
				(2, PeopleCountRejectionCodes.InactiveArea),
				(3, PeopleCountRejectionCodes.NoTime),
				(4, PeopleCountRejectionCodes.TooOld),
				(5, PeopleCountRejectionCodes.InFuture),
				(6, PeopleCountRejectionCodes.NoCount),
				(7, PeopleCountRejectionCodes.OutOfRange),
				(8, PeopleCountRejectionCodes.OutOfRange),
				(9, PeopleCountRejectionCodes.BadInterval),
				(10, PeopleCountRejectionCodes.BadInterval),
				(11, PeopleCountRejectionCodes.MisalignedInterval),
				(12, PeopleCountRejectionCodes.UnknownArea));
			result.Rejected.Should().OnlyContain(r => !string.IsNullOrEmpty(r.Message));
			h.Readings.Should().ContainSingle().Which.Value.Occupancy.Should().Be(400);
		}

		[Test]
		public async Task Counts_of_another_department_never_match_by_code()
		{
			var h = new Harness();
			h.Areas.Add(new PeopleCountArea { PeopleCountAreaId = 50, DepartmentId = 8, Code = "hall-a", Name = "Other", IsActive = true, WarningPercent = 85 });

			var result = await h.Occupancy("hall-a", 10);

			result.Accepted.Should().Be(0);
			result.Rejected.Single().Code.Should().Be(PeopleCountRejectionCodes.UnknownArea);
			h.Readings.Should().BeEmpty();
		}

		[Test]
		public async Task More_than_the_request_limit_throws_before_anything_is_stored()
		{
			var h = new Harness();
			h.Add("hall-a");
			var counts = Enumerable.Range(0, PeopleCountFormat.MaxReadingsPerRequest + 1).Select(i => new PeopleCountInput { Area = "hall-a", Time = h.Now, Occupancy = i }).ToList();

			Func<Task> act = () => h.Service.SubmitAsync(DepartmentId, counts, PeopleCountSources.Api, null);

			await act.Should().ThrowAsync<ArgumentException>();
			h.Readings.Should().BeEmpty();
		}

		[Test]
		public async Task Times_are_cut_to_the_minute_offsets_become_UTC_and_a_resend_replaces_the_count()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach);
			var local = new DateTimeOffset(2026, 7, 4, 8, 6, 42, TimeSpan.FromHours(-7));

			await h.Send(new PeopleCountInput { Area = "north", Time = local.UtcDateTime, Occupancy = 120 });
			await h.Send(new PeopleCountInput { Area = "north", Time = local.UtcDateTime.AddSeconds(5), Occupancy = 125 });

			var reading = h.Readings.Should().ContainSingle().Which;
			reading.Key.Minute.Should().Be(new DateTime(2026, 7, 4, 15, 6, 0, DateTimeKind.Utc));
			reading.Value.Occupancy.Should().Be(125);
			reading.Value.Source.Should().Be((int)PeopleCountSources.Api);
			reading.Value.EnteredByUserId.Should().BeNull();
			h.Stored(area.PeopleCountAreaId).LastOccupancy.Should().Be(125);
		}

		[Test]
		public async Task Two_counts_for_one_minute_merge_part_by_part_in_a_request_and_across_requests()
		{
			var h = new Harness();
			h.Add("gate-1", ConventionHall);
			var minute = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc);

			var result = await h.Send(
				new PeopleCountInput { Area = "gate-1", Time = minute, Occupancy = 300 },
				new PeopleCountInput { Area = "gate-1", Time = minute, Entries = 40, Exits = 12, Minutes = 5 });
			await h.Send(new PeopleCountInput { Area = "gate-1", Time = minute, Occupancy = 310 });

			result.Accepted.Should().Be(2);
			var stored = h.Readings.Should().ContainSingle().Which.Value;
			stored.Occupancy.Should().Be(310, "an occupancy count replaces only the occupancy");
			stored.Entries.Should().Be(40, "the entries and exits sent earlier stay");
			stored.Exits.Should().Be(12);
			stored.IntervalMinutes.Should().Be(5);
		}

		[Test]
		public async Task Each_hour_a_count_touches_is_recomputed_from_its_readings()
		{
			var h = new Harness();
			var area = h.Add("gate-1", ConventionHall);
			var hour = new DateTime(2026, 7, 4, 14, 0, 0, DateTimeKind.Utc);

			await h.Send(
				new PeopleCountInput { Area = "gate-1", Time = hour, Occupancy = 100, Entries = 30, Exits = 5, Minutes = 15 },
				new PeopleCountInput { Area = "gate-1", Time = hour.AddMinutes(15), Occupancy = 140, Entries = 50, Minutes = 15 },
				new PeopleCountInput { Area = "gate-1", Time = hour.AddMinutes(30), Occupancy = 121 },
				new PeopleCountInput { Area = "gate-1", Time = hour.AddHours(1), Occupancy = 90 });

			var row = h.Hours[(area.PeopleCountAreaId, hour)];
			row.DepartmentId.Should().Be(DepartmentId);
			row.Samples.Should().Be(3);
			row.OccupancyPeak.Should().Be(140);
			row.OccupancyAverage.Should().Be(120.33m);
			row.Entries.Should().Be(80);
			row.Exits.Should().Be(5, "an interval without exits adds nothing, not zero to a null");
			row.UpdatedOn.Should().Be(h.Now);
			h.Hours[(area.PeopleCountAreaId, hour.AddHours(1))].Entries.Should().BeNull("no entries were counted in that hour");

			// A late count for the same hour recomputes it from every reading, not from the last request only.
			await h.Send(new PeopleCountInput { Area = "gate-1", Time = hour.AddMinutes(45), Occupancy = 200 });
			h.Hours[(area.PeopleCountAreaId, hour)].Samples.Should().Be(4);
			h.Hours[(area.PeopleCountAreaId, hour)].OccupancyPeak.Should().Be(200);
			h.Hours[(area.PeopleCountAreaId, hour)].Entries.Should().Be(80);
		}

		[Test]
		public async Task The_newest_count_moves_forward_and_a_late_count_never_moves_it_back()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach);

			await h.Occupancy("north", 200, h.Now.AddMinutes(-2));
			await h.Send(new PeopleCountInput { Area = "north", Time = h.Now.AddMinutes(-1), Entries = 3, Minutes = 1 });
			await h.Occupancy("north", 150, h.Now.AddMinutes(-20));

			var stored = h.Stored(area.PeopleCountAreaId);
			stored.LastOccupancy.Should().Be(200);
			stored.LastOccupancyOn.Should().Be(PeopleCountMath.ToMinute(h.Now.AddMinutes(-2)));
			stored.LastReadingOn.Should().Be(PeopleCountMath.ToMinute(h.Now.AddMinutes(-1)), "an entries count moves the newest reading but not the occupancy");
		}

		[Test]
		public async Task Old_readings_are_pruned_at_most_once_a_day_and_hours_stay()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach);
			var old = new PeopleCountReading { PeopleCountAreaId = area.PeopleCountAreaId, DepartmentId = DepartmentId, ObservedOn = h.Now.AddDays(-40), Occupancy = 5 };
			h.Readings[(area.PeopleCountAreaId, old.ObservedOn)] = old;
			h.Hours[(area.PeopleCountAreaId, PeopleCountMath.ToHour(old.ObservedOn))] = new PeopleCountHour
			{
				PeopleCountAreaId = area.PeopleCountAreaId, DepartmentId = DepartmentId, HourStart = PeopleCountMath.ToHour(old.ObservedOn), Samples = 1, OccupancyPeak = 5
			};

			await h.Occupancy("north", 10);
			await h.Occupancy("north", 11);
			h.Now = h.Now.AddHours(25);
			await h.Occupancy("north", 12);

			h.Prunes.Should().HaveCount(2);
			h.Prunes[0].Should().Be(new DateTime(2026, 7, 4, 15, 7, 30, DateTimeKind.Utc).AddDays(-PeopleCountFormat.ReadingRetentionDays));
			h.Readings.Keys.Should().NotContain((area.PeopleCountAreaId, old.ObservedOn));
			h.Hours.Keys.Should().Contain((area.PeopleCountAreaId, PeopleCountMath.ToHour(old.ObservedOn)), "hourly rows stay for the report");
		}

		[Test]
		public async Task A_failed_prune_is_tried_again_minutes_later_not_the_next_day()
		{
			var h = new Harness();
			h.Add("north", NorthBeach);
			h.PruneFails = true;

			(await h.Occupancy("north", 10)).Accepted.Should().Be(1, "a failed prune does not fail the request");
			h.PruneFails = false;
			h.Now = h.Now.AddMinutes(5);
			await h.Occupancy("north", 11);
			h.Prunes.Should().HaveCount(1, "the retry waits a few minutes");

			h.Now = h.Now.AddMinutes(6);
			await h.Occupancy("north", 12);
			h.Prunes.Should().HaveCount(2);

			h.Now = h.Now.AddHours(2);
			await h.Occupancy("north", 13);
			h.Prunes.Should().HaveCount(2, "after a prune that worked the next is a day later");
		}

		#endregion Checking and storing counts

		#region Capacity levels and workflow events

		[Test]
		public async Task Crossing_into_nearly_full_and_full_raises_one_event_each_and_falling_back_raises_back_to_normal()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 1000, warning: 80);

			await h.Occupancy("north", 700);
			await h.Occupancy("north", 800);
			await h.Occupancy("north", 820);
			await h.Occupancy("north", 1000);
			await h.Occupancy("north", 1010);
			await h.Occupancy("north", 960, h.Now.AddMinutes(1));
			await h.Occupancy("north", 900, h.Now.AddMinutes(2));
			await h.Occupancy("north", 760, h.Now.AddMinutes(3));
			await h.Occupancy("north", 740, h.Now.AddMinutes(4));

			h.Events.Select(e => e.Change).Should().Equal(PeopleCountWorkflowChanges.NearlyFull, PeopleCountWorkflowChanges.Full, PeopleCountWorkflowChanges.BackToNormal);
			h.Stored(area.PeopleCountAreaId).AlertLevel.Should().Be((int)PeopleCountLevels.Normal);

			var full = h.Events[1];
			full.DepartmentId.Should().Be(DepartmentId);
			full.Trigger.Should().Be(WorkflowTriggerEventType.PeopleCountFull);
			full.AreaId.Should().Be(area.PeopleCountAreaId);
			full.AreaCode.Should().Be("north");
			full.StationGroupId.Should().Be(NorthBeach);
			full.StationName.Should().Be("North Beach");
			full.Occupancy.Should().Be(1000);
			full.Capacity.Should().Be(1000);
			full.WarningPercent.Should().Be(80);
			full.PercentOfCapacity.Should().Be(100m);
			full.OccurredOn.Should().Be(h.Now);
			h.Events[0].Trigger.Should().Be(WorkflowTriggerEventType.PeopleCountNearlyFull);
			h.Events[2].Trigger.Should().Be(WorkflowTriggerEventType.PeopleCountBackToNormal);
		}

		[Test]
		public void Levels_rise_at_once_and_fall_only_past_the_hysteresis_margin()
		{
			PeopleCountMath.NearlyFullAt(1000, 85).Should().Be(850);
			PeopleCountMath.NearlyFullAt(7, 85).Should().Be(6, "nearly full rounds up");
			PeopleCountMath.Level(849, 1000, 85).Should().Be(PeopleCountLevels.Normal);
			PeopleCountMath.Level(850, 1000, 85).Should().Be(PeopleCountLevels.NearlyFull);
			PeopleCountMath.Level(1000, 1000, 85).Should().Be(PeopleCountLevels.Full);
			PeopleCountMath.Level(5000, null, 85).Should().Be(PeopleCountLevels.Normal, "no capacity, no levels");

			PeopleCountMath.NextLevel(PeopleCountLevels.Normal, 1000, 1000, 85).Should().Be(PeopleCountLevels.Full);
			PeopleCountMath.NextLevel(PeopleCountLevels.Full, 950, 1000, 85).Should().Be(PeopleCountLevels.Full, "within 5 points of capacity");
			PeopleCountMath.NextLevel(PeopleCountLevels.Full, 949, 1000, 85).Should().Be(PeopleCountLevels.NearlyFull);
			PeopleCountMath.NextLevel(PeopleCountLevels.Full, 799, 1000, 85).Should().Be(PeopleCountLevels.Normal);
			PeopleCountMath.NextLevel(PeopleCountLevels.NearlyFull, 800, 1000, 85).Should().Be(PeopleCountLevels.NearlyFull);
			PeopleCountMath.NextLevel(PeopleCountLevels.NearlyFull, 799, 1000, 85).Should().Be(PeopleCountLevels.Normal);
		}

		[Test]
		public async Task Dropping_from_full_to_nearly_full_raises_nothing_and_rising_again_raises_full_again()
		{
			var h = new Harness();
			h.Add("hall-a", ConventionHall, capacity: 100, warning: 80);

			await h.Occupancy("hall-a", 100);
			await h.Occupancy("hall-a", 90, h.Now.AddMinutes(1));
			await h.Occupancy("hall-a", 100, h.Now.AddMinutes(2));

			h.Events.Select(e => e.Change).Should().Equal(PeopleCountWorkflowChanges.Full, PeopleCountWorkflowChanges.Full);
			h.Events[0].StationName.Should().Be("Convention Center");
		}

		[Test]
		public async Task Stale_backfilled_or_out_of_order_counts_never_change_the_level()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 100);

			await h.Occupancy("north", 100, h.Now.AddMinutes(-PeopleCountFormat.FreshMinutes - 1));
			h.Events.Should().BeEmpty("a count older than 30 minutes is history, not news");
			h.Stored(area.PeopleCountAreaId).AlertLevel.Should().Be((int)PeopleCountLevels.Normal);

			await h.Occupancy("north", 10, h.Now);
			await h.Occupancy("north", 100, h.Now.AddMinutes(-5));
			h.Events.Should().BeEmpty("a count older than the area's newest never moves the level");

			// In one request only the newest occupancy count decides.
			await h.Send(
				new PeopleCountInput { Area = "north", Time = h.Now.AddMinutes(1), Occupancy = 100 },
				new PeopleCountInput { Area = "north", Time = h.Now.AddMinutes(2), Occupancy = 20 });
			h.Events.Should().BeEmpty();
		}

		[Test]
		public async Task Areas_without_capacity_store_counts_but_never_alert()
		{
			var h = new Harness();
			var area = h.Add("field", null);

			await h.Occupancy("field", 50_000);

			h.Events.Should().BeEmpty();
			h.Stored(area.PeopleCountAreaId).LastOccupancy.Should().Be(50_000);
		}

		[Test]
		public async Task A_level_already_moved_by_another_node_raises_no_second_event()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 100);
			h.AnotherNodeWins = true;

			await h.Occupancy("north", 100);

			h.Events.Should().BeEmpty("TrySetAlertLevel only changes a level still at the expected value, so the other node raised the alert");
			h.Stored(area.PeopleCountAreaId).AlertLevel.Should().Be((int)PeopleCountLevels.Full);
		}

		[Test]
		public async Task An_older_count_never_leaves_its_level_beside_a_newer_count_stored_meanwhile()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 100);
			var newer = PeopleCountMath.ToMinute(h.Now).AddMinutes(1);
			// Request B stores 10 people a minute later (still Normal, nothing to change) between request A's read and A's level write.
			h.BeforeLevelWrite = stored => { stored.LastOccupancy = 10; stored.LastOccupancyOn = newer; stored.LastReadingOn = newer; };

			await h.Occupancy("north", 100);

			h.Events.Should().BeEmpty("the area is no longer at 100: B's count is the newest and B decides the level");
			var after = h.Stored(area.PeopleCountAreaId);
			after.AlertLevel.Should().Be((int)PeopleCountLevels.Normal);
			after.LastOccupancy.Should().Be(10);
		}

		[Test]
		public async Task A_level_write_that_lost_to_a_settings_save_is_tried_again_from_the_stored_level()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 100, warning: 80);
			// A settings save moved the level quietly between this request's read and its write; the count is still the newest.
			h.BeforeLevelWrite = stored => stored.AlertLevel = (int)PeopleCountLevels.NearlyFull;

			await h.Occupancy("north", 100);

			h.Events.Select(e => e.Change).Should().Equal(PeopleCountWorkflowChanges.Full);
			h.Stored(area.PeopleCountAreaId).AlertLevel.Should().Be((int)PeopleCountLevels.Full);
		}

		[Test]
		public async Task A_capacity_set_after_the_request_loaded_its_areas_still_levels_the_newest_count()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach);
			// The settings save adds a capacity after this request read the area list (which had none) and before it stores the count.
			h.AfterAreasRead = () => h.Stored(area.PeopleCountAreaId).Capacity = 100;

			await h.Occupancy("north", 100);

			h.Events.Select(e => e.Change).Should().Equal(PeopleCountWorkflowChanges.Full);
			h.Stored(area.PeopleCountAreaId).AlertLevel.Should().Be((int)PeopleCountLevels.Full);
		}

		/// <summary>
		/// PR #597 review: an area deleted after the request read its areas is not written to (the repository refuses the reading). Its counts
		/// were still reported as accepted and its hour, newest count and level were still worked on. They are now rejected as an unknown area,
		/// in request order, and the other areas' counts are unaffected.
		/// </summary>
		[Test]
		public async Task A_count_for_an_area_deleted_while_the_request_ran_is_rejected_not_accepted()
		{
			var h = new Harness();
			var north = h.Add("north", NorthBeach, capacity: 100);
			h.Add("south", NorthBeach);
			h.AfterAreasRead = () => h.Areas.RemoveAll(a => a.PeopleCountAreaId == north.PeopleCountAreaId);
			var at = h.Now.AddMinutes(-1);

			var result = await h.Send(
				new PeopleCountInput { Area = "north", Time = at, Occupancy = 90 },
				new PeopleCountInput { Area = "nope", Time = at, Occupancy = 5 },
				new PeopleCountInput { Area = "north", Time = at, Entries = 4, Exits = 1, Minutes = 1 },
				new PeopleCountInput { Area = "south", Time = at, Occupancy = 12 });

			result.Accepted.Should().Be(1, "only the south count was stored");
			result.Rejected.Select(r => (r.Index, r.Code)).Should().Equal((0, PeopleCountRejectionCodes.UnknownArea), (1, PeopleCountRejectionCodes.UnknownArea),
				(2, PeopleCountRejectionCodes.UnknownArea));
			h.Readings.Keys.Should().OnlyContain(k => k.Area != north.PeopleCountAreaId);
			h.Hours.Keys.Should().OnlyContain(k => k.Area != north.PeopleCountAreaId);
			h.Events.Should().BeEmpty();
		}

		[Test]
		public async Task A_level_judged_against_a_capacity_changed_meanwhile_is_not_written()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 100, warning: 80);
			// A settings save raises the capacity to 200 between this request's read and its level write, and re-levels 110 people as
			// Normal: the same level the request read, so only the capacity tells the write it is stale.
			h.BeforeLevelWrite = stored => { stored.Capacity = 200; stored.AlertLevel = (int)PeopleCountLevels.Normal; };

			await h.Occupancy("north", 110);

			h.Events.Should().BeEmpty("110 of 200 is below 80 %; the Full judged against 100 must not be stored or raised");
			h.Stored(area.PeopleCountAreaId).AlertLevel.Should().Be((int)PeopleCountLevels.Normal);
		}

		[Test]
		public async Task A_station_name_that_cannot_be_read_leaves_the_name_out_but_keeps_the_event()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 100);
			h.GroupsFail = true;

			await h.Occupancy("north", 100);

			var raised = h.Events.Should().ContainSingle().Which;
			raised.Change.Should().Be(PeopleCountWorkflowChanges.Full);
			raised.StationGroupId.Should().Be(NorthBeach);
			raised.StationName.Should().BeNull();
			h.Stored(area.PeopleCountAreaId).AlertLevel.Should().Be((int)PeopleCountLevels.Full);
		}

		#endregion Capacity levels and workflow events

		#region Areas

		[Test]
		public async Task Saving_an_area_checks_every_field_before_writing()
		{
			var h = new Harness();
			h.Add("hall-a", ConventionHall);

			async Task<string> Save(PeopleCountAreaInput input) => (await h.Service.SaveAreaAsync(DepartmentId, input, "admin")).Error;
			PeopleCountAreaInput Valid() => new PeopleCountAreaInput { Name = "Hall B", Code = "hall-b", Capacity = 500, IsActive = true };

			(await Save(null)).Should().Be("ErrorNotFound");
			(await Save(new PeopleCountAreaInput { Name = " ", Code = "x" })).Should().Be("ErrorNameRequired");
			var longName = Valid(); longName.Name = new string('n', 101);
			(await Save(longName)).Should().Be("ErrorNameTooLong");
			var badCode = Valid(); badCode.Code = "-hall b";
			(await Save(badCode)).Should().Be("ErrorCode");
			var taken = Valid(); taken.Code = "HALL-A";
			(await Save(taken)).Should().Be("ErrorCodeTaken");
			var capacity = Valid(); capacity.Capacity = 0;
			(await Save(capacity)).Should().Be("ErrorCapacity");
			var warning = Valid(); warning.WarningPercent = 49;
			(await Save(warning)).Should().Be("ErrorWarningPercent");
			var group = Valid(); group.DepartmentGroupId = OtherDepartmentGroup;
			(await Save(group)).Should().Be("ErrorGroup", "a group of another department is refused");
			var missing = Valid(); missing.PeopleCountAreaId = 9999;
			(await Save(missing)).Should().Be("ErrorNotFound");
			h.Writes.Should().BeEmpty();

			var saved = await h.Service.SaveAreaAsync(DepartmentId, new PeopleCountAreaInput { Name = " Hall B ", Code = " Hall-B ", Capacity = 500, DepartmentGroupId = ConventionHall, IsActive = true }, "admin");
			saved.Error.Should().BeNull();
			saved.Area.Name.Should().Be("Hall B");
			saved.Area.Code.Should().Be("hall-b");
			saved.Area.WarningPercent.Should().Be(PeopleCountFormat.DefaultWarningPercent);
			saved.Area.CreatedByUserId.Should().Be("admin");
			h.Writes.Should().Equal("insert hall-b");
		}

		[Test]
		public async Task A_department_holds_at_most_the_area_limit()
		{
			var h = new Harness();
			for (var i = 0; i < PeopleCountFormat.MaxAreasPerDepartment; i++) h.Add("a" + i);

			var result = await h.Service.SaveAreaAsync(DepartmentId, new PeopleCountAreaInput { Name = "One more", Code = "more", IsActive = true }, "admin");

			result.Error.Should().Be("ErrorTooManyAreas");
		}

		[Test]
		public async Task Changing_capacity_resets_the_level_quietly_from_the_newest_count()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 1000);
			await h.Occupancy("north", 900);
			h.Events.Should().ContainSingle();
			h.Events.Clear();

			var saved = await h.Service.SaveAreaAsync(DepartmentId, new PeopleCountAreaInput
			{
				PeopleCountAreaId = area.PeopleCountAreaId, Name = "North", Code = "north", DepartmentGroupId = NorthBeach, Capacity = 900, IsActive = true
			}, "admin");

			saved.Area.AlertLevel.Should().Be((int)PeopleCountLevels.Full);
			h.Events.Should().BeEmpty("a moved line is not a crossing");
			h.Stored(area.PeopleCountAreaId).Capacity.Should().Be(900);
		}

		[Test]
		public async Task Deleting_an_area_removes_its_counts_and_refuses_another_departments_area()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach);
			h.Areas.Add(new PeopleCountArea { PeopleCountAreaId = 77, DepartmentId = 8, Code = "theirs", Name = "Theirs", IsActive = true });
			await h.Occupancy("north", 10);

			(await h.Service.DeleteAreaAsync(DepartmentId, 77)).Error.Should().Be("ErrorNotFound");
			var deleted = await h.Service.DeleteAreaAsync(DepartmentId, area.PeopleCountAreaId);

			deleted.Error.Should().BeNull();
			h.Readings.Should().BeEmpty();
			h.Hours.Should().BeEmpty();
			h.Areas.Select(a => a.PeopleCountAreaId).Should().Equal(77);
		}

		[Test]
		public async Task Deleting_an_area_another_admin_deleted_meanwhile_is_not_found()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach);
			h.BeforeDelete = () => h.Areas.RemoveAll(a => a.PeopleCountAreaId == area.PeopleCountAreaId);

			(await h.Service.DeleteAreaAsync(DepartmentId, area.PeopleCountAreaId)).Error.Should().Be("ErrorNotFound");
		}

		[Test]
		public async Task Saving_settings_keeps_a_count_stored_while_the_form_was_open_and_levels_from_it()
		{
			var h = new Harness();
			var area = h.Add("north", NorthBeach, capacity: 1000, warning: 80);
			await h.Occupancy("north", 100);
			var counted = PeopleCountMath.ToMinute(h.Now).AddMinutes(1);
			// A counter stores 950 people between the admin opening the form and saving it.
			h.BeforeSettingsWrite = () =>
			{
				var stored = h.Stored(area.PeopleCountAreaId);
				stored.LastOccupancy = 950;
				stored.LastOccupancyOn = counted;
			};

			var saved = await h.Service.SaveAreaAsync(DepartmentId, new PeopleCountAreaInput
			{
				PeopleCountAreaId = area.PeopleCountAreaId, Name = "North", Code = "north", DepartmentGroupId = NorthBeach, Capacity = 1200, WarningPercent = 75, IsActive = true
			}, "admin");

			saved.Error.Should().BeNull();
			var after = h.Stored(area.PeopleCountAreaId);
			after.LastOccupancy.Should().Be(950, "a settings save never writes the newest count back");
			after.LastOccupancyOn.Should().Be(counted);
			after.Capacity.Should().Be(1200);
			after.WarningPercent.Should().Be(75);
			after.AlertLevel.Should().Be((int)PeopleCountLevels.NearlyFull, "950 of 1200 is past 75 % (900), read from the count stored at the write");
			saved.Area.AlertLevel.Should().Be((int)PeopleCountLevels.NearlyFull);
			h.Events.Should().BeEmpty("a moved line is not a crossing");
		}

		[Test]
		public async Task Members_see_the_menu_once_an_active_area_exists_and_admins_always()
		{
			var h = new Harness();

			(await h.Service.ShowInMenuAsync(DepartmentId, departmentAdmin: true)).Should().BeTrue();
			(await h.Service.ShowInMenuAsync(DepartmentId, departmentAdmin: false)).Should().BeFalse();

			await h.Service.SaveAreaAsync(DepartmentId, new PeopleCountAreaInput { Name = "Hall A", Code = "hall-a", IsActive = true }, "admin");

			(await h.Service.ShowInMenuAsync(DepartmentId, departmentAdmin: false)).Should().BeTrue("saving an area clears the cached answer");
		}

		#endregion Areas

		#region Head counts

		[Test]
		public async Task With_no_permission_row_department_admins_count_everywhere_and_group_admins_their_own_group()
		{
			var h = new Harness();
			var north = h.Add("north", NorthBeach);
			var hall = h.Add("hall-a", ConventionHall);
			var loose = h.Add("field", null);
			h.Add("off", NorthBeach, active: false);

			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "admin")).Should().BeEquivalentTo(new[] { north.PeopleCountAreaId, hall.PeopleCountAreaId, loose.PeopleCountAreaId });
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "captain")).Should().BeEquivalentTo(new[] { north.PeopleCountAreaId });
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "guard")).Should().BeEmpty();
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "stranger")).Should().BeEmpty();
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, null)).Should().BeEmpty();
		}

		[Test]
		public async Task Select_roles_and_everyone_follow_the_permission_and_its_group_lock()
		{
			var h = new Harness();
			var north = h.Add("north", NorthBeach);
			var hall = h.Add("hall-a", ConventionHall);
			h.Roles["guard"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 5, DepartmentId = DepartmentId } };

			h.Permission = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.RecordPeopleCounts, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = "5", LockToGroup = true };
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "guard")).Should().BeEquivalentTo(new[] { north.PeopleCountAreaId });
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "captain")).Should().BeEmpty("the captain holds none of the roles");

			h.Permission.LockToGroup = false;
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "guard")).Should().BeEquivalentTo(new[] { north.PeopleCountAreaId, hall.PeopleCountAreaId });

			h.Permission = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.RecordPeopleCounts, Action = (int)PermissionActions.Everyone, LockToGroup = true };
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "usher")).Should().BeEquivalentTo(new[] { hall.PeopleCountAreaId });

			h.Permission = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.RecordPeopleCounts, Action = (int)PermissionActions.DepartmentAdminsOnly };
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "captain")).Should().BeEmpty();
			(await h.Service.GetRecordableAreaIdsAsync(DepartmentId, "admin")).Should().HaveCount(2);
		}

		[Test]
		public async Task A_head_count_is_stored_as_manual_with_the_member_and_refused_outside_their_areas()
		{
			var h = new Harness();
			var north = h.Add("north", NorthBeach, capacity: 100);
			var hall = h.Add("hall-a", ConventionHall);

			var result = await h.Service.RecordHeadCountAsync(DepartmentId, "captain", north.PeopleCountAreaId, 95);

			result.Accepted.Should().Be(1);
			var reading = h.Readings.Single().Value;
			reading.Source.Should().Be((int)PeopleCountSources.Manual);
			reading.EnteredByUserId.Should().Be("captain");
			h.Events.Should().ContainSingle().Which.Change.Should().Be(PeopleCountWorkflowChanges.NearlyFull);

			Func<Task> outside = () => h.Service.RecordHeadCountAsync(DepartmentId, "captain", hall.PeopleCountAreaId, 5);
			await outside.Should().ThrowAsync<UnauthorizedAccessException>();
			Func<Task> guard = () => h.Service.RecordHeadCountAsync(DepartmentId, "guard", north.PeopleCountAreaId, 5);
			await guard.Should().ThrowAsync<UnauthorizedAccessException>();
			h.Readings.Should().HaveCount(1);
		}

		#endregion Head counts

		#region Live page

		[Test]
		public async Task The_live_page_groups_areas_by_station_with_today_totals_and_marks_stale_counts()
		{
			var h = new Harness();
			h.Department.TimeZone = "Pacific Standard Time";
			h.Add("north", NorthBeach, capacity: 1000, sortOrder: 2);
			h.Add("tower-4", NorthBeach, capacity: 200, sortOrder: 1);
			var field = h.Add("field", null);
			h.Add("off", NorthBeach, active: false);

			// 15:07 UTC is 08:07 in Los Angeles; the department's day began at 07:00 UTC.
			await h.Send(new PeopleCountInput { Area = "north", Time = new DateTime(2026, 7, 4, 6, 0, 0, DateTimeKind.Utc), Entries = 999, Minutes = 60 });
			await h.Send(
				new PeopleCountInput { Area = "north", Time = new DateTime(2026, 7, 4, 7, 0, 0, DateTimeKind.Utc), Entries = 40, Exits = 10, Minutes = 60, Occupancy = 300 },
				new PeopleCountInput { Area = "north", Time = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc), Entries = 25, Minutes = 5, Occupancy = 870 });
			await h.Occupancy("tower-4", 50, h.Now.AddMinutes(-45));

			var live = await h.Service.GetLiveAsync(DepartmentId);

			live.Stations.Select(s => s.Name).Should().Equal("North Beach", null);
			live.Stations[0].Areas.Select(a => a.Area.Code).Should().Equal("tower-4", "north");
			var northLive = live.Stations[0].Areas[1];
			northLive.Occupancy.Should().Be(870);
			northLive.Stale.Should().BeFalse();
			northLive.EntriesToday.Should().Be(65, "the 06:00 UTC hour was yesterday in Los Angeles");
			northLive.ExitsToday.Should().Be(10);
			northLive.PeakToday.Should().Be(870);
			northLive.Level.Should().Be(PeopleCountLevels.NearlyFull);
			northLive.PercentOfCapacity.Should().Be(87m);

			var towerLive = live.Stations[0].Areas[0];
			towerLive.Stale.Should().BeTrue();
			towerLive.Level.Should().BeNull("an out-of-date count shows no level");
			towerLive.EntriesToday.Should().BeNull();

			var fieldLive = live.Stations[1].Areas.Single();
			fieldLive.Area.PeopleCountAreaId.Should().Be(field.PeopleCountAreaId);
			fieldLive.Occupancy.Should().BeNull();
			fieldLive.Stale.Should().BeTrue();
		}

		#endregion Live page

		#region Report

		[Test]
		public async Task The_report_sums_areas_by_department_hour_and_finds_the_busiest_hour()
		{
			var h = new Harness();
			h.Now = new DateTime(2026, 7, 6, 12, 0, 0, DateTimeKind.Utc);
			var north = h.Add("north", NorthBeach, capacity: 100);
			var south = h.Add("south", NorthBeach);
			var hall = h.Add("hall-a", ConventionHall);

			void Hour(PeopleCountArea area, DateTime start, decimal? average, int? peak, int samples, int? entries = null, int? exits = null) =>
				h.Hours[(area.PeopleCountAreaId, start)] = new PeopleCountHour
				{
					PeopleCountAreaId = area.PeopleCountAreaId, DepartmentId = DepartmentId, HourStart = start, OccupancyAverage = average, OccupancyPeak = peak,
					Samples = samples, Entries = entries, Exits = exits
				};

			var saturday = new DateTime(2026, 7, 4, 0, 0, 0, DateTimeKind.Utc);
			Hour(north, saturday.AddHours(14), 80m, 100, 4, entries: 50, exits: 20);
			Hour(south, saturday.AddHours(14), 30.5m, 40, 2);
			Hour(north, saturday.AddHours(15), 90m, 95, 4, entries: 10);
			Hour(north, saturday.AddDays(1).AddHours(14), 60m, 70, 2, entries: 5, exits: 5);
			Hour(hall, saturday.AddHours(14), 999m, 999, 1, entries: 999);
			Hour(north, saturday.AddDays(-5), 1m, 1, 1);

			var report = await h.Service.BuildReportAsync(DepartmentId, new DateTime(2026, 7, 4), new DateTime(2026, 7, 5), NorthBeach, null);

			report.Granularity.Should().Be(PeopleCountGranularity.Day);
			report.StationName.Should().Be("North Beach");
			report.Totals.DaysWithCounts.Should().Be(2);
			report.Totals.Entries.Should().Be(65);
			report.Totals.Exits.Should().Be(25);
			report.Totals.BusiestHourOccupancy.Should().Be(110.5m, "80 + 30.5: occupancy of several areas is the sum of their hourly averages");
			report.Totals.BusiestHourAt.Should().Be(saturday.AddHours(14));

			var northRow = report.Areas.Single(a => a.Area.Code == "north");
			northRow.Peak.Should().Be(100);
			northRow.PeakAt.Should().Be(saturday.AddHours(14));
			northRow.HoursAtCapacity.Should().Be(1);
			northRow.DaysWithCounts.Should().Be(2);
			northRow.AverageOccupancy.Should().Be(Math.Round((80m * 4 + 90m * 4 + 60m * 2) / 10, 1));
			report.Areas.Single(a => a.Area.Code == "south").Entries.Should().BeNull();
			report.Areas.Should().NotContain(a => a.Area.Code == "hall-a");

			report.Days.Select(d => d.Totals.Entries).Should().Equal(60, 5);
			report.ByHour.Should().HaveCount(24);
			report.ByHour[14].Days.Should().Be(2);
			report.ByHour[14].AverageOccupancy.Should().Be(Math.Round((110.5m + 60m) / 2, 1));
			report.ByHour[14].AverageEntriesPerDay.Should().Be(27.5m);
			report.Heat.Select(c => (c.Weekday, c.Hour)).Should().Equal((5, 14), (5, 15), (6, 14));
		}

		[Test]
		public async Task Report_hours_are_department_local()
		{
			var h = new Harness();
			h.Department.TimeZone = "Pacific Standard Time";
			h.Now = new DateTime(2026, 7, 6, 12, 0, 0, DateTimeKind.Utc);
			var north = h.Add("north", NorthBeach);
			// 2026-07-05 02:00 UTC is 19:00 on 07-04 in Los Angeles.
			h.Hours[(north.PeopleCountAreaId, new DateTime(2026, 7, 5, 2, 0, 0, DateTimeKind.Utc))] = new PeopleCountHour
			{
				PeopleCountAreaId = north.PeopleCountAreaId, DepartmentId = DepartmentId, HourStart = new DateTime(2026, 7, 5, 2, 0, 0, DateTimeKind.Utc),
				OccupancyAverage = 42m, OccupancyPeak = 50, Samples = 3
			};

			var report = await h.Service.BuildReportAsync(DepartmentId, new DateTime(2026, 7, 4), new DateTime(2026, 7, 4), null, north.PeopleCountAreaId);

			report.AreaName.Should().Be("NORTH");
			report.Totals.BusiestHourAt.Should().Be(new DateTime(2026, 7, 4, 19, 0, 0));
			report.ByHour[19].AverageOccupancy.Should().Be(42m);
		}

		[Test]
		public async Task The_repeated_hour_of_a_fall_back_day_is_two_hours_not_one_of_double_occupancy()
		{
			var h = new Harness();
			h.Department.TimeZone = "Pacific Standard Time";
			h.Now = new DateTime(2026, 11, 2, 20, 0, 0, DateTimeKind.Utc);
			var north = h.Add("north", NorthBeach);
			// Clocks go back at 02:00 PDT on 2026-11-01: 08:00 UTC is 01:00 PDT and 09:00 UTC is 01:00 PST.
			foreach (var start in new[] { new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc) })
				h.Hours[(north.PeopleCountAreaId, start)] = new PeopleCountHour
				{
					PeopleCountAreaId = north.PeopleCountAreaId, DepartmentId = DepartmentId, HourStart = start, OccupancyAverage = 80m, OccupancyPeak = 90, Samples = 4,
					Entries = 10
				};

			var report = await h.Service.BuildReportAsync(DepartmentId, new DateTime(2026, 11, 1), new DateTime(2026, 11, 1), null, null);

			report.Totals.BusiestHourOccupancy.Should().Be(80m, "one area's occupancy in either 01:00 hour was 80, never 160");
			report.Totals.BusiestHourAt.Should().Be(new DateTime(2026, 11, 1, 1, 0, 0));
			report.Totals.Entries.Should().Be(20, "entries of both hours are counted");
			report.Totals.DaysWithCounts.Should().Be(1);
			report.ByHour[1].Days.Should().Be(1);
			report.ByHour[1].AverageOccupancy.Should().Be(80m);
			report.ByHour[1].AverageEntriesPerDay.Should().Be(20m);
			report.Heat.Should().ContainSingle().Which.Should().BeEquivalentTo(new PeopleCountHeatCell { Weekday = 6, Hour = 1, Days = 1, AverageOccupancy = 80m });
			report.Areas.Single().HoursWithCounts.Should().Be(2);
		}

		[Test]
		public async Task Report_periods_must_end_by_today_and_stay_within_the_limit()
		{
			var h = new Harness();
			var today = h.Now.Date;

			Func<Task> future = () => h.Service.BuildReportAsync(DepartmentId, today, today.AddDays(1), null, null);
			Func<Task> reversed = () => h.Service.BuildReportAsync(DepartmentId, today, today.AddDays(-1), null, null);
			Func<Task> tooLong = () => h.Service.BuildReportAsync(DepartmentId, today.AddDays(-PeopleCountReport.MaxPeriodDays), today, null, null);

			await future.Should().ThrowAsync<ArgumentOutOfRangeException>();
			await reversed.Should().ThrowAsync<ArgumentOutOfRangeException>();
			await tooLong.Should().ThrowAsync<ArgumentOutOfRangeException>();
			var longest = await h.Service.BuildReportAsync(DepartmentId, today.AddDays(-PeopleCountReport.MaxPeriodDays + 1), today, null, null);
			longest.Granularity.Should().Be(PeopleCountGranularity.Month);
			longest.ByHour.Should().HaveCount(24);
			(await h.Service.DefaultPeriodAsync(DepartmentId)).Should().Be((today.AddDays(-29), today));
		}

		[Test]
		public void Trend_buckets_are_days_ISO_weeks_or_months_clipped_to_the_period()
		{
			PeopleCountMath.GranularityFor(new DateTime(2026, 1, 1), new DateTime(2026, 3, 3)).Should().Be(PeopleCountGranularity.Day);
			PeopleCountMath.GranularityFor(new DateTime(2026, 1, 1), new DateTime(2026, 3, 4)).Should().Be(PeopleCountGranularity.Week);
			PeopleCountMath.GranularityFor(new DateTime(2026, 1, 1), new DateTime(2026, 7, 30)).Should().Be(PeopleCountGranularity.Month);

			var weeks = PeopleCountMath.Buckets(new DateTime(2026, 7, 1), new DateTime(2026, 7, 14), PeopleCountGranularity.Week);
			weeks.Select(b => (b.Start.Day, b.End.Day)).Should().Equal((1, 5), (6, 12), (13, 14));
			var months = PeopleCountMath.Buckets(new DateTime(2026, 1, 15), new DateTime(2026, 3, 2), PeopleCountGranularity.Month);
			months.Select(b => (b.Start, b.End)).Should().Equal(
				(new DateTime(2026, 1, 15), new DateTime(2026, 1, 31)), (new DateTime(2026, 2, 1), new DateTime(2026, 2, 28)), (new DateTime(2026, 3, 1), new DateTime(2026, 3, 2)));
		}

		[Test]
		public async Task The_CSV_quotes_and_defuses_cells_and_carries_every_section()
		{
			var h = new Harness();
			h.Now = new DateTime(2026, 7, 6, 12, 0, 0, DateTimeKind.Utc);
			var area = h.Add("north", NorthBeach, capacity: 100);
			area.Name = "=HYPERLINK(\"x\"), north";
			h.Hours[(area.PeopleCountAreaId, new DateTime(2026, 7, 4, 14, 0, 0, DateTimeKind.Utc))] = new PeopleCountHour
			{
				PeopleCountAreaId = area.PeopleCountAreaId, DepartmentId = DepartmentId, HourStart = new DateTime(2026, 7, 4, 14, 0, 0, DateTimeKind.Utc),
				OccupancyAverage = 80.25m, OccupancyPeak = 100, Samples = 4, Entries = 12
			};
			var report = await h.Service.BuildReportAsync(DepartmentId, new DateTime(2026, 7, 4), new DateTime(2026, 7, 5), null, null);

			var csv = h.Service.ToCsv(report, CultureInfo.GetCultureInfo("en-US"));

			csv[0].Should().Be('﻿');
			csv.Should().Contain("\"'=HYPERLINK(\"\"x\"\"), north\",north,North Beach,100,1,100,2026-07-04 14:00,80.2,12,,1");
			csv.Should().Contain("2026-07-04,12,,14:00,80.25");
			csv.Should().Contain("14:00,1,80.2,12,12");
			csv.Should().Contain("Saturday");
		}

		#endregion Report
	}
}
