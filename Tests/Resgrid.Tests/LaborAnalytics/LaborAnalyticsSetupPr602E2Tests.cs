using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.LaborAnalytics;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Model.WorkforcePay;
using Resgrid.Services;
using Resgrid.Tests.Services;

namespace Resgrid.Tests.LaborAnalytics
{
	/// <summary>
	/// PR #602 review fixes (fork E2) to the SM9 labor analytics setup writes: a metadata-only budget edit leaves the sealed columns as an ADP sweep
	/// left them; the audit row commits (or rolls back) with its change; a change must name its Revision; the funding source a tag goes to is read
	/// under the department lock; a new source is checked as the active source it becomes; a tag outlives no time entry (untag by id, the source's
	/// delete clears tags whose entry is gone, and the rebuild helper removes an entry's tags); a saved report is deleted as it stands under the
	/// lock; and a reversed saved range is checked for length the way the report reads it.
	/// </summary>
	[TestFixture]
	public class LaborAnalyticsSetupPr602E2Tests
	{
		private const int Dept = 62;
		private const string Admin = "admin-user";   // department admin: View labor analytics and Manage pay setup by default
		private const string Lead = "lead-user";     // group admin of Station 1: Approve timecards, no manage right
		private const int Station1 = 10;
		private const string Grant = "grant-token";

