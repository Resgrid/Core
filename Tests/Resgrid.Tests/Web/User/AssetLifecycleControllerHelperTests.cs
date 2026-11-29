using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.Inventories;
using Resgrid.Model.Readiness;
using Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Equipment service form helpers (PR #595 review): the import commit is bound to its preview, saved items survive a partial item list.</summary>
	[TestFixture]
	public class AssetLifecycleControllerHelperTests
	{
		[Test]
		public void The_preview_digest_matches_the_text_posted_back_and_not_an_edited_one()
		{
			var previewed = "asset,service,date,result\nEXT-001,annual,2026-11-02,pass\n";
			// A textarea posts CRLF and drops a leading line break; the same text still matches.
			AssetLifecycleController.ImportDigest("\r\nasset,service,date,result\r\nEXT-001,annual,2026-11-02,pass").Should().Be(AssetLifecycleController.ImportDigest(previewed));
			AssetLifecycleController.ImportDigest("asset,service,date,result\nEXT-001,annual,2026-11-03,pass").Should().NotBe(AssetLifecycleController.ImportDigest(previewed));
			AssetLifecycleController.ImportDigest("  ").Should().BeNull();
		}

		[Test]
		public void Saved_items_the_item_list_did_not_include_stay_selectable()
		{
			var listed = new List<InventoryItem> { new InventoryItem { Id = "11111111-1111-1111-1111-111111111111" } };
			var selected = new List<string> { "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222", "22222222-2222-2222-2222-222222222222" };
			AssetLifecycleController.UnlistedSelections(listed, selected).Should().Equal("22222222-2222-2222-2222-222222222222");
			AssetLifecycleController.UnlistedSelections(listed, new List<string> { "11111111-1111-1111-1111-111111111111" }).Should().BeEmpty("a complete list shows every saved item");
		}

		[Test]
		public void The_commit_outcome_separates_written_skipped_and_rejected_rows()
		{
			var result = new AssetImportResult
			{
				Rows = { new AssetImportRow(), new AssetImportRow(), new AssetImportRow { Error = "AlreadyRecorded" }, new AssetImportRow { Error = "RequirementNotFound" } }
			};
			AssetLifecycleController.ImportOutcome(result).Should().Be((2, 1, 1));
		}
	}
}
