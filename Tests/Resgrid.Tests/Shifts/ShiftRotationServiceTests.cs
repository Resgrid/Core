using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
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
using Resgrid.Model.Roster;
using Resgrid.Model.Rotations;
using Resgrid.Model.Services;
using Resgrid.Services;

namespace Resgrid.Tests.Shifts
{
	/// <summary>
	/// Shifts SM3 rotation service: binding a shift adds the crew's days to the horizon and nothing before today, re-running adds nothing,
	/// off-pattern days go only when nobody signed up, relief days are written once and a cancelled one stays cancelled, and only managers
	/// write.
	/// </summary>
	[TestFixture]
	public class ShiftRotationServiceTests
	{
		private const int Dept = 7;
		private const int ShiftId = 40;
		private const string Admin = "admin";
		private const string Member = "member";

		/// <summary>A unit of work that records its transactions: open between CreateOrGetConnectionAsync and Commit/Discard.</summary>
		private sealed class FakeUnitOfWork : IUnitOfWork
		{
			private sealed class FakeTransaction : DbTransaction
			{
				public override void Commit() { }
				public override void Rollback() { }
				protected override DbConnection DbConnection => null;
				public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
			}

			public int Begins, Commits, Discards;
			public bool Open;

			public DbTransaction Transaction => Open ? new FakeTransaction() : null;
			public DbConnection Connection => null;
			public DbConnection CreateOrGetConnection() => throw new NotSupportedException();

			public Task<DbConnection> CreateOrGetConnectionAsync(CancellationToken cancellationToken = default)
			{
				if (!Open)
				{
					Open = true;
					Begins++;
				}
				return Task.FromResult<DbConnection>(null);
			}

			public Task CommitChangesAsync(CancellationToken cancellationToken = default)
			{
				cancellationToken.ThrowIfCancellationRequested();
				CommitChanges();
				return Task.CompletedTask;
			}

			public void CommitChanges()
			{
				Commits++;
				Open = false;
			}

			public void DiscardChanges()
			{
				Discards++;
				Open = false;
			}

			public void Reset() => Begins = Commits = Discards = 0;

			public void Dispose() { }
		}

		private sealed class Fixture
		{
			public readonly List<RotationPattern> Patterns = new List<RotationPattern>();
			public readonly List<ShiftRotation> Rotations = new List<ShiftRotation>();
			public readonly List<ShiftDayException> Exceptions = new List<ShiftDayException>();
			public readonly List<ReliefRule> Rules = new List<ReliefRule>();
			public readonly List<ReliefRuleMember> RuleMembers = new List<ReliefRuleMember>();
			public readonly List<ShiftReliefDay> ReliefDays = new List<ShiftReliefDay>();
			public readonly List<MemberLeavePeriod> Leave = new List<MemberLeavePeriod>();
			public readonly Dictionary<int, List<ShiftSignup>> SignupsByDay = new Dictionary<int, List<ShiftSignup>>();
			public readonly List<RotationWorkflowEvent> Published = new List<RotationWorkflowEvent>();
			public readonly Shift Shift;
			public readonly Department Department = new Department { DepartmentId = Dept, ManagingUserId = Admin, TimeZone = "UTC" };
			public readonly Mock<IShiftsService> Shifts = new Mock<IShiftsService>();
			public readonly Mock<IMemberLeaveService> LeaveService = new Mock<IMemberLeaveService>();
			public readonly Mock<ITimeOffService> TimeOff = new Mock<ITimeOffService>();
			public readonly Mock<IEventAggregator> Events = new Mock<IEventAggregator>();
			public readonly Mock<IRosterService> Roster = new Mock<IRosterService>();
			public readonly Mock<IShiftReliefDaysRepository> ReliefDaysRepository;
			public readonly Mock<IReliefRuleMembersRepository> RuleMembersRepository;
			public readonly FakeUnitOfWork Uow = new FakeUnitOfWork();
			public readonly ShiftRotationService Service;
			public bool Enabled = true;

			/// <summary>The sweep and the relief reads hand out copies (what a database read does), so a stale copy can be written back.</summary>
			public bool CopyReads;

			/// <summary>Runs inside the next date write (a manager's edit landing mid-run).</summary>
			public Action OnDateWrite;

			/// <summary>Runs as a relief leave period is saved.</summary>
			public Action OnLeaveSaved;

			/// <summary>Date writes to fail before succeeding again.</summary>
			public int FailDateWrites;

			public readonly List<bool> DateWritesInTransaction = new List<bool>();
			public readonly List<bool> LeaveSavesInTransaction = new List<bool>();
			public readonly List<bool> ExceptionDeletesInTransaction = new List<bool>();

			public Fixture()
			{
				Shift = new Shift
				{
					ShiftId = ShiftId, DepartmentId = Dept, Name = "A platoon", StartTime = "07:00", EndTime = "07:00", StartMinuteOfDay = 420, DurationMinutes = 1440,
					Days = new List<ShiftDay>(), Groups = new List<ShiftGroup>(),
					Personnel = Enumerable.Range(1, 7).Select(i => new ShiftPerson { ShiftId = ShiftId, UserId = "m" + i }).ToList()
				};

				var patterns = Wire(new Mock<IRotationPatternsRepository>(), Patterns, (p, id) => p.RotationPatternId = id);
				patterns.Setup(r => r.GetForDepartmentAsync(Dept)).ReturnsAsync(() => Patterns.Where(p => !p.IsDeleted).ToList());
				patterns.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Patterns.FirstOrDefault(p => p.RotationPatternId == id));