		private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero); }

		private ShiftLogRows _rows;
		private DateTime _created;
		private Mock<IProtectedReadService> _read;
		private Mock<IProtectedWriteService> _write;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IUnitOfWork> _uow;
		private List<AuditLog> _audits;
		private List<string> _steps;

		[SetUp]
		public void SetUp()
		{
			_rows = new ShiftLogRows();
			_created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
			_audits = new List<AuditLog>();
			_steps = new List<string>();
			_audit = new Mock<IAuditLogsRepository>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback((AuditLog log, CancellationToken _, bool _) => { _audits.Add(log); _steps.Add("audit"); })
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			_uow = new Mock<IUnitOfWork>();
			_uow.Setup(u => u.CommitChanges()).Callback(() => _steps.Add("commit"));
			_uow.Setup(u => u.DiscardChanges()).Callback(() => _steps.Add("discard"));
			_read = new Mock<IProtectedReadService>();
			_write = new Mock<IProtectedWriteService>();
			// Budgets: sealed to "rgdp:" + base64, unsealed only under the test grant.
			_write.Setup(w => w.PrepareRecordsEntityWriteAsync(It.IsAny<int>(), It.IsAny<WorkforceLaborBudget>(), It.IsAny<WorkforceLaborBudget>(), It.IsAny<string>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceLaborBudget, string> Get, Action<WorkforceLaborBudget, string> Set)>>(), It.IsAny<Action>(), It.IsAny<string>(),
					It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
				.Callback((int _, WorkforceLaborBudget budget, WorkforceLaborBudget _, string _, IReadOnlyDictionary<string, (Func<WorkforceLaborBudget, string> Get, Action<WorkforceLaborBudget, string> Set)> fields,
					Action mark, string _, string _, bool _, CancellationToken _) =>
				{
					foreach (var field in fields.Values) field.Set(budget, Seal(field.Get(budget)));
					mark();
				})
				.ReturnsAsync(ProtectedWriteResult.Allowed(true));
			_read.Setup(r => r.ResolveRecordsEntitiesForReadAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<(WorkforceLaborBudget Entity, string RowKey)>>(),
					It.IsAny<IReadOnlyDictionary<string, (Func<WorkforceLaborBudget, string> Get, Action<WorkforceLaborBudget, string> Set)>>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.Callback((int _, IReadOnlyList<(WorkforceLaborBudget Entity, string RowKey)> rows, IReadOnlyDictionary<string, (Func<WorkforceLaborBudget, string> Get, Action<WorkforceLaborBudget, string> Set)> fields,
					string grant, string _, CancellationToken _) =>
				{
					foreach (var (budget, _) in rows)
						foreach (var field in fields.Values)
						{
							var value = field.Get(budget);
							if (value == null || !value.StartsWith(ProtectedDataEnvelope.Prefix, StringComparison.Ordinal)) continue;
							field.Set(budget, grant == Grant ? Encoding.UTF8.GetString(Convert.FromBase64String(value.Substring(ProtectedDataEnvelope.Prefix.Length))) : ProtectedDataEnvelope.RedactionValue);
						}
				})
				.ReturnsAsync(new ProtectedReadResult());
		}

		private static string Seal(string plain) => ProtectedDataEnvelope.Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));

		private LaborAnalyticsService Analytics()
		{
			var workforcePro = new Mock<IWorkforceProAccessService>();
			workforcePro.Setup(a => a.GetAccessAsync(Dept)).ReturnsAsync(() => new WorkforceProAccess
			{
				DepartmentId = Dept, Offered = true, State = WorkforceProSubscriptionStates.Active, Packs = 1, PackSize = 25,
				SeatHolderUserIds = new HashSet<string>(new[] { Admin, Lead }, StringComparer.OrdinalIgnoreCase)
			});
			var flags = new Mock<IFeatureToggleService>();
			flags.Setup(f => f.EvaluateFreshAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new FeatureFlagEvaluation { IsEnabled = true });
			var departments = new Mock<IDepartmentsService>();
			departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(() => new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" });
			departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string user, int department, bool _) =>
				new DepartmentMember { UserId = user, DepartmentId = department, IsAdmin = user == Admin });
			var station1 = new DepartmentGroup
			{
				DepartmentGroupId = Station1, DepartmentId = Dept, Name = "Station 1",
				Members = new List<DepartmentGroupMember> { new DepartmentGroupMember { DepartmentGroupId = Station1, DepartmentId = Dept, UserId = Lead, IsAdmin = true } }
			};
			var groups = new Mock<IDepartmentGroupsService>();
			groups.Setup(g => g.GetAllGroupsForDepartmentAsync(Dept)).ReturnsAsync(() => new List<DepartmentGroup> { station1 });
			groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) => user == Lead ? station1 : null);
			return new LaborAnalyticsService(new Lazy<IWorkforcePayService>(() => new Mock<IWorkforcePayService>().Object), _rows, workforcePro.Object, flags.Object,
				new Mock<IPermissionsService>().Object, departments.Object, groups.Object, new Mock<IPersonnelRolesService>().Object, new Mock<IUserProfileService>().Object,
				new Lazy<ITimeOffService>(() => new Mock<ITimeOffService>().Object), new Lazy<IRosterService>(() => new Mock<IRosterService>().Object),
				new Lazy<IShiftPositionsService>(() => new Mock<IShiftPositionsService>().Object), new Mock<IStaffingVacanciesRepository>().Object, _audit.Object, _uow.Object,
				new Lazy<IProtectedReadService>(() => _read.Object), new Lazy<IProtectedWriteService>(() => _write.Object), new Clock());
		}

		private static WorkforcePayActor As(string user, string grant = null) => new WorkforcePayActor { DepartmentId = Dept, UserId = user, GrantToken = grant, IpAddress = "10.0.0.9", UserAgent = "tests" };

		private T Add<T>(T row) where T : WorkforceRow
		{
			row.Id ??= Guid.NewGuid().ToString("D");
			row.DepartmentId = Dept;
			row.CreatedOn = _created = _created.AddSeconds(1);
			row.CreatedBy = Admin;
			_rows.All.Add(row);
			return row;
		}

		private WorkforceFundingSource Source(string name, bool archived = false) =>
			Add(new WorkforceFundingSource { Name = name, Kind = (int)FundingSourceKinds.Grant, IsArchived = archived, Revision = 1 });

		private WorkforceTimeEntry Entry() => Add(new WorkforceTimeEntry { TimecardId = "card-1", UserId = Lead, WorkDate = new DateTime(2026, 11, 2), Hours = 4m, Revision = 1 });

		private WorkforceFundingTag Tag(WorkforceFundingSource source, string entryId) =>
			Add(new WorkforceFundingTag { FundingSourceId = source.Id, TimeEntryId = entryId, TimecardId = "card-1", UserId = Lead, WorkDate = new DateTime(2026, 11, 2) });

		private static async Task<LaborAnalyticsException> Refused(Func<Task> call)
		{
			try { await call(); }
			catch (LaborAnalyticsException ex) { return ex; }
			throw new AssertionException("Expected a LaborAnalyticsException.");
		}

		private static LaborBudgetInput Budget(decimal? amount = 5000m) => new LaborBudgetInput
		{
			Name = "FY27 overtime", StartDate = new DateTime(2026, 11, 1), EndDate = new DateTime(2027, 10, 31), OvertimeAmount = amount, OvertimeHours = 200m, Note = "Council approved"
		};

		// ---------------------------------------------------------------- CR058: a metadata-only budget edit never writes the sealed columns

		[Test]
		public async Task Budget_AMetadataOnlyEdit_KeepsTheSealedColumnsAnAdpSweepWroteAfterTheEditReadTheRow()
		{
			var plain = JsonConvert.SerializeObject(new LaborBudgetContent { OvertimeAmount = 5000m, OvertimeHours = 200m });
			var stored = Add(new WorkforceLaborBudget
			{
				Name = "FY27 overtime", StartDate = new DateTime(2026, 11, 1), EndDate = new DateTime(2027, 10, 31), Content = plain, IsProtected = false, Revision = 1
			});
			var analytics = Analytics();
			// The ADP sweep seals the row after the edit read it: Content and IsProtected change, Revision does not.
			_rows.OnLock = () =>
			{
				stored.Content = Seal(plain);
				stored.IsProtected = true;
				return Task.CompletedTask;
			};

			var input = Budget(null);
			input.Id = stored.Id;
			input.Name = "FY27 overtime (revised)";
			input.Revision = 1;
			await analytics.SaveBudgetAsync(As(Admin), input);

			var after = _rows.Of<WorkforceLaborBudget>().Single();
			after.Name.Should().Be("FY27 overtime (revised)");
			after.Revision.Should().Be(2);
			after.Content.Should().Be(Seal(plain), "the edit carried no amount, so the envelope the sweep wrote stays");
			after.IsProtected.Should().BeTrue();
		}

		[Test]
		public async Task Budget_AnEditWithANewAmount_StillSealsAndWritesTheFigures()
		{
			var analytics = Analytics();
			await analytics.SaveBudgetAsync(As(Admin, Grant), Budget());
			var stored = _rows.Of<WorkforceLaborBudget>().Single();

			var input = Budget(7500m);
			input.Id = stored.Id;
			input.Revision = stored.Revision;
			await analytics.SaveBudgetAsync(As(Admin, Grant), input);

			var after = _rows.Of<WorkforceLaborBudget>().Single();
			after.IsProtected.Should().BeTrue();
			after.Content.Should().StartWith(ProtectedDataEnvelope.Prefix).And.NotBe(stored.Content);
			(await analytics.GetBudgetAsync(As(Admin, Grant), stored.Id)).OvertimeAmount.Should().Be(7500m);
		}

		[Test]
		public async Task TheDefaultKeepColumnsUpdate_RefusesRevisionAndUnknownColumns()
		{
			var budget = Add(new WorkforceLaborBudget { Name = "B", Revision = 1 });
			IWorkforceRowRepository rows = _rows;

			await FluentActions.Awaiting(() => rows.UpdateKeepingColumnsAsync(budget, 1, new[] { "Revision" })).Should().ThrowAsync<ArgumentException>();
			await FluentActions.Awaiting(() => rows.UpdateKeepingColumnsAsync(budget, 1, new[] { "NoSuchColumn" })).Should().ThrowAsync<ArgumentException>();
			(await rows.UpdateKeepingColumnsAsync(new WorkforceLaborBudget { Id = "missing", DepartmentId = Dept }, 1, new[] { "Content" })).Should().BeFalse();
		}

		// ---------------------------------------------------------------- CR060: the audit row commits with its change

		[Test]
		public async Task Writes_AuditInsideTheirTransaction_BeforeTheCommit()
		{
			var analytics = Analytics();

			await analytics.SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource { Name = "SAFER grant", Kind = (int)FundingSourceKinds.Grant });
			await analytics.SaveBudgetAsync(As(Admin, Grant), Budget());

			_steps.Should().Equal("audit", "commit", "audit", "commit");
		}

		[Test]
		public async Task AFailedAudit_RollsTheChangeBack_SoARetryCannotCreateASecondRow()
		{
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.Callback(() => _steps.Add("audit")).ThrowsAsync(new InvalidOperationException("audit store down"));
			var analytics = Analytics();

			await FluentActions.Awaiting(() => analytics.SaveBudgetAsync(As(Admin, Grant), Budget())).Should().ThrowAsync<InvalidOperationException>();

			_steps.Should().Equal("audit", "discard");
			_uow.Verify(u => u.CommitChanges(), Times.Never());
		}

		// ---------------------------------------------------------------- CR061: a change names its Revision

		[Test]
		public async Task AChangeWithoutItsRevision_IsRefused_ACreateNeedsNone()
		{
			var source = Source("SAFER grant");
			var analytics = Analytics();

			var refused = await Refused(() => analytics.SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource
			{
				Id = source.Id, Name = "SAFER grant (renamed)", Kind = (int)FundingSourceKinds.Grant, Revision = 0
			}));
			refused.StatusCode.Should().Be(400);
			refused.Code.Should().Be("InvalidInput");
			refused.Errors.Should().Equal("Revision");
			_rows.Of<WorkforceFundingSource>().Single().Name.Should().Be("SAFER grant");

			(await Refused(() => analytics.SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource
			{
				Id = source.Id, Name = "SAFER grant (renamed)", Kind = (int)FundingSourceKinds.Grant, Revision = 7
			}))).Code.Should().Be("Conflict");

			var saved = await analytics.SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource
			{
				Id = source.Id, Name = "SAFER grant (renamed)", Kind = (int)FundingSourceKinds.Grant, Revision = 1
			});
			saved.Revision.Should().Be(2);
			(await analytics.SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource { Name = "FEMA", Kind = (int)FundingSourceKinds.Grant })).Revision.Should().Be(1);

			await analytics.SaveBudgetAsync(As(Admin, Grant), Budget());
			var budget = _rows.Of<WorkforceLaborBudget>().Single();
			var edit = Budget(null);
			edit.Id = budget.Id;
			(await Refused(() => analytics.SaveBudgetAsync(As(Admin), edit))).Errors.Should().Equal("Revision");

			var report = await analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput { Name = "OT", ViewKey = LaborAnalyticsViews.OvertimeSpend });
			(await Refused(() => analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput { Id = report.Id, Name = "OT 2", ViewKey = LaborAnalyticsViews.OvertimeSpend })))
				.Errors.Should().Equal("Revision");
		}

		// ---------------------------------------------------------------- CR147: a new source is checked as the active source it becomes

		[Test]
		public async Task ANewSourceSentAsArchived_IsStillCheckedForAnActiveNameClash_AndIsCreatedActive()
		{
			Source("SAFER grant");
			var analytics = Analytics();

			(await Refused(() => analytics.SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource { Name = "safer grant", Kind = (int)FundingSourceKinds.Grant, IsArchived = true })))
				.Code.Should().Be("FundingSourceExists");

			var created = await analytics.SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource { Name = "FEMA", Kind = (int)FundingSourceKinds.Grant, IsArchived = true });
			created.IsArchived.Should().BeFalse("a source is created active");
		}

		[Test]
		public async Task AnArchivedSource_KeepsItsNameWhenEditedAndStaysArchived()
		{
			Source("SAFER grant");
			var old = Source("SAFER grant", archived: true);

			var saved = await Analytics().SaveFundingSourceAsync(As(Admin), new WorkforceFundingSource
			{
				Id = old.Id, Name = "SAFER grant", Kind = (int)FundingSourceKinds.Grant, Reference = "EMW-2024-FF-01234", IsArchived = true, Revision = 1
			});

			saved.IsArchived.Should().BeTrue();
			saved.Reference.Should().Be("EMW-2024-FF-01234");
		}

		// ---------------------------------------------------------------- CR059: the source is checked under the department lock

		[Test]
		public async Task Tagging_ReadsTheSourceUnderTheLock_SoAnArchiveOrDeleteThatLandsFirstIsSeen()
		{
			var entry = Entry();
			var archivedMeanwhile = Source("SAFER grant");
			var deletedMeanwhile = Source("FEMA");
			var analytics = Analytics();

			_rows.OnLock = () => { _rows.All.OfType<WorkforceFundingSource>().Single(s => s.Id == archivedMeanwhile.Id).IsArchived = true; return Task.CompletedTask; };
			(await Refused(() => analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = archivedMeanwhile.Id, EntryIds = new List<string> { entry.Id } })))
				.Code.Should().Be("FundingSourceArchived");

			_rows.OnLock = () => { _rows.All.RemoveAll(r => r.Id == deletedMeanwhile.Id); return Task.CompletedTask; };
			(await Refused(() => analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = deletedMeanwhile.Id, EntryIds = new List<string> { entry.Id } })))
				.Code.Should().Be("FundingSourceNotFound");

			_rows.Of<WorkforceFundingTag>().Should().BeEmpty();
			_steps.Should().NotContain("commit");
		}

		// ---------------------------------------------------------------- CR149: a tag outlives no time entry

		[Test]
		public async Task ATagWhoseEntryIsGone_CanBeRemovedById_ButNotTaggedOrMoved()
		{
			var source = Source("SAFER grant");
			var other = Source("FEMA");
			Tag(source, "gone-entry");
			var analytics = Analytics();

			(await Refused(() => analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = other.Id, EntryIds = new List<string> { "gone-entry" } })))
				.Code.Should().Be("TimeEntryNotFound");

			var removed = await analytics.TagEntriesAsync(As(Admin), new LaborTagInput { FundingSourceId = null, EntryIds = new List<string> { "gone-entry", "never-tagged" } });

			removed.Untagged.Should().Be(1);
			removed.Unchanged.Should().Be(1);
			_rows.Of<WorkforceFundingTag>().Should().BeEmpty();
		}

		[Test]
		public async Task DeletingASource_ClearsTagsWhoseEntryIsGone_ButRefusesWhileALiveEntryIsTagged()
		{
			var orphaned = Source("SAFER grant");
			Tag(orphaned, "gone-1");
			Tag(orphaned, "gone-2");
			var inUse = Source("FEMA");
			Tag(inUse, Entry().Id);
			Tag(inUse, "gone-3");
			var analytics = Analytics();

			(await Refused(() => analytics.DeleteFundingSourceAsync(As(Admin), inUse.Id))).Code.Should().Be("FundingSourceInUse");
			_rows.Of<WorkforceFundingTag>().Count(t => t.FundingSourceId == inUse.Id).Should().Be(2, "a refused delete removes nothing");

			await analytics.DeleteFundingSourceAsync(As(Admin), orphaned.Id);

			_rows.Of<WorkforceFundingSource>().Select(s => s.Id).Should().Equal(inUse.Id);
			_rows.Of<WorkforceFundingTag>().Should().OnlyContain(t => t.FundingSourceId == inUse.Id);
			_audits.Last().Data.Should().Contain("\"OrphanTagsRemoved\":2");
		}

		[Test]
		public async Task TheRebuildHelper_RemovesTheTagsOfADeletedEntry()
		{
			var source = Source("SAFER grant");
			var entry = Entry();
			Tag(source, entry.Id);
			var other = Entry();
			Tag(source, other.Id);

			(await LaborAnalyticsService.RemoveFundingTagsForEntryAsync(_rows, Dept, entry.Id)).Should().Be(1);

			_rows.Of<WorkforceFundingTag>().Select(t => t.TimeEntryId).Should().Equal(other.Id);
			(await LaborAnalyticsService.RemoveFundingTagsForEntryAsync(_rows, Dept, null)).Should().Be(0);
		}

		// ---------------------------------------------------------------- CR148: a saved report is deleted as it stands under the lock

		[Test]
		public async Task DeletingAPrivateReport_ThatWasSharedMeanwhile_IsJudgedAsShared()
		{
			var analytics = Analytics();
			var mine = await analytics.SaveReportAsync(As(Lead), new LaborSavedReportInput { Name = "My station OT", ViewKey = LaborAnalyticsViews.OvertimeSpend });
			// A manager shares it (a newer revision) after the delete read it as private, before the delete takes the lock.
			_rows.OnLock = () =>
			{
				var stored = _rows.All.OfType<WorkforceLaborSavedReport>().Single();
				stored.IsShared = true;
				stored.Revision = 2;
				return Task.CompletedTask;
			};

			(await Refused(() => analytics.DeleteSavedReportAsync(As(Lead), mine.Id))).Code.Should().Be("PermissionRequired");

			_rows.Of<WorkforceLaborSavedReport>().Should().ContainSingle();
			_audits.Should().NotContain(a => a.Data.Contains("deleted"));
		}

		[Test]
		public async Task DeletingASavedReport_IsAuditedWithItsCurrentState()
		{
			var analytics = Analytics();
			var shared = await analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput { Name = "Department OT", ViewKey = LaborAnalyticsViews.OvertimeSpend, IsShared = true });

			await analytics.DeleteSavedReportAsync(As(Admin), shared.Id);

			_rows.Of<WorkforceLaborSavedReport>().Should().BeEmpty();
			_audits.Last().Data.Should().Contain("\"Shared\":true").And.Contain("deleted");
			(await Refused(() => analytics.DeleteSavedReportAsync(As(Admin), shared.Id))).Code.Should().Be("SavedReportNotFound");
		}

		// ---------------------------------------------------------------- CR146: a reversed range is as long either way round

		[Test]
		public async Task ASavedReport_WithAReversedRangeLongerThanTheReportReads_IsRefused_AShortReversedOneSaves()
		{
			var analytics = Analytics();

			var refused = await Refused(() => analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput
			{
				Name = "Long", ViewKey = LaborAnalyticsViews.OvertimeSpend, Filter = new LaborReportFilter { From = new DateTime(2025, 1, 1), To = new DateTime(2000, 1, 1) }
			}));
			refused.Code.Should().Be("SavedReportInvalid");
			refused.Errors.Should().Contain("Range");

			var saved = await analytics.SaveReportAsync(As(Admin), new LaborSavedReportInput
			{
				Name = "Short", ViewKey = LaborAnalyticsViews.OvertimeSpend, Filter = new LaborReportFilter { From = new DateTime(2026, 2, 1), To = new DateTime(2026, 1, 1) }
			});
			saved.Filter.Resolve(new DateTime(2026, 11, 20)).Should().Be((new DateTime(2026, 1, 1), new DateTime(2026, 2, 1)));
		}

		[Test]
		public void TheFilterValidation_ChecksTheLengthOfAReversedRange()
		{
			new LaborReportFilter { From = new DateTime(2026, 1, 1), To = new DateTime(2010, 1, 1) }.Validate().Should().Equal("Range");
			new LaborReportFilter { From = new DateTime(2026, 1, 1), To = new DateTime(2025, 1, 1) }.Validate().Should().BeEmpty();
		}
	}
}
