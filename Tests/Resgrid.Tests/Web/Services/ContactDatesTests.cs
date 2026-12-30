using System;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Web.Services.Controllers.v4;

namespace Resgrid.Tests.Web.Services
{
	/// <summary>The contact dates without a "Utc" suffix are the department's wall clock, not the stored UTC value.</summary>
	[TestFixture]
	public class ContactDatesTests
	{
		private static readonly DateTime Added = new DateTime(2026, 11, 23, 19, 30, 21, DateTimeKind.Utc);
		private static readonly DateTime Later = Added.AddDays(1);
		private static readonly Department Pacific = new Department { DepartmentId = 1, TimeZone = "Pacific Standard Time", Use24HourTime = true };

		[Test]
		public void Contact_dates_are_in_department_time_beside_their_utc_values()
		{
			var data = ContactsController.ConvertContactData(new Contact { AddedOn = Added, EditedOn = Later }, Pacific, null, null);

			data.AddedOnUtc.Should().Be(Added);
			data.AddedOn.Should().Be("11/23/2026 11:30:21");
			data.EditedOnUtc.Should().Be(Later);
			data.EditedOn.Should().Be("11/24/2026 11:30:21");
		}

		[Test]
		public void Contact_note_dates_are_in_department_time_beside_their_utc_values()
		{
			var data = ContactsController.ConvertContactNoteData(new ContactNote { AddedOn = Added, EditedOn = Later, ExpiresOn = Later }, null, Pacific, null, null);

			data.AddedOn.Should().Be("11/23/2026 11:30:21");
			data.EditedOn.Should().Be("11/24/2026 11:30:21");
			data.ExpiresOnUtc.Should().Be(Later);
			data.ExpiresOn.Should().Be("11/24/2026 11:30:21");
		}

		[Test]
		public void Contact_preplan_review_dates_are_in_department_time_beside_their_utc_values()
		{
			var data = ContactsController.ConvertPreplanData(new ContactPreplan { AddedOn = Added, LastReviewedOn = Added, NextReviewDue = Later }, Pacific);

			data.LastReviewedOnUtc.Should().Be(Added);
			data.LastReviewedOn.Should().Be("11/23/2026 11:30:21");
			data.NextReviewDueUtc.Should().Be(Later);
			data.NextReviewDue.Should().Be("11/24/2026 11:30:21");
		}

		[Test]
		public void Contact_category_dates_are_in_department_time()
		{
			var data = ContactsController.ConvertCategoryData(new ContactCategory { AddedOn = Added, EditedOn = Later }, Pacific, null, null);

			data.AddedOn.Should().Be("11/23/2026 11:30:21");
			data.EditedOn.Should().Be("11/24/2026 11:30:21");
		}
	}
}
