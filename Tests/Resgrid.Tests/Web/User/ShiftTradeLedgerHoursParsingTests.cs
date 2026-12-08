using System.Globalization;
using System.Reflection;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>
	/// Trade ledger hours as typed on the MVC pages (adjust, forgive, rules): one reading per input, following the grouping and decimal rules
	/// of the culture that produced it, then a plain "." decimal where that culture's point is not ".". Under de-DE "1.5" is never 15.
	/// </summary>
	[TestFixture]
	public class ShiftTradeLedgerHoursParsingTests
	{
		private static readonly MethodInfo TryHoursMethod = typeof(ShiftTradeLedgerController).GetMethod("TryHours", BindingFlags.NonPublic | BindingFlags.Static, null,
			new[] { typeof(string), typeof(CultureInfo), typeof(decimal).MakeByRefType() }, null);

		private static decimal? Parse(string value, string culture)
		{
			var arguments = new object[] { value, CultureInfo.GetCultureInfo(culture), 0m };
			return (bool)TryHoursMethod.Invoke(null, arguments) ? (decimal)arguments[2] : (decimal?)null;
		}

		[TestCase("de-DE", "1,5", 1.5)]
		[TestCase("de-DE", "1.5", 1.5)]
		[TestCase("de-DE", "1.500", 1500)]
		[TestCase("de-DE", "1.500,25", 1500.25)]
		[TestCase("de-DE", "12", 12)]
		[TestCase("de-DE", "1.50", 1.5)]
		[TestCase("de-DE", ",5", 0.5)]
		[TestCase("en-US", "1.5", 1.5)]
		[TestCase("en-US", "1,500", 1500)]
		[TestCase("en-US", "1,500.5", 1500.5)]
		[TestCase("en-US", " 8 ", 8)]
		[TestCase("en-US", "-2", -2)]
		[TestCase("fr-FR", "1,5", 1.5)]
		[TestCase("fr-FR", "1.5", 1.5)]
		[TestCase("fr-FR", "1 500", 1500)]
		public void Hours_have_one_reading_in_the_culture_that_typed_them(string culture, string value, double expected)
		{
			Parse(value, culture).Should().Be((decimal)expected);
		}

		[TestCase("en-US", "1,5")]
		[TestCase("en-US", "1,50")]
		[TestCase("de-DE", "1.5.0")]
		[TestCase("de-DE", "1,5,0")]
		[TestCase("en-US", "")]
		[TestCase("en-US", "   ")]
		[TestCase("en-US", "abc")]
		[TestCase("en-US", "1e3")]
		[TestCase("en-US", "1.")]
		public void Ambiguous_or_malformed_hours_are_rejected(string culture, string value)
		{
			Parse(value, culture).Should().BeNull();
		}

		[Test]
		public void The_current_culture_overload_reads_the_requests_culture()
		{
			var previous = CultureInfo.CurrentCulture;
			try
			{
				CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
				var arguments = new object[] { "1.5", 0m };
				var currentCulture = typeof(ShiftTradeLedgerController).GetMethod("TryHours", BindingFlags.NonPublic | BindingFlags.Static, null,
					new[] { typeof(string), typeof(decimal).MakeByRefType() }, null);

				((bool)currentCulture.Invoke(null, arguments)).Should().BeTrue();
				((decimal)arguments[1]).Should().Be(1.5m);
			}
			finally
			{
				CultureInfo.CurrentCulture = previous;
			}
		}
	}
}
