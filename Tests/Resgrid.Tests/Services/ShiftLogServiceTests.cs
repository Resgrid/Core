using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.DepartmentTasks;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Services;
using Resgrid.Services;
using Resgrid.Services.Records;
using Resgrid.Tests.Rms;

namespace Resgrid.Tests.Services
{
	/// <summary>
	/// Workforce Pro SM12 ShiftLogService over the real Records engine (RmsDefinitionHarness fakes): the gate matrix (flag, offer, membership,
	/// lapse read-only, seat to manage, crew, crew lead, next crew), the sweep (one log per anchor window, idempotent under two concurrent
	/// sweeps, no backfill), entries refused after finalize, the digest frozen at finalize, the L1 handover sign-off, the F14 events and the
	/// supervisor review of a finalized log (seated manager, separation of duties, the review queue behind the "My reviews" lane).
	/// </summary>
	[TestFixture]
	public partial class ShiftLogServiceTests
	{
		private const int Dept = RmsDefinitionHarness.Dept;
		private const string Admin = RmsDefinitionHarness.Admin;   // managing user, department admin
		private const string Lead = RmsDefinitionHarness.Author;   // crew, admin of group 11
		private const string Crew2 = "p2";                          // crew
		private const string Next = "p3";                           // the next day's crew, group 11
		private const string Outsider = "p4";                       // another group
		private const int GroupId = 11;
		private const int ShiftId = 5;

		/// <summary>Digests the test controls (counts that move after finalize), as both the service's digest and the Records seam.</summary>
		private sealed class Digests : IShiftLogDigestService, IRecordActivityDigestSource
		{
			private readonly ShiftLogRows _rows;
			public int Calls = 2;
			public Digests(ShiftLogRows rows) { _rows = rows; }

			public Task<ShiftLogDigest> ComputeAsync(ShiftLogLink link, string kind, CancellationToken cancellationToken = default)
			{
				var digest = new ShiftLogDigest { Kind = kind, WindowStartUtc = link.WindowStartUtc, WindowEndUtc = link.WindowEndUtc, ComputedOn = link.WindowStartUtc };
				if (kind == ShiftLogDigestKinds.Activity)
					digest.Sources.Add(new ShiftLogDigestSource { Key = ShiftLogDigestSources.Calls, Count = Calls, References = Enumerable.Range(1, Calls).Select(i => new ShiftLogDigestReference { Id = i.ToString() }).ToList() });
				if (kind == ShiftLogDigestKinds.OpenTasks)
					digest.Sources.Add(new ShiftLogDigestSource { Key = ShiftLogDigestSources.TasksOpen, Count = 1, References = { new ShiftLogDigestReference { Id = "t1" } } });
				return Task.FromResult(digest);
			}

			/// <summary>The viewers the page views were labelled for (the Tasks read policy runs as them).</summary>
			public readonly List<DepartmentTaskActor> Viewers = new List<DepartmentTaskActor>();
			/// <summary>The Records seam answers nothing for a draft read (as while Workforce.ShiftLog is off); finalize still freezes.</summary>
			public bool SeamOff;

			public Task<ShiftLogDigestView> ViewAsync(int departmentId, string recordId, ShiftLogDigest digest, bool frozen, DepartmentTaskActor viewer = null)
			{
				Viewers.Add(viewer);
				return Task.FromResult(new ShiftLogDigestView
				{
					RecordId = recordId, Kind = digest?.Kind, Frozen = frozen, Fingerprint = ShiftLogDigest.Fingerprint(ShiftLogDigest.Serialize(digest)),
					Sections = (digest?.Sources ?? new List<ShiftLogDigestSource>()).Select(s => new ShiftLogDigestSection { Source = s.Key, Count = s.Count }).ToList()
				});
			}

			public async Task<string> ComputeAsync(int departmentId, string recordId, string digestKind, CancellationToken cancellationToken = default, bool freezing = false)
			{
				if (SeamOff && !freezing) return null;
				var link = (await _rows.ListAsync<ShiftLogLink>(departmentId, new { RecordId = recordId })).FirstOrDefault();
				return link == null ? null : ShiftLogDigest.Serialize(await ComputeAsync(link, digestKind, cancellationToken));
			}
		}

		private sealed class Clock : TimeProvider
		{
			public DateTimeOffset Now;
			public override DateTimeOffset GetUtcNow() => Now;
		}

		private RmsDefinitionHarness _h;
		private ShiftLogRows _rows;
		private Digests _digests;
		private Clock _clock;
		private WorkforceProAccess _access;
		private bool _flag;
		private Mock<IWorkforceProAccessService> _workforcePro;
		private Mock<IFeatureToggleService> _flags;
		private Mock<IShiftsService> _shifts;
		private Mock<ISignatureService> _signatures;
		private Mock<IAuditLogsRepository> _audit;
		private Mock<IEventAggregator> _events;
		/// <summary>The domain event outbox the Opened event goes through (the harness store's rows; dispatch raises it on <see cref="_events"/>).</summary>
		private DomainEventOutboxService _outbox;
		private ShiftLogOutboxListener _outboxListener;
		private RecordsService _records;
		private RecordDefinitionsService _definitions;
		private ShiftLogService _sut;
		private List<ShiftLogWorkflowEvent> _published;
		private List<SignatureRequest> _signed;
		private List<AuditLog> _audits;

