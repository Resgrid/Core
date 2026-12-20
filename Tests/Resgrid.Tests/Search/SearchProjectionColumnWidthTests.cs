using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Resgrid.Model;
using Resgrid.Model.Repositories;
using Resgrid.Model.Search;
using Resgrid.Model.Services;
using Resgrid.Services.Search;

namespace Resgrid.Tests.Search
{
	/// <summary>
	/// The bounded free-text columns of SearchProjections (M0208) carry department and CAD text. A value wider than the
	/// column used to fail the insert ("String or binary data would be truncated in table 'SearchProjections', column
	/// 'Category'"): the call dropped out of search, and the call history backfill stopped on it at every sweep.
	/// </summary>
	[TestFixture]
	public class SearchProjectionColumnWidthTests
	{
		// The call type an HTML e-mail produced in production: the Resgrid e-mail template split the message's MJML markup
		// on the pipe in "<!--[if mso | IE]>".
		private const string HtmlCallType = "IE]><table align=\"center\" border=\"0\" cellpadding=\"0\" cellspacing=\"0\" class=\"\" " +
			"role=\"presentation\" style=\"width:600px;\" width=\"600\" ><tr><td style=\"line-height:0px;font-size:0px;mso-line-height-rule:exactly;\"><![endif]";

		[Test]
		public async Task A_call_type_wider_than_the_category_column_is_shortened_to_fit()
		{
			var protection = new Mock<IDepartmentDataProtectionService>();
			protection.Setup(p => p.GetPolicyByDepartmentIdAsync(It.IsAny<int>(), It.IsAny<bool>())).ReturnsAsync(new DepartmentDataProtectionPolicy());
			var service = new SearchProjectionService(Mock.Of<ISearchProjectionsRepository>(), protection.Object,
				Mock.Of<IProtocolVersionTranslationsRepository>());
			var call = new Call
			{
				CallId = 42, DepartmentId = 7, Number = "2026-000042", Name = "Call", NatureOfCall = "Nature", Type = HtmlCallType,
				State = (int)CallStates.Active, LoggedOn = new DateTime(2026, 12, 15)
			};

			var p = await service.BuildCallAsync(call);
			p.Category.Length.Should().BeGreaterThan(SearchProjection.CategoryMaxLength, "the builder copies the call type as it is");

			p.FitToColumns();

			p.Category.Length.Should().BeLessThanOrEqualTo(SearchProjection.CategoryMaxLength);
			p.Category.Should().StartWith("IE]><table align=\"center\"");
			p.EntityId.Should().Be("42");
		}

		[Test]
		public void Every_bounded_text_column_is_shortened_to_its_width()
		{
			var p = new SearchProjection
			{
				Title = new string('t', 900),
				Summary = new string('s', 1500),
				Keywords = new string('k', 401),
				Category = new string('c', 101),
				Status = new string('x', 51),
				SearchText = new string('f', 50000)
			};

			p.FitToColumns();

			p.Title.Length.Should().Be(SearchProjection.TitleMaxLength);
			p.Summary.Length.Should().Be(SearchProjection.SummaryMaxLength);
			p.Keywords.Length.Should().Be(SearchProjection.KeywordsMaxLength);
			p.Category.Length.Should().Be(SearchProjection.CategoryMaxLength);
			p.Status.Length.Should().Be(SearchProjection.StatusMaxLength);
			p.SearchText.Length.Should().Be(50000, "SearchText is nvarchar(max)");
		}

		[Test]
		public void Values_that_already_fit_are_left_as_they_are()
		{
			var p = new SearchProjection { Title = "House Fire", Category = new string('c', 100), Status = null, Summary = "" };

			p.FitToColumns();

			p.Title.Should().Be("House Fire");
			p.Category.Should().Be(new string('c', 100));
			p.Status.Should().BeNull();
			p.Summary.Should().Be("");
		}

		[Test]
		public void Identifier_columns_are_never_shortened()
		{
			var id = new string('9', 200);
			var p = new SearchProjection { EntityId = id, OwnerUserId = id, Url = "/" + id };

			p.FitToColumns();

			p.EntityId.Should().Be(id);
			p.OwnerUserId.Should().Be(id);
			p.Url.Should().Be("/" + id);
		}

		[Test]
		public void A_surrogate_pair_on_the_boundary_is_not_split()
		{
			// 99 letters, then an emoji (two UTF-16 units) that straddles the 100th position.
			var p = new SearchProjection { Category = new string('a', 99) + "\U0001F692" + "tail" };

			p.FitToColumns();

			p.Category.Should().Be(new string('a', 99));
			char.IsHighSurrogate(p.Category[p.Category.Length - 1]).Should().BeFalse();
		}
	}
}
