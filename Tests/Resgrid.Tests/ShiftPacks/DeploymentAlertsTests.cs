using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Invoicing;
using Resgrid.Model.ShiftPacks;
using Resgrid.Services;
using MvcPacks = Resgrid.Web.Areas.User.Controllers.ShiftPacksController;
using Resgrid.Web.Areas.User.Models.ShiftPacks;

namespace Resgrid.Tests.ShiftPacks
{
	/// <summary>
	/// Shifts SM9 deployment rotation alerts: day numbering (day 1 = the start day), the latest-only send with the earlier due days recorded as
	/// skipped, the next alert day, the NWCG preset (14, 21, 28), the day counts from deployments (the later of the deployment start and when the
	/// member was added, in the deployment's zone; removed members and closed deployments left out), and the MVC settings form.
	/// </summary>
	[TestFixture]
	public class DeploymentAlertsTests
	{
		private static readonly DeploymentAlertSettings Nwcg = DeploymentAlertPresets.Build(DeploymentAlertPresets.Nwcg);

		[Test]
		public void Day_one_is_the_start_day()
		{
			var start = new DateTime(2026, 12, 1, 18, 0, 0);
			DeploymentDayMath.DayNumber(start, start.Date).Should().Be(1);
			DeploymentDayMath.DayNumber(start, new DateTime(2026, 12, 14, 7, 0, 0)).Should().Be(14);
			DeploymentDayMath.DayNumber(start, start.AddDays(-2)).Should().Be(0);
		}

		[Test]
		public void The_nwcg_preset_alerts_on_14_21_and_28()
		{
			Nwcg.PresetKey.Should().Be("nwcg");
			Nwcg.Days().Should().Equal(14, 21, 28);
			Nwcg.NotifyMember.Should().BeTrue();
			Nwcg.NotifyManagers.Should().BeTrue();
			DeploymentAlertPresets.Build("anything").PresetKey.Should().Be(DeploymentAlertPresets.Custom);
			DeploymentAlertPresets.NwcgSource.Should().Contain("PMS 902");
		}

		[Test]
		public void Only_the_latest_due_day_is_sent_and_the_earlier_ones_are_skipped()
		{
			var (send, skip) = DeploymentDayMath.Due(Nwcg, 22, Array.Empty<int>());
			send.Should().Be(21);
			skip.Should().Equal(14);

			(send, skip) = DeploymentDayMath.Due(Nwcg, 30, new[] { 14 });
			send.Should().Be(28);
			skip.Should().Equal(21);
		}

		[Test]
		public void Nothing_is_due_before_the_first_day_or_once_sent()
		{
			DeploymentDayMath.Due(Nwcg, 13, Array.Empty<int>()).Send.Should().BeNull();
			DeploymentDayMath.Due(Nwcg, 14, new[] { 14 }).Send.Should().BeNull();
			DeploymentDayMath.Due(Nwcg, 25, new[] { 14, 21 }).Send.Should().BeNull();
			DeploymentDayMath.Due(null, 25, null).Send.Should().BeNull();
		}

		[Test]
		public void The_next_alert_day_follows_today()
		{
			DeploymentDayMath.NextAlertDay(Nwcg, 1).Should().Be(14);
			DeploymentDayMath.NextAlertDay(Nwcg, 14).Should().Be(21);
			DeploymentDayMath.NextAlertDay(Nwcg, 28).Should().BeNull();
			DeploymentDayMath.NextAlertDay(null, 5).Should().BeNull();
		}

		[Test]
		public void Settings_are_normalized_and_validated()
		{
			var settings = DeploymentAlertsService.Normalize(new DeploymentAlertSettings { AlertDays = new List<int> { 21, 7 }, PresetKey = " Custom " });
			settings.AlertDays.Should().Equal(7, 21);
			settings.PresetKey.Should().Be("custom");
			DeploymentAlertsService.Normalize(new DeploymentAlertSettings()).PresetKey.Should().Be("custom");

			new DeploymentAlertSettings { AlertDays = new List<int> { 366 } }.Validate().Should().Contain("AlertDays");
			new DeploymentAlertSettings { AlertDays = Enumerable.Range(1, 11).ToList() }.Validate().Should().Contain("AlertDays");
			new DeploymentAlertSettings { AlertDays = new List<int> { 5, 5 } }.Validate().Should().Contain("AlertDaysDuplicate");
		}

