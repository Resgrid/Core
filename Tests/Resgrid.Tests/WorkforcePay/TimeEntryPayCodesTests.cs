using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.WorkforcePay;

namespace Resgrid.Tests.WorkforcePay
{
	/// <summary>A line keeps its own pay code after the code is archived; new lines and code changes take active codes only (PR #599 review).</summary>
	[TestFixture]
	public class TimeEntryPayCodesTests
	{
		private static List<WorkforcePayCode> Codes() => new List<WorkforcePayCode>
		{
			new WorkforcePayCode { Id = "reg", Code = "REG" },
			new WorkforcePayCode { Id = "old", Code = "OLD", IsArchived = true }
		};

		[Test]
		public void an_active_code_is_selectable_for_any_line()
		{
			TimeEntryPayCodes.Selectable(Codes(), "reg", null).Id.Should().Be("reg");
			TimeEntryPayCodes.Selectable(Codes(), "REG", "old").Id.Should().Be("reg");
		}

		[Test]
		public void a_line_saved_again_keeps_its_own_archived_code()
		{
			TimeEntryPayCodes.Selectable(Codes(), "old", "OLD").Id.Should().Be("old");
		}

		[Test]
		public void an_archived_code_is_not_selectable_for_a_new_line_or_a_change_of_code()
		{
			TimeEntryPayCodes.Selectable(Codes(), "old", null).Should().BeNull();
			TimeEntryPayCodes.Selectable(Codes(), "old", "reg").Should().BeNull();
		}

		[Test]
		public void an_unknown_or_blank_code_is_not_selectable()
		{
			TimeEntryPayCodes.Selectable(Codes(), "missing", "missing").Should().BeNull();
			TimeEntryPayCodes.Selectable(Codes(), " ", null).Should().BeNull();
			TimeEntryPayCodes.Selectable(null, "reg", null).Should().BeNull();
		}
	}
}
