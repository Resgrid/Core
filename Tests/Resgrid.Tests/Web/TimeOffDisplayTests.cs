using FluentAssertions;
using NUnit.Framework;
using Resgrid.Web.Areas.User.Models.ShiftTimeOff;

namespace Resgrid.Tests.Web
{
	/// <summary>
	/// The category shown beside a time-off type's name. The seeded types (Vacation, Sick, Personal) are named after their category,
	/// so the pages read "Vacation Vacation" until the repeat is dropped.
	/// </summary>
	[TestFixture]
	public class TimeOffDisplayTests
	{
		[TestCase("Vacation", "Vacation", null)]
		[TestCase("sick", "Sick", null)]
		[TestCase(" Personal ", "Personal", null)]
		[TestCase("Annual leave", "Vacation", "Vacation")]
		[TestCase(null, "Sick", "Sick")]
		[TestCase("Vacation", "", null)]
		[TestCase("Vacation", null, null)]
		public void The_category_is_shown_only_when_it_adds_something(string typeName, string categoryName, string expected)
		{
			TimeOffDisplay.CategoryBesideName(typeName, categoryName).Should().Be(expected);
		}
	}
}
