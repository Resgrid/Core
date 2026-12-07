using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.Services;
using Resgrid.Workers.Framework.Logic;

namespace Resgrid.Tests.Shifts
{
	/// <summary>Shift-driven staffing's worker phase: a locked department is skipped and one department's failure never stops the rest.</summary>
	[TestFixture]
	public class ShiftStaffingAutomationLogicTests
	{
		[Test]
		public async Task Locked_and_failing_departments_never_stop_the_others()
		{
			var ran = new List<int>();

			var result = await ShiftStaffingAutomationLogic.RunDepartmentsAsync(new[] { 1, 2, 3, 4 },
				departmentId => Task.FromResult(departmentId == 2),
				departmentId =>
				{
					ran.Add(departmentId);
					if (departmentId == 3)
						throw new InvalidOperationException("department 3 failed");
					return Task.FromResult(new ShiftStaffingAutomationRunResult { DepartmentId = departmentId, Applied = 2, Skipped = 1, Deferred = 1, Failed = 1 });
				}, CancellationToken.None);

			ran.Should().Equal(1, 3, 4);
			result.Departments.Should().Be(4);
			result.Locked.Should().Be(1);
			result.Errored.Should().Be(1);
			result.Applied.Should().Be(4);
			result.Skipped.Should().Be(2);
			result.Deferred.Should().Be(2);
			result.Failed.Should().Be(2);
		}

		[Test]
		public async Task A_department_stopped_by_a_lock_taken_during_its_pass_counts_as_locked()
		{
			var result = await ShiftStaffingAutomationLogic.RunDepartmentsAsync(new[] { 1, 2 }, _ => Task.FromResult(false),
				departmentId => Task.FromResult(new ShiftStaffingAutomationRunResult { DepartmentId = departmentId, Applied = 1, Locked = departmentId == 2 }),
				CancellationToken.None);

			result.Locked.Should().Be(1);
			result.Applied.Should().Be(2);
		}

		[Test]
		public async Task A_cancelled_pass_stops()
		{
			using var cancellation = new CancellationTokenSource();

			Func<Task> pass = () => ShiftStaffingAutomationLogic.RunDepartmentsAsync(new[] { 1, 2 }, _ => Task.FromResult(false), departmentId =>
			{
				cancellation.Cancel();
				cancellation.Token.ThrowIfCancellationRequested();
				return Task.FromResult(new ShiftStaffingAutomationRunResult());
			}, cancellation.Token);

			await pass.Should().ThrowAsync<OperationCanceledException>();
		}
	}
}