		private static DateTime Utc(int day, int hour, int minute = 0) => new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Utc);

		private WorkforceProAccess Access(WorkforceProSubscriptionStates state, bool offered = true, params string[] seats) => new WorkforceProAccess
		{
			DepartmentId = Dept, Offered = offered, State = state, Packs = 1, PackSize = 25, SeatHolderUserIds = new HashSet<string>(seats, StringComparer.OrdinalIgnoreCase)
		};

		private static DepartmentTaskActor As(string user) => new DepartmentTaskActor { DepartmentId = Dept, UserId = user };

		[SetUp]
		public void SetUp()
		{
			_h = new RmsDefinitionHarness();
			_rows = new ShiftLogRows();
			_digests = new Digests(_rows);
			_clock = new Clock { Now = new DateTimeOffset(Utc(28, 11)) }; // 06:00 EST, before the 07:00 shift
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin);
			_flag = true;
			_published = new List<ShiftLogWorkflowEvent>();
			_signed = new List<SignatureRequest>();

			var everyone = new[] { Admin, Lead, Crew2, Next, Outsider };
			_h.Departments.Setup(d => d.GetDepartmentByIdAsync(Dept, It.IsAny<bool>())).ReturnsAsync(new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "Eastern Standard Time" });
			_h.Departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, It.IsAny<bool>())).ReturnsAsync((string user, int _, bool _) =>
				everyone.Contains(user) ? new DepartmentMember { UserId = user, DepartmentId = Dept, IsAdmin = user == Admin } : null);
			_h.Departments.Setup(d => d.GetActiveMemberUserIdsAsync(Dept)).ReturnsAsync(new HashSet<string>(everyone, StringComparer.OrdinalIgnoreCase));
			_h.Departments.Setup(d => d.GetAllPersonnelNamesForDepartmentAsync(Dept)).ReturnsAsync(everyone.Select(u => new PersonName { UserId = u, FirstName = "First", LastName = u }).ToList());

			var group = new DepartmentGroup
			{
				DepartmentGroupId = GroupId, DepartmentId = Dept, Name = "Station 1",
				Members = new List<DepartmentGroupMember>
				{
					new DepartmentGroupMember { UserId = Lead, DepartmentGroupId = GroupId, IsAdmin = true }, new DepartmentGroupMember { UserId = Crew2, DepartmentGroupId = GroupId },
					new DepartmentGroupMember { UserId = Next, DepartmentGroupId = GroupId }
				}
			};
			_h.Groups.Setup(g => g.GetGroupForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync((string user, int _) => group.Members.Any(m => m.UserId == user) ? group : null);
			_h.Groups.Setup(g => g.GetGroupByIdAsync(GroupId, It.IsAny<bool>())).ReturnsAsync(group);
			_h.Groups.Setup(g => g.GetAllMembersForGroupAsync(GroupId)).ReturnsAsync(group.Members.ToList());

			var shift = new Shift { ShiftId = ShiftId, DepartmentId = Dept, Name = "A shift", StartTime = "07:00", EndTime = "19:00", Groups = new List<ShiftGroup> { new ShiftGroup { DepartmentGroupId = GroupId, ShiftId = ShiftId } } };
			_shifts = new Mock<IShiftsService>();
			_shifts.Setup(s => s.GetShiftByIdAsync(ShiftId)).ReturnsAsync(shift);
			_shifts.Setup(s => s.GetShiftDaySchedulesForDateRangeAsync(Dept, It.IsAny<DateTime>(), It.IsAny<DateTime>(), ShiftId)).ReturnsAsync(() => new List<ShiftDaySchedule>
			{
				Schedule(shift, 801, new DateTime(2026, 11, 28), Lead, Crew2), Schedule(shift, 802, new DateTime(2026, 11, 29), Next)
			});

			_workforcePro = new Mock<IWorkforceProAccessService>();
			_workforcePro.Setup(w => w.GetAccessAsync(Dept)).ReturnsAsync(() => _access);
			_flags = new Mock<IFeatureToggleService>();
			_flags.Setup(f => f.EvaluateFreshAsync(FeatureFlagKeys.WorkforceShiftLog, Dept)).ReturnsAsync(() => new FeatureFlagEvaluation { IsEnabled = _flag });
			_signatures = new Mock<ISignatureService>();
			_signatures.Setup(s => s.SignAsync(It.IsAny<SignatureRequest>(), It.IsAny<SignatureProof>(), It.IsAny<CancellationToken>()))
				.Callback((SignatureRequest r, SignatureProof _, CancellationToken _) => _signed.Add(r))
				.ReturnsAsync((SignatureRequest r, SignatureProof p, CancellationToken _) => new SignatureResult
				{
					Outcome = SignatureOutcomes.Signed, Record = new SignatureRecord { SignatureRecordId = 900 + _signed.Count, SignerUserId = p.UserId, SignedOn = _clock.GetUtcNow().UtcDateTime, Level = (int)r.Use.Floor }
				});
			_audit = new Mock<IAuditLogsRepository>();
			_audits = new List<AuditLog>();
			_audit.Setup(a => a.InsertAsync(It.IsAny<AuditLog>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).Callback((AuditLog log, CancellationToken _, bool _) => _audits.Add(log))
				.ReturnsAsync((AuditLog log, CancellationToken _, bool _) => log);
			_events = new Mock<IEventAggregator>();
			_events.Setup(e => e.SendMessage(It.IsAny<ShiftLogWorkflowEvent>())).Callback<ShiftLogWorkflowEvent>(e => _published.Add(e));
			// The outbox awaits the async rail; the shift log listener raises the row's event on the in-process rail above, as in production.
			_outboxListener = new ShiftLogOutboxListener(_events.Object);
			_events.Setup(e => e.SendMessageAsync(It.IsAny<DomainEventDispatchedEvent>())).Returns<DomainEventDispatchedEvent>(d => _outboxListener.OnDispatchedAsync(d));
			_outbox = new DomainEventOutboxService(_h.Store.OutboxRepo.Object, _events.Object);

			var typed = new RecordTypedValuesService(_h.Defs.ValuesRepo.Object, _h.Defs.GroupsRepo.Object, _h.Store.AttachmentsRepo.Object, _h.Departments.Object, _h.Units.Object,
				_h.Groups.Object, _h.Contacts.Object, _h.Calls.Object, _h.Inventory.Object, _h.Protection, new Lazy<IRecordActivityDigestSource>(() => _digests));
			_definitions = new RecordDefinitionsService(_h.Defs.DefinitionsRepo.Object, _h.Defs.VersionsRepo.Object, _h.Defs.SectionsRepo.Object, _h.Defs.FieldsRepo.Object,
				_h.Store.RecordsRepo.Object, _h.Defs.ValuesRepo.Object, typed, _h.Templates, _h.Authorization.Object, _h.Protection, _h.Outbox, _h.Flags.Object, _h.Store.AuditsRepo.Object, _h.Store.UnitOfWork.Object);
			_records = new RecordsService(_h.Store.RecordsRepo.Object, new RmsRecordValueService(_h.Store.DetailsRepo.Object), _h.Store.ParticipantsRepo.Object, _h.Store.UnitsRepo.Object,
				_h.Store.AttachmentsRepo.Object, _h.Store.RevisionsRepo.Object, _h.Evidence.Object, _h.Store.ScopesRepo.Object, _h.Store.SharesRepo.Object, _h.Store.ProjectionsRepo.Object,
				_h.Store.AuditsRepo.Object, _h.Outbox, _h.Cutover.Object, _h.Settings.Object, _h.Groups.Object, _h.Profiles.Object, _h.Units.Object, _h.Calls.Object, _h.Adp.Object,
				_h.Store.UnitOfWork.Object, _h.OutboundQueue.Object, new NullRecordAttachmentScanner(), _h.Authorization.Object, Mock.Of<IRecordsUdfService>(), _h.Protection, _definitions, typed, _h.Roles.Object, _h.Departments.Object);

			_sut = new ShiftLogService(_rows, new ShiftLogStore(_rows), _workforcePro.Object, _flags.Object, _h.Departments.Object, _h.Groups.Object, _shifts.Object, _records,
				_definitions, _digests, _signatures.Object, new Mock<IUnitOfWork>().Object, _audit.Object, _events.Object, _h.Store.RecordsRepo.Object, _outbox, _clock);
		}

		private static ShiftDaySchedule Schedule(Shift shift, int shiftDayId, DateTime day, params string[] crew) => new ShiftDaySchedule
		{
			Shift = shift, Day = new ShiftDay { ShiftDayId = shiftDayId, ShiftId = shift.ShiftId, Day = day },
			Roster = crew.Select(u => new ShiftDayRosterEntry { UserId = u, DepartmentGroupId = GroupId, Source = ShiftRosterSources.Assigned })
				.Append(new ShiftDayRosterEntry { UserId = "pending-user", DepartmentGroupId = GroupId, ApprovalPending = true })
				.Append(new ShiftDayRosterEntry { UserId = "other-group-user", DepartmentGroupId = 99 }).ToList()
		};

		/// <summary>Saves the A-shift anchor at 06:00 EST and sweeps at 07:05 EST: the day's log opens.</summary>
		private async Task<ShiftLogLink> OpenLogAsync()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			(await _sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(1);
			return _rows.Of<ShiftLogLink>().Single();
		}

		private IEnumerable<RmsOperationalRecord> Logs => _h.Store.Records.Where(r => r.DefinitionKey == ShiftLogRules.DefinitionKey);

		// ---------------------------------------------------------------- gate

		[Test]
		public async Task The_module_is_invisible_without_the_flag_or_the_offer_and_closed_to_non_members()
		{
			(await _sut.GetAccessAsync(As(Lead))).Offered.Should().BeTrue();
			_flag = false;
			(await _sut.GetAccessAsync(As(Lead))).Offered.Should().BeFalse();
			(await FluentActions.Awaiting(() => _sut.ListLogsAsync(As(Lead))).Should().ThrowAsync<ShiftLogException>()).Which.StatusCode.Should().Be(404);
			_flag = true;
			_access = Access(WorkforceProSubscriptionStates.Active, false, Admin);
			(await FluentActions.Awaiting(() => _sut.ListLogsAsync(As(Lead))).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("ShiftLogUnavailable");
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin);
			(await FluentActions.Awaiting(() => _sut.ListLogsAsync(As("stranger"))).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("MembershipRequired");
		}

		[Test]
		public async Task Anchors_need_a_seated_department_administrator_and_install_the_definition_once()
		{
			var input = new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId };
			_access = Access(WorkforceProSubscriptionStates.Active, true, Lead);
			(await FluentActions.Awaiting(() => _sut.SaveAnchorAsync(As(Lead), null, input)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("PermissionRequired", "a group admin is not a department admin");
			(await FluentActions.Awaiting(() => _sut.SaveAnchorAsync(As(Admin), null, input)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("SeatRequired", "D33: the acting member's seat");
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin);
			(await FluentActions.Awaiting(() => _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.Crew, GroupId = GroupId })).Should().ThrowAsync<ShiftLogException>())
				.Which.Code.Should().Be("AnchorKindNotSupported", "crews wait for SM3");
			var saved = await _sut.SaveAnchorAsync(As(Admin), null, input);
			saved.TimeZoneId.Should().Be("Eastern Standard Time");
			saved.OpensFromUtc.Should().Be(Utc(28, 11));
			(await FluentActions.Awaiting(() => _sut.SaveAnchorAsync(As(Admin), null, input)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("AnchorExists");
			_h.Defs.Definitions.Should().ContainSingle(d => d.DefinitionKey == ShiftLogRules.DefinitionKey && d.TemplateKey == ShiftLogRules.TemplateKey);
			(await _definitions.GetCurrentPublishedAsync(Dept, ShiftLogRules.DefinitionKey)).Should().NotBeNull();
		}

		[Test]
		public async Task A_lapsed_add_on_leaves_logs_readable_and_refuses_every_write_and_the_sweep()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.None, true, Admin, Lead);

			var detail = await _sut.GetLogAsync(As(Crew2), link.Id);
			detail.Can.CanAddEntry.Should().BeFalse();
			detail.Can.CanFinalize.Should().BeFalse();
			(await _sut.GetAccessAsync(As(Crew2))).ReadOnly.Should().BeTrue();
			foreach (var write in new Func<Task>[]
			{
				() => _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Text = "x" }),
				() => _sut.SaveHandoverSummaryAsync(As(Lead), link.Id, "x"),
				() => _sut.SignHandoverAsync(As(Lead), link.Id, SignatureProof.SessionOnly(Lead, null, null), null),
				() => _sut.FinalizeAsync(As(Lead), link.Id),
				() => _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = 2, GroupId = GroupId, DailyStartMinute = 420 }),
				() => _sut.OpenCurrentAsync(As(Admin), link.AnchorId),
				() => _sut.MarkReviewedAsync(As(Admin), link.Id, link.Revision)
			})
				(await FluentActions.Awaiting(write).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("WorkforceProRequired");

			_clock.Now = new DateTimeOffset(Utc(29, 12, 5));
			(await _sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(0, "system writes are skipped while unlicensed");
			_rows.Of<ShiftLogLink>().Should().HaveCount(1);
		}

		// ---------------------------------------------------------------- sweep

		[Test]
		public async Task The_sweep_opens_one_log_per_anchor_window_with_the_days_on_duty_crew_and_a_re_run_opens_nothing()
		{
			var link = await OpenLogAsync();
			link.WindowStartUtc.Should().Be(Utc(28, 12));
			link.WindowEndUtc.Should().Be(new DateTime(2026, 11, 29, 0, 0, 0, DateTimeKind.Utc));
			link.ShiftDayId.Should().Be(801);
			link.RosterUserIds.Should().BeEquivalentTo(new[] { Lead, Crew2 }, "on duty in the group: not pending, not another group");
			link.RecordId.Should().Be(ShiftLogRules.RecordIdFor(Dept, link.AnchorId, link.WindowStartUtc));
			Logs.Should().ContainSingle(r => r.RmsOperationalRecordId == link.RecordId && r.StationGroupId == GroupId && r.AuthorUserId == Admin);
			_published.Should().ContainSingle(e => e.Trigger == (WorkflowTriggerEventType)321 && e.RecordId == link.RecordId && e.GroupId == GroupId);

			var again = await _sut.SweepDepartmentAsync(Dept);
			again.Opened.Should().Be(0);
			again.AlreadyOpen.Should().Be(1);
			_rows.Of<ShiftLogLink>().Should().HaveCount(1);
			Logs.Should().HaveCount(1);
			_published.Should().HaveCount(1, "raised once per change");
		}

		[Test]
		public async Task Two_concurrent_sweeps_open_exactly_one_log_for_the_window()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			ShiftLogSweepResult inner = null;
			// The first sweep passed its existence check; before it inserts, the other worker host's sweep runs end to end.
			_rows.BeforeLinkInsert = async _ =>
			{
				if (inner != null) return;
				inner = new ShiftLogSweepResult();
				inner = await _sut.SweepDepartmentAsync(Dept);
			};
			var outer = await _sut.SweepDepartmentAsync(Dept);

			(inner.Opened + outer.Opened).Should().Be(1);
			(inner.AlreadyOpen + outer.AlreadyOpen).Should().Be(1, "the unique index made the loser read the winner");
			(inner.Failed + outer.Failed).Should().Be(0);
			_rows.Of<ShiftLogLink>().Should().HaveCount(1);
			Logs.Should().HaveCount(1);
			_published.Should().HaveCount(1);
		}

		[Test]
		public async Task The_sweep_never_backfills_a_window_that_started_before_the_anchor_or_long_ago()
		{
			_clock.Now = new DateTimeOffset(Utc(28, 12, 3)); // the 07:00 EST window started three minutes ago
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.ShiftGroup, ShiftId = ShiftId, GroupId = GroupId });
			_clock.Now = new DateTimeOffset(Utc(28, 12, 5));
			(await _sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(0, "the window started before the anchor existed");

			// A seated manager may still open the running window by hand? No: it started before the anchor too.
			(await FluentActions.Awaiting(() => _sut.OpenCurrentAsync(As(Admin), _rows.Of<ShiftLogAnchor>().Single().Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("NoCurrentWindow");

			// The next day's window, swept four hours late (an outage or an unlicensed stretch), is not opened late either.
			_clock.Now = new DateTimeOffset(Utc(29, 16, 0));
			(await _sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(0);
			_rows.Of<ShiftLogLink>().Should().BeEmpty();
			// ...but a seated manager can open the running window by hand.
			var opened = await _sut.OpenCurrentAsync(As(Admin), _rows.Of<ShiftLogAnchor>().Single().Id);
			opened.Log.WindowStartUtc.Should().Be(Utc(29, 12));
		}

		[Test]
		public async Task A_daily_anchor_opens_at_its_set_time_in_the_department_zone_for_the_groups_members()
		{
			await _sut.SaveAnchorAsync(As(Admin), null, new ShiftLogAnchorInput { Kind = (int)ShiftLogAnchorKinds.DailyGroup, GroupId = GroupId, DailyStartMinute = 6 * 60 + 30 });
			_clock.Now = new DateTimeOffset(Utc(28, 11, 35)); // 06:35 EST
			(await _sut.SweepDepartmentAsync(Dept)).Opened.Should().Be(1);
			var link = _rows.Of<ShiftLogLink>().Single();
			link.WindowStartUtc.Should().Be(Utc(28, 11, 30));
			(link.WindowEndUtc - link.WindowStartUtc).Should().Be(TimeSpan.FromHours(24));
			link.RosterUserIds.Should().BeEquivalentTo(new[] { Lead, Crew2, Next });
		}

		// ---------------------------------------------------------------- entries, handover, finalize

		[Test]
		public async Task Any_crew_member_adds_entries_without_a_seat_and_others_are_refused()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true); // nobody seated: D33, anyone on the crew writes entries
			var detail = await _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Category = "equipment", Text = "Engine 1 pump check passed" });
			detail.Entries.Should().ContainSingle();
			var entry = detail.Entries.Single();
			entry.Text.Should().Be("Engine 1 pump check passed");
			entry.Category.Should().Be("equipment");
			entry.AuthorUserId.Should().BeEquivalentTo(Crew2, "the member is the author whoever Records acts as");
			entry.TimeUtc.Should().Be(Utc(28, 12, 5));
			_h.Defs.Values.Single(v => v.FieldKey == "text" && v.RevisionId == null).ProtectionRequired.Should().BeTrue();

			(await FluentActions.Awaiting(() => _sut.AddEntryAsync(As(Next), link.Id, new ShiftLogEntryInput { Text = "not my shift" })).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("CrewRequired");
			(await FluentActions.Awaiting(() => _sut.AddEntryAsync(As(Outsider), link.Id, new ShiftLogEntryInput { Text = "x" })).Should().ThrowAsync<ShiftLogException>()).Which.StatusCode.Should().Be(404);
			(await FluentActions.Awaiting(() => _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Text = "x", TimeUtc = Utc(27, 1) })).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("InvalidTime");
			(await FluentActions.Awaiting(() => _sut.AddEntryAsync(As(Admin), link.Id, new ShiftLogEntryInput { Text = "x" })).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("SeatRequired", "a manager outside the crew needs a seat");
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin);
			(await _sut.AddEntryAsync(As(Admin), link.Id, new ShiftLogEntryInput { Text = "Supervisor note" })).Entries.Should().HaveCount(2, "a seated manager adds entries");
		}

		[Test]
		public async Task The_crew_lead_signs_the_handover_at_L1_and_the_next_crew_acknowledges_it()
		{
			var link = await OpenLogAsync();
			await _sut.SaveHandoverSummaryAsync(As(Crew2), link.Id, "Ladder 2 tiller light out");
			(await FluentActions.Awaiting(() => _sut.SignHandoverAsync(As(Crew2), link.Id, SignatureProof.SessionOnly(Crew2, null, null), null)).Should().ThrowAsync<ShiftLogException>())
				.Which.Code.Should().Be("CrewLeadRequired", "the group's admin on the crew is its lead");
			(await FluentActions.Awaiting(() => _sut.SignHandoverAsync(As(Lead), link.Id, SignatureProof.SessionOnly(Crew2, null, null), null)).Should().ThrowAsync<ShiftLogException>())
				.Which.Code.Should().Be("InvalidInput", "the proof must be the actor's own session");

			var signed = await _sut.SignHandoverAsync(As(Lead), link.Id, SignatureProof.SessionOnly(Lead, null, null), null);
			signed.Log.State.Should().Be((int)ShiftLogStates.HandoverSigned);
			signed.Log.HandoverSignedByUserId.Should().Be(Lead);
			signed.HandoverSummary.Should().Be("Ladder 2 tiller light out");
			var request = _signed.Single();
			request.Use.Should().BeSameAs(SignatureUse.ShiftLogHandover);
			request.Use.Floor.Should().Be(SignatureLevels.Attest);
			request.SubjectId.Should().Be(link.Id);
			SignaturePolicy.IsSha256(request.ArtifactSha256).Should().BeTrue();
			_rows.Of<ShiftLogLink>().Single().HandoverSignatureId.Should().Be(901);
			_published.Should().Contain(e => e.Trigger == (WorkflowTriggerEventType)322 && e.SignedByUserId == Lead && e.OpenTasksCarried == 1);
			(await FluentActions.Awaiting(() => _sut.SaveHandoverSummaryAsync(As(Lead), link.Id, "late edit")).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("AlreadySigned");

			(await FluentActions.Awaiting(() => _sut.AcknowledgeHandoverAsync(As(Lead), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("NextCrewRequired", "not your own sign-off");
			(await FluentActions.Awaiting(() => _sut.AcknowledgeHandoverAsync(As(Crew2), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("NextCrewRequired");
			var acknowledged = await _sut.AcknowledgeHandoverAsync(As(Next), link.Id);
			acknowledged.Log.State.Should().Be((int)ShiftLogStates.HandoverAcknowledged);
			acknowledged.Log.AcknowledgedByUserId.Should().Be(Next);
			_published.Should().Contain(e => e.Trigger == (WorkflowTriggerEventType)323 && e.AcknowledgedByUserId == Next);
		}

		[Test]
		public async Task Finalize_needs_the_acting_members_seat_freezes_the_digest_and_refuses_later_entries()
		{
			var link = await OpenLogAsync();
			await _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Text = "Quiet night" });
			(await _sut.GetLogAsync(As(Lead), link.Id)).Activity.Sections.Single().Count.Should().Be(2);

			(await FluentActions.Awaiting(() => _sut.FinalizeAsync(As(Lead), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("SeatRequired", "D33");
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead, Crew2);
			(await FluentActions.Awaiting(() => _sut.FinalizeAsync(As(Crew2), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("CrewLeadRequired");

			var finalized = await _sut.FinalizeAsync(As(Lead), link.Id);
			finalized.Log.State.Should().Be((int)ShiftLogStates.Finalized);
			finalized.Activity.Frozen.Should().BeTrue();
			Logs.Single().State.Should().Be((int)RmsRecordState.Finalized);
			_h.Store.Revisions.Should().ContainSingle();

			_digests.Calls = 9;
			var later = await _sut.GetLogAsync(As(Lead), link.Id);
			later.Activity.Sections.Single().Count.Should().Be(2, "later module changes do not change a finalized log");
			later.Can.CanAddEntry.Should().BeFalse();
			(await FluentActions.Awaiting(() => _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Text = "too late" })).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("LogFinalized");
			(await FluentActions.Awaiting(() => _sut.FinalizeAsync(As(Lead), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("LogFinalized");
		}

		[Test]
		public async Task A_seated_manager_reopens_a_finalized_log_as_an_amendment_and_the_digest_stays_frozen()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			await _sut.FinalizeAsync(As(Lead), link.Id);
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead, Crew2);
			(await FluentActions.Awaiting(() => _sut.ReopenAsync(As(Crew2), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.Code.Should().Be("PermissionRequired", "a seated crew member is not a manager");

			_digests.Calls = 4;
			var reopened = await _sut.ReopenAsync(As(Admin), link.Id);
			reopened.Log.State.Should().NotBe((int)ShiftLogStates.Finalized);
			reopened.Can.CanAddEntry.Should().BeTrue();
			await _sut.AddEntryAsync(As(Lead), link.Id, new ShiftLogEntryInput { Text = "Correction: hydrant 12 tagged" });
			var again = await _sut.FinalizeAsync(As(Lead), link.Id);
			again.Log.State.Should().Be((int)ShiftLogStates.Finalized);
			again.Activity.Sections.Single().Count.Should().Be(2, "frozen at the first finalize, kept through the amendment");
			_h.Store.Revisions.Should().HaveCount(2);
		}

		[Test]
		public async Task Members_see_their_groups_logs_and_not_other_groups()
		{
			var link = await OpenLogAsync();
			(await _sut.ListLogsAsync(As(Next))).Should().ContainSingle(l => l.Id == link.Id && l.IsCurrent);
			(await _sut.ListLogsAsync(As(Outsider))).Should().BeEmpty();
			(await FluentActions.Awaiting(() => _sut.GetLogAsync(As(Outsider), link.Id)).Should().ThrowAsync<ShiftLogException>()).Which.StatusCode.Should().Be(404);
			(await _sut.GetLogByRecordAsync(As(Lead), link.RecordId)).Log.Id.Should().Be(link.Id);
			(await _sut.GetDigestAsync(As(Lead), link.RecordId)).Sections.Single().Count.Should().Be(2);
		}

		// ---------------------------------------------------------------- supervisor review (§11.5, §11.6)

		private ShiftLogLink Stored(string id) => _rows.Of<ShiftLogLink>().Single(l => l.Id == id);

		private static async Task<ShiftLogException> Refused(Func<Task> action)
		{
			try { await action(); }
			catch (ShiftLogException ex) { return ex; }
			throw new AssertionException("Expected a ShiftLogException.");
		}

		/// <summary>A link stored straight in the rows (no record): the review queue reads links only.</summary>
		private ShiftLogLink AddLink(int groupId, DateTime? finalizedOn, string finalizedBy = Crew2, DateTime? reviewedOn = null, string signer = null, int department = Dept)
		{
			var start = Utc(20, 12).AddMinutes(_rows.All.Count);
			var link = new ShiftLogLink
			{
				Id = Guid.NewGuid().ToString("D"), DepartmentId = department, CreatedOn = start, CreatedBy = ShiftLogService.SystemUserId, RecordId = Guid.NewGuid().ToString("D"),
				AnchorId = Guid.NewGuid().ToString("D"), GroupId = groupId, WindowStartUtc = start, WindowEndUtc = start.AddHours(12), HandoverSignedByUserId = signer,
				HandoverSignedOn = signer == null ? null : start.AddHours(11), FinalizedOn = finalizedOn, FinalizedByUserId = finalizedOn == null ? null : finalizedBy,
				ReviewedOn = reviewedOn, ReviewedByUserId = reviewedOn == null ? null : Admin, UpdatedOn = start
			};
			_rows.All.Add(link);
			return link;
		}

		[Test]
		public async Task A_seated_manager_who_neither_signed_nor_finalized_the_log_marks_it_reviewed_once()
		{
			var link = await OpenLogAsync();
			await _sut.AddEntryAsync(As(Crew2), link.Id, new ShiftLogEntryInput { Text = "Hydrant 12 leaking at the base" });
			await _sut.SaveHandoverSummaryAsync(As(Crew2), link.Id, "Ladder 2 tiller light out");
			await _sut.SignHandoverAsync(As(Lead), link.Id, SignatureProof.SessionOnly(Lead, null, null), null);
			(await Refused(() => _sut.MarkReviewedAsync(As(Admin), link.Id, Stored(link.Id).Revision))).Should()
				.Match<ShiftLogException>(e => e.StatusCode == 409 && e.Code == "LogNotFinalized", "only a finalized log is reviewed");

			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead, Crew2);
			var finalized = await _sut.FinalizeAsync(As(Lead), link.Id);
			finalized.Can.CanMarkReviewed.Should().BeFalse("the crew lead signed the handover off and finalized the log");
			finalized.Log.FinalizedByUserId.Should().Be(Lead);
			var row = Stored(link.Id);

			(await Refused(() => _sut.MarkReviewedAsync(As(Lead), link.Id, row.Revision))).Should()
				.Match<ShiftLogException>(e => e.StatusCode == 403 && e.Code == "SeparationOfDuties", "a seated group admin, but the log's signer and finalizer");
			(await Refused(() => _sut.MarkReviewedAsync(As(Crew2), link.Id, row.Revision))).Code.Should().Be("PermissionRequired", "a seated crew member is not a manager");
			(await Refused(() => _sut.MarkReviewedAsync(As(Outsider), link.Id, row.Revision))).StatusCode.Should().Be(404);
			_access = Access(WorkforceProSubscriptionStates.Active, true, Lead, Crew2);
			(await Refused(() => _sut.MarkReviewedAsync(As(Admin), link.Id, row.Revision))).Code.Should().Be("SeatRequired", "D33: the acting member's seat");
			(await _sut.GetLogAsync(As(Admin), link.Id)).Can.CanMarkReviewed.Should().BeFalse();

			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead, Crew2);
			(await _sut.GetLogAsync(As(Admin), link.Id)).Can.CanMarkReviewed.Should().BeTrue();
			(await Refused(() => _sut.MarkReviewedAsync(As(Admin), link.Id, row.Revision - 1))).Code.Should().Be("Conflict");
			_audits.Should().NotContain(a => a.LogType == (int)AuditLogTypes.ShiftLogReviewed, "nothing was reviewed yet");

			_clock.Now = new DateTimeOffset(Utc(29, 14));
			var reviewed = await _sut.MarkReviewedAsync(As(Admin), link.Id, row.Revision);
			reviewed.Log.ReviewedByUserId.Should().Be(Admin);
			reviewed.Log.ReviewedOn.Should().Be(Utc(29, 14));
			reviewed.Log.State.Should().Be((int)ShiftLogStates.Finalized, "a review is not a state");
			reviewed.Can.CanMarkReviewed.Should().BeFalse();
			reviewed.Can.CanReopen.Should().BeTrue();
			Stored(link.Id).Revision.Should().Be(row.Revision + 1);
			Logs.Single().State.Should().Be((int)RmsRecordState.Finalized);
			_h.Store.Revisions.Should().ContainSingle("the review never touches the Records record");

			(await Refused(() => _sut.MarkReviewedAsync(As(Admin), link.Id, row.Revision + 1))).Should().Match<ShiftLogException>(e => e.StatusCode == 409 && e.Code == "AlreadyReviewed");

			var audit = _audits.Single(a => a.LogType == (int)AuditLogTypes.ShiftLogReviewed);
			audit.UserId.Should().Be(Admin);
			audit.ObjectId.Should().Be(link.Id);
			audit.DepartmentId.Should().Be(Dept);
			audit.Message.Should().Be(nameof(AuditLogTypes.ShiftLogReviewed));
			audit.Data.Should().Contain(link.RecordId).And.NotContain("Hydrant").And.NotContain("tiller", "ids and instants only, never entry text or the summary");
		}

		[Test]
		public async Task The_review_queue_lists_finalized_unreviewed_logs_of_the_managers_groups_from_the_review_window()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead, Crew2);
			await _sut.FinalizeAsync(As(Lead), link.Id); // 28th 12:05, by the lead
			_clock.Now = new DateTimeOffset(Utc(28, 15));

			var signedByLead = AddLink(GroupId, Utc(26, 9), signer: Lead.ToUpperInvariant());
			var otherGroup = AddLink(22, Utc(28, 13));
			var crewFinalized = AddLink(GroupId, Utc(28, 14));
			AddLink(GroupId, Utc(28, 15) - ShiftLogRules.ReviewWindow - TimeSpan.FromMinutes(1)); // older than the review window
			AddLink(GroupId, Utc(27, 9), reviewedOn: Utc(27, 10));                                // already reviewed
			AddLink(GroupId, null);                                                               // still open
			AddLink(GroupId, Utc(27, 9), department: Dept + 1);                                   // another department

			var admin = await _sut.ListAwaitingReviewAsync(As(Admin));
			admin.Logs.Select(l => l.Id).Should().Equal(new[] { signedByLead.Id, link.Id, otherGroup.Id, crewFinalized.Id }, "every group for a department admin, oldest finalized first");
			admin.Count.Should().Be(4);
			admin.TimeZoneId.Should().Be("Eastern Standard Time");
			var mine = admin.Logs.Single(l => l.Id == link.Id);
			mine.GroupName.Should().Be("Station 1");
			mine.FinalizedByUserId.Should().Be(Lead);
			mine.ReviewedOn.Should().BeNull();
			mine.State.Should().Be((int)ShiftLogStates.Finalized);

			var first = await _sut.ListAwaitingReviewAsync(As(Admin), 1);
			first.Count.Should().Be(4, "the true count");
			first.Logs.Should().ContainSingle();

			var lead = await _sut.ListAwaitingReviewAsync(As(Lead));
			lead.Logs.Select(l => l.Id).Should().Equal(new[] { crewFinalized.Id }, "the own group only, never a log the member signed off (any case) or finalized");
			lead.Count.Should().Be(1);

			(await _sut.ListAwaitingReviewAsync(As(Crew2))).Should().BeNull("a seated crew member reviews nothing");
			_access = Access(WorkforceProSubscriptionStates.Active, true, Lead, Crew2);
			(await _sut.ListAwaitingReviewAsync(As(Admin))).Should().BeNull("D33: no seat, no review");
			_access = Access(WorkforceProSubscriptionStates.None, true, Admin, Lead);
			(await _sut.ListAwaitingReviewAsync(As(Admin))).Should().BeNull("a lapsed add-on is read-only");
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin);
			_flag = false;
			(await Refused(() => _sut.ListAwaitingReviewAsync(As(Admin)))).Should().Match<ShiftLogException>(e => e.StatusCode == 404 && e.Code == "ShiftLogUnavailable");
		}

		[Test]
		public async Task Reopening_a_reviewed_log_clears_the_review_so_the_amended_log_waits_again()
		{
			var link = await OpenLogAsync();
			_access = Access(WorkforceProSubscriptionStates.Active, true, Admin, Lead);
			await _sut.FinalizeAsync(As(Lead), link.Id);
			await _sut.MarkReviewedAsync(As(Admin), link.Id, Stored(link.Id).Revision);
			(await _sut.ListAwaitingReviewAsync(As(Admin))).Count.Should().Be(0);

			var reopened = await _sut.ReopenAsync(As(Admin), link.Id);
			reopened.Log.ReviewedOn.Should().BeNull();
			reopened.Log.ReviewedByUserId.Should().BeNull();
			reopened.Can.CanMarkReviewed.Should().BeFalse("an amendment is open");
			(await Refused(() => _sut.MarkReviewedAsync(As(Admin), link.Id, Stored(link.Id).Revision))).Code.Should().Be("LogNotFinalized");
			_audits.Single(a => a.LogType == (int)AuditLogTypes.ShiftLogReopened).Data.Should().Contain("\"WasReviewed\":true");
			_audits.Should().ContainSingle(a => a.LogType == (int)AuditLogTypes.ShiftLogReviewed, "the audit keeps the earlier review");

			await _sut.FinalizeAsync(As(Lead), link.Id);
			(await _sut.ListAwaitingReviewAsync(As(Admin))).Logs.Should().ContainSingle(l => l.Id == link.Id);
		}
	}
}
