using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.DepartmentTasks;

namespace Resgrid.Tests.Models
{
	[TestFixture]
	public class DepartmentTaskRulesTests
	{
		private static readonly DateTime Now = new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);

		private static DepartmentTask Task(DepartmentTaskStates state, DateTime? due) => new DepartmentTask { Id = "t", State = (int)state, DueOn = due };

		[TestCase(DepartmentTaskStates.Open, DepartmentTaskStates.InProgress, false, true)]
		[TestCase(DepartmentTaskStates.Blocked, DepartmentTaskStates.InProgress, false, true)]
		[TestCase(DepartmentTaskStates.Done, DepartmentTaskStates.InProgress, false, false)]
		[TestCase(DepartmentTaskStates.Done, DepartmentTaskStates.InProgress, true, true)]
		[TestCase(DepartmentTaskStates.Open, DepartmentTaskStates.Blocked, false, true)]
		[TestCase(DepartmentTaskStates.InProgress, DepartmentTaskStates.Blocked, false, true)]
		[TestCase(DepartmentTaskStates.Done, DepartmentTaskStates.Blocked, true, false)]
		[TestCase(DepartmentTaskStates.Open, DepartmentTaskStates.Done, false, true)]
		[TestCase(DepartmentTaskStates.InProgress, DepartmentTaskStates.Done, false, true)]
		[TestCase(DepartmentTaskStates.Blocked, DepartmentTaskStates.Done, false, false)]
		[TestCase(DepartmentTaskStates.Done, DepartmentTaskStates.Verified, true, true)]
		[TestCase(DepartmentTaskStates.Done, DepartmentTaskStates.Verified, false, false)]
		[TestCase(DepartmentTaskStates.InProgress, DepartmentTaskStates.Verified, true, false)]
		[TestCase(DepartmentTaskStates.Open, DepartmentTaskStates.Cancelled, false, true)]
		[TestCase(DepartmentTaskStates.Blocked, DepartmentTaskStates.Cancelled, false, true)]
		[TestCase(DepartmentTaskStates.Done, DepartmentTaskStates.Cancelled, true, false)]
		[TestCase(DepartmentTaskStates.Verified, DepartmentTaskStates.Cancelled, true, false)]
		[TestCase(DepartmentTaskStates.Done, DepartmentTaskStates.Open, false, true)]
		[TestCase(DepartmentTaskStates.Verified, DepartmentTaskStates.Open, true, true)]
		[TestCase(DepartmentTaskStates.Cancelled, DepartmentTaskStates.Open, false, true)]
		[TestCase(DepartmentTaskStates.InProgress, DepartmentTaskStates.Open, false, false)]
		public void Transitions_follow_the_state_machine(DepartmentTaskStates from, DepartmentTaskStates to, bool requiresVerification, bool allowed)
		{
			DepartmentTaskRules.CanTransition(from, to, requiresVerification).Should().Be(allowed);
		}

		[Test]
		public void Done_is_closed_only_without_verification_and_verified_and_cancelled_always()
		{
			DepartmentTaskRules.IsClosed(Task(DepartmentTaskStates.Done, null), false).Should().BeTrue();
			DepartmentTaskRules.IsClosed(Task(DepartmentTaskStates.Done, null), true).Should().BeFalse();
			DepartmentTaskRules.IsClosed(Task(DepartmentTaskStates.Verified, null), true).Should().BeTrue();
			DepartmentTaskRules.IsClosed(Task(DepartmentTaskStates.Cancelled, null), false).Should().BeTrue();
			DepartmentTaskRules.IsClosed(Task(DepartmentTaskStates.Blocked, null), false).Should().BeFalse();
		}

		[Test]
		public void Overdue_needs_open_work_and_a_passed_due_date()
		{
			DepartmentTaskRules.IsOverdue(Task(DepartmentTaskStates.Open, Now.AddMinutes(-1)), Now).Should().BeTrue();
			DepartmentTaskRules.IsOverdue(Task(DepartmentTaskStates.Blocked, Now), Now).Should().BeTrue();
			DepartmentTaskRules.IsOverdue(Task(DepartmentTaskStates.InProgress, Now.AddMinutes(1)), Now).Should().BeFalse();
			DepartmentTaskRules.IsOverdue(Task(DepartmentTaskStates.Done, Now.AddDays(-1)), Now).Should().BeFalse();
			DepartmentTaskRules.IsOverdue(Task(DepartmentTaskStates.Open, null), Now).Should().BeFalse();
			DepartmentTaskRules.IsOverdue(null, Now).Should().BeFalse();
		}