				var rotations = Wire(new Mock<IShiftRotationsRepository>(), Rotations, (r, id) => r.ShiftRotationId = id);
				rotations.Setup(r => r.GetForShiftAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rotations.FirstOrDefault(r => r.ShiftId == id));
				rotations.Setup(r => r.GetForDepartmentAsync(Dept)).ReturnsAsync(() => Rotations.ToList());
				rotations.Setup(r => r.GetForPatternAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rotations.Where(r => r.RotationPatternId == id).ToList());
				rotations.Setup(r => r.GetActiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => Rotations.Where(r => r.IsActive).Select(r => CopyReads ? Copy(r) : r).ToList());
				// A whole-row write replaces the stored row (a stale copy written back wins, as in the database).
				rotations.Setup(r => r.UpdateAsync(It.IsAny<ShiftRotation>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((ShiftRotation row, CancellationToken _, bool __) => Replace(Rotations, row, r => r.ShiftRotationId == row.ShiftRotationId));
				rotations.Setup(r => r.UpdateGenerationProgressAsync(It.IsAny<ShiftRotation>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((ShiftRotation b, DateTime through, int version, CancellationToken _) =>
					{
						var stored = Rotations.FirstOrDefault(r => r.ShiftRotationId == b.ShiftRotationId);
						if (stored == null || !stored.IsActive || stored.RotationPatternId != b.RotationPatternId || stored.Crew != b.Crew ||
						    (stored.ShiftCode ?? "") != (b.ShiftCode ?? "") || stored.AnchorDate != b.AnchorDate || stored.GenerateDaysAhead != b.GenerateDaysAhead)
							return false;
						stored.GeneratedThrough = through.Date;
						stored.PatternVersion = version;
						return true;
					});

				var exceptions = Wire(new Mock<IShiftDayExceptionsRepository>(), Exceptions, (e, id) => e.ShiftDayExceptionId = id);
				exceptions.Setup(r => r.GetForShiftAsync(Dept, It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
					.ReturnsAsync((int _, int shiftId, DateTime from, DateTime to) => Exceptions.Where(e => e.ShiftId == shiftId &&
						((e.Day >= from.Date && e.Day <= to.Date) || (e.MovedToDay.HasValue && e.MovedToDay.Value >= from.Date && e.MovedToDay.Value <= to.Date))).ToList());
				exceptions.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Exceptions.FirstOrDefault(e => e.ShiftDayExceptionId == id));
				exceptions.Setup(r => r.DeleteAsync(It.IsAny<ShiftDayException>(), It.IsAny<CancellationToken>())).ReturnsAsync((ShiftDayException row, CancellationToken _) =>
				{
					ExceptionDeletesInTransaction.Add(Uow.Open);
					return Exceptions.Remove(row);
				});

				var rules = Wire(new Mock<IReliefRulesRepository>(), Rules, (r, id) => r.ReliefRuleId = id);
				rules.Setup(r => r.GetForShiftAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rules.Where(r => r.ShiftId == id).Select(r => CopyReads ? Copy(r) : r).ToList());
				rules.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => Rules.FirstOrDefault(r => r.ReliefRuleId == id));
				rules.Setup(r => r.UpdateAsync(It.IsAny<ReliefRule>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
					.ReturnsAsync((ReliefRule row, CancellationToken _, bool __) => Replace(Rules, row, r => r.ReliefRuleId == row.ReliefRuleId));
				rules.Setup(r => r.UpdateAppliedThroughAsync(Dept, It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int _, int id, DateTime through, CancellationToken __) =>
					{
						var stored = Rules.FirstOrDefault(r => r.ReliefRuleId == id);
						if (stored == null || !stored.IsActive)
							return false;
						stored.AppliedThrough = through.Date;
						return true;
					});

				var ruleMembers = Wire(new Mock<IReliefRuleMembersRepository>(), RuleMembers, (m, id) => m.ReliefRuleMemberId = id);
				RuleMembersRepository = ruleMembers;
				ruleMembers.Setup(r => r.GetForRuleAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => RuleMembers.Where(m => m.ReliefRuleId == id).ToList());
				ruleMembers.Setup(r => r.DeleteForRuleAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int _, int id, CancellationToken __) => RuleMembers.RemoveAll(m => m.ReliefRuleId == id));

				var reliefDays = Wire(new Mock<IShiftReliefDaysRepository>(), ReliefDays, (d, id) => d.ShiftReliefDayId = id);
				reliefDays.Setup(r => r.GetForRuleAsync(Dept, It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>()))
					.ReturnsAsync((int _, int id, DateTime from, DateTime to) => ReliefDays.Where(d => d.ReliefRuleId == id && d.Day >= from.Date && d.Day <= to.Date).ToList());
				reliefDays.Setup(r => r.GetByIdForDepartmentAsync(Dept, It.IsAny<int>())).ReturnsAsync((int _, int id) => ReliefDays.FirstOrDefault(d => d.ShiftReliefDayId == id));
				ReliefDaysRepository = reliefDays;

				Shifts.Setup(s => s.GetShiftByIdAsync(ShiftId)).ReturnsAsync(() => Shift);
				Shifts.Setup(s => s.UpdateShiftDatesAsync(Shift, It.IsAny<List<ShiftDay>>(), It.IsAny<CancellationToken>()))
					.Callback((Shift _, List<ShiftDay> days, CancellationToken __) =>
					{
						DateWritesInTransaction.Add(Uow.Open);
						var hook = OnDateWrite;
						OnDateWrite = null;
						hook?.Invoke();
						if (FailDateWrites > 0)
						{
							FailDateWrites--;
							throw new InvalidOperationException("The date write failed.");
						}

						var next = Shift.Days.Select(d => d.ShiftDayId).DefaultIfEmpty(0).Max();
						foreach (var day in days.Where(d => d.ShiftDayId == 0))
							day.ShiftDayId = ++next;
						Shift.Days = days.ToList();
					})
					.ReturnsAsync(true);
				Shifts.Setup(s => s.GetShiftSignpsForShiftDayAsync(It.IsAny<int>()))
					.ReturnsAsync((int id) => SignupsByDay.TryGetValue(id, out var list) ? list : new List<ShiftSignup>());

				LeaveService.Setup(l => l.SaveReliefAsync(Dept, It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int _, string userId, DateTime from, DateTime to, string __, CancellationToken ___) =>
					{
						LeaveSavesInTransaction.Add(Uow.Open);
						var hook = OnLeaveSaved;
						OnLeaveSaved = null;
						hook?.Invoke();
						var period = new MemberLeavePeriod { MemberLeavePeriodId = Leave.Count + 1, DepartmentId = Dept, UserId = userId, StartsOn = from, EndsOn = to,
							Source = (int)MemberLeaveSources.Relief, OffDuty = true, PausesTraining = false };
						Leave.Add(period);
						return period;
					});
				LeaveService.Setup(l => l.RemoveReliefAsync(Dept, It.IsAny<int>(), It.IsAny<CancellationToken>()))
					.ReturnsAsync((int _, int id, CancellationToken __) => Leave.RemoveAll(l => l.MemberLeavePeriodId == id) > 0);

				var departments = new Mock<IDepartmentsService>();
				departments.Setup(d => d.GetDepartmentMemberAsync(It.IsAny<string>(), Dept, false))
					.ReturnsAsync((string userId, int _, bool __) => new DepartmentMember { UserId = userId, DepartmentId = Dept, IsAdmin = userId == Admin });
				departments.Setup(d => d.GetDepartmentByIdAsync(Dept, false)).ReturnsAsync(Department);
				var groups = new Mock<IDepartmentGroupsService>();
				groups.Setup(g => g.GetGroupIdsForAllUsersInDepartmentAsync(Dept)).ReturnsAsync(new Dictionary<string, int>());
				groups.Setup(g => g.GetAllGroupAdminsByDepartmentIdAsync(Dept)).ReturnsAsync(new List<DepartmentGroupMember>());
				var roles = new Mock<IPersonnelRolesService>();
				roles.Setup(r => r.GetRolesForUserAsync(It.IsAny<string>(), Dept)).ReturnsAsync(new List<PersonnelRole>());
				var permissions = new Mock<IPermissionsService>();
				permissions.Setup(p => p.GetPermissionByDepartmentTypeAsync(Dept, PermissionTypes.ManageRotations)).ReturnsAsync((Permission)null);
				var flags = new Mock<IFeatureToggleService>();
				flags.Setup(f => f.IsEnabledAsync(FeatureFlagKeys.ShiftsRotations, Dept, true, It.IsAny<IDictionary<string, string>>())).ReturnsAsync(() => Enabled);
				Events.Setup(e => e.SendMessage(It.IsAny<RotationWorkflowEvent>())).Callback((RotationWorkflowEvent e) => Published.Add(e));

				Service = new ShiftRotationService(patterns.Object, rotations.Object, exceptions.Object, rules.Object, ruleMembers.Object, reliefDays.Object,
					Shifts.Object, departments.Object, groups.Object, roles.Object, permissions.Object, flags.Object, LeaveService.Object,
					new Lazy<IRosterService>(() => Roster.Object), Events.Object, Uow, new Lazy<ITimeOffService>(() => TimeOff.Object));
			}

			private static T Replace<T>(List<T> rows, T row, Func<T, bool> same)
			{
				var index = rows.FindIndex(r => same(r));
				if (index >= 0)
					rows[index] = row;
				return row;
			}

			private static ShiftRotation Copy(ShiftRotation r) => new ShiftRotation
			{
				ShiftRotationId = r.ShiftRotationId, DepartmentId = r.DepartmentId, ShiftId = r.ShiftId, RotationPatternId = r.RotationPatternId, Crew = r.Crew,
				ShiftCode = r.ShiftCode, AnchorDate = r.AnchorDate, GenerateDaysAhead = r.GenerateDaysAhead, GeneratedThrough = r.GeneratedThrough,
				PatternVersion = r.PatternVersion, IsActive = r.IsActive, CreatedOn = r.CreatedOn, CreatedByUserId = r.CreatedByUserId, UpdatedOn = r.UpdatedOn
			};

			private static ReliefRule Copy(ReliefRule r) => new ReliefRule
			{
				ReliefRuleId = r.ReliefRuleId, DepartmentId = r.DepartmentId, ShiftId = r.ShiftId, Name = r.Name, EveryNthTour = r.EveryNthTour,
				TimeOffTypeId = r.TimeOffTypeId, IsActive = r.IsActive, AppliedThrough = r.AppliedThrough, CreatedOn = r.CreatedOn,
				CreatedByUserId = r.CreatedByUserId, UpdatedOn = r.UpdatedOn
			};

			private static Mock<TRepo> Wire<TRepo, T>(Mock<TRepo> mock, List<T> rows, Action<T, int> setId) where TRepo : class, IRepository<T> where T : class, IEntity
			{
				mock.Setup(r => r.InsertAsync(It.IsAny<T>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((T row, CancellationToken _, bool __) =>
				{
					setId(row, rows.Count + 1);
					rows.Add(row);
					return row;
				});
				mock.Setup(r => r.UpdateAsync(It.IsAny<T>(), It.IsAny<CancellationToken>(), It.IsAny<bool>())).ReturnsAsync((T row, CancellationToken _, bool __) => row);
				mock.Setup(r => r.DeleteAsync(It.IsAny<T>(), It.IsAny<CancellationToken>())).ReturnsAsync((T row, CancellationToken _) => rows.Remove(row));
				return mock;
			}

			public RotationPattern Kelly()
			{
				var pattern = RotationPresets.Find(RotationPresets.Kelly).ToPattern(Dept, "Kelly 24/48");
				pattern.RotationPatternId = Patterns.Count + 1;
				Patterns.Add(pattern);
				return pattern;
			}

			public DateTime Today => DateTime.UtcNow.Date;

			public ShiftRotation Binding(RotationPattern pattern, string crew = "A", DateTime? anchor = null) =>
				new ShiftRotation { DepartmentId = Dept, ShiftId = ShiftId, RotationPatternId = pattern.RotationPatternId, Crew = crew, AnchorDate = anchor ?? Today, GenerateDaysAhead = 30 };
		}

		[Test]
		public async Task Binding_adds_the_crews_days_to_the_horizon_and_a_second_pass_adds_nothing()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			// A day from last week stays as it is: the past is a record.
			f.Shift.Days.Add(new ShiftDay { ShiftDayId = 900, ShiftId = ShiftId, Day = f.Today.AddDays(-7) });

			var result = await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);

			result.Succeeded.Should().BeTrue();
			result.Value.DaysToAdd.Should().HaveCount(11, "days 0, 3, ... 30 of a 30-day horizon");
			f.Shift.Days.Select(d => d.Day).Should().Contain(f.Today.AddDays(-7)).And.Contain(f.Today).And.Contain(f.Today.AddDays(30));
			f.Rotations.Single().GeneratedThrough.Should().Be(f.Today.AddDays(30));
			f.Published.Should().ContainSingle(e => e.Change == RotationWorkflowChanges.DaysGenerated && e.DaysGenerated == 11 && e.ActorUserId == Admin);

			var sweep = await f.Service.GenerateAllAsync(DateTime.UtcNow);
			sweep.DaysAdded.Should().Be(0);
			sweep.Failures.Should().Be(0);
			f.Shift.Days.Should().HaveCount(12);
		}

		[Test]
		public async Task Moving_the_crew_removes_future_days_nobody_signed_up_for_and_keeps_the_others()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var signedUpDay = f.Shift.Days.Single(d => d.Day == f.Today.AddDays(3));
			f.SignupsByDay[signedUpDay.ShiftDayId] = new List<ShiftSignup> { new ShiftSignup { UserId = "m1" } };

			var result = await f.Service.SaveRotationAsync(f.Binding(pattern, "B"), true, Admin);

			result.Value.DaysKept.Should().Equal(f.Today.AddDays(3));
			result.Value.DaysToRemove.Should().HaveCount(9, "A's days 6..30 go; today is left alone");
			f.Shift.Days.Select(d => d.Day).Should().Contain(f.Today).And.Contain(f.Today.AddDays(3)).And.Contain(f.Today.AddDays(1)).And.NotContain(f.Today.AddDays(6));
		}

		[Test]
		public async Task Relief_days_are_written_once_and_a_cancelled_one_stays_cancelled()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);

			var saved = await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7 }, groups, Admin);