		[Test]
		public void Only_active_and_demobilizing_deployments_count()
		{
			DeploymentAlertsService.IsDeployed((int)DeploymentStatuses.Active).Should().BeTrue();
			DeploymentAlertsService.IsDeployed((int)DeploymentStatuses.Demobilizing).Should().BeTrue();
			DeploymentAlertsService.IsDeployed((int)DeploymentStatuses.Standby).Should().BeFalse();
			DeploymentAlertsService.IsDeployed((int)DeploymentStatuses.Completed).Should().BeFalse();
		}

		[Test]
		public void Day_counts_start_at_the_later_of_deployment_start_and_added_and_skip_removed_members()
		{
			var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
			var deployment = new Deployment
			{
				DeploymentId = "dep-1", DepartmentId = 5, Name = "Wildfire strike team", Status = (int)DeploymentStatuses.Active, MaxDays = 14,
				StartOn = new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc), LocalTimeZoneId = "UTC",
				Personnel = new List<DeploymentPersonnel>
				{
					new DeploymentPersonnel { UserId = "early", AddedOn = new DateTime(2026, 11, 28), DisplayName = "Early" },
					new DeploymentPersonnel { UserId = "late", AddedOn = new DateTime(2026, 12, 10, 9, 0, 0), DisplayName = "Late" },
					new DeploymentPersonnel { UserId = "home", AddedOn = new DateTime(2026, 12, 1), RemovedOn = now.AddDays(-1) },
					new DeploymentPersonnel { UserId = "LATE", AddedOn = new DateTime(2026, 12, 15) }
				}
			};
			var closed = new Deployment { DeploymentId = "dep-2", Status = (int)DeploymentStatuses.Completed, Personnel = deployment.Personnel };

			var counts = DeploymentAlertsService.DayCounts(new[] { deployment, closed }, new Department { DepartmentId = 5, TimeZone = "UTC" }, Nwcg, now);

			counts.Select(c => c.UserId).Should().BeEquivalentTo(new[] { "early", "late" });
			var early = counts.Single(c => c.UserId == "early");
			early.Day.Should().Be(22);
			early.StartLocal.Should().Be(new DateTime(2026, 12, 1));
			early.ReachedAlertDays.Should().Equal(14, 21);
			early.NextAlertDay.Should().Be(28);
			early.MaxDays.Should().Be(14);
			early.DeploymentName.Should().Be("Wildfire strike team");
			var late = counts.Single(c => c.UserId == "late");
			late.Day.Should().Be(13);
			late.Name.Should().Be("Late");
			late.NextAlertDay.Should().Be(14);
		}

		[Test]
		public void Day_counts_use_the_deployments_time_zone()
		{
			// 06:00 UTC on 22 December is still 21 December in Pacific time.
			var now = new DateTime(2026, 12, 22, 6, 0, 0, DateTimeKind.Utc);
			var deployment = new Deployment
			{
				DeploymentId = "dep-1", Status = (int)DeploymentStatuses.Active, StartOn = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc),
				LocalTimeZoneId = "America/Los_Angeles",
				Personnel = new List<DeploymentPersonnel> { new DeploymentPersonnel { UserId = "u", AddedOn = new DateTime(2026, 11, 1) } }
			};

			var counts = DeploymentAlertsService.DayCounts(new[] { deployment }, new Department { TimeZone = "UTC" }, null, now);

			counts.Single().Day.Should().Be(21);
			counts.Single().NextAlertDay.Should().BeNull();
			counts.Single().ReachedAlertDays.Should().BeEmpty();
		}

		[Test]
		public void The_mvc_form_reads_the_preset_or_the_custom_days()
		{
			var nwcg = MvcPacks.ToAlertSettings(new DeploymentAlertsInput { PresetKey = "NWCG", AlertDays = "1, 2", NotifyMember = true }, out var unreadable);
			unreadable.Should().BeFalse();
			nwcg.Days().Should().Equal(14, 21, 28);
			nwcg.NotifyMember.Should().BeTrue();
			nwcg.NotifyManagers.Should().BeFalse();

			var custom = MvcPacks.ToAlertSettings(new DeploymentAlertsInput { PresetKey = "custom", AlertDays = "7, 14;21 28" }, out unreadable);
			unreadable.Should().BeFalse();
			custom.AlertDays.Should().Equal(7, 14, 21, 28);
			custom.PresetKey.Should().Be("custom");

			MvcPacks.ToAlertSettings(new DeploymentAlertsInput { PresetKey = "custom", AlertDays = "7, two" }, out unreadable);
			unreadable.Should().BeTrue();
		}
	}
}
