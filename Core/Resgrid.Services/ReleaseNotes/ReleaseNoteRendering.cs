using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Markdig;
using Resgrid.Config;
using Resgrid.Framework;
using Resgrid.Model.ReleaseNotes;

namespace Resgrid.Services.ReleaseNotes;

public static partial class ReleaseNoteRendering
{
	private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().Build();

	public static (string Html, string Text) Render(string markdown, bool allowPages = true)
	{
		if (string.IsNullOrWhiteSpace(markdown))
			return ("", "");

		var document = Parse(markdown);
		foreach (var element in document.QuerySelectorAll("[href], [src]"))
		{
			if (!Links(element).All(link => IsAllowed(link.Value, allowPages && link.Name == "href")))
			{
				element.Replace(document.CreateTextNode(element.GetAttribute("alt") ?? element.TextContent));
			}
		}

		return (StringHelpers.SanitizeHtmlForDisplay(document.Body.InnerHtml), document.Body.TextContent.Trim());
	}

	public static bool HasAllowedLinks(string markdown, bool allowPages = true) => string.IsNullOrWhiteSpace(markdown) ||
		Parse(markdown).QuerySelectorAll("[href], [src]").SelectMany(Links).All(link => IsAllowed(link.Value, allowPages && link.Name == "href"));

	internal static bool HasNoLinks(string markdown) => Parse(markdown).QuerySelector("[href], [src]") == null;

	public static bool HasEmbeddedImage(string markdown) => !string.IsNullOrWhiteSpace(markdown) && Parse(markdown).QuerySelector("img") != null;

	private static AngleSharp.Html.Dom.IHtmlDocument Parse(string markdown) =>
		new HtmlParser().ParseDocument(Markdown.ToHtml(markdown, Pipeline));

	private static IEnumerable<IAttr> Links(IElement element) => element.Attributes.Where(a => a.Name is "href" or "src");

	public static bool IsAllowed(string link, bool allowPage = false)
	{
		if (string.IsNullOrWhiteSpace(link) || link.Length > 2048 || link.Any(char.IsControl) ||
			link != link.Trim() || link.Contains('\\'))
			return false;
		if (allowPage && IsPagePath(link))
			return true;

		return Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
			uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
			(ReleaseNotesConfig.AllowedLinkHosts ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
				.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>Validates product download/store/release destinations without opening arbitrary external hosts in markdown prose.</summary>
	public static bool IsAllowedDestination(ReleaseProduct product, string link)
	{
		if (IsAllowed(link))
			return true;
		if (string.IsNullOrWhiteSpace(link) || link.Length > 2048 || link.Any(char.IsControl) ||
			link != link.Trim() || link.Contains('\\') || !Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
			uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
			return false;

		return product switch
		{
			ReleaseProduct.Omni => (uri.IdnHost.Equals("apps.apple.com", StringComparison.OrdinalIgnoreCase) &&
					uri.AbsolutePath.Contains("/app/", StringComparison.OrdinalIgnoreCase)) ||
				(uri.IdnHost.Equals("play.google.com", StringComparison.OrdinalIgnoreCase) &&
					uri.AbsolutePath.StartsWith("/store/apps/", StringComparison.OrdinalIgnoreCase)) ||
				(uri.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
					uri.AbsolutePath.StartsWith("/Resgrid/Omni/releases/", StringComparison.OrdinalIgnoreCase)),
			ReleaseProduct.Relay => uri.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
				uri.AbsolutePath.StartsWith("/Resgrid/Relay/releases/", StringComparison.OrdinalIgnoreCase),
			_ => false
		};
	}

	/// <summary>Validates CI run URLs (HTTPS, default port, no userinfo, no private/loopback literals).</summary>
	public static bool IsAllowedRunUrl(string link)
	{
		if (string.IsNullOrWhiteSpace(link) || link.Length > 2048 || link.Any(char.IsControl) ||
			link != link.Trim() || link.Contains('\\') || !Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
			uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) ||
			uri.HostNameType != UriHostNameType.Dns || uri.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase))
			return false;
		return true;
	}

	public static bool IsPagePath(string link) => link != null && PagePath().IsMatch(link);
	public static bool IsAppRoute(string link) => link != null && AppRoute().IsMatch(link);

	[GeneratedRegex(@"\A/User/[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+){0,3}\z", RegexOptions.CultureInvariant)]
	private static partial Regex PagePath();

	[GeneratedRegex(@"\A/[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+){0,5}\z", RegexOptions.CultureInvariant)]
	private static partial Regex AppRoute();
}