			saved.Succeeded.Should().BeTrue();
			var written = f.ReliefDays.Where(d => !d.IsCancelled).ToList();
			written.Should().HaveCount(41, "a tour every 3 days over 121 days, one member off each");
			written.GroupBy(d => d.Day).Should().OnlyContain(g => g.Count() == 1);
			f.Leave.Should().HaveCount(41).And.OnlyContain(l => l.Source == (int)MemberLeaveSources.Relief && !l.PausesTraining && l.OffDuty);
			var first = written.Single(d => d.Day == f.Today);
			first.UserId.Should().Be("m1");
			f.Leave.Single(l => l.MemberLeavePeriodId == first.MemberLeavePeriodId).StartsOn.Should().Be(f.Today.AddHours(7));

			// A future relief day (today's may already have started at 07:00).
			var next = written.Single(d => d.Day == f.Today.AddDays(3));
			var cancelled = await f.Service.CancelReliefDayAsync(Dept, next.ShiftReliefDayId, Admin);
			cancelled.Succeeded.Should().BeTrue();
			next.IsCancelled.Should().BeTrue();
			next.CancelledByUserId.Should().Be(Admin);

			await f.Service.GenerateAllAsync(DateTime.UtcNow);
			f.ReliefDays.Should().HaveCount(41, "nothing is written twice");
			next.IsCancelled.Should().BeTrue("a person cancelled it");
			f.Leave.Should().HaveCount(40);
		}

