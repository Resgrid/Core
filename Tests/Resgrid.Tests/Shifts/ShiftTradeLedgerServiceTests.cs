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

				Service = new ShiftTradeLedgerService(Entries.Object, Policies.Object, Mock.Of<IShiftSignupTradeRepository>(), new Lazy<IShiftsService>(() => Shifts.Object),
					new Lazy<IShiftStaffingService>(() => Mock.Of<IShiftStaffingService>()), Departments.Object, Groups.Object, Roles.Object, Permissions.Object,
					Flags.Object, Events.Object);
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
	}
}
