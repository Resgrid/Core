using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.FireProtection;
using Resgrid.Web.Areas.User.Models.FireProtection;

namespace Resgrid.Tests.Web.FireProtection
{
	/// <summary>
	/// The impairment form's spare system rows post a type of 0, which does not bind to FireProtectionSystemType, so the row keeps the
	/// default (sprinkler zone). Saving the form must not turn those spare rows into unnamed sprinkler zones.
	/// </summary>
	[TestFixture]
	public class FireImpairmentSystemRowsTests
	{
		[Test]
		public void Spare_rows_are_dropped_and_filled_rows_kept()
		{
			var rows = new List<FireImpairmentSystemInput>
			{
				new FireImpairmentSystemInput { SystemType = FireProtectionSystemType.SprinklerRiser, Label = "Riser 2" },
				new FireImpairmentSystemInput(), // spare row: posted 0, kept the default type
				new FireImpairmentSystemInput { SystemType = FireProtectionSystemType.FirePump },
				new FireImpairmentSystemInput(),
			};
			var posted = new Dictionary<int, string> { [0] = "2", [1] = "0", [2] = "4", [3] = "0" };

			var kept = FireImpairmentSystemRows.Filled(rows, i => posted[i]);

			kept.Should().HaveCount(2);
			kept[0].Label.Should().Be("Riser 2");
			kept[1].SystemType.Should().Be(FireProtectionSystemType.FirePump);
		}

		[Test]
		public void A_named_row_without_a_type_is_kept_as_other()
		{
			var rows = new List<FireImpairmentSystemInput>
			{
				new FireImpairmentSystemInput { Label = "Deluge valve, tank farm" },
				new FireImpairmentSystemInput { InventoryAssetId = "6b84ac8b-3838-42ab-9650-9729a129fa62" },
			};

			var kept = FireImpairmentSystemRows.Filled(rows, _ => "0");

			kept.Should().HaveCount(2).And.OnlyContain(r => r.SystemType == FireProtectionSystemType.Other);
		}

		[Test]
		public void Without_posted_form_values_the_bound_type_decides()
		{
			var rows = new List<FireImpairmentSystemInput> { new FireImpairmentSystemInput { SystemType = FireProtectionSystemType.Standpipe }, null, new FireImpairmentSystemInput { SystemType = 0 } };

			FireImpairmentSystemRows.Filled(rows, _ => null).Should().ContainSingle().Which.SystemType.Should().Be(FireProtectionSystemType.Standpipe);
		}
	}
}