		/// <summary>Wires the time-off mock: the type exists, time off is on, grants write a TimeOff leave period and revokes remove it.</summary>
		private static void WireTimeOff(Fixture f, int typeId, bool enabled = true)
		{
			f.TimeOff.Setup(t => t.IsEnabledAsync(Dept)).ReturnsAsync(enabled);
			f.TimeOff.Setup(t => t.GetTypeAsync(Dept, typeId)).ReturnsAsync(new TimeOffType { TimeOffTypeId = typeId, DepartmentId = Dept, Name = "Kelly day" });
			var nextRequest = 500;
			f.TimeOff.Setup(t => t.GrantReliefAsync(Dept, It.IsAny<string>(), typeId, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, string userId, int __, DateTime from, DateTime to, string ___, CancellationToken ____) =>
				{
					var period = new MemberLeavePeriod
					{
						MemberLeavePeriodId = f.Leave.Count + 1, DepartmentId = Dept, UserId = userId, StartsOn = from, EndsOn = to, Source = (int)MemberLeaveSources.TimeOff,
						TimeOffRequestId = ++nextRequest, OffDuty = true
					};
					f.Leave.Add(period);
					return period;
				});
			f.TimeOff.Setup(t => t.RevokeReliefAsync(Dept, It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
				.ReturnsAsync((int _, int requestId, string __, CancellationToken ___) => f.Leave.RemoveAll(l => l.TimeOffRequestId == requestId) > 0);
		}

		[Test]
		public async Task A_relief_rule_with_a_time_off_type_grants_its_days_as_time_off_and_cancels_them_through_the_request()
		{
			var f = new Fixture();
			WireTimeOff(f, 77);
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);

			var saved = await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7, TimeOffTypeId = 77 }, groups, Admin);

