using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.PublicConditions
{
	/// <summary>
	/// Lifeguard use case G1: the public conditions service. Who may set up the board, update a location and publish notices; what the
	/// anonymous page carries (an allowlist: no member names, unit names or statuses); staffing from unit statuses; weather alert filtering;
	/// links, the flag as kill switch and the condition log.
	/// </summary>
	[TestFixture, NonParallelizable]
	public class PublicConditionsServiceTests
	{
		private const int DepartmentId = 7;
		private const int NorthBeach = 11;
		private const int SouthBeach = 12;
		private const int Pool = 13;
		private const int GuardedStateId = 501;
		private const int UnguardedStateId = 502;

		private sealed class Harness
		{
			public readonly List<PublicConditionBoard> Boards = new List<PublicConditionBoard>();
			public readonly List<PublicConditionLocation> Locations = new List<PublicConditionLocation>();
			public readonly List<PublicConditionNotice> Notices = new List<PublicConditionNotice>();
			public readonly List<PublicConditionChange> Changes = new List<PublicConditionChange>();
			public readonly List<AuditLog> Audits = new List<AuditLog>();
			public readonly List<Unit> Units = new List<Unit>();
			public readonly List<UnitState> States = new List<UnitState>();
			public readonly List<WeatherAlert> Weather = new List<WeatherAlert>();
			public readonly Dictionary<string, DepartmentMember> Members = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
			public readonly Dictionary<string, DepartmentGroup> UserGroups = new Dictionary<string, DepartmentGroup>(StringComparer.OrdinalIgnoreCase);
			public readonly Dictionary<string, List<PersonnelRole>> Roles = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase);
			public readonly List<DepartmentGroup> Stations;
			public Permission Permission;
			public bool FlagOn = true;
			public DepartmentOperatingProfile Profile;
			public DateTime Now = new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc);
			public readonly Department Department = new Department { DepartmentId = DepartmentId, Name = "Bay Lifeguards", ManagingUserId = "admin", TimeZone = "UTC" };
			public PublicConditionsService Service;
			public readonly Mock<IMarineConditionsService> Marine = new Mock<IMarineConditionsService>();
			public readonly Mock<IPublicConditionLocationsRepository> LocationsRepository = new Mock<IPublicConditionLocationsRepository>();

			/// <summary>Location reads return copies, as the database does, so a write made after a read is not seen through the read's object.</summary>
			public bool CopyOnRead;

			/// <summary>Runs once, after the next location read: another member's write landing between that read and the service's write.</summary>
			public Action AfterLocationsRead;

			/// <summary>Board-by-token reads (one per page build); a gate holds them open, a failure makes the next one throw.</summary>
			public int TokenReads;
			public TaskCompletionSource<bool> TokenGate;
			public bool FailNextTokenRead;

			private PublicConditionLocation Read(PublicConditionLocation l) => l == null || !CopyOnRead ? l : new PublicConditionLocation
			{
				PublicConditionLocationId = l.PublicConditionLocationId, DepartmentId = l.DepartmentId, DepartmentGroupId = l.DepartmentGroupId, PublicName = l.PublicName,
				SortOrder = l.SortOrder, IsVisible = l.IsVisible, Level = l.Level, Hazards = l.Hazards, Note = l.Note, ConditionUpdatedOn = l.ConditionUpdatedOn,
				ConditionUpdatedByUserId = l.ConditionUpdatedByUserId
			};

			private T Then<T>(T result)
			{
				var after = AfterLocationsRead;
				AfterLocationsRead = null;
				after?.Invoke();
				return result;
			}

			private PublicConditionLocation Stored(int departmentId, int id) => Locations.FirstOrDefault(l => l.DepartmentId == departmentId && l.PublicConditionLocationId == id);

			public Harness()
			{
				Stations = new List<DepartmentGroup>
				{
					new DepartmentGroup { DepartmentGroupId = NorthBeach, DepartmentId = DepartmentId, Name = "North Beach", Type = 2, Members = new List<DepartmentGroupMember>() },
					new DepartmentGroup { DepartmentGroupId = SouthBeach, DepartmentId = DepartmentId, Name = "South Beach", Type = 2, Members = new List<DepartmentGroupMember>() },
					new DepartmentGroup { DepartmentGroupId = Pool, DepartmentId = DepartmentId, Name = "City Pool", Type = 2, Members = new List<DepartmentGroupMember>() }
				};
				AddMember("admin", null);
				AddMember("captain", NorthBeach, groupAdmin: true);
				AddMember("guard", NorthBeach);
				AddMember("southguard", SouthBeach);

				var boards = new Mock<IPublicConditionBoardsRepository>();
				boards.Setup(r => r.GetByDepartmentIdAsync(It.IsAny<int>())).ReturnsAsync((int d) => Boards.FirstOrDefault(b => b.DepartmentId == d));
				boards.Setup(r => r.GetByTokenAsync(It.IsAny<string>())).Returns(async (string t) =>
				{
					Interlocked.Increment(ref TokenReads);
					if (TokenGate != null)
						await TokenGate.Task;
					if (FailNextTokenRead)
					{
						FailNextTokenRead = false;
						throw new InvalidOperationException("database unavailable");
					}
					return ProtocolPublicPages.IsTokenShape(t) ? Boards.FirstOrDefault(b => b.Token == t) : null;
				});
				boards.Setup(r => r.InsertAsync(It.IsAny<PublicConditionBoard>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((PublicConditionBoard b, CancellationToken _, bool __) => { b.PublicConditionBoardId = Boards.Count + 1; Boards.Add(b); return b; });
				boards.Setup(r => r.UpdateAsync(It.IsAny<PublicConditionBoard>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((PublicConditionBoard b, CancellationToken _, bool __) => b);

				var locations = LocationsRepository;
				locations.Setup(r => r.GetForDepartmentAsync(It.IsAny<int>()))
					.ReturnsAsync((int d) => Then(Locations.Where(l => l.DepartmentId == d).OrderBy(l => l.SortOrder).Select(Read).ToList()));
				locations.Setup(r => r.GetByIdForDepartmentAsync(It.IsAny<int>(), It.IsAny<int>()))
					.ReturnsAsync((int d, int id) => Then(Read(Stored(d, id))));
				locations.Setup(r => r.InsertAsync(It.IsAny<PublicConditionLocation>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((PublicConditionLocation l, CancellationToken _, bool __) => { l.PublicConditionLocationId = Locations.Count + 100; Locations.Add(l); return l; });
				locations.Setup(r => r.UpdateAsync(It.IsAny<PublicConditionLocation>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((PublicConditionLocation l, CancellationToken _, bool __) => l);
				// The column-scoped writes touch only their own columns of the stored row, as their UPDATE statements do.
				locations.Setup(r => r.UpdatePlacementAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int d, int id, string name, int order, bool visible, CancellationToken _) =>
					{
						var row = Stored(d, id);
						if (row == null) return false;
						row.PublicName = name; row.SortOrder = order; row.IsVisible = visible;
						return true;
					});
				locations.Setup(r => r.UpdateConditionAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(),
						It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int d, int id, string level, string hazards, string note, DateTime on, string userId, CancellationToken _) =>
					{
						var row = Stored(d, id);
						if (row == null) return false;
						row.Level = level; row.Hazards = hazards; row.Note = note; row.ConditionUpdatedOn = on; row.ConditionUpdatedByUserId = userId;
						return true;
					});
				locations.Setup(r => r.ClearLevelAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int d, int id, string level, CancellationToken _) =>
					{
						var row = Stored(d, id);
						if (row == null || row.Level != level) return false;
						row.Level = null;
						return true;
					});

				var notices = new Mock<IPublicConditionNoticesRepository>();
				notices.Setup(r => r.GetCurrentForDepartmentAsync(It.IsAny<int>(), It.IsAny<DateTime>()))
					.ReturnsAsync((int d, DateTime now) => Notices.Where(n => n.DepartmentId == d && !n.RemovedOn.HasValue && (!n.ExpiresOn.HasValue || n.ExpiresOn > now)).ToList());
				notices.Setup(r => r.GetByIdForDepartmentAsync(It.IsAny<int>(), It.IsAny<int>()))
					.ReturnsAsync((int d, int id) => Notices.FirstOrDefault(n => n.DepartmentId == d && n.PublicConditionNoticeId == id));
				notices.Setup(r => r.InsertAsync(It.IsAny<PublicConditionNotice>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((PublicConditionNotice n, CancellationToken _, bool __) => { n.PublicConditionNoticeId = Notices.Count + 1; Notices.Add(n); return n; });
				notices.Setup(r => r.TryRemoveAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int d, int id, string u, DateTime on, CancellationToken _) =>
					{
						var n = Notices.FirstOrDefault(x => x.DepartmentId == d && x.PublicConditionNoticeId == id && !x.RemovedOn.HasValue);
						if (n == null) return false;
						n.RemovedOn = on; n.RemovedByUserId = u; return true;
					});

				var changes = new Mock<IPublicConditionChangesRepository>();
				changes.Setup(r => r.InsertAsync(It.IsAny<PublicConditionChange>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((PublicConditionChange c, CancellationToken _, bool __) => { c.PublicConditionChangeId = Changes.Count + 1; Changes.Add(c); return c; });
				changes.Setup(r => r.GetForLocationAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
					.ReturnsAsync((int d, int l, int take) => Changes.Where(c => c.DepartmentId == d && c.PublicConditionLocationId == l).OrderByDescending(c => c.ChangedOn).Take(take).ToList());

				var flags = new Mock<IFeatureToggleService>();
				flags.Setup(f => f.EvaluateAsync(FeatureFlagKeys.PublicConditions, It.IsAny<int>(), It.IsAny<IDictionary<string, string>>()))
					.ReturnsAsync(() => new FeatureFlagEvaluation { Key = FeatureFlagKeys.PublicConditions, IsEnabled = FlagOn });

				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetDepartmentByIdAsync(DepartmentId, It.IsAny<bool>())).ReturnsAsync(Department);
				departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), DepartmentId, It.IsAny<bool>()))
					.ReturnsAsync((string u, int d, bool _) => Members.TryGetValue(u, out var m) ? m : null);
				departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(DepartmentId)).ReturnsAsync(() =>
					Members.Keys.Select(u => new PersonName { UserId = u, FirstName = "Person", LastName = u }).ToList());

				var groups = new Mock<IDepartmentGroupsService>();
				groups.Setup(g => g.GetAllStationGroupsForDepartmentAsync(DepartmentId)).ReturnsAsync(() => Stations.ToList());
				groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), DepartmentId)).ReturnsAsync((string u, int d) => UserGroups.TryGetValue(u, out var g) ? g : null);

				var roles = new Mock<IPersonnelRolesService>();
				roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), DepartmentId)).ReturnsAsync((string u, int d) => Roles.TryGetValue(u, out var list) ? list : new List<PersonnelRole>());

				var permissions = new Mock<IPermissionsService>();
				permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(DepartmentId, PermissionTypes.UpdatePublicConditions)).ReturnsAsync(() => Permission);

				var settings = new Mock<IDepartmentSettingsService>();
				settings.Setup(s => s.GetOperatingProfileAsync(DepartmentId)).ReturnsAsync(() => Profile);

				var units = new Mock<IUnitsService>();
				units.Setup(u => u.GetUnitsForDepartmentAsync(DepartmentId)).ReturnsAsync(() => Units.ToList());
				units.Setup(u => u.GetAllLatestStatusForUnitsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(() => States.ToList());

				var customStates = new Mock<ICustomStateService>();
				customStates.Setup(c => c.GetCustomUnitStateAsync(It.IsAny<UnitState>())).ReturnsAsync((UnitState s) => s.State switch
				{
					GuardedStateId => new CustomStateDetail { CustomStateDetailId = GuardedStateId, ButtonText = "Guarded", BaseType = (int)ActionBaseTypes.Available },
					UnguardedStateId => new CustomStateDetail { CustomStateDetailId = UnguardedStateId, ButtonText = "Unguarded", BaseType = (int)ActionBaseTypes.Unavailable },
					_ => null
				});

				var weather = new Mock<IWeatherAlertService>();
				weather.Setup(w => w.GetActiveAlertsByDepartmentIdAsync(DepartmentId)).ReturnsAsync(() => Weather.ToList());

				var audit = new Mock<IAuditLogsRepository>();
				audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((AuditLog a, CancellationToken _, bool __) => { Audits.Add(a); return a; });

				var clock = new Mock<TimeProvider>();
				clock.Setup(c => c.GetUtcNow()).Returns(() => new DateTimeOffset(Now));

				Service = new PublicConditionsService(boards.Object, locations.Object, notices.Object, changes.Object, flags.Object, departments.Object, groups.Object,
					roles.Object, permissions.Object, settings.Object, units.Object, customStates.Object, weather.Object, audit.Object, clock.Object, Marine.Object);
			}

			public void AddMember(string userId, int? groupId, bool groupAdmin = false)
			{
				Members[userId] = new DepartmentMember { DepartmentId = DepartmentId, UserId = userId, IsAdmin = userId == "admin" };
				if (groupId.HasValue)
				{
					var group = Stations.First(s => s.DepartmentGroupId == groupId.Value);
					group.Members.Add(new DepartmentGroupMember { DepartmentGroupId = groupId.Value, DepartmentId = DepartmentId, UserId = userId, IsAdmin = groupAdmin });
					UserGroups[userId] = group;
				}
			}

			/// <summary>A board set up by the admin with the three stations on it (City Pool hidden).</summary>
			public async Task<PublicConditionBoard> SetUpAsync(PublicStaffingWordings staffing = PublicStaffingWordings.Lifeguard, PublicWeatherAlertModes weather = PublicWeatherAlertModes.Off,
				string events = null, string unitTypes = null, bool marine = false)
			{
				var board = await Service.SaveBoardAsync(DepartmentId, "admin", new PublicConditionBoardInput
				{
					IsEnabled = true, Title = "Beach conditions", Intro = "Lifeguards on duty 9 to 5.", LevelSet = PublicConditionCatalog.BeachFlags,
					StaffingWording = (int)staffing, StaffingMaxAgeHours = 12, WeatherAlertMode = (int)weather, WeatherAlertEvents = events, StaffingUnitTypes = unitTypes,
					ShowMarineConditions = marine
				});
				await Service.SaveLocationsAsync(DepartmentId, "admin", new[]
				{
					new PublicConditionLocationInput { DepartmentGroupId = NorthBeach, Included = true, SortOrder = 1 },
					new PublicConditionLocationInput { DepartmentGroupId = SouthBeach, Included = true, PublicName = "South Beach (Pier)", SortOrder = 2 },
					new PublicConditionLocationInput { DepartmentGroupId = Pool, Included = true, IsVisible = false, SortOrder = 3 }
				});
				return board;
			}

			public PublicConditionLocation LocationOf(int groupId) => Locations.Single(l => l.DepartmentGroupId == groupId);
		}

		[SetUp]
		public void SetUp() => PublicConditionsService.ClearPageCache();

		[Test]
		public async Task The_public_page_carries_only_the_allowlisted_fields_of_visible_locations()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			await h.Service.UpdateConditionAsync(DepartmentId, "admin", h.LocationOf(NorthBeach).PublicConditionLocationId, "red", new[] { "rip-currents", "bogus", "high-surf" },
				"Strong rip currents\u0007 near the jetty.");
			h.Units.Add(new Unit { UnitId = 1, DepartmentId = DepartmentId, Name = "Tower 4 (Smith)", Type = "Lifeguard Tower", StationGroupId = NorthBeach });
			h.States.Add(new UnitState { UnitId = 1, State = GuardedStateId, Timestamp = h.Now.AddHours(-1), Note = "guard: J. Smith" });

			var page = await h.Service.GetPublicPageAsync(board.Token);

			page.Should().NotBeNull();
			page.Title.Should().Be("Beach conditions");
			page.Locations.Select(l => l.Name).Should().Equal("North Beach", "South Beach (Pier)");
			var north = page.Locations[0];
			north.Level.Should().Be("red");
			north.LevelColor.Should().Be("#c62828");
			north.Hazards.Should().Equal("rip-currents", "high-surf");
			north.Note.Should().Be("Strong rip currents near the jetty.");
			north.Staffed.Should().BeTrue();
			page.Locations[1].Level.Should().BeNull("no condition has been set there yet");

			var json = JsonConvert.SerializeObject(page);
			foreach (var secret in new[] { "admin", "Person", "Tower 4", "Smith", "Guarded", board.Token, "City Pool" })
				json.Should().NotContain(secret, "the public page names no member, unit, status, token or hidden location");
		}

		[Test]
		public async Task Unknown_tokens_boards_that_are_off_and_the_flag_off_give_no_page()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();

			(await h.Service.GetPublicPageAsync("short")).Should().BeNull();
			(await h.Service.GetPublicPageAsync(new string('a', 32))).Should().BeNull();

			board.IsEnabled = false;
			PublicConditionsService.ClearPageCache();
			(await h.Service.GetPublicPageAsync(board.Token)).Should().BeNull();

			board.IsEnabled = true;
			h.FlagOn = false;
			PublicConditionsService.ClearPageCache();
			(await h.Service.GetPublicPageAsync(board.Token)).Should().BeNull();
			(await h.Service.GetEmbedPolicyAsync(board.Token)).Enabled.Should().BeFalse();
			Func<Task> staff = () => h.Service.GetStaffViewAsync(DepartmentId, "admin");
			(await staff.Should().ThrowAsync<PublicConditionsException>()).Which.Status.Should().Be(404);
		}

		[Test]
		public async Task Replacing_the_link_retires_the_old_token_at_once()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			var old = board.Token;
			(await h.Service.GetPublicPageAsync(old)).Should().NotBeNull();

			var replaced = await h.Service.ReplaceLinkAsync(DepartmentId, "admin");

			replaced.Token.Should().NotBe(old);
			ProtocolPublicPages.IsTokenShape(replaced.Token).Should().BeTrue();
			(await h.Service.GetPublicPageAsync(old)).Should().BeNull("the change clears this node's page cache");
			(await h.Service.GetPublicPageAsync(replaced.Token)).Should().NotBeNull();
			h.Audits.Should().Contain(a => a.LogType == (int)AuditLogTypes.PublicConditionsBoardChanged && a.Data.Contains("LinkReplaced") && !a.Data.Contains(replaced.Token));
		}

		[Test]
		public async Task With_no_permission_row_a_group_admin_updates_only_their_own_station()
		{
			var h = new Harness();
			await h.SetUpAsync();
			var north = h.LocationOf(NorthBeach).PublicConditionLocationId;
			var south = h.LocationOf(SouthBeach).PublicConditionLocationId;

			await h.Service.UpdateConditionAsync(DepartmentId, "captain", north, "yellow", null, null);
			h.LocationOf(NorthBeach).Level.Should().Be("yellow");

			Func<Task> otherStation = () => h.Service.UpdateConditionAsync(DepartmentId, "captain", south, "red", null, null);
			(await otherStation.Should().ThrowAsync<PublicConditionsException>()).Which.Status.Should().Be(403);

			Func<Task> member = () => h.Service.UpdateConditionAsync(DepartmentId, "guard", north, "red", null, null);
			(await member.Should().ThrowAsync<PublicConditionsException>()).Which.Status.Should().Be(403);

			Func<Task> pageNotice = () => h.Service.PublishNoticeAsync(DepartmentId, "captain", new PublicConditionNoticeInput { Title = "Beach closed", Severity = 3 });
			(await pageNotice.Should().ThrowAsync<PublicConditionsException>()).Which.Status.Should().Be(403, "a member locked to a station publishes only that station's notices");
			(await h.Service.PublishNoticeAsync(DepartmentId, "captain", new PublicConditionNoticeInput { LocationId = north, Title = "Jellyfish", Severity = 1 })).Should().NotBeNull();

			var view = await h.Service.GetStaffViewAsync(DepartmentId, "captain");
			view.CanConfigure.Should().BeFalse();
			view.CanPublishPageNotices.Should().BeFalse();
			view.Locations.Single(l => l.Location.DepartmentGroupId == NorthBeach).CanUpdate.Should().BeTrue();
			view.Locations.Single(l => l.Location.DepartmentGroupId == SouthBeach).CanUpdate.Should().BeFalse();
		}

		[Test]
		public async Task An_everyone_row_not_locked_to_group_lets_any_member_update_any_location_and_the_page()
		{
			var h = new Harness();
			await h.SetUpAsync();
			h.Permission = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.UpdatePublicConditions, Action = (int)PermissionActions.Everyone, LockToGroup = false };

			await h.Service.UpdateConditionAsync(DepartmentId, "southguard", h.LocationOf(NorthBeach).PublicConditionLocationId, "green", null, null);
			(await h.Service.PublishNoticeAsync(DepartmentId, "southguard", new PublicConditionNoticeInput { Title = "Fireworks tonight", Severity = 0 })).Should().NotBeNull();
		}

		[Test]
		public async Task A_select_roles_row_admits_only_holders_of_those_roles()
		{
			var h = new Harness();
			await h.SetUpAsync();
			h.Permission = new Permission { DepartmentId = DepartmentId, PermissionType = (int)PermissionTypes.UpdatePublicConditions, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = "40", LockToGroup = false };
			h.Roles["southguard"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = 40, DepartmentId = DepartmentId, Name = "Lieutenant" } };

			await h.Service.UpdateConditionAsync(DepartmentId, "southguard", h.LocationOf(NorthBeach).PublicConditionLocationId, "green", null, null);
			Func<Task> other = () => h.Service.UpdateConditionAsync(DepartmentId, "guard", h.LocationOf(NorthBeach).PublicConditionLocationId, "green", null, null);
			(await other.Should().ThrowAsync<PublicConditionsException>()).Which.Status.Should().Be(403);
		}

		[Test]
		public async Task Only_department_admins_set_the_board_up_and_input_is_validated()
		{
			var h = new Harness();
			Func<Task> captain = () => h.Service.SaveBoardAsync(DepartmentId, "captain", new PublicConditionBoardInput { LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 12 });
			(await captain.Should().ThrowAsync<PublicConditionsException>()).Which.Status.Should().Be(403);

			async Task<string> Refused(PublicConditionBoardInput input)
			{
				try { await h.Service.SaveBoardAsync(DepartmentId, "admin", input); return null; }
				catch (PublicConditionsException ex) { ex.Status.Should().Be(400); return ex.Code; }
			}

			(await Refused(new PublicConditionBoardInput { LevelSet = "rainbow", StaffingMaxAgeHours = 12 })).Should().Be("InvalidLevelSet");
			(await Refused(new PublicConditionBoardInput { LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 0 })).Should().Be("InvalidStaffingAge");
			(await Refused(new PublicConditionBoardInput { LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 12, EmbedOrigins = "http://city.gov" })).Should().Be("InvalidEmbedOrigins");
			(await Refused(new PublicConditionBoardInput { LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 12, StaffingWording = 9 })).Should().Be("InvalidInput");
			h.Boards.Should().BeEmpty();

			var board = await h.Service.SaveBoardAsync(DepartmentId, "admin", new PublicConditionBoardInput
			{
				LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 12, Title = "  Beaches\u0000 ", EmbedOrigins = "https://WWW.City.gov/ https://www.city.gov",
				WeatherAlertEvents = "Rip Current Statement\nrip current statement\n\nHigh Surf Advisory"
			});
			board.Title.Should().Be("Beaches");
			board.EmbedOrigins.Should().Be("https://www.city.gov");
			board.WeatherAlertEvents.Should().Be("Rip Current Statement\nHigh Surf Advisory");
			board.IsEnabled.Should().BeFalse("a new board is off until an admin turns it on");
			h.Audits.Should().ContainSingle(a => a.Data.Contains("Created"));
		}

		[Test]
		public async Task Changing_the_level_set_clears_levels_the_new_set_does_not_have()
		{
			var h = new Harness();
			await h.SetUpAsync();
			await h.Service.UpdateConditionAsync(DepartmentId, "admin", h.LocationOf(NorthBeach).PublicConditionLocationId, "double-red", null, null);

			await h.Service.SaveBoardAsync(DepartmentId, "admin", new PublicConditionBoardInput { IsEnabled = true, LevelSet = PublicConditionCatalog.OpenCautionClosed, StaffingMaxAgeHours = 12 });

			h.LocationOf(NorthBeach).Level.Should().BeNull();
			Func<Task> stale = () => h.Service.UpdateConditionAsync(DepartmentId, "admin", h.LocationOf(NorthBeach).PublicConditionLocationId, "red", null, null);
			(await stale.Should().ThrowAsync<PublicConditionsException>()).Which.Code.Should().Be("InvalidLevel");
			await h.Service.UpdateConditionAsync(DepartmentId, "admin", h.LocationOf(NorthBeach).PublicConditionLocationId, "closed", null, null);
		}

		[Test]
		public async Task Every_condition_change_is_logged_and_shows_on_the_page_at_once()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			var north = h.LocationOf(NorthBeach).PublicConditionLocationId;
			(await h.Service.GetPublicPageAsync(board.Token)).Locations[0].Level.Should().BeNull();

			await h.Service.UpdateConditionAsync(DepartmentId, "captain", north, "green", null, null);
			h.Now = h.Now.AddHours(2);
			await h.Service.UpdateConditionAsync(DepartmentId, "captain", north, "red", new[] { "lightning" }, "Lightning: water cleared.");

			(await h.Service.GetPublicPageAsync(board.Token)).Locations[0].Level.Should().Be("red", "a change clears this node's page cache");
			var log = await h.Service.GetChangesAsync(DepartmentId, "captain", north);
			log.Select(c => c.Change.Level).Should().Equal("red", "green");
			log[0].Change.Hazards.Should().Be("lightning");
			log[0].ChangedByName.Should().Be("Person captain");
			Func<Task> other = () => h.Service.GetChangesAsync(DepartmentId, "southguard", north);
			(await other.Should().ThrowAsync<PublicConditionsException>()).Which.Status.Should().Be(403);
		}

		[Test]
		public async Task Staffing_counts_current_on_duty_units_of_the_station_and_the_chosen_types()
		{
			var h = new Harness();
			var board = await h.SetUpAsync(unitTypes: "Lifeguard Tower");
			h.Units.Add(new Unit { UnitId = 1, DepartmentId = DepartmentId, Name = "Tower 1", Type = "Lifeguard Tower", StationGroupId = NorthBeach });
			h.Units.Add(new Unit { UnitId = 2, DepartmentId = DepartmentId, Name = "Tower 2", Type = "lifeguard tower", StationGroupId = NorthBeach });
			h.Units.Add(new Unit { UnitId = 3, DepartmentId = DepartmentId, Name = "Truck 1", Type = "Beach Patrol", StationGroupId = NorthBeach });
			h.Units.Add(new Unit { UnitId = 4, DepartmentId = DepartmentId, Name = "Tower 9", Type = "Lifeguard Tower", StationGroupId = SouthBeach });
			h.States.Add(new UnitState { UnitId = 1, State = GuardedStateId, Timestamp = h.Now.AddHours(-2) });
			h.States.Add(new UnitState { UnitId = 2, State = UnguardedStateId, Timestamp = h.Now.AddMinutes(-5) });
			h.States.Add(new UnitState { UnitId = 3, State = GuardedStateId, Timestamp = h.Now.AddMinutes(-5) });
			h.States.Add(new UnitState { UnitId = 4, State = GuardedStateId, Timestamp = h.Now.AddHours(-13), }); // left on Guarded overnight

			var page = await h.Service.GetPublicPageAsync(board.Token);

			var north = page.Locations.Single(l => l.Name == "North Beach");
			north.Staffed.Should().BeTrue();
			north.StaffedPosts.Should().Be(1);
			north.Posts.Should().Be(2, "the patrol truck is not a counted unit type");
			var south = page.Locations.Single(l => l.Name == "South Beach (Pier)");
			south.Staffed.Should().BeFalse("a status older than the board's 12 hours counts as off duty");
			south.Posts.Should().Be(1);
		}

		[Test]
		public async Task Hidden_staffing_and_locations_without_counted_units_say_nothing_about_staffing()
		{
			var h = new Harness();
			var board = await h.SetUpAsync(staffing: PublicStaffingWordings.Hidden);
			h.Units.Add(new Unit { UnitId = 1, DepartmentId = DepartmentId, Type = "Lifeguard Tower", StationGroupId = NorthBeach });
			h.States.Add(new UnitState { UnitId = 1, State = GuardedStateId, Timestamp = h.Now });

			var page = await h.Service.GetPublicPageAsync(board.Token);
			page.Locations.Should().OnlyContain(l => l.Staffed == null && l.Posts == 0);
		}

		[Test]
		public async Task Notices_show_from_their_start_until_they_expire_or_are_removed()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			var north = h.LocationOf(NorthBeach).PublicConditionLocationId;
			var now = h.Now;

			await h.Service.PublishNoticeAsync(DepartmentId, "admin", new PublicConditionNoticeInput { Title = "Beach closed for event", Severity = (int)PublicNoticeSeverities.Closure });
			await h.Service.PublishNoticeAsync(DepartmentId, "admin", new PublicConditionNoticeInput { LocationId = north, Title = "Jellyfish", Severity = 1, ExpiresOnUtc = now.AddHours(1) });
			await h.Service.PublishNoticeAsync(DepartmentId, "admin", new PublicConditionNoticeInput { Title = "Fireworks", Severity = 0, StartsOnUtc = now.AddHours(5) });
			var removed = await h.Service.PublishNoticeAsync(DepartmentId, "admin", new PublicConditionNoticeInput { Title = "Old notice", Severity = 0 });
			await h.Service.RemoveNoticeAsync(DepartmentId, "admin", removed.PublicConditionNoticeId);

			var page = await h.Service.GetPublicPageAsync(board.Token);
			page.Notices.Select(n => n.Title).Should().Equal("Beach closed for event");
			page.Locations.Single(l => l.Name == "North Beach").Notices.Select(n => n.Title).Should().Equal("Jellyfish");

			var staff = await h.Service.GetStaffViewAsync(DepartmentId, "admin");
			staff.Notices.Should().Contain(n => n.Notice.Title == "Fireworks" && n.Scheduled);
			staff.Notices.Should().NotContain(n => n.Notice.Title == "Old notice");

			h.Now = now.AddHours(6);
			PublicConditionsService.ClearPageCache();
			page = await h.Service.GetPublicPageAsync(board.Token);
			page.Notices.Select(n => n.Title).Should().BeEquivalentTo(new[] { "Beach closed for event", "Fireworks" });
			page.Locations.Single(l => l.Name == "North Beach").Notices.Should().BeEmpty("the jellyfish notice expired");
		}

		[Test]
		public async Task Notice_input_is_validated()
		{
			var h = new Harness();
			await h.SetUpAsync();
			async Task<string> Refused(PublicConditionNoticeInput input)
			{
				try { await h.Service.PublishNoticeAsync(DepartmentId, "admin", input); return null; }
				catch (PublicConditionsException ex) { return ex.Code; }
			}

			(await Refused(new PublicConditionNoticeInput { Title = "  " })).Should().Be("NoticeTitleRequired");
			(await Refused(new PublicConditionNoticeInput { Title = "x", Severity = 7 })).Should().Be("InvalidInput");
			(await Refused(new PublicConditionNoticeInput { Title = "x", ExpiresOnUtc = h.Now.AddMinutes(-1) })).Should().Be("NoticeExpiresBeforeStart");
			(await Refused(new PublicConditionNoticeInput { Title = "x", ExpiresOnUtc = h.Now.AddDays(400) })).Should().Be("NoticeTooFar");
			(await Refused(new PublicConditionNoticeInput { Title = "x", LocationId = 9999 })).Should().Be("LocationNotFound");
		}

		[Test]
		public async Task Weather_alerts_follow_the_mode_and_the_event_list()
		{
			var h = new Harness();
			var board = await h.SetUpAsync(weather: PublicWeatherAlertModes.All, events: "Rip Current Statement\nTornado Warning");
			h.Weather.Add(new WeatherAlert { DepartmentId = DepartmentId, Event = "Rip Current Statement", Severity = (int)WeatherAlertSeverity.Moderate, Headline = "High rip current risk", ExpiresUtc = h.Now.AddHours(6), EffectiveUtc = h.Now });
			h.Weather.Add(new WeatherAlert { DepartmentId = DepartmentId, Event = "Frost Advisory", Severity = (int)WeatherAlertSeverity.Minor, ExpiresUtc = h.Now.AddHours(6), EffectiveUtc = h.Now });
			h.Weather.Add(new WeatherAlert { DepartmentId = DepartmentId, Event = "Tornado Warning", Severity = (int)WeatherAlertSeverity.Extreme, ExpiresUtc = h.Now.AddMinutes(-1), EffectiveUtc = h.Now.AddHours(-1) });

			var page = await h.Service.GetPublicPageAsync(board.Token);
			page.WeatherAlerts.Select(a => a.Event).Should().Equal("Rip Current Statement");

			await h.Service.SaveBoardAsync(DepartmentId, "admin", new PublicConditionBoardInput
			{
				IsEnabled = true, LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 12, WeatherAlertMode = (int)PublicWeatherAlertModes.SevereAndExtreme
			});
			h.Weather.Add(new WeatherAlert { DepartmentId = DepartmentId, Event = "Severe Thunderstorm Warning", Severity = (int)WeatherAlertSeverity.Severe, EffectiveUtc = h.Now });
			page = await h.Service.GetPublicPageAsync(board.Token);
			page.WeatherAlerts.Select(a => a.Event).Should().Equal("Severe Thunderstorm Warning");
		}

		[Test]
		public async Task A_lifeguard_department_gets_beach_defaults_for_a_new_board()
		{
			var h = new Harness { Profile = new DepartmentOperatingProfile { Archetypes = new List<string> { "lifeguard" } } };
			var view = await h.Service.GetStaffViewAsync(DepartmentId, "admin");
			view.Board.Should().BeNull();
			view.Defaults.LevelSet.Should().Be(PublicConditionCatalog.BeachFlags);
			view.Defaults.StaffingWording.Should().Be((int)PublicStaffingWordings.Lifeguard);
			view.Defaults.WeatherAlertEvents.Should().Contain("Rip Current Statement");
			view.Defaults.ShowMarineConditions.Should().BeTrue();

			var other = new Harness { Profile = new DepartmentOperatingProfile { Archetypes = new List<string> { "fire" } } };
			var otherDefaults = (await other.Service.GetStaffViewAsync(DepartmentId, "admin")).Defaults;
			otherDefaults.LevelSet.Should().Be(PublicConditionCatalog.OpenCautionClosed);
			otherDefaults.ShowMarineConditions.Should().BeFalse();
		}

		private static MarineConditionsLocation NorthBeachMarine(DateTime now) => new MarineConditionsLocation
		{
			DepartmentGroupId = NorthBeach,
			Name = "North Beach",
			Source = new MarineConditionSource { DepartmentId = DepartmentId, DepartmentGroupId = NorthBeach, BuoyStationId = "46025", TideStationId = "9410840", SurfForecastOffice = "LOX", SurfZoneId = "CAZ364" },
			Buoy = new MarineBuoyObservation { StationId = "46025", Found = true, ObservedOnUtc = now.AddMinutes(-40), WaterTemperatureC = 21.5m, WaveHeightM = 1.4m, DominantWavePeriodS = 12m },
			WaterTemperatureC = 21.5m,
			WaterTemperatureSource = MarineSourceKinds.Buoy,
			WaterTemperatureObservedOnUtc = now.AddMinutes(-40),
			NextTides = new List<MarineTideEvent>
			{
				new MarineTideEvent { TimeUtc = now.AddHours(2), HeightM = 1.6m, High = true },
				new MarineTideEvent { TimeUtc = now.AddHours(8), HeightM = 0.2m, High = false },
				new MarineTideEvent { TimeUtc = now.AddHours(14), HeightM = 1.4m, High = true }
			},
			Surf = new MarineSurfSegment
			{
				Zones = new List<string> { "CAZ364" },
				AreaName = "Los Angeles County Beaches",
				Periods = new List<MarineSurfPeriod>
				{
					new MarineSurfPeriod { Name = "TODAY", Items = new List<MarineSurfItem> { new MarineSurfItem { Label = "Rip Current Risk", Value = "High" }, new MarineSurfItem { Label = "Surf Height", Value = "3 to 5 feet" } } }
				}
			},
			SurfIssuedOnUtc = now.AddHours(-5),
			RipCurrentRisk = MarineRipCurrentRisk.High
		};

		[Test]
		public async Task Marine_conditions_join_the_public_page_only_when_the_board_shows_them()
		{
			var h = new Harness();
			var board = await h.SetUpAsync(marine: true);
			h.Marine.Setup(m => m.GetConditionsAsync(DepartmentId, It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync(new List<MarineConditionsLocation> { NorthBeachMarine(h.Now) });

			var page = await h.Service.GetPublicPageAsync(board.Token);

			var north = page.Locations[0].Marine;
			north.Should().NotBeNull();
			north.WaterTemperatureC.Should().Be(21.5m);
			north.WaveHeightM.Should().Be(1.4m);
			north.WavePeriodS.Should().Be(12m);
			north.RipCurrentRisk.Should().Be(MarineRipCurrentRisk.High);
			north.SurfHeight.Should().Be("3 to 5 feet");
			north.ObservedOnUtc.Should().Be(h.Now.AddMinutes(-40));
			north.SurfForecastIssuedOnUtc.Should().Be(h.Now.AddHours(-5));
			north.NextTides.Should().HaveCount(2, "the page shows the next two tides");
			north.NextTides[0].High.Should().BeTrue();
			page.Locations[1].Marine.Should().BeNull("South Beach has no marine sources");
			JsonConvert.SerializeObject(page).Should().NotContain("46025").And.NotContain("CAZ364", "station and zone ids stay off the public page");
			h.Marine.Verify(m => m.GetConditionsAsync(DepartmentId, It.Is<IReadOnlyCollection<int>>(ids => ids.Contains(NorthBeach) && ids.Contains(SouthBeach)), It.IsAny<CancellationToken>()), Times.Once());

			board.ShowMarineConditions = false;
			PublicConditionsService.ClearPageCache();
			(await h.Service.GetPublicPageAsync(board.Token)).Locations[0].Marine.Should().BeNull();
			h.Marine.Verify(m => m.GetConditionsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()), Times.Once(), "a board that hides them never asks NOAA");
		}

		[Test]
		public async Task A_marine_data_failure_leaves_the_rest_of_the_public_page()
		{
			var h = new Harness();
			var board = await h.SetUpAsync(marine: true);
			h.Marine.Setup(m => m.GetConditionsAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
				.ThrowsAsync(new InvalidOperationException("marine down"));

			var page = await h.Service.GetPublicPageAsync(board.Token);

			page.Should().NotBeNull();
			page.Locations.Should().HaveCount(2);
			page.Locations.Should().OnlyContain(l => l.Marine == null);
		}

		[Test]
		public void Marine_conditions_with_nothing_current_give_no_public_block()
		{
			PublicConditionsService.PublicMarine(null, t => t).Should().BeNull();
			PublicConditionsService.PublicMarine(new MarineConditionsLocation
			{
				DepartmentGroupId = NorthBeach,
				Problems = new List<MarineProblem> { new MarineProblem { Source = MarineSourceKinds.Buoy, Code = MarineProblemCodes.Unavailable } }
			}, t => t).Should().BeNull();

			var local = PublicConditionsService.PublicMarine(NorthBeachMarine(new DateTime(2026, 7, 4, 15, 0, 0, DateTimeKind.Utc)), t => t.AddHours(-7));
			local.ObservedOnLocal.Should().Be(new DateTime(2026, 7, 4, 7, 20, 0, DateTimeKind.Utc));
			local.NextTides[0].TimeLocal.Should().Be(new DateTime(2026, 7, 4, 10, 0, 0, DateTimeKind.Utc));
		}

		[Test]
		public async Task Showing_marine_conditions_is_saved_with_the_board()
		{
			var h = new Harness();
			var board = await h.SetUpAsync(marine: true);
			board.ShowMarineConditions.Should().BeTrue();

			await h.Service.SaveBoardAsync(DepartmentId, "admin", new PublicConditionBoardInput { IsEnabled = true, LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 12, ShowMarineConditions = false });
			h.Boards.Single().ShowMarineConditions.Should().BeFalse();
		}

		[Test]
		public async Task Taking_a_station_off_the_page_keeps_its_row_and_history()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			await h.Service.UpdateConditionAsync(DepartmentId, "admin", h.LocationOf(SouthBeach).PublicConditionLocationId, "yellow", null, null);

			await h.Service.SaveLocationsAsync(DepartmentId, "admin", new[] { new PublicConditionLocationInput { DepartmentGroupId = NorthBeach, Included = true } });

			h.LocationOf(SouthBeach).IsVisible.Should().BeFalse();
			h.LocationOf(SouthBeach).Level.Should().Be("yellow");
			(await h.Service.GetPublicPageAsync(board.Token)).Locations.Select(l => l.Name).Should().Equal("North Beach");
		}

		[Test]
		public async Task Embedding_is_off_unless_enabled_and_then_limited_to_the_listed_origins()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			(await h.Service.GetEmbedPolicyAsync(board.Token)).Enabled.Should().BeFalse();

			await h.Service.SaveBoardAsync(DepartmentId, "admin", new PublicConditionBoardInput
			{
				IsEnabled = true, LevelSet = PublicConditionCatalog.BeachFlags, StaffingMaxAgeHours = 12, EmbedEnabled = true, EmbedOrigins = "https://www.city.gov"
			});
			var policy = await h.Service.GetEmbedPolicyAsync(board.Token);
			policy.Enabled.Should().BeTrue();
			policy.FrameAncestors.Should().Be("https://www.city.gov");
		}

		[Test]
		public void The_catalog_keeps_hazards_known_and_ordered()
		{
			PublicConditionCatalog.NormalizeHazards(new[] { "HIGH-SURF", "rip-currents", "x", "rip-currents" }).Should().Equal("rip-currents", "high-surf");
			PublicConditionCatalog.ParseHazards("lightning,,unknown,heat").Should().Equal("lightning", "heat");
			PublicConditionCatalog.Level(PublicConditionCatalog.BeachFlags, "purple").Should().BeNull();
			PublicConditionCatalog.LevelSets.Keys.Should().BeEquivalentTo(new[] { PublicConditionCatalog.BeachFlags, PublicConditionCatalog.OpenCautionClosed, PublicConditionCatalog.NoLevels });
		}

		// PR #597 review (CR8): the settings page and the condition form write different columns of one location row. A full-row write from
		// either one put back the other's columns as they were when it read the row: a settings save restored an older flag on the public page.

		[Test]
		public async Task A_locations_save_keeps_a_condition_set_after_it_read_the_rows()
		{
			var h = new Harness();
			await h.SetUpAsync();
			h.CopyOnRead = true;
			h.AfterLocationsRead = () =>
			{
				var north = h.LocationOf(NorthBeach);
				north.Level = "red"; north.Note = "Rip currents at the jetty."; north.ConditionUpdatedByUserId = "captain";
				h.LocationOf(SouthBeach).Level = "yellow";
			};

			// North Beach renamed, South Beach taken off the page.
			await h.Service.SaveLocationsAsync(DepartmentId, "admin", new[]
			{
				new PublicConditionLocationInput { DepartmentGroupId = NorthBeach, Included = true, PublicName = "North Beach (Tower 1)", SortOrder = 1 }
			});

			var stored = h.LocationOf(NorthBeach);
			stored.PublicName.Should().Be("North Beach (Tower 1)");
			stored.Level.Should().Be("red", "the save writes only the name, order and visibility");
			stored.Note.Should().Be("Rip currents at the jetty.");
			stored.ConditionUpdatedByUserId.Should().Be("captain");
			h.LocationOf(SouthBeach).IsVisible.Should().BeFalse();
			h.LocationOf(SouthBeach).Level.Should().Be("yellow", "hiding a location writes only its placement");
			h.LocationsRepository.Verify(r => r.UpdateAsync(It.IsAny<PublicConditionLocation>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never());
		}

		[Test]
		public async Task A_condition_update_keeps_a_placement_changed_after_it_read_the_row()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			h.CopyOnRead = true;
			var south = h.LocationOf(SouthBeach).PublicConditionLocationId;
			h.AfterLocationsRead = () => h.LocationOf(SouthBeach).IsVisible = false;

			var updated = await h.Service.UpdateConditionAsync(DepartmentId, "admin", south, "yellow", new[] { "high-surf" }, "High surf near the pier.");

			updated.Level.Should().Be("yellow");
			var stored = h.LocationOf(SouthBeach);
			stored.IsVisible.Should().BeFalse("the condition update writes only the condition columns, so the location stays off the page");
			stored.PublicName.Should().Be("South Beach (Pier)");
			stored.Level.Should().Be("yellow");
			stored.Hazards.Should().Be("high-surf");
			stored.Note.Should().Be("High surf near the pier.");
			stored.ConditionUpdatedOn.Should().Be(h.Now);
			stored.ConditionUpdatedByUserId.Should().Be("admin");
			h.Changes.Should().ContainSingle(c => c.PublicConditionLocationId == south && c.Level == "yellow");
			(await h.Service.GetPublicPageAsync(board.Token)).Locations.Select(l => l.Name).Should().Equal("North Beach");
		}

		[Test]
		public async Task Changing_the_level_set_keeps_a_level_set_after_the_save_read_the_rows()
		{
			var h = new Harness();
			await h.SetUpAsync();
			await h.Service.UpdateConditionAsync(DepartmentId, "admin", h.LocationOf(NorthBeach).PublicConditionLocationId, "double-red", new[] { "high-surf" }, "Closed to swimmers.");
			await h.Service.UpdateConditionAsync(DepartmentId, "admin", h.LocationOf(SouthBeach).PublicConditionLocationId, "double-red", null, null);
			h.CopyOnRead = true;
			h.AfterLocationsRead = () => h.LocationOf(SouthBeach).Level = "closed";

			await h.Service.SaveBoardAsync(DepartmentId, "admin", new PublicConditionBoardInput { IsEnabled = true, LevelSet = PublicConditionCatalog.OpenCautionClosed, StaffingMaxAgeHours = 12 });

			h.LocationOf(NorthBeach).Level.Should().BeNull("a level the new set does not have is cleared");
			h.LocationOf(NorthBeach).Hazards.Should().Be("high-surf", "only the level column is cleared");
			h.LocationOf(NorthBeach).Note.Should().Be("Closed to swimmers.");
			h.LocationOf(SouthBeach).Level.Should().Be("closed", "a level set after the save read the row is not the one it clears");
		}

		[Test]
		public async Task An_intro_only_change_is_recorded_in_the_board_audit()
		{
			var h = new Harness();
			await h.SetUpAsync();

			await h.Service.SaveBoardAsync(DepartmentId, "admin", new PublicConditionBoardInput
			{
				IsEnabled = true, Title = "Beach conditions", Intro = "Lifeguards on duty 10 to 6.", LevelSet = PublicConditionCatalog.BeachFlags,
				StaffingWording = (int)PublicStaffingWordings.Lifeguard, StaffingMaxAgeHours = 12, WeatherAlertMode = (int)PublicWeatherAlertModes.Off
			});

			var details = JObject.Parse(h.Audits.Last().Data)["Details"];
			details["Before"]["Intro"].Value<string>().Should().Be("Lifeguards on duty 9 to 5.");
			details["After"]["Intro"].Value<string>().Should().Be("Lifeguards on duty 10 to 6.");
			h.Audits.Last().Data.Should().NotContain(h.Boards.Single().Token, "the link token stays out of the audit");
		}

		// PR #597 review (N1): concurrent misses for one token used to build the page once each (repository, staffing, weather and marine
		// reads per request). They now share one build; a failed build is not kept.

		[Test]
		public async Task Concurrent_misses_for_one_token_share_one_page_build()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			PublicConditionsService.ClearPageCache();
			h.TokenReads = 0;
			h.TokenGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

			var requests = Enumerable.Range(0, 5).Select(_ => h.Service.GetPublicPageAsync(board.Token)).ToList();
			h.TokenGate.SetResult(true);
			var pages = await Task.WhenAll(requests);

			h.TokenReads.Should().Be(1, "every request waits on the one build already running");
			pages.Should().OnlyContain(p => p != null && ReferenceEquals(p, pages[0]));

			// A change still drops the cached page at once.
			await h.Service.UpdateConditionAsync(DepartmentId, "admin", h.LocationOf(NorthBeach).PublicConditionLocationId, "red", null, null);
			(await h.Service.GetPublicPageAsync(board.Token)).Locations[0].Level.Should().Be("red");
			h.TokenReads.Should().Be(2);
		}

		[Test]
		public async Task A_failed_page_build_is_not_cached()
		{
			var h = new Harness();
			var board = await h.SetUpAsync();
			PublicConditionsService.ClearPageCache();
			h.FailNextTokenRead = true;

			Func<Task> failing = () => h.Service.GetPublicPageAsync(board.Token);
			await failing.Should().ThrowAsync<InvalidOperationException>();

			(await h.Service.GetPublicPageAsync(board.Token)).Should().NotBeNull("the next request builds the page again");
		}
	}
}
