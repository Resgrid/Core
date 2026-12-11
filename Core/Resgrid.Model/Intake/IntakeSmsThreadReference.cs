using System;

namespace Resgrid.Model;

public static class IntakeSmsThreadReference
{
	private const string Prefix = "THREAD ";

	public static string For(string conversationId) => Guid.TryParseExact(conversationId, "D", out var id)
		? Prefix + id.ToString("N").ToUpperInvariant()
		: null;

	public static string Content(string original, string conversationId) =>
		TryRead(original, out var selected) && selected != null && selected == conversationId
			? original.TrimStart()[(Prefix.Length + 33)..].TrimStart()
			: original;

	public static string Instructions(string conversationId) => $"Reply / Responda: {For(conversationId)} + message / mensaje.\n";

	// Reserve the command even if the reference has a typo. It must never fall through to the default conversation.
	public static bool TryRead(string original, out string conversationId)
	{
		conversationId = null;
		var text = original.AsSpan().TrimStart();
		if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
			return false;
		var command = text[Prefix.Length..];
		if (command.Length > 32 && char.IsWhiteSpace(command[32]) &&
			Guid.TryParseExact(command[..32], "N", out var id) && !command[33..].Trim().IsEmpty)
			conversationId = id.ToString("D");
		return true;
	}
}
