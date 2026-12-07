using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;

namespace Resgrid.Tests.Providers
{
	/// <summary>
	/// <see cref="Resgrid.Providers.Bus.EventAggregator"/> has two independent rails: <c>SendMessage</c> reaches only
	/// <c>AddListener</c> subscribers, <c>SendMessageAsync</c> reaches only <c>AddAsyncListener</c> subscribers. A
	/// listener registered on the rail no producer publishes on is silently dead: chat provisioning sat on the async
	/// rail for every call/incident event while all of them were raised with <c>SendMessage</c>, so incident channels
	/// were only ever created by the read-path backfill.
	///
	/// This scans the production sources and fails when an event type has listeners on one rail and producers on the
	/// other but none on the listeners' rail. Types sent on both rails (DomainEventDispatchedEvent) pass, as do types
	/// with no producer at all (a separate concern).
	/// </summary>
	[TestFixture]
	public class EventAggregatorRailParityTests
	{
		private static readonly string[] SourceRoots = { "Core", "Providers", "Repositories", "Web", "Workers", "Tools" };

		private static readonly Regex TypedListener = new Regex(@"\bAdd(?<async>Async)?Listener\s*<\s*(?<type>\w+)\s*>\s*\(", RegexOptions.Compiled);
		private static readonly Regex FieldListener = new Regex(@"\bAdd(?<async>Async)?Listener\s*\(\s*(?<name>\w+)\s*\)", RegexOptions.Compiled);
		private static readonly Regex TypedSend = new Regex(@"\bSendMessage(?<async>Async)?\s*<\s*(?<type>\w+)\s*>\s*\(", RegexOptions.Compiled);
		private static readonly Regex NewSend = new Regex(@"\bSendMessage(?<async>Async)?\s*\(\s*new\s+(?<type>\w+)", RegexOptions.Compiled);
		private static readonly Regex VariableSend = new Regex(@"\bSendMessage(?<async>Async)?\s*\(\s*(?<name>\w+)\s*\)", RegexOptions.Compiled);

		[Test]
		public void every_event_listener_should_be_on_the_rail_its_producers_publish_on()
		{
			var listeners = new Rails();
			var senders = new Rails();

			foreach (var file in ProductionSources())
			{
				var source = File.ReadAllText(file);
				var where = Path.GetRelativePath(RepositoryRoot(), file);

				foreach (Match match in TypedListener.Matches(source))
					listeners.Add(match, match.Groups["type"].Value, where);

				foreach (Match match in FieldListener.Matches(source))
				{
					// OutboundEventProvider style: AddListener(handlerField) with "Action<TEvent> handlerField = ...".
					var field = Regex.Match(source, @"\b(?:Action|Func)\s*<\s*(?<type>\w+)\s*(?:,\s*Task\s*)?>\s+" + Regex.Escape(match.Groups["name"].Value) + @"\b");
					if (field.Success)
						listeners.Add(match, field.Groups["type"].Value, where);
				}

				foreach (Match match in TypedSend.Matches(source))
					senders.Add(match, match.Groups["type"].Value, where);

				foreach (Match match in NewSend.Matches(source))
					senders.Add(match, match.Groups["type"].Value, where);

				foreach (Match match in VariableSend.Matches(source))
				{
					// DomainEventOutboxService style: "var dispatched = new TEvent { ... }; SendMessage(dispatched);".
					var local = Regex.Match(source, @"\bvar\s+" + Regex.Escape(match.Groups["name"].Value) + @"\s*=\s*new\s+(?<type>\w+)");
					if (local.Success)
						senders.Add(match, local.Groups["type"].Value, where);
				}
			}

			// Sanity: the scan must see both rails, or a broken regex would pass vacuously.
			listeners.Sync.Should().ContainKey("CallAddedEvent");
			listeners.Async.Should().ContainKey("DomainEventDispatchedEvent");
			senders.Sync.Should().ContainKey("CallAddedEvent");
			senders.Async.Should().ContainKey("DomainEventDispatchedEvent");

			var mismatches = new List<string>();
			mismatches.AddRange(Mismatches(listeners.Async, senders.Async, senders.Sync, "AddAsyncListener", "SendMessageAsync", "SendMessage"));
			mismatches.AddRange(Mismatches(listeners.Sync, senders.Sync, senders.Async, "AddListener", "SendMessage", "SendMessageAsync"));

			mismatches.Should().BeEmpty("a listener only runs for producers on its own EventAggregator rail");
		}

		private static IEnumerable<string> Mismatches(Dictionary<string, SortedSet<string>> listeners, Dictionary<string, SortedSet<string>> sameRailSenders,
			Dictionary<string, SortedSet<string>> otherRailSenders, string listenerCall, string sameRailCall, string otherRailCall)
		{
			foreach (var (type, listenerFiles) in listeners.OrderBy(x => x.Key, StringComparer.Ordinal))
			{
				if (sameRailSenders.ContainsKey(type) || !otherRailSenders.TryGetValue(type, out var producerFiles))
					continue;

				yield return $"{type}: {listenerCall} in {string.Join(", ", listenerFiles)} never runs, every producer uses {otherRailCall} " +
					$"({string.Join(", ", producerFiles)}) and none uses {sameRailCall}";
			}
		}

		private static IEnumerable<string> ProductionSources()
		{
			var root = RepositoryRoot();
			return SourceRoots
				.Select(dir => Path.Combine(root, dir))
				.Where(Directory.Exists)
				.SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
				.Where(file =>
				{
					var parts = file.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
					return !parts.Contains("bin") && !parts.Contains("obj") && !parts.Contains("node_modules");
				});
		}

		private static string RepositoryRoot()
		{
			var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Resgrid.sln")))
				directory = directory.Parent;

			directory.Should().NotBeNull("the repository root should be locatable from the test directory");
			return directory!.FullName;
		}

		private sealed class Rails
		{
			public Dictionary<string, SortedSet<string>> Sync { get; } = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
			public Dictionary<string, SortedSet<string>> Async { get; } = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

			public void Add(Match match, string type, string where)
			{
				// The IEventAggregator/EventAggregator declarations themselves ("AddListener<T>(...)").
				if (type == "T" || type == "TMessage")
					return;

				var rail = match.Groups["async"].Success ? Async : Sync;
				if (!rail.TryGetValue(type, out var files))
					rail[type] = files = new SortedSet<string>(StringComparer.Ordinal);
				files.Add(where);
			}
		}
	}
}
