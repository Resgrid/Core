using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.ShiftBids;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// PR #602 review fixes (fork A2) to the SM8 seniority list: the seniority and service-start reads page within the store's 5,000-row limit and
	/// read every page (a failed service-start read fails the order instead of dropping the dates); a rank change commits with the seniority
	/// write and its audit, and the audit's before state is read under the department lock; a new rank commits with its audit; deleting a rank
	/// clears every holder (deleted members too), deletes the rank checked and audits in one transaction; member caches clear after commit.
	/// </summary>
	[TestFixture]
	public class ShiftBidSeniorityPr602A2Tests
	{
		private const int Dept = 7;
		private const string Admin = "admin";
		private const string Ann = "ann";
		private const string Ben = "ben";
		private const string Cal = "cal";

		private sealed class Clock : TimeProvider
		{
			public DateTime Now;
			public override DateTimeOffset GetUtcNow() => new DateTimeOffset(Now);
		}

		private Pr602A2PageCappedRows _rows;
		private Clock _clock;
		private List<string> _events;
		private List<AuditLog> _audits;
		private List<DepartmentMember> _members;
		private List<DepartmentMember> _allMembers;
		private Mock<IDepartmentsService> _departments;
		private Mock<IRanksRepository> _ranks;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IUnitOfWork> _uow;
		private ShiftBidService _sut;

		private static ShiftBidActor As(string user) => new ShiftBidActor { DepartmentId = Dept, UserId = user };

		[SetUp]
		public void SetUp()
		{
			_rows = new Pr602A2PageCappedRows();
			_clock = new Clock { Now = new DateTime(2027, 1, 5, 17, 0, 0, DateTimeKind.Utc) };
			_events = new List<string>();
			_audits = new List<AuditLog>();
			_rows.Inner.OnLock = () => { _events.Add("lock"); return Task.CompletedTask; };

			_members = new[] { Admin, Ann, Ben, Cal }.Select(u => new DepartmentMember { UserId = u, DepartmentId = Dept, IsAdmin = u == Admin }).ToList();
			_allMembers = _members.ToList();
			_departments = new Mock<IDepartmentsService>();
			_departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "Eastern Standard Time" });
			_departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>()))
				.ReturnsAsync((string user, int _, bool _) => _members.FirstOrDefault(m => m.UserId == user));
			_departments.Setup(d => d.GetAllMembersForDepartmentAsync(Dept)).ReturnsAsync(() => _members.ToList());
			_departments.Setup(d => d.GetAllMembersForDepartmentIncludingDeletedAsync(Dept)).ReturnsAsync(() => _allMembers.ToList());
			_departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept))
				.ReturnsAsync(() => _members.Select(m => new PersonName { UserId = m.UserId, FirstName = "First", LastName = m.UserId }).ToList());
			_departments.Setup(d => d.SaveDepartmentMemberAsync(It.IsAny<DepartmentMember>(), It.IsAny<CancellationToken>()))
				.Callback((DepartmentMember m, CancellationToken _) => _events.Add("member:" + m.UserId + ":" + (m.RankId?.ToString() ?? "none")))
				.ReturnsAsync((DepartmentMember m, CancellationToken _) => m);
			_departments.Setup(d => d.InvalidateDepartmentMemberInCache(It.IsAny<string>(), Dept)).Callback((string user, int _) => _events.Add("invalidate:" + user));
			_departments.Setup(d => d.InvalidateAllDepartmentsCache(Dept)).Callback(() => _events.Add("invalidate-all")).ReturnsAsync(true);

			var workforcePro = new Mock<IWorkforceProAccessService>();
			workforcePro.Setup(w => w.GetAccessAsync(Dept)).ReturnsAsync(new WorkforceProAccess
			{
				DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 1, PackSize = 25,
				SeatHolderUserIds = new HashSet<string>(new[] { Admin }, StringComparer.OrdinalIgnoreCase)
			});
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceBids, Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });

			_ranks = new Mock<IRanksRepository>();
			_ranks.Setup(r => r.GetAllByDepartmentIdAsync(Dept)).ReturnsAsync(new List<Rank>
			{
				new Rank { RankId = 1, DepartmentId = Dept, Name = "Captain", SortWeight = 1 }, new Rank { RankId = 2, DepartmentId = Dept, Name = "Firefighter", SortWeight = 2 }
			});
			_ranks.Setup(r => r.GetByIdAsync(It.IsAny<object>())).ReturnsAsync((object id) => (int)id is 1 or 2
				? new Rank { RankId = (int)id, DepartmentId = Dept, Name = (int)id == 1 ? "Captain" : "Firefighter", SortWeight = (int)id }
				: null);

			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback((AuditLog log, CancellationToken _, bool _) => { _events.Add("audit"); _audits.Add(log); })
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);

			_uow = new Mock<IUnitOfWork>();
			_uow.Setup(u => u.CommitChanges()).Callback(() => _events.Add("commit"));
			_uow.Setup(u => u.DiscardChanges()).Callback(() => _events.Add("discard"));

			var businessOps = new Mock<IBusinessOperationsAccessService>();
			_sut = new ShiftBidService(_rows, workforcePro.Object, flags.Object, new Mock<IPermissionsService>().Object, _departments.Object, new Mock<IDepartmentGroupsService>().Object,
				new Mock<IPersonnelRolesService>().Object, _ranks.Object, _uow.Object, _audit.Object, new Mock<IEventAggregator>().Object,
				new Lazy<ITimeOffService>(() => new Mock<ITimeOffService>().Object), new Lazy<IShiftsService>(() => new Mock<IShiftsService>().Object),
				new Lazy<IShiftRotationService>(() => new Mock<IShiftRotationService>().Object), new Lazy<IShiftPositionsService>(() => new Mock<IShiftPositionsService>().Object),
				new Lazy<ILaborRulesService>(() => new Mock<ILaborRulesService>().Object), new Lazy<IBusinessOperationsAccessService>(() => businessOps.Object),
				new Mock<IWorkforceWorkerRepository>().Object, new Mock<IWorkforceEmploymentRepository>().Object, new Lazy<ICommunicationService>(() => new Mock<ICommunicationService>().Object),
				new Mock<IDepartmentSettingsService>().Object, new Mock<IUserProfileService>().Object, _clock);

			Seniority(Ann, 2008);
			Seniority(Ben, 2012);
			Seniority(Cal, 2015);
		}

		private void Seniority(string user, int year, DateTime? createdOn = null) =>
			_rows.Inner.All.Add(new WorkforceMemberSeniority
			{
				Id = "sen-" + user, DepartmentId = Dept, UserId = user, SeniorityDate = new DateTime(year, 4, 1), CreatedOn = createdOn ?? _clock.Now, UpdatedOn = _clock.Now
			});

		/// <summary>More rows than one page, all older than the members' own rows, so a single-page read would miss every member's row.</summary>
		private void FillFirstPage<T>(Func<int, T> make) where T : WorkforceRow
		{
			for (var i = 0; i <= Pr602A2PageCappedRows.MaxPage; i++)
				_rows.Inner.All.Add(make(i));
		}

		private static async Task<ShiftBidException> Refused(Func<Task> action)
		{
			try { await action(); }
			catch (ShiftBidException ex) { return ex; }
			throw new AssertionException("expected a ShiftBidException");
		}

		private int At(string evt) => _events.IndexOf(evt);

		// ---------------------------------------------------------------- CR165 / CR167: paged reads

		[Test]
		public async Task The_seniority_list_reads_every_page_within_the_store_limit()
		{
			FillFirstPage(i => new WorkforceMemberSeniority
			{
				Id = "old-" + i, DepartmentId = Dept, UserId = "former-" + i, SeniorityDate = new DateTime(1990, 1, 1), CreatedOn = _clock.Now.AddYears(-5), UpdatedOn = _clock.Now
			});

			var list = await _sut.GetSeniorityListAsync(As(Admin));

			list.Members.Select(m => m.Standing.UserId).Should().Equal(Ann, Ben, Cal, Admin);
			list.Members.Take(3).Select(m => m.EnteredDate).Should().Equal(new DateTime(2008, 4, 1), new DateTime(2012, 4, 1), new DateTime(2015, 4, 1));
			var pages = _rows.Pages.Where(p => p.Type == typeof(WorkforceMemberSeniority)).ToList();
			pages.Should().HaveCountGreaterThan(1, "the rows past the first 5,000 are read on the next page");
			pages.Should().OnlyContain(p => p.Take <= Pr602A2PageCappedRows.MaxPage);
		}

		[Test]
		public async Task A_seniority_edit_in_a_large_department_saves_and_returns_the_member()
		{
			FillFirstPage(i => new WorkforceMemberSeniority
			{
				Id = "old-" + i, DepartmentId = Dept, UserId = "former-" + i, SeniorityDate = new DateTime(1990, 1, 1), CreatedOn = _clock.Now.AddYears(-5), UpdatedOn = _clock.Now
			});

			var saved = await _sut.SaveSeniorityAsync(As(Admin), new SeniorityEditInput { UserId = Cal, SeniorityDate = new DateTime(2005, 6, 1) });

			saved.Standing.Position.Should().Be(1, "the reload after the save reads every page instead of failing a saved edit");
			saved.EnteredDate.Should().Be(new DateTime(2005, 6, 1));
		}

		[Test]
		public async Task Service_starts_past_the_first_page_place_members_without_an_entered_date()
		{
			const string Dan = "dan";
			_members.Add(new DepartmentMember { UserId = Dan, DepartmentId = Dept });
			FillFirstPage(i => new WorkforcePayMember
			{
				Id = "pay-old-" + i, DepartmentId = Dept, UserId = "former-" + i, ServiceStartDate = new DateTime(1990, 1, 1), CreatedOn = _clock.Now.AddYears(-5), UpdatedOn = _clock.Now
			});
			_rows.Inner.All.Add(new WorkforcePayMember { Id = "pay-dan", DepartmentId = Dept, UserId = Dan, ServiceStartDate = new DateTime(2010, 3, 1), CreatedOn = _clock.Now, UpdatedOn = _clock.Now });

			var order = await _sut.GetSeniorityOrderAsync(Dept, new[] { Ben, Dan, Ann });

			order.Select(s => s.UserId).Should().Equal(Ann, Dan, Ben);
			var dan = order.Single(s => s.UserId == Dan);
			dan.SeniorityDate.Should().Be(new DateTime(2010, 3, 1));
			dan.DateSource.Should().Be(SeniorityDateSources.ServiceStart);
			_rows.Pages.Where(p => p.Type == typeof(WorkforcePayMember)).Should().HaveCountGreaterThan(1).And.OnlyContain(p => p.Take <= Pr602A2PageCappedRows.MaxPage);
		}

		[Test]
		public void A_failed_service_start_read_fails_the_order_instead_of_dropping_the_dates()
		{
			_rows.FailPage = (type, _) => type == typeof(WorkforcePayMember) ? new InvalidOperationException("The pay store is unreachable.") : null;

			Assert.ThrowsAsync<InvalidOperationException>(() => _sut.GetSeniorityOrderAsync(Dept, new[] { Ann, Ben }));
		}

		// ---------------------------------------------------------------- CR166 / CR087: the seniority edit

		[Test]
		public async Task A_rank_change_commits_with_the_seniority_write_and_its_audit_and_clears_caches_after_commit()
		{
			await _sut.SaveSeniorityAsync(As(Admin), new SeniorityEditInput { UserId = Ann, RankId = 1, SeniorityDate = new DateTime(2008, 4, 1), ListNumber = 3 });

			At("lock").Should().BeGreaterThanOrEqualTo(0);
			At("member:ann:1").Should().BeGreaterThan(At("lock"), "the rank is written inside the transaction");
			At("audit").Should().BeGreaterThan(At("member:ann:1"));
			At("commit").Should().BeGreaterThan(At("audit"));
			At("invalidate:ann").Should().BeGreaterThan(At("commit"), "the member's cached row is cleared once the rank is committed");
			_events.Should().NotContain("discard");
			_rows.Inner.Of<WorkforceMemberSeniority>().Single(s => s.UserId == Ann).ListNumber.Should().Be(3);
		}

		[Test]
		public async Task A_failed_audit_rolls_the_rank_back_with_the_seniority_write()
		{
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("audit store down"));

			Assert.ThrowsAsync<InvalidOperationException>(() =>
				_sut.SaveSeniorityAsync(As(Admin), new SeniorityEditInput { UserId = Ann, RankId = 1, SeniorityDate = new DateTime(2009, 4, 1) }));

			At("member:ann:1").Should().BeGreaterThan(At("lock"), "the rank write is part of the transaction the failure discards");
			_events.Should().Contain("discard").And.NotContain("commit");
			_events.Should().NotContain(e => e.StartsWith("invalidate", StringComparison.Ordinal), "nothing committed, so no after-commit step runs");
			await Task.CompletedTask;
		}

		[Test]
		public async Task The_audit_records_the_state_read_under_the_lock()
		{
			// Another edit lands Y (2009) between this edit's request and its lock; the audit says Y → Z, not X → Z.
			var landed = false;
			_rows.Inner.OnLock = async () =>
			{
				if (landed) return;
				landed = true;
				var row = _rows.Inner.Of<WorkforceMemberSeniority>().Single(s => s.UserId == Ann);
				row.SeniorityDate = new DateTime(2009, 4, 1);
				row.Revision++;
				await _rows.Inner.UpdateAsync(row);
			};

			await _sut.SaveSeniorityAsync(As(Admin), new SeniorityEditInput { UserId = Ann, SeniorityDate = new DateTime(2011, 4, 1) });

			var data = JObject.Parse(_audits.Single(a => a.LogType == (int)AuditLogTypes.WorkforceSeniorityChanged).Data);
			data["Before"]["SeniorityDate"].Value<DateTime>().Should().Be(new DateTime(2009, 4, 1));
			data["After"]["SeniorityDate"].Value<DateTime>().Should().Be(new DateTime(2011, 4, 1));
		}

		// ---------------------------------------------------------------- CR086: a new rank

		[Test]
		public async Task A_new_rank_and_its_audit_commit_together()
		{
			_ranks.Setup(r => r.SaveOrUpdateAsync(It.IsAny<Rank>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback(() => _events.Add("rank")).ReturnsAsync((Rank r, CancellationToken _, bool _) => { r.RankId = 9; return r; });

			var saved = await _sut.SaveRankAsync(As(Admin), new RankInput { Name = "Lieutenant", SortOrder = 2 });

			saved.RankId.Should().Be(9);
			At("rank").Should().BeGreaterThan(At("lock"));
			At("audit").Should().BeGreaterThan(At("rank"));
			At("commit").Should().BeGreaterThan(At("audit"));
		}

		[Test]
		public void A_new_rank_whose_audit_fails_is_discarded()
		{
			_ranks.Setup(r => r.SaveOrUpdateAsync(It.IsAny<Rank>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback(() => _events.Add("rank")).ReturnsAsync((Rank r, CancellationToken _, bool _) => { r.RankId = 9; return r; });
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ThrowsAsync(new InvalidOperationException("audit store down"));

			Assert.ThrowsAsync<InvalidOperationException>(() => _sut.SaveRankAsync(As(Admin), new RankInput { Name = "Lieutenant", SortOrder = 2 }));

			At("rank").Should().BeGreaterThan(At("lock"), "the insert is inside the transaction");
			_events.Should().Contain("discard").And.NotContain("commit");
		}

		// ---------------------------------------------------------------- CR164: deleting a rank

		[Test]
		public async Task Deleting_a_rank_clears_every_holder_deletes_and_audits_in_one_transaction()
		{
			_members.Single(m => m.UserId == Ann).RankId = 1;
			_members.Single(m => m.UserId == Ben).RankId = 2;
			_allMembers.Add(new DepartmentMember { UserId = "gone", DepartmentId = Dept, IsDeleted = true, RankId = 1 });
			_ranks.Setup(r => r.DeleteAsync(It.IsAny<Rank>(), It.IsAny<CancellationToken>())).Callback(() => _events.Add("delete")).ReturnsAsync(true);

			await _sut.DeleteRankAsync(As(Admin), 1);

			_events.Should().Contain(new[] { "member:ann:none", "member:gone:none" }, "a deleted member's row still references the rank");
			_events.Should().NotContain(e => e.StartsWith("member:ben", StringComparison.Ordinal));
			At("member:ann:none").Should().BeGreaterThan(At("lock"));
			At("member:gone:none").Should().BeGreaterThan(At("lock"));
			At("delete").Should().BeGreaterThan(Math.Max(At("member:ann:none"), At("member:gone:none")));
			At("audit").Should().BeGreaterThan(At("delete"));
			At("commit").Should().BeGreaterThan(At("audit"));
			At("invalidate:ann").Should().BeGreaterThan(At("commit"));
			At("invalidate:gone").Should().BeGreaterThan(At("commit"));
			_departments.Verify(d => d.GetAllMembersForDepartmentAsync(Dept), Times.Never, "the plan-limited, cached list misses holders");
		}

		[Test]
		public async Task A_rank_delete_that_removes_nothing_rolls_the_holders_back_and_writes_no_audit()
		{
			_members.Single(m => m.UserId == Ann).RankId = 1;
			_ranks.Setup(r => r.DeleteAsync(It.IsAny<Rank>(), It.IsAny<CancellationToken>())).Callback(() => _events.Add("delete")).ReturnsAsync(false);

			var refused = await Refused(() => _sut.DeleteRankAsync(As(Admin), 1));

			refused.StatusCode.Should().Be(404);
			At("member:ann:none").Should().BeGreaterThan(At("lock"), "the holder's update is inside the transaction the refusal discards");
			_events.Should().Contain("discard").And.NotContain("commit").And.NotContain("audit");
			_events.Should().NotContain(e => e.StartsWith("invalidate", StringComparison.Ordinal));
		}

		[Test]
		public async Task A_rank_delete_whose_delete_throws_discards_the_holder_updates()
		{
			_members.Single(m => m.UserId == Ann).RankId = 1;
			_ranks.Setup(r => r.DeleteAsync(It.IsAny<Rank>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("FK_dbo.DepartmentMembers_dbo.Ranks_RankId"));

			Assert.ThrowsAsync<InvalidOperationException>(() => _sut.DeleteRankAsync(As(Admin), 1));

			_events.Should().Contain("discard").And.NotContain("commit").And.NotContain("audit");
			await Task.CompletedTask;
		}
	}
}
