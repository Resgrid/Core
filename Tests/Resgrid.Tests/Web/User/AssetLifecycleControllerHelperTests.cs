using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using Resgrid.Model.Inventories;
using Resgrid.Model.Readiness;
using Resgrid.Services;
using Resgrid.Web.Areas.User.Controllers;

namespace Resgrid.Tests.Web.User
{
	/// <summary>Equipment service form helpers (PR #595 review): the import commit is bound to its preview, saved items survive a partial item list.</summary>
	[TestFixture]
	public class AssetLifecycleControllerHelperTests
	{
		[Test]
		public void The_preview_digest_matches_the_text_posted_back_and_not_an_edited_text_or_another_resolution()
		{
			var previewed = "asset,service,date,result\nEXT-001,annual,2026-11-02,pass\n";
			var rows = new List<AssetImportRow> { new AssetImportRow { Line = 2, AssetId = "a", RequirementId = "r" } };
			var digest = AssetLifecycleService.ImportPreviewDigest(previewed, rows);
			// A textarea posts CRLF and drops a leading line break (which moves the physical line numbers); the same preview still matches.
			AssetLifecycleService.ImportPreviewDigest("\r\nasset,service,date,result\r\nEXT-001,annual,2026-11-02,pass", new List<AssetImportRow> { new AssetImportRow { Line = 3, AssetId = "a", RequirementId = "r" } })
				.Should().Be(digest);
			AssetLifecycleService.ImportPreviewDigest("asset,service,date,result\nEXT-001,annual,2026-11-03,pass", rows).Should().NotBe(digest);
			AssetLifecycleService.ImportPreviewDigest(previewed, new List<AssetImportRow> { new AssetImportRow { Line = 2, AssetId = "b", RequirementId = "r" } })
				.Should().NotBe(digest, "the same text resolving to another asset is another preview");
			AssetLifecycleService.ImportPreviewDigest(previewed, new List<AssetImportRow> { new AssetImportRow { Line = 2, AssetId = "a", RequirementId = "s" } })
				.Should().NotBe(digest, "or to another requirement");
			AssetLifecycleService.ImportPreviewDigest("  ", rows).Should().BeNull();
		}

		[Test]
		public void A_failing_result_that_asked_for_a_work_order_and_got_none_is_reported()
		{
			var asked = new AssetServiceInput { Result = AssetServiceResult.Fail, CreateWorkOrder = true };
			AssetLifecycleController.WorkOrderWasNotCreated(asked, new AssetServiceEvent()).Should().BeTrue();
			AssetLifecycleController.WorkOrderWasNotCreated(new AssetServiceInput { Result = AssetServiceResult.Missing, CreateWorkOrder = true }, new AssetServiceEvent()).Should().BeTrue();
			AssetLifecycleController.WorkOrderWasNotCreated(asked, new AssetServiceEvent { WorkOrderId = "wo" }).Should().BeFalse("the order was created");
			AssetLifecycleController.WorkOrderWasNotCreated(new AssetServiceInput { Result = AssetServiceResult.Fail }, new AssetServiceEvent()).Should().BeFalse("no order was asked for");
			AssetLifecycleController.WorkOrderWasNotCreated(new AssetServiceInput { Result = AssetServiceResult.Pass, CreateWorkOrder = true }, new AssetServiceEvent()).Should().BeFalse("a pass raises no order");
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

		[Test]
		public void The_due_list_pages_reach_every_entry_and_stay_within_the_pages_that_exist()
		{
			AssetLifecycleController.ClampDuePage(0, 0).Should().Be(0);
			AssetLifecycleController.ClampDuePage(-3, 500).Should().Be(0);
			AssetLifecycleController.ClampDuePage(1, 201).Should().Be(1, "entry 201 is on the second page");
			AssetLifecycleController.ClampDuePage(2, 201).Should().Be(1, "a page past the last one shows the last one");
			AssetLifecycleController.ClampDuePage(1, 200).Should().Be(0, "200 entries fit on one page");
		}
	}
}
