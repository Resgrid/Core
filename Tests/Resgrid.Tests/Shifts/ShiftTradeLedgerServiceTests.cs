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
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM4 trade ledger service: who may do what (department admins, Manage Trade Ledger 146 with its no-row default and group lock,
	/// members), recording a completed trade's sides once (idempotent), reversing them when the trade changes, forgiving, adjustments and
	/// their audit. Repositories are in memory; the ledger is append only.
	/// </summary>
	[TestFixture]
	public class ShiftTradeLedgerServiceTests
	{
		private const int Dept = 7;
		private const string Admin = "admin";
		private const string Requester = "requester";
		private const string Taker = "taker";
		private const string Other = "other";
		private const string GroupAdmin = "group-admin";

		private sealed class Fixture
		{
			public readonly List<ShiftTradeLedgerEntry> Rows = new List<ShiftTradeLedgerEntry>();
			public readonly Mock<IShiftTradeLedgerEntriesRepository> Entries = new Mock<IShiftTradeLedgerEntriesRepository>();
			public readonly Mock<IShiftTradePoliciesRepository> Policies = new Mock<IShiftTradePoliciesRepository>();
			public readonly Mock<IShiftsService> Shifts = new Mock<IShiftsService>();
			public readonly Mock<IDepartmentsService> Departments = new Mock<IDepartmentsService>();
			public readonly Mock<IDepartmentGroupsService> Groups = new Mock<IDepartmentGroupsService>();
			public readonly Mock<IPersonnelRolesService> Roles = new Mock<IPersonnelRolesService>();
			public readonly Mock<IPermissionsService> Permissions = new Mock<IPermissionsService>();
			public readonly Mock<IFeatureToggleService> Flags = new Mock<IFeatureToggleService>();
			public readonly Mock<IEventAggregator> Events = new Mock<IEventAggregator>();
			public readonly Mock<IShiftStaffingService> Staffing = new Mock<IShiftStaffingService>();
			public readonly Mock<IUnitOfWork> UnitOfWork = new Mock<IUnitOfWork>();
			/// <summary>Lock, commit, discard and audit in the order they happened.</summary>
			public readonly List<string> Log = new List<string>();
			/// <summary>Runs when a write takes the department's lock: what other writers committed while this one waited.</summary>
			public Action OnLock;
			public readonly ShiftTradeLedgerService Service;
			public Permission Permission;
			public bool Enabled = true;

			public Fixture()
			{
				Flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsTradeLedger, Dept, true, It.IsAny<IDictionary<string, string>>())).ReturnsAsync(() => Enabled);
				Departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, false)).ReturnsAsync((string userId, int departmentId, bool _) =>
					new DepartmentMember { UserId = userId, DepartmentId = departmentId, IsAdmin = userId == Admin });
				Departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync((Department)null);
				Groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, int>
				{
					[Requester] = 1, [Taker] = 1, [GroupAdmin] = 1, [Other] = 2
				});
				Groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember>
				{
					new DepartmentGroupMember { DepartmentId = Dept, DepartmentGroupId = 1, UserId = GroupAdmin, IsAdmin = true }
				});
				Roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
				Permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ManageShiftTradeLedger)).ReturnsAsync(() => Permission);

				Entries.Setup(e => e.GetForTradeAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int tradeId) => Rows.Where(r => r.ShiftSignupTradeId == tradeId).ToList());
				Entries.Setup(e => e.GetForMemberAsync(Dept, It.IsAny<string>())).ReturnsAsync((int _, string userId) =>
					Rows.Where(r => r.OwedByUserId == userId || r.OwedToUserId == userId).ToList());
				Entries.Setup(e => e.GetForDepartmentAsync(Dept)).ReturnsAsync(() => Rows.ToList());
				Entries.Setup(e => e.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rows.FirstOrDefault(r => r.ShiftTradeLedgerEntryId == id));
				Entries.Setup(e => e.AppendAsync(It.IsAny<ShiftTradeLedgerEntry>(), It.IsAny<CancellationToken>())).ReturnsAsync((ShiftTradeLedgerEntry entry, CancellationToken _) =>
				{
					var existing = Rows.FirstOrDefault(r => r.DepartmentId == entry.DepartmentId && r.EntryKey == entry.EntryKey);
					if (existing != null)
						return (existing, false);
					entry.ShiftTradeLedgerEntryId = Rows.Count + 1;
					Rows.Add(entry);
					return (entry, true);
				});

				Entries.Setup(e => e.LockDepartmentAsync(Dept, It.IsAny<CancellationToken>())).Returns(() =>
				{
					Log.Add("lock");
					OnLock?.Invoke();
					return Task.CompletedTask;
				});
				UnitOfWork.Setup(u => u.CommitChanges()).Callback(() => Log.Add("commit"));
				UnitOfWork.Setup(u => u.DiscardChanges()).Callback(() => Log.Add("discard"));
				Events.Setup(e => e.SendMessage(It.IsAny<AuditEvent>())).Callback(() => Log.Add("audit"));

				Service = new ShiftTradeLedgerService(Entries.Object, Policies.Object, Mock.Of<IShiftSignupTradeRepository>(), new Lazy<IShiftsService>(() => Shifts.Object),
					new Lazy<IShiftStaffingService>(() => Staffing.Object), Departments.Object, Groups.Object, Roles.Object, Permissions.Object,
					Flags.Object, Events.Object, UnitOfWork.Object);
			}

			public ShiftTradeLedgerEntry Debt(string owedBy, string owedTo, decimal hours)
			{
				var entry = new ShiftTradeLedgerEntry
				{
					ShiftTradeLedgerEntryId = Rows.Count + 1, DepartmentId = Dept, EntryKey = "w:seed:" + (Rows.Count + 1), Kind = (int)ShiftTradeLedgerEntryKinds.Worked,
					ShiftSignupTradeId = 900 + Rows.Count, Leg = (int)ShiftTradeLedgerLegs.Source, OwedByUserId = owedBy, OwedToUserId = owedTo,
					WorkDate = new DateTime(2026, 11, 2), StartsOnUtc = new DateTime(2026, 11, 2, 7, 0, 0), Hours = hours, OccurredOn = new DateTime(2026, 11, 3)
				};
				Rows.Add(entry);
				return entry;
			}

			/// <summary>A completed shift trade: the requester's 24-hour 07:00 shift on 2026-11-10 taken by <paramref name="taker"/>.</summary>
			public ShiftSignupTrade Trade(int id, string taker, bool complete = true)
			{
				var shift = new Shift { ShiftId = 3, DepartmentId = Dept, StartTime = "07:00", EndTime = "07:00", Hours = 24 };
				var source = new ShiftSignup { ShiftSignupId = 30, ShiftId = 3, UserId = Requester, ShiftDay = new DateTime(2026, 11, 10), Shift = shift };
				var trade = new ShiftSignupTrade
				{
					ShiftSignupTradeId = id, SourceShiftSignupId = 30, SourceShiftSignup = source, UserId = taker, DepartmentId = Dept,
					ApprovalPending = !complete
				};
				Shifts.Setup(s => s.GetShiftTradeByIdAsync(id)).ReturnsAsync(trade);
				return trade;
			}
		}

		// ---------------------------------------------------------------- access

		[Test]
		public async Task Access_DepartmentAdmin_ManagesAndEditsRules()
		{
			var f = new Fixture();
			var access = await f.Service.GetAccessAsync(Dept, Admin);

			access.CanManage.Should().BeTrue();
			access.CanEditRules.Should().BeTrue();
			access.CanManageMember(Other).Should().BeTrue();
		}

		[Test]
		public async Task Access_NoRow_GroupAdminsManageTheirOwnGroupOnly()
		{
			var f = new Fixture();

			var groupAdmin = await f.Service.GetAccessAsync(Dept, GroupAdmin);
			groupAdmin.CanManage.Should().BeTrue();
			groupAdmin.LockedToGroup.Should().BeTrue();
			groupAdmin.CanEditRules.Should().BeFalse();
			groupAdmin.CanManageMember(Requester).Should().BeTrue();
			groupAdmin.CanManageMember(Other).Should().BeFalse();
			groupAdmin.CanManagePair(Requester, Other).Should().BeTrue();

			var member = await f.Service.GetAccessAsync(Dept, Requester);
			member.IsMember.Should().BeTrue();
			member.CanManage.Should().BeFalse();
		}

		[Test]
		public async Task Access_FlagOff_NothingIsAllowed()
		{
			var f = new Fixture { Enabled = false };
			var access = await f.Service.GetAccessAsync(Dept, Admin);

			access.Enabled.Should().BeFalse();
			access.CanManage.Should().BeFalse();
			access.CanEditRules.Should().BeFalse();
			(await f.Service.GetMemberLedgerAsync(Dept, Admin, Admin)).Should().BeNull();
		}

		[Test]
		public async Task MemberLedger_SelfAlways_OthersOnlyForManagers()
		{
			var f = new Fixture();
			f.Debt(Requester, Taker, 24m);

			(await f.Service.GetMemberLedgerAsync(Dept, Requester, Requester)).HoursOwed.Should().Be(24m);
			(await f.Service.GetMemberLedgerAsync(Dept, Taker, Taker)).HoursOwedToMember.Should().Be(24m);
			(await f.Service.GetMemberLedgerAsync(Dept, Requester, Taker)).Should().BeNull();
			(await f.Service.GetMemberLedgerAsync(Dept, Requester, Admin)).Should().NotBeNull();
			(await f.Service.GetDepartmentLedgerAsync(Dept, Taker)).Should().BeNull();
			(await f.Service.GetDepartmentLedgerAsync(Dept, Admin)).Members.Should().HaveCount(2);
		}

		// ---------------------------------------------------------------- sync

		[Test]
		public async Task Sync_CompletedTrade_RecordsTheSideOnce()
		{
			var f = new Fixture();
			f.Trade(41, Taker);

			(await f.Service.SyncTradeAsync(Dept, 41, Admin)).Should().Be(1);
			(await f.Service.SyncTradeAsync(Dept, 41, Admin)).Should().Be(0);

			var row = f.Rows.Should().ContainSingle().Subject;
			row.Kind.Should().Be((int)ShiftTradeLedgerEntryKinds.Worked);
			row.Leg.Should().Be((int)ShiftTradeLedgerLegs.Source);
			row.OwedByUserId.Should().Be(Requester);
			row.OwedToUserId.Should().Be(Taker);
			row.Hours.Should().Be(24m);
			row.WorkDate.Should().Be(new DateTime(2026, 11, 10));
			row.EntryKey.Should().Be("w:41:1:0");
			row.DueOn.Should().BeNull();
		}

		[Test]
		public async Task Sync_RepaymentWindow_SetsTheDueDate()
		{
			var f = new Fixture();
			f.Policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(new ShiftTradePolicy { DepartmentId = Dept, RepaymentDays = 30 });
			f.Trade(41, Taker);

			await f.Service.SyncTradeAsync(Dept, 41, Admin);

			f.Rows.Single().DueOn.Should().Be(new DateTime(2026, 12, 10));
		}

		[Test]
		public async Task Sync_PendingTrade_RecordsNothing()
		{
			var f = new Fixture();
			f.Trade(41, Taker, complete: false);

			(await f.Service.SyncTradeAsync(Dept, 41, Admin)).Should().Be(0);
			f.Rows.Should().BeEmpty();
		}

		[Test]
		public async Task Sync_TakerChanged_ReversesAndRecordsTheNewTaker()
		{
			var f = new Fixture();
			f.Trade(41, Taker);
			await f.Service.SyncTradeAsync(Dept, 41, Admin);

			f.Trade(41, Other);
			(await f.Service.SyncTradeAsync(Dept, 41, Admin)).Should().Be(2);

			f.Rows.Should().HaveCount(3);
			f.Rows[1].Kind.Should().Be((int)ShiftTradeLedgerEntryKinds.Reversed);
			f.Rows[1].RelatedEntryId.Should().Be(f.Rows[0].ShiftTradeLedgerEntryId);
			f.Rows[2].OwedToUserId.Should().Be(Other);
			f.Rows[2].EntryKey.Should().Be("w:41:1:1");
			(await f.Service.GetHoursOwedAsync(Dept, Requester)).Should().Be(24m);
		}

		/// <summary>The trade's shift, now 24 hours, was 12 hours (07:00-19:00) when the side was recorded.</summary>
		private static ShiftTradeLedgerEntry RecordedAtTwelveHours(Fixture f, ShiftSignupTrade trade)
		{
			var day = trade.SourceShiftSignup.ShiftDay;
			var row = f.Debt(Requester, Taker, 12m);
			row.ShiftSignupTradeId = trade.ShiftSignupTradeId;
			row.ShiftSignupId = trade.SourceShiftSignupId;
			row.WorkDate = day.Date;
			row.StartsOnUtc = day.Date.AddHours(7);
			row.EndsOnUtc = day.Date.AddHours(19);
			return row;
		}

		[Test]
		public async Task Sync_AFinishedDay_KeepsItsRecordedHours_WhenTheShiftsTimesChange()
		{
			var f = new Fixture();
			var trade = f.Trade(41, Taker);
			trade.SourceShiftSignup.ShiftDay = DateTime.UtcNow.Date.AddDays(-3);
			RecordedAtTwelveHours(f, trade);

			(await f.Service.SyncTradeAsync(Dept, 41, null)).Should().Be(0);

			f.Rows.Should().ContainSingle().Which.Hours.Should().Be(12m);

			// Another taker is a different trade of the day: that still reverses and records.
			f.Trade(41, Other).SourceShiftSignup.ShiftDay = DateTime.UtcNow.Date.AddDays(-3);
			(await f.Service.SyncTradeAsync(Dept, 41, null)).Should().Be(2);
		}

		[Test]
		public async Task Sync_AnUpcomingDay_FollowsTheShiftsNewTimes()
		{
			var f = new Fixture();
			var trade = f.Trade(41, Taker);
			trade.SourceShiftSignup.ShiftDay = DateTime.UtcNow.Date.AddDays(5);
			RecordedAtTwelveHours(f, trade);

			(await f.Service.SyncTradeAsync(Dept, 41, null)).Should().Be(2);

			f.Rows.Last().Hours.Should().Be(24m);
			(await f.Service.GetHoursOwedAsync(Dept, Requester)).Should().Be(24m);
		}

		[Test]
		public async Task Sync_RecordsTheDaysOwnHours_NotTheShiftsCurrentOnes()
		{
			var f = new Fixture();
			var trade = f.Trade(41, Taker);
			var day = trade.SourceShiftSignup.ShiftDay;
			f.Shifts.Setup(s => s.GetShiftByIdAsync(3)).ReturnsAsync(new Shift
			{
				ShiftId = 3, DepartmentId = Dept, StartTime = "07:00", EndTime = "07:00", Hours = 24,
				Days = new List<ShiftDay> { new ShiftDay { ShiftDayId = 9, ShiftId = 3, Day = day, StartsOnUtc = day.AddHours(7), EndsOnUtc = day.AddHours(19) } }
			});

			await f.Service.SyncTradeAsync(Dept, 41, null);
			f.Rows.Should().ContainSingle().Which.Hours.Should().Be(12m);

			// Assigned only the last four hours of the day: that is what was traded.
			trade.SourceShiftSignup.AssignedStartsOnUtc = day.AddHours(15);
			trade.SourceShiftSignup.AssignedEndsOnUtc = day.AddHours(19);
			(await f.Service.GetTradeLegsAsync(trade)).Single().Hours.Should().Be(4m);
		}

		[Test]
		public async Task Sync_TradeGone_ReversesItsRows()
		{
			var f = new Fixture();
			f.Trade(41, Taker);
			await f.Service.SyncTradeAsync(Dept, 41, Admin);
			f.Shifts.Setup(s => s.GetShiftTradeByIdAsync(41)).ReturnsAsync((ShiftSignupTrade)null);

			await f.Service.SyncTradeAsync(Dept, 41, null);

			f.Rows.Last().Kind.Should().Be((int)ShiftTradeLedgerEntryKinds.Reversed);
			(await f.Service.GetHoursOwedAsync(Dept, Requester)).Should().Be(0m);
		}

		[Test]
		public async Task Sync_TradeOfAnotherDepartment_WritesNothing()
		{
			var f = new Fixture();
			var trade = f.Trade(41, Taker);
			trade.SourceShiftSignup.Shift.DepartmentId = Dept + 1;

			(await f.Service.SyncTradeAsync(Dept, 41, Admin)).Should().Be(0);
			f.Rows.Should().BeEmpty();
		}

		// ---------------------------------------------------------------- forgive and adjust

		[Test]
		public async Task Forgive_TheMemberOwed_MayForgive_TheDebtorMayNot()
		{
			var f = new Fixture();
			var debt = f.Debt(Requester, Taker, 24m);

			(await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, 4m, Requester)).Error.Should().Be(ShiftTradeLedgerErrors.NotAllowed);
			(await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, 30m, Taker)).Error.Should().Be(ShiftTradeLedgerErrors.HoursInvalid);

			var part = await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, 4m, Taker);
			part.Succeeded.Should().BeTrue();
			part.Value.Kind.Should().Be((int)ShiftTradeLedgerEntryKinds.Forgiven);
			part.Value.EntryKey.Should().Be("f:" + debt.ShiftTradeLedgerEntryId + ":0");

			var rest = await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, null, Taker);
			rest.Value.Hours.Should().Be(20m);
			(await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, null, Taker)).Error.Should().Be(ShiftTradeLedgerErrors.NothingOwed);
			(await f.Service.GetHoursOwedAsync(Dept, Requester)).Should().Be(0m);

			// The creditor forgiving their own hours is not audited.
			f.Events.Verify(e => e.SendMessage(It.IsAny<AuditEvent>()), Times.Never);
		}

		[Test]
		public async Task Forgive_OnBehalf_IsAudited()
		{
			var f = new Fixture();
			var debt = f.Debt(Requester, Taker, 24m);

			(await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, null, Admin)).Succeeded.Should().BeTrue();

			f.Events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.ShiftTradeLedgerAdjusted)), Times.Once);
		}

		[Test]
		public async Task Adjust_ManagersOnly_WithAReason_Audited_AndReversible()
		{
			var f = new Fixture();

			(await f.Service.AdjustAsync(Dept, Requester, Taker, 6m, ShiftTradeAdjustmentReasons.CarriedOver, null, Taker)).Error.Should().Be(ShiftTradeLedgerErrors.NotAllowed);
			(await f.Service.AdjustAsync(Dept, Requester, Requester, 6m, ShiftTradeAdjustmentReasons.CarriedOver, null, Admin)).Error.Should().Be(ShiftTradeLedgerErrors.MembersInvalid);
			(await f.Service.AdjustAsync(Dept, Requester, Taker, 0m, ShiftTradeAdjustmentReasons.CarriedOver, null, Admin)).Error.Should().Be(ShiftTradeLedgerErrors.HoursInvalid);
			(await f.Service.AdjustAsync(Dept, Requester, Taker, 6m, (ShiftTradeAdjustmentReasons)99, null, Admin)).Error.Should().Be(ShiftTradeLedgerErrors.ReasonInvalid);

			var adjusted = await f.Service.AdjustAsync(Dept, Requester, Taker, 6m, ShiftTradeAdjustmentReasons.CarriedOver, new DateTime(2026, 10, 1), Admin);
			adjusted.Succeeded.Should().BeTrue();
			adjusted.Value.ReasonCode.Should().Be((int)ShiftTradeAdjustmentReasons.CarriedOver);
			(await f.Service.GetHoursOwedAsync(Dept, Requester)).Should().Be(6m);

			(await f.Service.ReverseAdjustmentAsync(Dept, adjusted.Value.ShiftTradeLedgerEntryId, Taker)).Error.Should().Be(ShiftTradeLedgerErrors.NotAllowed);
			(await f.Service.ReverseAdjustmentAsync(Dept, adjusted.Value.ShiftTradeLedgerEntryId, Admin)).Succeeded.Should().BeTrue();
			(await f.Service.GetHoursOwedAsync(Dept, Requester)).Should().Be(0m);

			f.Events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.ShiftTradeLedgerAdjusted)), Times.Exactly(2));
		}

		[Test]
		public async Task ReverseAdjustment_WorkedRowsFollowTheirTrade()
		{
			var f = new Fixture();
			var debt = f.Debt(Requester, Taker, 24m);

			(await f.Service.ReverseAdjustmentAsync(Dept, debt.ShiftTradeLedgerEntryId, Admin)).Error.Should().Be(ShiftTradeLedgerErrors.NotFound);
		}

		// ---------------------------------------------------------------- rules

		[Test]
		public async Task SavePolicy_DepartmentAdminsOnly_Validated_Audited()
		{
			var f = new Fixture();
			f.Policies.Setup(p => p.InsertAsync(It.IsAny<ShiftTradePolicy>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ShiftTradePolicy p, CancellationToken _, bool __) => p);

			(await f.Service.SavePolicyAsync(new ShiftTradePolicy { DepartmentId = Dept }, GroupAdmin)).Error.Should().Be(ShiftTradeLedgerErrors.NotAllowed);
			var invalid = await f.Service.SavePolicyAsync(new ShiftTradePolicy { DepartmentId = Dept, MaxOpenRequests = 0, RepaymentDays = 0 }, Admin);
			invalid.Errors.Should().BeEquivalentTo("max_open_invalid", "repayment_days_invalid");

			var saved = await f.Service.SavePolicyAsync(new ShiftTradePolicy { DepartmentId = Dept, MaxOpenRequests = 2, RepaymentDays = 60 }, Admin);
			saved.Succeeded.Should().BeTrue();
			saved.Value.UpdatedByUserId.Should().Be(Admin);
			f.Events.Verify(e => e.SendMessage(It.Is<AuditEvent>(a => a.Type == AuditLogTypes.ShiftTradeRulesChanged)), Times.Once);
		}

		[Test]
		public async Task CheckRequest_UsesTheLedgersHoursOwed_AndFailsOpenWhenOff()
		{
			var f = new Fixture();
			f.Policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(new ShiftTradePolicy { DepartmentId = Dept, MaxHoursOwed = 12 });
			f.Debt(Requester, Taker, 24m);

			(await f.Service.CheckRequestAsync(Dept, Requester, null, 0)).Should().Be(ShiftActionErrors.TradeHoursOwedLimit);
			(await f.Service.CheckRequestAsync(Dept, Taker, null, 0)).Should().Be(ShiftActionErrors.None);

			f.Enabled = false;
			(await f.Service.CheckRequestAsync(Dept, Requester, null, 0)).Should().Be(ShiftActionErrors.None);
		}

		// ---------------------------------------------------------------- serialized writes (one writer per department at a time)

		[Test]
		public async Task Sync_writes_under_the_departments_lock_and_a_settled_trade_takes_none()
		{
			var f = new Fixture();
			f.Trade(41, Taker);

			await f.Service.SyncTradeAsync(Dept, 41, Admin);
			await f.Service.SyncTradeAsync(Dept, 41, Admin);

			f.Log.Should().Equal("lock", "commit");
		}

		[Test]
		public async Task Sync_decides_from_the_trade_and_its_rows_as_they_are_once_it_holds_the_lock()
		{
			// The first look sees no rows and the old taker. While the sync waits for the lock a sweep records the old taker and the trade is
			// re-picked. Under the lock the sync sees both: it reverses the sweep's row and records the new taker in the next generation.
			var f = new Fixture();
			f.Trade(41, Taker);
			f.OnLock = () =>
			{
				f.OnLock = null;
				f.Rows.Add(new ShiftTradeLedgerEntry
				{
					ShiftTradeLedgerEntryId = f.Rows.Count + 1, DepartmentId = Dept, EntryKey = "w:41:1:0", Kind = (int)ShiftTradeLedgerEntryKinds.Worked,
					ShiftSignupTradeId = 41, Leg = (int)ShiftTradeLedgerLegs.Source, OwedByUserId = Requester, OwedToUserId = Taker,
					WorkDate = new DateTime(2026, 11, 10), StartsOnUtc = new DateTime(2026, 11, 10, 7, 0, 0), Hours = 24m, OccurredOn = new DateTime(2026, 11, 10)
				});
				f.Trade(41, Other);
			};

			(await f.Service.SyncTradeAsync(Dept, 41, Admin)).Should().Be(2);

			f.Rows.Should().HaveCount(3);
			f.Rows[1].Kind.Should().Be((int)ShiftTradeLedgerEntryKinds.Reversed);
			f.Rows[1].RelatedEntryId.Should().Be(1);
			f.Rows[2].OwedToUserId.Should().Be(Other);
			f.Rows[2].EntryKey.Should().Be("w:41:1:1");
			(await f.Service.GetHoursOwedAsync(Dept, Requester)).Should().Be(24m);
		}

		[Test]
		public async Task A_write_that_fails_under_the_lock_is_discarded()
		{
			var f = new Fixture();
			f.Trade(41, Taker);
			f.Entries.Setup(e => e.AppendAsync(It.IsAny<ShiftTradeLedgerEntry>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));

			Func<Task> sync = () => f.Service.SyncTradeAsync(Dept, 41, Admin);

			await sync.Should().ThrowAsync<InvalidOperationException>();
			f.Log.Should().Equal("lock", "discard");
		}

		[Test]
		public async Task Forgive_checks_the_amount_against_what_is_owed_once_it_holds_the_lock()
		{
			// The taker repays the 8 hours (a trade the other way) while the forgiveness waits for the lock: nothing is left to forgive, and no
			// Forgiven row is written that would leave the taker owing 8 hours that were already repaid.
			var f = new Fixture();
			var debt = f.Debt(Requester, Taker, 8m);
			f.OnLock = () =>
			{
				f.OnLock = null;
				f.Debt(Taker, Requester, 8m);
			};

			(await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, null, Taker)).Error.Should().Be(ShiftTradeLedgerErrors.NothingOwed);

			f.Rows.Should().NotContain(r => r.Kind == (int)ShiftTradeLedgerEntryKinds.Forgiven);
			(await f.Service.GetHoursOwedAsync(Dept, Taker)).Should().Be(0m);
			(await f.Service.GetHoursOwedAsync(Dept, Requester)).Should().Be(0m);
		}

		[Test]
		public async Task Forgive_whose_key_another_write_took_reports_the_change_and_is_not_audited()
		{
			var f = new Fixture();
			var debt = f.Debt(Requester, Taker, 8m);
			var theirs = new ShiftTradeLedgerEntry
			{
				ShiftTradeLedgerEntryId = 99, DepartmentId = Dept, EntryKey = "f:" + debt.ShiftTradeLedgerEntryId + ":0", Kind = (int)ShiftTradeLedgerEntryKinds.Forgiven,
				RelatedEntryId = debt.ShiftTradeLedgerEntryId, OwedByUserId = Requester, OwedToUserId = Taker, Hours = 2m
			};
			f.Entries.Setup(e => e.AppendAsync(It.Is<ShiftTradeLedgerEntry>(x => x.Kind == (int)ShiftTradeLedgerEntryKinds.Forgiven), It.IsAny<CancellationToken>()))
				.ReturnsAsync((theirs, false));

			var outcome = await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, 3m, Admin);

			outcome.Succeeded.Should().BeFalse();
			outcome.Error.Should().Be(ShiftTradeLedgerErrors.Changed);
			outcome.Value.Should().BeNull();
			f.Events.Verify(e => e.SendMessage(It.IsAny<AuditEvent>()), Times.Never);
		}

		[Test]
		public async Task Forgive_on_behalf_is_audited_after_its_row_is_committed()
		{
			var f = new Fixture();
			var debt = f.Debt(Requester, Taker, 8m);

			(await f.Service.ForgiveAsync(Dept, debt.ShiftTradeLedgerEntryId, 2m, Admin)).Succeeded.Should().BeTrue();

			f.Log.Should().Equal("lock", "commit", "audit");
		}

		[Test]
		public async Task Adjustments_and_their_reversal_are_written_under_the_lock_and_audited_after_commit()
		{
			var f = new Fixture();

			var adjusted = await f.Service.AdjustAsync(Dept, Requester, Taker, 6m, ShiftTradeAdjustmentReasons.CarriedOver, null, Admin);
			(await f.Service.ReverseAdjustmentAsync(Dept, adjusted.Value.ShiftTradeLedgerEntryId, Admin)).Succeeded.Should().BeTrue();

			f.Log.Should().Equal("lock", "commit", "audit", "lock", "commit", "audit");
		}

		// ---------------------------------------------------------------- approval projection

		/// <summary>The requester's 8-hour 07:00 shift on 2026-11-10 swapped for the taker's 12-hour 07:00 shift on 2026-11-12: the taker then owes 4.</summary>
		private static ShiftSignupTrade Swap(Fixture f, int id)
		{
			var mine = new Shift { ShiftId = 3, DepartmentId = Dept, StartTime = "07:00", EndTime = "15:00" };
			var theirs = new Shift { ShiftId = 4, DepartmentId = Dept, StartTime = "07:00", EndTime = "19:00" };
			var trade = new ShiftSignupTrade
			{
				ShiftSignupTradeId = id, DepartmentId = Dept, UserId = Taker, ApprovalPending = true,
				SourceShiftSignupId = 30, SourceShiftSignup = new ShiftSignup { ShiftSignupId = 30, ShiftId = 3, UserId = Requester, ShiftDay = new DateTime(2026, 11, 10), Shift = mine },
				TargetShiftSignupId = 31, TargetShiftSignup = new ShiftSignup { ShiftSignupId = 31, ShiftId = 4, UserId = Taker, ShiftDay = new DateTime(2026, 11, 12), Shift = theirs }
			};
			f.Shifts.Setup(s => s.GetShiftTradeByIdAsync(id)).ReturnsAsync(trade);
			return trade;
		}

		[Test]
		public async Task Approval_projection_never_offsets_a_debt_to_one_member_with_a_credit_from_another()
		{
			// The requester owes Other 8 hours. The swap leaves the taker owing the requester 4. The ledger still has the requester owing 8 (a
			// credit from the taker does not repay Other), so a 6-hour threshold holds the pick for an approver.
			var f = new Fixture();
			f.Policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(new ShiftTradePolicy { DepartmentId = Dept, ApprovalAboveHoursOwed = 6m });
			f.Debt(Requester, Other, 8m);

			(await f.Service.NeedsApprovalAsync(Swap(f, 42), false)).Should().BeTrue();
		}

		[Test]
		public async Task Approval_projection_offsets_the_swap_against_a_debt_to_the_same_member()
		{
			// The requester owes the taker 8 hours; the swap adds 8 owed and 12 back, so the requester owes the taker 4: under the threshold.
			var f = new Fixture();
			f.Policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(new ShiftTradePolicy { DepartmentId = Dept, ApprovalAboveHoursOwed = 6m });
			f.Debt(Requester, Taker, 8m);

			(await f.Service.NeedsApprovalAsync(Swap(f, 42), false)).Should().BeFalse();
		}

		[Test]
		public async Task Approval_projection_counts_an_already_recorded_trade_once()
		{
			var f = new Fixture();
			f.Policies.Setup(p => p.GetForDepartmentAsync(Dept)).ReturnsAsync(new ShiftTradePolicy { DepartmentId = Dept, ApprovalAboveHoursOwed = 30m });
			var trade = f.Trade(41, Taker);
			await f.Service.SyncTradeAsync(Dept, 41, Admin);

			// 24 hours owed for this very trade: projecting it again replaces its row (a re-pick reverses it), never adds the same 24 again.
			(await f.Service.NeedsApprovalAsync(trade, false)).Should().BeFalse();
		}

		// ---------------------------------------------------------------- reads

		[Test]
		public async Task Trade_rows_are_shown_row_by_row_so_a_former_taker_never_sees_the_new_pair()
		{
			var f = new Fixture();
			f.Trade(41, Taker);
			await f.Service.SyncTradeAsync(Dept, 41, Admin);
			f.Trade(41, Other);
			await f.Service.SyncTradeAsync(Dept, 41, Admin);

			(await f.Service.GetTradeEntriesAsync(Dept, 41, Taker)).Should().HaveCount(2).And.OnlyContain(r => r.OwedToUserId == Taker);
			(await f.Service.GetTradeEntriesAsync(Dept, 41, Other)).Should().ContainSingle().Which.OwedToUserId.Should().Be(Other);
			(await f.Service.GetTradeEntriesAsync(Dept, 41, Requester)).Should().HaveCount(3);
		}

		[Test]
		public async Task Export_reads_the_members_rows_while_the_ledger_is_off_and_after_they_left()
		{
			var f = new Fixture { Enabled = false };
			f.Debt(Requester, Taker, 24m);
			f.Debt(Taker, Other, 5m);
			f.Departments.Setup(d => d.GetDepartmentMemberAsync(Requester, Dept, false)).ReturnsAsync((DepartmentMember)null);

			(await f.Service.GetMemberLedgerAsync(Dept, Requester, Requester)).Should().BeNull();
			var export = await f.Service.GetMemberLedgerForExportAsync(Dept, Requester);
			export.HoursOwed.Should().Be(24m);
			export.History.Should().ContainSingle().Which.OwedToUserId.Should().Be(Taker);
			(await f.Service.GetMemberLedgerForExportAsync(Dept, " ")).Should().BeNull();

			var section = new ShiftTradeLedgerGdprExportSection(f.Service);
			(await section.BuildAsync(Requester, Dept)).Should().NotBeOfType<List<object>>();
			(await section.BuildAsync("nobody", Dept)).Should().BeOfType<List<object>>().Which.Should().BeEmpty();
		}

		[Test]
		public async Task A_static_shift_trade_over_the_fall_back_hour_counts_its_real_hours()
		{
			// 05:30-06:30 UTC on 2026-11-01 is 01:30 EDT to 01:30 EST: both local ends read the same, but an hour was worked.
			var f = new Fixture();
			var eastern = new Department { DepartmentId = Dept, TimeZone = "Eastern Standard Time" };
			f.Departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(eastern);
			var startUtc = new DateTime(2026, 11, 1, 5, 30, 0, DateTimeKind.Utc);
			var workshift = new Workshift { WorkshiftId = "ws", DepartmentId = Dept, Name = "Night", Start = startUtc, End = startUtc.AddHours(1) };
			var staffing = ShiftStaffingService.FromWorkshiftDay(workshift, new WorkshiftDay { WorkshiftDayId = "wsd", WorkshiftId = "ws", Day = startUtc }, null, null,
				new ShiftStaffingService.UnitLookups(), eastern, null);
			staffing.Start.Should().Be(staffing.End);
			f.Staffing.Setup(s => s.GetWorkshiftDayStaffingAsync("wsd")).ReturnsAsync(staffing);

			var legs = await f.Service.GetTradeLegsAsync(new ShiftSignupTrade
			{
				ShiftSignupTradeId = 43, DepartmentId = Dept, WorkshiftDayId = "wsd", SourceUserId = Requester, UserId = Taker
			});

			var leg = legs.Should().ContainSingle().Subject;
			leg.Hours.Should().Be(1m);
			leg.StartsOnUtc.Should().Be(startUtc);
			leg.EndsOnUtc.Should().Be(startUtc.AddHours(1));
			leg.WorkDate.Should().Be(new DateTime(2026, 11, 1));
		}
	}
}
