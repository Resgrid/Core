using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftSharing;
using Resgrid.Model.ShiftWorkspace;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM1/SM2 roster sharing (<see cref="RosterShareService"/>): a token is shown once and only its hash is stored; it opens only views
	/// of its own kind in its own department; rotate, revoke and expiry stop it at once; Share Shift Rosters (152) with and without the group
	/// lock; the Shifts module and the Shifts.Workspace flag; per-day view counting; and member removal revoking the member's calendar feed
	/// while the department's own tokens stay. Audits never carry the token or its hash.
	/// </summary>
	[TestFixture]
	public class RosterShareServiceTests
	{
		private const int Dept = 9;
		private const int OtherDept = 10;
		private const int Station1 = 100;
		private const int Station2 = 200;
		private const int ElsewhereGroup = 300;
		private const int Medic = 5;

		private List<RosterShareToken> _store;
		private Dictionary<(int Token, DateTime Day), RosterShareView> _views;
		private List<AuditEvent> _audits;
		private Dictionary<string, DepartmentMember> _members;
		private Dictionary<string, int> _groupOf;
		private List<DepartmentGroupMember> _groupAdmins;
		private Dictionary<string, List<PersonnelRole>> _rolesOf;
		private Permission _permission;
		private bool _workspaceOn;
		private bool _shiftsOff;
		private bool _viewsFail;
		private int _nextId;
		private Mock<IRosterShareTokensRepository> _tokens;
		private RosterShareService _service;

		private static readonly Department Metro = new Department { DepartmentId = Dept, Name = "Metro Fire", ManagingUserId = "owner", TimeZone = "Eastern Standard Time" };
		private static readonly Department Elsewhere = new Department { DepartmentId = OtherDept, Name = "Elsewhere", ManagingUserId = "other-owner", TimeZone = "UTC" };

		[SetUp]
		public void SetUp()
		{
			_store = new List<RosterShareToken>();
			_views = new Dictionary<(int, DateTime), RosterShareView>();
			_audits = new List<AuditEvent>();
			_members = new Dictionary<string, DepartmentMember>(StringComparer.OrdinalIgnoreCase);
			foreach (var user in new[] { "admin", "holder", "locked", "plain", "groupadmin", "leaver" })
				_members[user] = new DepartmentMember { DepartmentId = Dept, UserId = user, IsAdmin = user == "admin" };
			_members["other-admin"] = new DepartmentMember { DepartmentId = OtherDept, UserId = "other-admin", IsAdmin = true };
			_groupOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["locked"] = Station1, ["plain"] = Station1, ["holder"] = Station2 };
			_groupAdmins = new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = Station2, UserId = "groupadmin", IsAdmin = true } };
			_rolesOf = new Dictionary<string, List<PersonnelRole>>(StringComparer.OrdinalIgnoreCase)
			{
				["holder"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Medic, DepartmentId = Dept, Name = "Medic" } },
				["locked"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Medic, DepartmentId = Dept, Name = "Medic" } }
			};
			_permission = null;
			_workspaceOn = true;
			_shiftsOff = false;
			_viewsFail = false;
			_nextId = 0;

			_tokens = new Mock<IRosterShareTokensRepository>();
			_tokens.Setup(t => t.InsertAsync(It.IsAny<RosterShareToken>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((RosterShareToken token, CancellationToken _, bool __) => { token.RosterShareTokenId = ++_nextId; _store.Add(token); return token; });
			_tokens.Setup(t => t.UpdateAsync(It.IsAny<RosterShareToken>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((RosterShareToken token, CancellationToken _, bool __) => token);
			_tokens.Setup(t => t.GetByHashAsync(It.IsAny<string>())).ReturnsAsync((string hash) => _store.FirstOrDefault(t => t.TokenHash == hash));
			_tokens.Setup(t => t.GetByIdForDepartmentAsync(It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync((int department, int id) => _store.FirstOrDefault(t => t.DepartmentId == department && t.RosterShareTokenId == id));
			_tokens.Setup(t => t.GetForDepartmentAsync(It.IsAny<int>(), It.IsAny<int>()))
				.ReturnsAsync((int department, int kind) => _store.Where(t => t.DepartmentId == department && t.Kind == kind).OrderByDescending(t => t.RosterShareTokenId).ToList());
			_tokens.Setup(t => t.GetForUserAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>()))
				.ReturnsAsync((int department, string user, int kind) => _store
					.Where(t => t.DepartmentId == department && t.Kind == kind && string.Equals(t.UserId, user, StringComparison.OrdinalIgnoreCase))
					.OrderByDescending(t => t.RosterShareTokenId).ToList());
			_tokens.Setup(t => t.TouchAsync(It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int id, DateTime now, CancellationToken _) =>
				{
					var token = _store.First(t => t.RosterShareTokenId == id);
					token.UseCount++;
					token.LastUsedOnUtc = now;
					return 1;
				});

			var views = new Mock<IRosterShareViewsRepository>();
			views.Setup(v => v.IncrementAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int token, int department, DateTime day, CancellationToken _) =>
				{
					if (_viewsFail) throw new TimeoutException("database");
					if (!_views.TryGetValue((token, day.Date), out var row))
						_views[(token, day.Date)] = row = new RosterShareView { RosterShareTokenId = token, DepartmentId = department, Day = day.Date };
					return ++row.Views;
				});
			views.Setup(v => v.GetForDepartmentAsync(It.IsAny<int>(), It.IsAny<DateTime>()))
				.ReturnsAsync((int department, DateTime from) => _views.Values.Where(r => r.DepartmentId == department && r.Day >= from.Date).ToList());

			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync((string user, int department, bool _) => user != null && _members.TryGetValue(user, out var m) && m.DepartmentId == department ? m : null);
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(Metro);
			departments.Setup(d => d.GetDepartmentByIdAsync(OtherDept, It.IsAny<bool>())).ReturnsAsync(Elsewhere);

			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = Station1, DepartmentId = Dept, Name = "Station 1" },
				new DepartmentGroup { DepartmentGroupId = Station2, DepartmentId = Dept, Name = "Station 2" }
			});
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(OtherDept)).ReturnsAsync(new List<DepartmentGroup>
			{
				new DepartmentGroup { DepartmentGroupId = ElsewhereGroup, DepartmentId = OtherDept, Name = "Elsewhere 1" }
			});
			groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(() => new Dictionary<string, int>(_groupOf));
			groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(OtherDept)).ReturnsAsync(new Dictionary<string, int>());
			groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(It.IsAny<int>())).ReturnsAsync(() => _groupAdmins.ToList());

			var roles = new Mock<IPersonnelRolesService>();
			roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), It.IsAny<int>()))
				.ReturnsAsync((string user, int _) => _rolesOf.TryGetValue(user, out var held) ? held.ToList() : new List<PersonnelRole>());

			var permissions = new Mock<IPermissionsService>();
			permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ShareShiftRosters)).ReturnsAsync(() => _permission);

			var settings = new Mock<IDepartmentSettingsService>();
			settings.Setup(s => s.GetDepartmentModuleSettingsAsync(It.IsAny<int>(), It.IsAny<bool>()))
				.ReturnsAsync(() => new DepartmentModuleSettings { ShiftsDisabled = _shiftsOff });

			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsWorkspace, It.IsAny<int>(), true, It.IsAny<IDictionary<string, string>>())).ReturnsAsync(() => _workspaceOn);

			var events = new Mock<IEventAggregator>();
			events.Setup(e => e.SendMessage<AuditEvent>(It.IsAny<AuditEvent>())).Callback<AuditEvent>(_audits.Add);

			_service = new RosterShareService(_tokens.Object, views.Object, departments.Object, groups.Object, roles.Object, permissions.Object, settings.Object,
				flags.Object, events.Object);
		}

		private static RosterShareRequest Request(RosterShareKinds kind, string name = "Lobby", params int[] groups) => new RosterShareRequest
		{
			DepartmentId = Dept,
			Kind = kind,
			Name = name,
			Scope = new RosterShareScope { GroupIds = groups.ToList(), IncludeNames = true, DaysAhead = 14 }
		};

		private async Task<RosterShareOutcome> Issue(string user, RosterShareRequest request)
		{
			var outcome = await _service.IssueAsync(request, user);
			return outcome;
		}

		// ---------------------------------------------------------------- tokens are bearer secrets

		[Test]
		public async Task A_member_calendar_is_shown_once_and_only_its_hash_is_stored_or_audited()
		{
			var outcome = await Issue("plain", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.MemberCalendar });

			outcome.Success.Should().BeTrue();
			RosterShareUrls.IsTokenShape(outcome.PlainToken).Should().BeTrue();
			var stored = _store.Should().ContainSingle().Subject;
			stored.TokenHash.Should().Be(RosterShareTokens.Hash(outcome.PlainToken)).And.NotBe(outcome.PlainToken);
			stored.TokenPrefix.Should().Be(outcome.PlainToken.Substring(0, RosterShareTokens.PrefixLength));
			stored.UserId.Should().Be("plain");
			stored.ExpiresOnUtc.Should().BeNull("a member's own feed does not expire; it is revoked");
			stored.ScopeJson.Should().NotContain(outcome.PlainToken);

			var audit = _audits.Should().ContainSingle().Subject;
			audit.Type.Should().Be(AuditLogTypes.ShiftCalendarFeedTokenChanged);
			audit.DepartmentId.Should().Be(Dept);
			audit.After.Should().Contain("MemberCalendar").And.NotContain(outcome.PlainToken).And.NotContain(stored.TokenHash);
		}

		[Test]
		public async Task Issuing_a_member_calendar_again_replaces_the_old_one()
		{
			var first = await Issue("plain", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.MemberCalendar });
			var second = await Issue("plain", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.MemberCalendar });

			(await _service.ResolveAsync(first.PlainToken, RosterShareKinds.MemberCalendar)).Should().BeNull("one active calendar per member");
			(await _service.ResolveAsync(second.PlainToken, RosterShareKinds.MemberCalendar)).Should().NotBeNull();
			(await _service.GetMemberCalendarAsync(Dept, "plain")).RosterShareTokenId.Should().Be(second.Token.RosterShareTokenId);
		}

		[Test]
		public async Task A_token_opens_only_its_own_kind_in_its_own_department_and_counts_the_use()
		{
			var link = await Issue("admin", Request(RosterShareKinds.RosterLink));
			var feed = await Issue("plain", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.MemberCalendar });

			var resolved = await _service.ResolveAsync(link.PlainToken, RosterShareKinds.RosterLink);
			resolved.Should().NotBeNull();
			resolved.Department.DepartmentId.Should().Be(Dept);
			resolved.Scope.DaysAhead.Should().Be(14);
			link.Token.UseCount.Should().Be(1);

			foreach (var kind in new[] { RosterShareKinds.MemberCalendar, RosterShareKinds.DepartmentCalendar, RosterShareKinds.StationDisplay })
				(await _service.ResolveAsync(link.PlainToken, kind)).Should().BeNull($"a link token never opens a {kind}");
			foreach (var kind in new[] { RosterShareKinds.RosterLink, RosterShareKinds.DepartmentCalendar, RosterShareKinds.StationDisplay })
				(await _service.ResolveAsync(feed.PlainToken, kind)).Should().BeNull($"a calendar token never opens a {kind}");

			(await _service.ResolveAsync(RosterShareTokens.NewToken(), RosterShareKinds.RosterLink)).Should().BeNull("unknown");
			(await _service.ResolveAsync("short", RosterShareKinds.RosterLink)).Should().BeNull("never looked up");
			(await _service.ResolveAsync(link.Token.TokenHash, RosterShareKinds.RosterLink)).Should().BeNull("the stored hash is not a token");
		}

		[Test]
		public async Task Another_department_can_neither_rotate_nor_revoke_a_token()
		{
			var link = await Issue("admin", Request(RosterShareKinds.RosterLink));

			(await _service.RevokeAsync(OtherDept, link.Token.RosterShareTokenId, "other-admin")).Error.Should().Be(RosterShareErrors.NotFound);
			(await _service.RotateAsync(OtherDept, link.Token.RosterShareTokenId, "other-admin")).Error.Should().Be(RosterShareErrors.NotFound);
			(await _service.RevokeAsync(Dept, link.Token.RosterShareTokenId, "other-admin")).Error.Should().Be(RosterShareErrors.NotMember);
			(await _service.ResolveAsync(link.PlainToken, RosterShareKinds.RosterLink)).Should().NotBeNull();
		}

		[Test]
		public async Task Rotating_stops_the_old_url_at_once_and_keeps_name_scope_and_expiry()
		{
			var link = await Issue("admin", Request(RosterShareKinds.RosterLink, "Lobby", Station1));
			var expires = link.Token.ExpiresOnUtc;
			_audits.Clear();

			var rotated = await _service.RotateAsync(Dept, link.Token.RosterShareTokenId, "admin");

			rotated.Success.Should().BeTrue();
			rotated.PlainToken.Should().NotBe(link.PlainToken);
			(await _service.ResolveAsync(link.PlainToken, RosterShareKinds.RosterLink)).Should().BeNull();
			var resolved = await _service.ResolveAsync(rotated.PlainToken, RosterShareKinds.RosterLink);
			resolved.Token.Name.Should().Be("Lobby");
			resolved.Scope.GroupIds.Should().Equal(Station1);
			resolved.Token.ExpiresOnUtc.Should().Be(expires);
			_audits.Should().ContainSingle().Which.Type.Should().Be(AuditLogTypes.RosterShareLinkCreated);
			_audits[0].Before.Should().NotContain(link.PlainToken);
			_audits[0].After.Should().NotContain(rotated.PlainToken);
		}

		[Test]
		public async Task Revoking_stops_the_token_and_is_idempotent_and_audited()
		{
			var display = await Issue("admin", new RosterShareRequest
			{
				DepartmentId = Dept, Kind = RosterShareKinds.StationDisplay, Name = "Bay", Scope = new RosterShareScope { StationGroupId = Station2 }
			});
			_audits.Clear();

			(await _service.RevokeAsync(Dept, display.Token.RosterShareTokenId, "admin")).Success.Should().BeTrue();
			(await _service.RevokeAsync(Dept, display.Token.RosterShareTokenId, "admin")).Success.Should().BeTrue();

			(await _service.ResolveAsync(display.PlainToken, RosterShareKinds.StationDisplay)).Should().BeNull();
			display.Token.RevokedByUserId.Should().Be("admin");
			_audits.Should().ContainSingle("the second revoke changes nothing").Which.Type.Should().Be(AuditLogTypes.StationDisplayChanged);
			(await _service.RotateAsync(Dept, display.Token.RosterShareTokenId, "admin")).Error.Should().Be(RosterShareErrors.NotFound, "a revoked token is not brought back");
		}

		[Test]
		public async Task Links_expire_after_90_days_by_default_or_the_chosen_days_and_stop_when_expired()
		{
			var before = DateTime.UtcNow;
			var link = await Issue("admin", Request(RosterShareKinds.RosterLink));
			link.Token.ExpiresOnUtc.Should().BeCloseTo(before.AddDays(RosterShareTokens.DefaultLinkExpiryDays), TimeSpan.FromMinutes(1));

			var week = Request(RosterShareKinds.RosterLink);
			week.ExpiresInDays = 7;
			(await Issue("admin", week)).Token.ExpiresOnUtc.Should().BeCloseTo(before.AddDays(7), TimeSpan.FromMinutes(1));

			foreach (var days in new[] { 0, -1, RosterShareService.MaxExpiryDays + 1 })
			{
				var bad = Request(RosterShareKinds.RosterLink);
				bad.ExpiresInDays = days;
				(await Issue("admin", bad)).Error.Should().Be(RosterShareErrors.InvalidExpiry);
			}

			(await Issue("admin", Request(RosterShareKinds.DepartmentCalendar))).Token.ExpiresOnUtc.Should().BeNull("department feeds do not expire");

			link.Token.ExpiresOnUtc = DateTime.UtcNow.AddMinutes(-1);
			(await _service.ResolveAsync(link.PlainToken, RosterShareKinds.RosterLink)).Should().BeNull("expired");
			(await _service.RotateAsync(Dept, link.Token.RosterShareTokenId, "admin")).Error.Should().Be(RosterShareErrors.NotFound);
		}

		// ---------------------------------------------------------------- permission 152 and the group lock

		[Test]
		public async Task With_no_permission_row_only_department_admins_share_and_every_member_has_their_own_feed()
		{
			(await Issue("plain", Request(RosterShareKinds.DepartmentCalendar))).Error.Should().Be(RosterShareErrors.NotAllowed);
			(await Issue("holder", Request(RosterShareKinds.RosterLink))).Error.Should().Be(RosterShareErrors.NotAllowed);
			(await Issue("groupadmin", Request(RosterShareKinds.RosterLink, "Lobby", Station2))).Error.Should().Be(RosterShareErrors.NotAllowed);
			(await Issue("plain", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.MemberCalendar })).Success.Should().BeTrue();
			(await Issue("admin", Request(RosterShareKinds.DepartmentCalendar))).Success.Should().BeTrue();
			(await Issue("owner", Request(RosterShareKinds.DepartmentCalendar))).Error.Should().Be(RosterShareErrors.NotMember, "only current members act");

			var noRow = await _service.GetAccessAsync(Dept, "plain");
			noRow.CanShareAny.Should().BeFalse();
			ShiftSharingPermissionCatalog.Get(PermissionTypes.ShareShiftRosters).NoRowDefault.Should().Be(PermissionActions.DepartmentAdminsOnly);
		}

		[Test]
		public async Task Selected_roles_share_any_roster_when_not_locked_to_their_group()
		{
			_permission = new Permission
			{
				DepartmentId = Dept, PermissionType = (int)PermissionTypes.ShareShiftRosters, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = Medic.ToString()
			};

			(await Issue("holder", Request(RosterShareKinds.RosterLink))).Success.Should().BeTrue("department-wide (every group)");
			(await Issue("holder", Request(RosterShareKinds.RosterLink, "Other", Station1))).Success.Should().BeTrue();
			(await Issue("plain", Request(RosterShareKinds.RosterLink))).Error.Should().Be(RosterShareErrors.NotAllowed, "not in a selected role");
		}

		[Test]
		public async Task A_holder_locked_to_their_group_shares_and_manages_only_their_own_groups()
		{
			_permission = new Permission
			{
				DepartmentId = Dept, PermissionType = (int)PermissionTypes.ShareShiftRosters, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles,
				Data = Medic.ToString(), LockToGroup = true
			};

			(await Issue("locked", Request(RosterShareKinds.RosterLink))).Error.Should().Be(RosterShareErrors.GroupNotAllowed, "an empty scope is every group");
			(await Issue("locked", Request(RosterShareKinds.RosterLink, "Other", Station2))).Error.Should().Be(RosterShareErrors.GroupNotAllowed);
			(await Issue("locked", Request(RosterShareKinds.RosterLink, "Both", Station1, Station2))).Error.Should().Be(RosterShareErrors.GroupNotAllowed);
			var own = await Issue("locked", Request(RosterShareKinds.RosterLink, "Mine", Station1));
			own.Success.Should().BeTrue();
			(await Issue("locked", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.StationDisplay, Name = "Bay", Scope = new RosterShareScope { StationGroupId = Station2 } }))
				.Error.Should().Be(RosterShareErrors.GroupNotAllowed);

			var others = await Issue("admin", Request(RosterShareKinds.RosterLink, "Theirs", Station2));
			(await _service.RevokeAsync(Dept, others.Token.RosterShareTokenId, "locked")).Error.Should().Be(RosterShareErrors.NotAllowed);
			(await _service.RotateAsync(Dept, others.Token.RosterShareTokenId, "locked")).Error.Should().Be(RosterShareErrors.NotAllowed);
			(await _service.RevokeAsync(Dept, own.Token.RosterShareTokenId, "locked")).Success.Should().BeTrue();
		}

		[Test]
		public async Task Group_admins_with_the_lock_share_the_groups_they_administer()
		{
			_permission = new Permission
			{
				DepartmentId = Dept, PermissionType = (int)PermissionTypes.ShareShiftRosters, Action = (int)PermissionActions.DepartmentAndGroupAdmins, LockToGroup = true
			};

			(await Issue("groupadmin", Request(RosterShareKinds.DepartmentCalendar, "Station 2 feed", Station2))).Success.Should().BeTrue();
			(await Issue("groupadmin", Request(RosterShareKinds.DepartmentCalendar, "Station 1 feed", Station1))).Error.Should().Be(RosterShareErrors.GroupNotAllowed);
			(await Issue("plain", Request(RosterShareKinds.DepartmentCalendar, "Station 1 feed", Station1))).Error.Should().Be(RosterShareErrors.NotAllowed, "not a group admin");
		}

		[Test]
		public async Task Scopes_are_checked_against_the_department()
		{
			(await Issue("admin", Request(RosterShareKinds.RosterLink, "Theirs", ElsewhereGroup))).Error.Should().Be(RosterShareErrors.InvalidScope);
			(await Issue("admin", Request(RosterShareKinds.RosterLink, "  "))).Error.Should().Be(RosterShareErrors.InvalidName);
			(await Issue("admin", Request(RosterShareKinds.RosterLink, new string('x', RosterShareService.MaxNameLength + 1)))).Error.Should().Be(RosterShareErrors.InvalidName);
			(await Issue("admin", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.StationDisplay, Name = "Bay" })).Error.Should().Be(RosterShareErrors.InvalidStation);
			(await Issue("admin", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.StationDisplay, Name = "Bay", Scope = new RosterShareScope { StationGroupId = ElsewhereGroup } }))
				.Error.Should().Be(RosterShareErrors.InvalidStation);
			(await Issue("admin", new RosterShareRequest { DepartmentId = Dept, Kind = (RosterShareKinds)99, Name = "Bay" })).Error.Should().Be(RosterShareErrors.InvalidKind);

			var display = await Issue("admin", new RosterShareRequest
			{
				DepartmentId = Dept, Kind = RosterShareKinds.StationDisplay, Name = "Bay",
				Scope = new RosterShareScope { StationGroupId = Station2, GroupIds = new List<int> { Station1 }, ShiftIds = new List<int> { 4 }, ShowMap = true }
			});
			var scope = display.Token.Scope;
			scope.GroupIds.Should().Equal(Station2);
			scope.ShiftIds.Should().BeEmpty();
			scope.ShowMap.Should().BeFalse();

			var feed = await Issue("admin", new RosterShareRequest
			{
				DepartmentId = Dept, Kind = RosterShareKinds.DepartmentCalendar, Name = "Feed", Scope = new RosterShareScope { ShowMap = true, StationGroupId = Station1, DaysAhead = 500 }
			});
			feed.Token.Scope.ShowMap.Should().BeFalse();
			feed.Token.Scope.StationGroupId.Should().BeNull();
			feed.Token.Scope.DaysAhead.Should().Be(RosterShareScope.MaxDaysAhead);
		}

		// ---------------------------------------------------------------- module and flag

		[Test]
		public async Task Links_and_displays_need_the_workspace_flag_and_everything_needs_the_shifts_module()
		{
			var link = await Issue("admin", Request(RosterShareKinds.RosterLink));
			var feed = await Issue("admin", Request(RosterShareKinds.DepartmentCalendar));

			_workspaceOn = false;
			(await Issue("admin", Request(RosterShareKinds.RosterLink))).Error.Should().Be(RosterShareErrors.Disabled);
			(await Issue("admin", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.StationDisplay, Name = "Bay", Scope = new RosterShareScope { StationGroupId = Station1 } }))
				.Error.Should().Be(RosterShareErrors.Disabled);
			(await Issue("admin", Request(RosterShareKinds.DepartmentCalendar))).Success.Should().BeTrue("calendar feeds are SM1, not the workspace");
			(await _service.ResolveAsync(link.PlainToken, RosterShareKinds.RosterLink)).Should().BeNull();
			(await _service.ResolveAsync(feed.PlainToken, RosterShareKinds.DepartmentCalendar)).Should().NotBeNull();

			_shiftsOff = true;
			(await _service.ResolveAsync(feed.PlainToken, RosterShareKinds.DepartmentCalendar)).Should().BeNull();
			(await Issue("plain", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.MemberCalendar })).Error.Should().Be(RosterShareErrors.Disabled);
		}

		// ---------------------------------------------------------------- member removal

		[Test]
		public async Task Member_removal_revokes_the_members_calendar_and_keeps_the_department_tokens_they_made()
		{
			var feed = await Issue("leaver", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.MemberCalendar });
			_permission = new Permission
			{
				DepartmentId = Dept, PermissionType = (int)PermissionTypes.ShareShiftRosters, Action = (int)PermissionActions.DepartmentAdminsAndSelectRoles, Data = Medic.ToString()
			};
			_rolesOf["leaver"] = new List<PersonnelRole> { new PersonnelRole { PersonnelRoleId = Medic, DepartmentId = Dept } };
			var link = await Issue("leaver", Request(RosterShareKinds.RosterLink));
			link.Success.Should().BeTrue();
			_audits.Clear();

			(await _service.RevokeForMemberAsync(Dept, "leaver", "chief")).Should().Be(1);

			feed.Token.RevokedOnUtc.Should().NotBeNull();
			feed.Token.RevokedByUserId.Should().Be("chief");
			(await _service.ResolveAsync(feed.PlainToken, RosterShareKinds.MemberCalendar)).Should().BeNull();
			(await _service.ResolveAsync(link.PlainToken, RosterShareKinds.RosterLink)).Should().NotBeNull("department tokens belong to the department");
			var audit = _audits.Should().ContainSingle().Subject;
			audit.Type.Should().Be(AuditLogTypes.ShiftCalendarFeedTokenChanged);
			audit.UserId.Should().Be("chief");
			audit.After.Should().Contain("MemberRemoved");

			(await _service.RevokeForMemberAsync(Dept, "leaver", "chief")).Should().Be(0, "nothing left to revoke");
		}

		[Test]
		public async Task A_member_calendar_stops_as_soon_as_the_member_leaves_even_without_the_revoke()
		{
			var feed = await Issue("leaver", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.MemberCalendar });
			(await _service.ResolveAsync(feed.PlainToken, RosterShareKinds.MemberCalendar)).Should().NotBeNull();

			_members["leaver"].IsDeleted = true;
			(await _service.ResolveAsync(feed.PlainToken, RosterShareKinds.MemberCalendar)).Should().BeNull();
			_members["leaver"].IsDeleted = false;
			_members["leaver"].IsDisabled = true;
			(await _service.ResolveAsync(feed.PlainToken, RosterShareKinds.MemberCalendar)).Should().BeNull();
		}

		// ---------------------------------------------------------------- view counting

		[Test]
		public async Task Views_are_counted_per_department_local_day_and_summed_per_token()
		{
			var link = await Issue("admin", Request(RosterShareKinds.RosterLink));
			var display = await Issue("admin", new RosterShareRequest { DepartmentId = Dept, Kind = RosterShareKinds.StationDisplay, Name = "Bay", Scope = new RosterShareScope { StationGroupId = Station1 } });

			for (var i = 0; i < 3; i++)
				await _service.RecordViewAsync(link.Token, Metro);
			await _service.RecordViewAsync(display.Token, Metro);
			var today = DateTime.UtcNow.TimeConverter(Metro).Date;
			_views[(link.Token.RosterShareTokenId, today.AddDays(-2))] = new RosterShareView { RosterShareTokenId = link.Token.RosterShareTokenId, DepartmentId = Dept, Day = today.AddDays(-2), Views = 4 };
			_views[(link.Token.RosterShareTokenId, today.AddDays(-40))] = new RosterShareView { RosterShareTokenId = link.Token.RosterShareTokenId, DepartmentId = Dept, Day = today.AddDays(-40), Views = 100 };
			_views[(999, today)] = new RosterShareView { RosterShareTokenId = 999, DepartmentId = OtherDept, Day = today, Views = 50 };

			_views.Keys.Should().Contain((link.Token.RosterShareTokenId, today), "the department's local day, not the UTC date");
			var counts = await _service.GetViewCountsAsync(Dept, 30);
			counts[link.Token.RosterShareTokenId].Should().Be(7);
			counts[display.Token.RosterShareTokenId].Should().Be(1);
			counts.Should().NotContainKey(999);

			_viewsFail = true;
			Func<Task> count = () => _service.RecordViewAsync(link.Token, Metro);
			await count.Should().NotThrowAsync("a view count is best effort");
		}

		[Test]
		public void Audit_types_follow_the_kind_and_snapshots_never_carry_the_secret()
		{
			RosterShareService.AuditTypeFor(RosterShareKinds.MemberCalendar, "Created").Should().Be(AuditLogTypes.ShiftCalendarFeedTokenChanged);
			RosterShareService.AuditTypeFor(RosterShareKinds.DepartmentCalendar, "Revoked").Should().Be(AuditLogTypes.ShiftCalendarFeedTokenChanged);
			RosterShareService.AuditTypeFor(RosterShareKinds.RosterLink, "Created").Should().Be(AuditLogTypes.RosterShareLinkCreated);
			RosterShareService.AuditTypeFor(RosterShareKinds.RosterLink, "Rotated").Should().Be(AuditLogTypes.RosterShareLinkCreated);
			RosterShareService.AuditTypeFor(RosterShareKinds.RosterLink, "Revoked").Should().Be(AuditLogTypes.RosterShareLinkRevoked);
			RosterShareService.AuditTypeFor(RosterShareKinds.StationDisplay, "Created").Should().Be(AuditLogTypes.StationDisplayChanged);

			var token = new RosterShareToken { RosterShareTokenId = 4, Kind = (int)RosterShareKinds.RosterLink, TokenHash = "abcdef0123", TokenPrefix = "Zx9_Qw", Name = "Lobby" };
			RosterShareService.Snapshot(token, "Created").Should().Contain("Lobby").And.NotContain("abcdef0123").And.NotContain("Zx9_Qw");
		}
	}
}
