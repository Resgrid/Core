using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Services
{
	/// <summary>
	/// Bridges domain events to chat channel provisioning. Registered as an auto-activated singleton so
	/// every host that raises call/incident events provisions the matching chat channels.
	///
	/// The scoped chat/incident services are NOT constructor-injected: this is a singleton, and capturing
	/// InstancePerLifetimeScope services in it would be a captive dependency (one shared instance — and one
	/// shared DB connection — for the whole app lifetime). Instead an <see cref="ILifetimeScope"/> is
	/// injected and each event runs in its own child scope, giving fresh scoped services (and their own
	/// unit-of-work/connection) that are disposed afterward. Provisioning is idempotent and best-effort:
	/// a chat failure must never affect call or command flow, so every handler swallows and logs.
	/// </summary>
	public class ChatProvisioningEventService : IChatProvisioningEventService
	{
		private readonly IEventAggregator _eventAggregator;
		private readonly ILifetimeScope _lifetimeScope;

		public ChatProvisioningEventService(IEventAggregator eventAggregator, ILifetimeScope lifetimeScope)
		{
			_eventAggregator = eventAggregator;
			_lifetimeScope = lifetimeScope;

			// Every producer raises these with the synchronous SendMessage, and EventAggregator keeps its two rails
			// apart (SendMessage reaches only AddListener subscribers, SendMessageAsync only AddAsyncListener ones),
			// so these are synchronous listeners that hand off: fire and forget into RunAsync, which opens its own
			// child scope and logs every failure. The publisher (a call save, a command action) is never held up and
			// a chat failure never reaches it. EventAggregatorRailParityTests fails if a listener and its producers
			// end up on different rails again.
			_eventAggregator.AddListener<CallAddedEvent>(message => _ = OnCallAddedAsync(message));
			_eventAggregator.AddListener<CallUpdatedEvent>(message => _ = OnCallUpdatedAsync(message));
			_eventAggregator.AddListener<CallClosedEvent>(message => _ = OnCallClosedAsync(message));
			_eventAggregator.AddListener<CommandEstablishedEvent>(message => _ = OnCommandEstablishedAsync(message));
			_eventAggregator.AddListener<IncidentClosedEvent>(message => _ = OnIncidentClosedAsync(message));
			_eventAggregator.AddListener<LaneLeadChangedEvent>(message => _ = OnLaneLeadChangedAsync(message));
			_eventAggregator.AddListener<IncidentReopenedEvent>(message => _ = OnIncidentReopenedAsync(message));
			// Security refresh is published through SendMessage (the synchronous event path), so register
			// a synchronous bridge and wait for the fail-safe RunAsync handler to finish.
			_eventAggregator.AddListener<SecurityRefreshEvent>(message => OnDepartmentSecurityChangedAsync(message).GetAwaiter().GetResult());
		}

		private Task OnCallAddedAsync(CallAddedEvent message)
		{
			if (message?.Call == null || message.Call.CallId <= 0)
				return Task.CompletedTask;

			// An archived call (saved closed, after the fact) is over: like OnCallUpdatedAsync, it gets no live channel, and no
			// CallClosedEvent follows to archive one.
			if (IsCallOver(message.Call))
				return Task.CompletedTask;

			return EnsureCallChannelAsync(message.Call);
		}

		/// <summary>
		/// The incident channel's name IS the call's display name, and every other incident-scoped channel
		/// takes its prefix from that channel — so an edited call name or number has to flow back through.
		/// Ensure is idempotent and renames in place, so this is a no-op when nothing naming-related changed.
		/// </summary>
		private Task OnCallUpdatedAsync(CallUpdatedEvent message)
		{
			if (message?.Call == null || message.Call.CallId <= 0)
				return Task.CompletedTask;

			// Ensure creates when the channel is missing, so a closed or deleted call would gain a live
			// channel nobody asked for. Only running calls get provisioned (or renamed) here.
			if (message.Call.IsDeleted || message.Call.State != (int)CallStates.Active)
				return Task.CompletedTask;

			return EnsureCallChannelAsync(message.Call);
		}

		/// <summary>
		/// Ensures the call's incident channel, then reads the call again and matches the channel's archive state to it: a close
		/// that landed while the channel was being created archived only the rows that existed then, so a call found closed (or
		/// deleted) now has its channels archived here instead of keeping a live one; and a call that is running again (Dispatch
		/// reopens a call with only a CallUpdatedEvent) gets back the call-wide channel its close archived. Either write checks
		/// the call again in the same statement (ChatChannelRepository.SetArchivedByCallIdAsync), so a stale read here cannot
		/// archive a reopened call or thaw a closed one.
		/// </summary>
		private Task EnsureCallChannelAsync(Call call)
		{
			// Read now: the publisher keeps using (and may change) the call after the hand-off, and the lock below can delay the action.
			var departmentId = call.DepartmentId;
			var callId = call.CallId;
			var name = call.GetDisplayName();

			return RunAsync(CallKey(callId), async scope =>
			{
				var chatChannelService = scope.Resolve<IChatChannelService>();
				var channel = await chatChannelService.EnsureIncidentChannelAsync(departmentId, callId, name);

				var current = await scope.Resolve<ICallsService>().GetCallByIdAsync(callId);
				if (current == null)
					return;

				// A thaw restores the call-wide channel only: the commands closed before the call keep their channels frozen.
				if (IsCallOver(current))
					await chatChannelService.SetIncidentChannelsArchivedAsync(callId, true);
				else if (channel != null && channel.IsArchived)
					await chatChannelService.SetIncidentChannelsArchivedAsync(callId, false);
			});
		}

		private Task OnCallClosedAsync(CallClosedEvent message)
		{
			if (message?.Call == null || message.Call.CallId <= 0)
				return Task.CompletedTask;

			var callId = message.Call.CallId;

			return RunAsync(CallKey(callId), async scope =>
			{
				// Archive for the call as it is now, not as the event saw it: a call reopened since (its own update handler may already
				// have run) keeps its channel. The archive itself checks the call in the same statement and applies only to a call that
				// is closed, deleted or gone, so the read here is only a shortcut: when it fails the archive is still attempted rather
				// than dropped, and a reopen that commits after the read still wins.
				Call current = null;
				try
				{
					current = await scope.Resolve<ICallsService>().GetCallByIdAsync(callId);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Chat provisioning could not read call {callId} after its close; archiving its channels if the call is still closed.");
				}

				if (current != null && !IsCallOver(current))
					return;

				await scope.Resolve<IChatChannelService>().SetIncidentChannelsArchivedAsync(callId, true);
			});
		}

		private Task OnCommandEstablishedAsync(CommandEstablishedEvent message)
		{
			if (message == null || string.IsNullOrWhiteSpace(message.IncidentCommandId))
				return Task.CompletedTask;

			var incidentCommandId = message.IncidentCommandId;
			var departmentId = message.DepartmentId;
			var callId = message.CallId;

			return RunAsync(CommandKey(incidentCommandId), async scope =>
			{
				var chatChannelService = scope.Resolve<IChatChannelService>();
				var incidentCommandService = scope.Resolve<IIncidentCommandService>();

				var command = await incidentCommandService.GetCommandByIdAsync(incidentCommandId);
				if (command == null)
					return;

				// Same entry point the read-path backfill uses, so establish and heal-on-read can never
				// drift apart. One existing-channel read, then only the missing rows are inserted.
				// Template-seeded lanes are covered here; later ad-hoc lanes come via SaveNodeAsync.
				var nodes = await incidentCommandService.GetNodesForCallAsync(departmentId, callId);
				await chatChannelService.EnsureIncidentChannelsAsync(command, nodes);

				// A close that landed while these were created archived only the rows that existed then.
				var current = await incidentCommandService.GetCommandByIdAsync(incidentCommandId);
				if (current != null && current.Status == (int)IncidentCommandStatus.Closed)
				{
					await chatChannelService.SetCommandChannelsArchivedAsync(incidentCommandId, true);

					// The ensure can also have created the call-wide channel, which carries no command id, so the archive above misses
					// it. When the call was closed after the command (its close archived only the rows that existed then), archive that
					// channel too; the write checks the call again itself, so a call reopened since keeps it. Only the channels with no
					// command: this handler can run late, after a later command on the same call made its own channels, and those stay
					// live. Only once this command is closed: an active command's channels stay live even on a closed call. The read is
					// only a shortcut (as in OnCallClosedAsync): when it fails the archive is still attempted rather than dropped.
					Call call = null;
					var callRead = false;
					try
					{
						call = await scope.Resolve<ICallsService>().GetCallByIdAsync(command.CallId);
						callRead = true;
					}
					catch (Exception ex)
					{
						Logging.LogException(ex, $"Chat provisioning could not read call {command.CallId} after its command {incidentCommandId} closed; archiving its call-wide channel if the call is over.");
					}

					if (!callRead || call == null || IsCallOver(call))
						await chatChannelService.ArchiveCallWideChannelsAsync(command.CallId);
				}
			});
		}

		/// <summary>
		/// A lane lead changed hands, so who can see the lane and "All Leads" channels changed with it.
		/// Both audiences are derived live from the board, but the permission service caches its verdicts —
		/// without this the outgoing lead keeps access, and the incoming one is locked out, until the cache
		/// expires on its own.
		/// </summary>
		private Task OnLaneLeadChangedAsync(LaneLeadChangedEvent message)
		{
			if (message == null)
				return Task.CompletedTask;

			return RunAsync(async scope =>
			{
				var channelRepository = scope.Resolve<IChatChannelRepository>();
				var permissionService = scope.Resolve<IChatPermissionService>();

				var leadsChannel = await channelRepository.GetByCallIdAndTypeAsync(message.CallId, (int)ChatChannelType.IncidentLeads);
				if (leadsChannel != null)
					await permissionService.InvalidateChannelCacheAsync(leadsChannel.ChatChannelId);

				if (!string.IsNullOrWhiteSpace(message.CommandStructureNodeId))
				{
					var laneChannel = await channelRepository.GetByCommandStructureNodeIdAsync(message.CommandStructureNodeId);
					if (laneChannel != null)
						await permissionService.InvalidateChannelCacheAsync(laneChannel.ChatChannelId);
				}
			});
		}

		/// <summary>
		/// Command closed: freeze its command and lane channels into a point-in-time record. Scoped to the
		/// command, NOT the call — the call may still be running, and its own incident channel has to stay
		/// live. (The call-level freeze is CallClosedEvent's job.)
		/// </summary>
		private Task OnIncidentClosedAsync(IncidentClosedEvent message)
		{
			if (message == null || string.IsNullOrWhiteSpace(message.IncidentCommandId))
				return Task.CompletedTask;

			var incidentCommandId = message.IncidentCommandId;

			return RunAsync(CommandKey(incidentCommandId), async scope =>
			{
				// For the command as it is now: a close handled after the reopen that followed it must not freeze the reopened
				// command's channels. A command that cannot be read is archived, as the event says it closed. The archive checks the
				// command again in the same statement, so when the read fails the archive is still attempted rather than dropped.
				IncidentCommand command = null;
				try
				{
					command = await scope.Resolve<IIncidentCommandService>().GetCommandByIdAsync(incidentCommandId);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Chat provisioning could not read incident command {incidentCommandId} after its close; archiving its channels if it is still closed.");
				}

				if (command != null && command.Status != (int)IncidentCommandStatus.Closed)
					return;

				await scope.Resolve<IChatChannelService>().SetCommandChannelsArchivedAsync(incidentCommandId, true);
			});
		}

		private Task OnIncidentReopenedAsync(IncidentReopenedEvent message)
		{
			if (message == null)
				return Task.CompletedTask;

			var incidentCommandId = message.IncidentCommandId;
			var callId = message.CallId;

			// Two separate hand-offs, each under its own key, so no handler ever holds two keys at once.
			var commandPart = string.IsNullOrWhiteSpace(incidentCommandId)
				? Task.CompletedTask
				: RunAsync(CommandKey(incidentCommandId), async scope =>
				{
					// Thaw the reopened command's own channels — this is the part that must happen even when the underlying call is
					// closed. Skipped when the command is closed again by now (its close handler then archives them).
					var command = await scope.Resolve<IIncidentCommandService>().GetCommandByIdAsync(incidentCommandId);
					if (command != null && command.Status == (int)IncidentCommandStatus.Closed)
						return;

					await scope.Resolve<IChatChannelService>().SetCommandChannelsArchivedAsync(incidentCommandId, false);
				});

			var callPart = callId <= 0
				? Task.CompletedTask
				: RunAsync(CallKey(callId), async scope =>
				{
					// The call's incident channel only comes back when the call itself is open again; reopening
					// command on a closed call must not resurrect the call-wide conversation. The thaw restores that one
					// channel only (an earlier, closed command's lanes stay frozen; the command part above thaws this
					// command's own) and checks the call again as it writes. A call reopened after this read gets its
					// channel back from its own CallUpdatedEvent (EnsureCallChannelAsync).
					var call = await scope.Resolve<ICallsService>().GetCallByIdAsync(callId);
					if (call != null && !call.ClosedOn.HasValue && !IsCallOver(call))
						await scope.Resolve<IChatChannelService>().SetIncidentChannelsArchivedAsync(callId, false);
				});

			return Task.WhenAll(commandPart, callPart);
		}

		private Task OnDepartmentSecurityChangedAsync(SecurityRefreshEvent message)
		{
			// DepartmentsService emits this once per membership/admin/visibility refresh (alongside
			// the other visibility matrices). Handle one type only so a single change does not rotate
			// every chat group four times.
			if (message == null || message.DepartmentId <= 0 || message.Type != SecurityCacheTypes.WhoCanViewPersonnel)
				return Task.CompletedTask;

			return RunAsync(async scope =>
			{
				var channelRepository = scope.Resolve<IChatChannelRepository>();
				var permissionService = scope.Resolve<IChatPermissionService>();
				var channels = await channelRepository.GetAllByDepartmentIdAsync(message.DepartmentId, true);

				if (channels != null)
				{
					foreach (var channel in channels.Where(c => c != null))
						await permissionService.InvalidateChannelCacheAsync(channel.ChatChannelId);
				}

				_eventAggregator.SendMessage<ChatEventRaised>(new ChatEventRaised
				{
					DepartmentId = message.DepartmentId,
					Kind = ChatEventKinds.ChannelUpdated,
					PayloadJson = Newtonsoft.Json.JsonConvert.SerializeObject(new
					{
						DepartmentId = message.DepartmentId,
						AuthorizationChanged = true
					})
				});
			});
		}

		/// <summary>
		/// Runs a provisioning action in its own DI lifetime scope so each event gets fresh scoped
		/// services (and their own unit-of-work/DB connection), disposed when the action completes.
		/// Best-effort: failures are swallowed and logged so chat never affects call/command flow.
		/// </summary>
		/// <remarks>
		/// Nothing awaits the hand-off, so this catch is the only place a failure is seen. The action runs
		/// synchronously up to its first await, so the call values a handler passes in are read at publish time,
		/// before the publisher can go on to change the call.
		/// </remarks>
		private async Task RunAsync(Func<ILifetimeScope, Task> action)
		{
			try
			{
				using var scope = _lifetimeScope.BeginLifetimeScope();
				await action(scope);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Chat channel provisioning failed for a domain event.");
			}
		}

		/// <summary>
		/// <see cref="RunAsync(Func{ILifetimeScope, Task})"/>, one action at a time per key (a call or a command). The handlers are
		/// fire-and-forget, so a close and the reopen (or add) that follows it can otherwise run at once and finish in either order;
		/// under the key each handler reads the call or command as it is now and writes the archive state that matches, so whichever
		/// runs last leaves the right state. The publisher is still never held up: a busy key only delays the hand-off's own task.
		/// </summary>
		/// <remarks>
		/// The serialization is per process: events for the same call or command raised on two hosts can still interleave. What makes
		/// that safe is the writes themselves: every archive and thaw, and a command-scoped channel moving to another command, checks
		/// the call or command in the same statement (ChatChannelRepository SetArchivedByCallIdAsync, SetArchivedByIncidentCommandIdAsync,
		/// RebindToIncidentCommandAsync), so a handler that read a state which has changed since writes nothing.
		/// </remarks>
		private async Task RunAsync(string key, Func<ILifetimeScope, Task> action)
		{
			try
			{
				using var gate = await _gates.EnterAsync(key);
				using var scope = _lifetimeScope.BeginLifetimeScope();
				await action(scope);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, "Chat channel provisioning failed for a domain event.");
			}
		}

		private static string CallKey(int callId) => "call:" + callId;

		private static string CommandKey(string incidentCommandId) => "command:" + incidentCommandId;

		/// <summary>Deleted, or in a closing state (Closed through FalseAlarm): a call that must not have a live incident channel.</summary>
		private static bool IsCallOver(Call call) =>
			call.IsDeleted || (call.State >= (int)CallStates.Closed && call.State <= (int)CallStates.FalseAlarm);

		private readonly KeyedGates _gates = new KeyedGates();

		/// <summary>
		/// One <see cref="SemaphoreSlim"/> per key that has a handler running or waiting, removed when the last one leaves, so the map
		/// holds only keys in use and never grows with the number of calls or commands seen. Public for its tests.
		/// </summary>
		public sealed class KeyedGates
		{
			private readonly Dictionary<string, Gate> _gates = new Dictionary<string, Gate>(StringComparer.Ordinal);

			/// <summary>Keys with a holder or a waiter right now.</summary>
			public int Count
			{
				get
				{
					lock (_gates)
						return _gates.Count;
				}
			}

			/// <summary>Waits for the key, then holds it until the returned handle is disposed.</summary>
			public async Task<IDisposable> EnterAsync(string key)
			{
				Gate gate;
				lock (_gates)
				{
					if (!_gates.TryGetValue(key, out gate))
					{
						gate = new Gate();
						_gates[key] = gate;
					}

					gate.Users++;
				}

				try
				{
					await gate.Semaphore.WaitAsync();
				}
				catch
				{
					Leave(key, gate, entered: false);
					throw;
				}

				return new Release(this, key, gate);
			}

			private void Leave(string key, Gate gate, bool entered)
			{
				if (entered)
					gate.Semaphore.Release();

				lock (_gates)
				{
					gate.Users--;
					if (gate.Users == 0)
						_gates.Remove(key);
				}
			}

			private sealed class Gate
			{
				public readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);
				public int Users;
			}

			private sealed class Release : IDisposable
			{
				private KeyedGates _owner;
				private readonly string _key;
				private readonly Gate _gate;

				public Release(KeyedGates owner, string key, Gate gate)
				{
					_owner = owner;
					_key = key;
					_gate = gate;
				}

				public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Leave(_key, _gate, entered: true);
			}
		}
	}
}