		[Test]
		public void Due_soon_goes_inside_its_window_and_due_at_the_due_time_each_once()
		{
			var task = Task(DepartmentTaskStates.Open, Now.AddMinutes(30));
			DepartmentTaskRules.DueReminders(task, 60, new HashSet<int>(), Now).Should().Equal(DepartmentTaskReminderSteps.DueSoon);
			DepartmentTaskRules.DueReminders(task, 20, new HashSet<int>(), Now).Should().BeEmpty("the window opens 20 minutes before");
			DepartmentTaskRules.DueReminders(task, 0, new HashSet<int>(), Now).Should().BeEmpty("0 switches due-soon off");
			DepartmentTaskRules.DueReminders(task, 60, new HashSet<int> { (int)DepartmentTaskReminderSteps.DueSoon }, Now).Should().BeEmpty();

			var due = Task(DepartmentTaskStates.InProgress, Now.AddMinutes(-5));
			DepartmentTaskRules.DueReminders(due, 60, new HashSet<int>(), Now).Should().Equal(DepartmentTaskReminderSteps.Due);
			DepartmentTaskRules.DueReminders(due, 60, new HashSet<int> { (int)DepartmentTaskReminderSteps.Due }, Now).Should().BeEmpty();
			DepartmentTaskRules.DueReminders(Task(DepartmentTaskStates.Done, Now.AddMinutes(-5)), 60, new HashSet<int>(), Now).Should().BeEmpty();
		}

		[Test]
		public void Escalation_rungs_fire_once_each_after_their_minutes()
		{
			var ladder = new List<DepartmentTaskEscalationStep>
			{
				new DepartmentTaskEscalationStep { AfterMinutes = 0 }, new DepartmentTaskEscalationStep { AfterMinutes = 60 }, new DepartmentTaskEscalationStep { AfterMinutes = 240 }
			};
			var task = Task(DepartmentTaskStates.Open, Now.AddMinutes(-90));
			DepartmentTaskRules.DueEscalations(task, ladder, new HashSet<int>(), Now).Should().Equal(1, 2);
			DepartmentTaskRules.DueEscalations(task, ladder, new HashSet<int> { 1 }, Now).Should().Equal(2);
			DepartmentTaskRules.DueEscalations(task, ladder, new HashSet<int> { 1, 2 }, Now).Should().BeEmpty();
			DepartmentTaskRules.DueEscalations(Task(DepartmentTaskStates.Cancelled, Now.AddDays(-1)), ladder, new HashSet<int>(), Now).Should().BeEmpty();
			DepartmentTaskRules.DueEscalations(task, null, new HashSet<int>(), Now).Should().BeEmpty();
		}

		[Test]
		public void Ladder_reads_sorted_at_most_five_rungs_and_ignores_bad_json()
		{
			DepartmentTaskRules.Ladder(null).Should().BeEmpty();
			DepartmentTaskRules.Ladder("{ not json").Should().BeEmpty();
			var json = Newtonsoft.Json.JsonConvert.SerializeObject(Enumerable.Range(0, 7).Reverse().Select(i => new DepartmentTaskEscalationStep { AfterMinutes = i * 10 }).ToList());
			var ladder = DepartmentTaskRules.Ladder(json);
			ladder.Should().HaveCount(5);
			ladder.Select(s => s.AfterMinutes).Should().BeInAscendingOrder();
			ladder[0].AfterMinutes.Should().Be(0);
		}

		[Test]
		public void Presets_are_the_four_generic_categories_and_corrective_action_needs_verification_and_a_note()
		{
			var presets = DepartmentTaskRules.Presets();
			presets.Select(p => p.Name).Should().Equal("Corrective action", "Maintenance", "Administrative", "Follow-up");
			var corrective = presets[0];
			corrective.RequiresVerification.Should().BeTrue();
			corrective.CompletionNoteRequired.Should().BeTrue();
			corrective.VerifierMustDiffer.Should().BeTrue("separation of duties is on by default (§12.4)");
			presets.Skip(1).Should().OnlyContain(p => !p.RequiresVerification);
			DepartmentTaskRules.Presets().Should().NotBeSameAs(presets, "each department gets its own copies");
		}

		[Test]
		public void Final_and_open_work_sets_do_not_overlap()
		{
			foreach (DepartmentTaskStates state in Enum.GetValues(typeof(DepartmentTaskStates)))
				(DepartmentTaskRules.IsFinal(state) && DepartmentTaskRules.IsOpenWork(state)).Should().BeFalse();
			DepartmentTaskRules.IsOpenWork(DepartmentTaskStates.Done).Should().BeFalse();
		}

		[Test]
		public void Only_the_task_tables_content_is_protected()
		{
			WorkforceTables.IsProtected(typeof(DepartmentTask)).Should().BeTrue();
			WorkforceTables.IsProtected(typeof(DepartmentTaskEvent)).Should().BeTrue();
			WorkforceTables.IsProtected(typeof(DepartmentTaskCategory)).Should().BeFalse();
			WorkforceTables.Fields<DepartmentTask>().Keys.Should().Equal("departmenttasks.content");
			WorkforceTables.Fields<DepartmentTaskEvent>().Keys.Should().Equal("departmenttaskevents.content");
			WorkforceTables.Fields<DepartmentTaskCategory>().Should().BeEmpty();
		}
	}
}