			saved.Succeeded.Should().BeTrue();
			saved.Value.TimeOffTypeId.Should().Be(77);
			var written = f.ReliefDays.Where(d => !d.IsCancelled).ToList();
			written.Should().HaveCount(41).And.OnlyContain(d => d.TimeOffRequestId.HasValue && d.MemberLeavePeriodId.HasValue);
			f.Leave.Should().OnlyContain(l => l.Source == (int)MemberLeaveSources.TimeOff);
			f.LeaveService.Verify(l => l.SaveReliefAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string>(),
				It.IsAny<CancellationToken>()), Times.Never);

			var next = written.Single(d => d.Day == f.Today.AddDays(3));
			var requestId = next.TimeOffRequestId.Value;
			(await f.Service.CancelReliefDayAsync(Dept, next.ShiftReliefDayId, Admin)).Succeeded.Should().BeTrue();
			f.TimeOff.Verify(t => t.RevokeReliefAsync(Dept, requestId, Admin, It.IsAny<CancellationToken>()), Times.Once);
			f.LeaveService.Verify(l => l.RemoveReliefAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
			next.TimeOffRequestId.Should().BeNull();
			f.Leave.Should().HaveCount(40);
		}

		[Test]
		public async Task Relief_falls_back_to_plain_leave_when_time_off_is_off_and_a_missing_type_is_refused()
		{
			var f = new Fixture();
			WireTimeOff(f, 77, enabled: false);
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);

			var missing = await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7, TimeOffTypeId = 12 }, groups, Admin);
			missing.Succeeded.Should().BeFalse();
			missing.Error.Should().Be(RotationErrors.InvalidTimeOffType);

			var saved = await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7, TimeOffTypeId = 77 }, groups, Admin);
			saved.Succeeded.Should().BeTrue();
			f.ReliefDays.Should().HaveCount(41).And.OnlyContain(d => !d.TimeOffRequestId.HasValue);
			f.Leave.Should().OnlyContain(l => l.Source == (int)MemberLeaveSources.Relief);
		}

		[Test]
		public async Task Changing_a_rules_time_off_type_regrants_its_future_days_and_keeps_a_day_a_person_cancelled()
		{
			var f = new Fixture();
			WireTimeOff(f, 77);
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);
			var rule = (await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7 }, groups, Admin)).Value;
			var cancelledByPerson = f.ReliefDays.Single(d => d.Day == f.Today.AddDays(6));
			await f.Service.CancelReliefDayAsync(Dept, cancelledByPerson.ShiftReliefDayId, Admin);

			var saved = await f.Service.SaveReliefRuleAsync(new ReliefRule
			{
				ReliefRuleId = rule.ReliefRuleId, DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7, TimeOffTypeId = 77
			}, groups, Admin);

			saved.Succeeded.Should().BeTrue();
			var future = f.ReliefDays.Where(d => d.Day > f.Today && !d.IsCancelled).ToList();
			future.Should().NotBeEmpty().And.OnlyContain(d => d.TimeOffRequestId.HasValue, "future days come back as time off");
			cancelledByPerson.IsCancelled.Should().BeTrue("a person cancelled it");
			cancelledByPerson.TimeOffRequestId.Should().BeNull();
		}

		[Test]
		public async Task A_relief_day_that_has_started_cannot_be_cancelled()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var leave = new MemberLeavePeriod { MemberLeavePeriodId = 500, DepartmentId = Dept, UserId = "m1", Source = (int)MemberLeaveSources.Relief, OffDuty = true };
			f.Leave.Add(leave);
			var yesterday = new ShiftReliefDay { ShiftReliefDayId = 900, DepartmentId = Dept, ReliefRuleId = 1, ShiftId = ShiftId, UserId = "m1", Day = f.Today.AddDays(-1), MemberLeavePeriodId = 500 };
			f.ReliefDays.Add(yesterday);

			var result = await f.Service.CancelReliefDayAsync(Dept, yesterday.ShiftReliefDayId, Admin);

			result.Error.Should().Be(RotationErrors.AlreadyCancelled, "the tour started yesterday at 07:00");
			yesterday.IsCancelled.Should().BeFalse();
			f.Leave.Should().Contain(leave, "the off-duty period stays with the day");
		}

		[Test]
		public async Task Relief_grants_and_cancellations_commit_with_their_ledger_rows_and_a_failed_ledger_write_rolls_the_period_back()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);
			await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7 }, groups, Admin);
			f.LeaveSavesInTransaction.Should().HaveCount(41).And.OnlyContain(open => open, "each period is saved inside its grant's transaction");

			// A second writer (the other host's run) won the ledger row: the insert fails and the period saved with it rolls back.
			f.Uow.Reset();
			f.ReliefDays.Clear();
			f.ReliefDaysRepository.Setup(r => r.InsertAsync(It.IsAny<ShiftReliefDay>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ThrowsAsync(new InvalidOperationException("UX_ShiftReliefDays_Rule_User_Day"));

			var run = await f.Service.GenerateAllAsync(DateTime.UtcNow);

			run.Failures.Should().Be(1);
			f.Uow.Discards.Should().Be(1, "the leave period and the ledger insert are one transaction");
			f.Uow.Open.Should().BeFalse();
		}

		[Test]
		public async Task A_cancellation_only_relief_change_clears_the_roster_cache()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);
			var rule = (await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7 }, groups, Admin)).Value;
			f.Roster.Invocations.Clear();

			// m7 leaves the stagger: their future relief days are cancelled and nothing new is written.
			groups.Remove("m7");
			var saved = await f.Service.SaveReliefRuleAsync(new ReliefRule { ReliefRuleId = rule.ReliefRuleId, DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7 }, groups, Admin);

			saved.Succeeded.Should().BeTrue();
			f.ReliefDays.Where(d => d.UserId == "m7" && d.Day > f.Today).Should().NotBeEmpty().And.OnlyContain(d => d.IsCancelled);
			f.Roster.Verify(r => r.InvalidateAsync(Dept), Times.AtLeastOnce());
		}

		[Test]
		public async Task A_relief_rule_and_its_groups_are_replaced_in_one_transaction()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);
			f.Uow.Reset();
			var inserts = 0;
			f.RuleMembersRepository.Setup(r => r.InsertAsync(It.IsAny<ReliefRuleMember>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()))
				.ReturnsAsync((ReliefRuleMember m, CancellationToken _, bool __) =>
				{
					if (++inserts == 3)
						throw new InvalidOperationException("The member insert failed.");
					return m;
				});

			Func<Task> save = () => f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7 }, groups, Admin);

			await save.Should().ThrowAsync<InvalidOperationException>();
			f.Uow.Begins.Should().Be(1);
			f.Uow.Discards.Should().Be(1, "the rule, the group delete and the inserts so far roll back together");
			f.Uow.Commits.Should().Be(0);
			f.Leave.Should().BeEmpty("no relief is written for a rule that was not saved");
		}

		[Test]
		public async Task The_sweep_does_not_turn_back_on_a_relief_rule_turned_off_during_the_run()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var groups = Enumerable.Range(1, 7).ToDictionary(i => "m" + i, i => i);
			var rule = (await f.Service.SaveReliefRuleAsync(new ReliefRule { DepartmentId = Dept, ShiftId = ShiftId, Name = "Kelly", EveryNthTour = 7 }, groups, Admin)).Value;
			f.ReliefDays.Remove(f.ReliefDays.Last());
			f.CopyReads = true;
			// The manager turns the rule off while the run is writing its relief days.
			f.OnLeaveSaved = () => f.Rules.Single(r => r.ReliefRuleId == rule.ReliefRuleId).IsActive = false;

			await f.Service.GenerateAllAsync(DateTime.UtcNow);

			f.Rules.Single(r => r.ReliefRuleId == rule.ReliefRuleId).IsActive.Should().BeFalse("the run writes AppliedThrough only, and only to an active rule");
		}

		[Test]
		public async Task A_skip_exception_removes_the_future_day_and_its_relief()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);

			var result = await f.Service.SaveExceptionAsync(new ShiftDayException
			{
				DepartmentId = Dept, ShiftId = ShiftId, Day = f.Today.AddDays(6), Kind = (int)ShiftDayExceptionKinds.Holiday, Note = "Station closed"
			}, Admin);

			result.Succeeded.Should().BeTrue();
			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today.AddDays(6));
			(await f.Service.SaveExceptionAsync(new ShiftDayException { DepartmentId = Dept, ShiftId = ShiftId, Day = f.Today.AddDays(-1), Kind = 0 }, Admin))
				.Error.Should().Be(RotationErrors.InvalidException, "the past is a record");
		}

		[Test]
		public async Task Only_managers_write_and_nothing_happens_with_the_flag_off()
		{
			var f = new Fixture();
			var pattern = f.Kelly();

			(await f.Service.SaveRotationAsync(f.Binding(pattern), false, Member)).Error.Should().Be(RotationErrors.NotAllowed);
			(await f.Service.SavePatternAsync(RotationPresets.Find(RotationPresets.Pitman).ToPattern(Dept, "2-2-3"), Member)).Error.Should().Be(RotationErrors.NotAllowed);
			f.Enabled = false;
			(await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin)).Error.Should().Be(RotationErrors.Disabled);
			(await f.Service.GenerateAllAsync(DateTime.UtcNow)).Bindings.Should().Be(0);
			f.Shift.Days.Should().BeEmpty();
		}

		[Test]
		public async Task Saving_a_pattern_validates_the_grid_and_a_changed_grid_bumps_the_version_and_reapplies()
		{
			var f = new Fixture();
			var bad = new RotationPattern { DepartmentId = Dept, Name = "Bad", CycleDays = 3, Crews = "A,B", Grid = "W,O,O" };
			var refused = await f.Service.SavePatternAsync(bad, Admin);
			refused.Error.Should().Be(RotationErrors.InvalidGrid);
			refused.GridError.Should().Be(RotationGridErrors.RowCountMismatch);

			var pattern = (await f.Service.SavePatternAsync(new RotationPattern { DepartmentId = Dept, Name = "Two crews", CycleDays = 2, Crews = "A,B", Grid = "W,O|O,W" }, Admin)).Value;
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			f.Shift.Days.Should().HaveCount(16);

			// An edit posts a new copy (the stored row is not the edited object).
			var edit = new RotationPattern { RotationPatternId = pattern.RotationPatternId, DepartmentId = Dept, Name = pattern.Name, CycleDays = 3, Crews = "A,B", Grid = "W,W,O|O,O,W" };
			var changed = await f.Service.SavePatternAsync(edit, Admin);
			changed.Value.Version.Should().Be(2);
			f.Published.Should().Contain(e => e.Change == RotationWorkflowChanges.PatternChanged && e.PatternVersion == 2);
			f.Shift.Days.Select(d => d.Day).Should().Contain(f.Today.AddDays(1), "A now works two days in three");
			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today.AddDays(2));
		}

		private static async Task<RotationPattern> TwoCrews(Fixture f) =>
			(await f.Service.SavePatternAsync(new RotationPattern { DepartmentId = Dept, Name = "Two crews", CycleDays = 2, Crews = "A,B", Grid = "W,O|O,W" }, Admin)).Value;

		[Test]
		public async Task A_pattern_edit_takes_effect_from_tomorrow_and_the_nightly_run_leaves_today_alone()
		{
			var f = new Fixture();
			var pattern = await TwoCrews(f);
			// Crew B works the odd days: not today.
			await f.Service.SaveRotationAsync(f.Binding(pattern, "B"), false, Admin);
			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today);

			// B now works days 0 and 1 of three: today would be a work day under the new grid.
			var edit = new RotationPattern { RotationPatternId = pattern.RotationPatternId, DepartmentId = Dept, Name = pattern.Name, CycleDays = 3, Crews = "A,B", Grid = "O,O,W|W,W,O" };
			(await f.Service.SavePatternAsync(edit, Admin)).Succeeded.Should().BeTrue();

			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today, "today's schedule stays as it was").And.Contain(f.Today.AddDays(4)).And.NotContain(f.Today.AddDays(5));
			f.Published.Should().Contain(e => e.Change == RotationWorkflowChanges.PatternChanged && e.EffectiveFrom == f.Today.AddDays(1));

			await f.Service.GenerateAllAsync(DateTime.UtcNow);
			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today, "the nightly run rolls forward from tomorrow");
		}

		[Test]
		public async Task A_pattern_edit_whose_reapply_failed_stays_pending_and_the_nightly_run_finishes_it_with_removals()
		{
			var f = new Fixture();
			var pattern = await TwoCrews(f);
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			f.Rotations.Single().PatternVersion.Should().Be(1);

			f.FailDateWrites = 1;
			var edit = new RotationPattern { RotationPatternId = pattern.RotationPatternId, DepartmentId = Dept, Name = pattern.Name, CycleDays = 3, Crews = "A,B", Grid = "W,W,O|O,O,W" };
			(await f.Service.SavePatternAsync(edit, Admin)).Succeeded.Should().BeTrue("the pattern is saved; its re-apply is retried");

			f.Uow.Discards.Should().Be(1);
			f.Rotations.Single().PatternVersion.Should().Be(1, "the binding still follows the old version");
			f.Shift.Days.Select(d => d.Day).Should().Contain(f.Today.AddDays(2), "nothing was removed yet");

			var run = await f.Service.GenerateAllAsync(DateTime.UtcNow);

			run.Failures.Should().Be(0);
			f.Rotations.Single().PatternVersion.Should().Be(2);
			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today.AddDays(2), "the edit's removal was finished").And.Contain(f.Today.AddDays(4));
		}

		[Test]
		public async Task A_pending_binding_is_finished_by_a_save_of_its_pattern_that_changes_nothing()
		{
			var f = new Fixture();
			var pattern = await TwoCrews(f);
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			f.FailDateWrites = 1;
			var edit = new RotationPattern { RotationPatternId = pattern.RotationPatternId, DepartmentId = Dept, Name = pattern.Name, CycleDays = 3, Crews = "A,B", Grid = "W,W,O|O,O,W" };
			await f.Service.SavePatternAsync(edit, Admin);

			var rename = new RotationPattern { RotationPatternId = pattern.RotationPatternId, DepartmentId = Dept, Name = "Renamed", CycleDays = 3, Crews = "A,B", Grid = "W,W,O|O,O,W" };
			(await f.Service.SavePatternAsync(rename, Admin)).Value.Version.Should().Be(2, "a rename does not bump the version");

			f.Rotations.Single().PatternVersion.Should().Be(2);
			f.Shift.Days.Select(d => d.Day).Should().NotContain(f.Today.AddDays(2));
		}

		[Test]
		public async Task The_sweep_does_not_write_back_a_binding_removed_during_the_run()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			f.Shift.Days = f.Shift.Days.Where(d => d.Day != f.Today.AddDays(9)).ToList();
			f.CopyReads = true;
			// The manager removes the rotation while the run is writing its days.
			f.OnDateWrite = () => f.Rotations.Single().IsActive = false;

			var run = await f.Service.GenerateAllAsync(DateTime.UtcNow);

			run.Failures.Should().Be(0);
			f.Rotations.Single().IsActive.Should().BeFalse("the run records progress only on the binding as it applied it");
		}

		[Test]
		public async Task Preview_and_save_plan_the_same_default_horizon_and_a_preview_without_removal_reads_no_sign_ups()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			var binding = f.Binding(pattern);
			binding.GenerateDaysAhead = 0;

			var preview = await f.Service.PreviewAsync(binding, Admin);
			preview.Value.GenerateThrough.Should().Be(f.Today.AddDays(ShiftRotation.DefaultDaysAhead), "0 is the default horizon, as the save stores it");
			var zero = f.Binding(pattern);
			zero.GenerateDaysAhead = 0;
			var saved = await f.Service.SaveRotationAsync(zero, false, Admin);
			f.Rotations.Single().GenerateDaysAhead.Should().Be(ShiftRotation.DefaultDaysAhead);
			saved.Value.GenerateThrough.Should().Be(preview.Value.GenerateThrough);
			preview.Value.DaysToAdd.Should().Equal(f.Shift.Days.Select(d => d.Day).OrderBy(d => d), "the preview planned what the save wrote");

			f.Shifts.Invocations.Clear();
			var moved = await f.Service.PreviewAsync(f.Binding(pattern, "B"), Admin, removeOffPatternDays: false);
			moved.Value.DaysToRemove.Should().BeEmpty("the save with removal off removes nothing");
			moved.Value.DaysKept.Should().BeEmpty();
			f.Shifts.Verify(s => s.GetShiftSignpsForShiftDayAsync(It.IsAny<int>()), Times.Never);
			(await f.Service.PreviewAsync(f.Binding(pattern, "B"), Admin)).Value.DaysToRemove.Should().NotBeEmpty();
		}

		[Test]
		public async Task Exception_changes_and_their_date_reconciliation_commit_together()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			var moved = (await f.Service.SaveExceptionAsync(new ShiftDayException
			{
				DepartmentId = Dept, ShiftId = ShiftId, Day = f.Today.AddDays(6), Kind = (int)ShiftDayExceptionKinds.Moved, MovedToDay = f.Today.AddDays(7)
			}, Admin)).Value;
			f.Shift.Days.Select(d => d.Day).Should().Contain(f.Today.AddDays(7)).And.NotContain(f.Today.AddDays(6));
			f.DateWritesInTransaction.Should().OnlyContain(open => open);

			f.Uow.Reset();
			f.FailDateWrites = 1;
			Func<Task> delete = () => f.Service.DeleteExceptionAsync(Dept, moved.ShiftDayExceptionId, Admin);

			await delete.Should().ThrowAsync<InvalidOperationException>();
			f.ExceptionDeletesInTransaction.Should().Equal(true);
			f.Uow.Begins.Should().Be(1, "the delete and the date write are one transaction");
			f.Uow.Discards.Should().Be(1);
			f.Uow.Commits.Should().Be(0);
		}

		[Test]
		public async Task Crews_follow_the_effective_schedule()
		{
			var f = new Fixture();
			var pattern = f.Kelly();
			await f.Service.SaveRotationAsync(f.Binding(pattern), false, Admin);
			f.Exceptions.Add(new ShiftDayException { ShiftDayExceptionId = 1, DepartmentId = Dept, ShiftId = ShiftId, Day = f.Today, Kind = (int)ShiftDayExceptionKinds.Holiday });
			f.Exceptions.Add(new ShiftDayException
			{
				ShiftDayExceptionId = 2, DepartmentId = Dept, ShiftId = ShiftId, Day = f.Today.AddDays(3), Kind = (int)ShiftDayExceptionKinds.Moved, MovedToDay = f.Today.AddDays(4)
			});

			var crew = (await f.Service.GetCrewsAsync(Dept, DateTime.UtcNow)).Single();

			crew.WorksToday.Should().BeFalse("today is a holiday for the crew");
			crew.NextWorkDay.Should().Be(f.Today.AddDays(4), "the next tour moved a day later");
		}
	}
}
