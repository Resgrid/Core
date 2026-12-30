using Resgrid.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Newtonsoft.Json;
using Resgrid.Framework;
using Resgrid.Model;
using Resgrid.Model.AdminAssist;
using Resgrid.Model.Helpers;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Services;
using SharpKml.Dom;

namespace Resgrid.Workers.Framework.Logic
{
	public class BroadcastCallLogic
	{
		public static Task<bool> ProcessCallQueueItem(CallQueueItem cqi) => ProcessCallQueueItem(cqi, Bootstrapper.GetKernel());

		public static async Task<bool> ProcessCallQueueItem(CallQueueItem cqi, ILifetimeScope root)
		{
			// Own scope per message. These services used to be static fields resolved from the root scope,
			// shared by every call processed concurrently and by the process-wide root unit of work.
			using var scope = root.BeginLifetimeScope();
			var _callsService = scope.Resolve<ICallsService>();
			var _departmentSettingsService = scope.Resolve<IDepartmentSettingsService>();
			cqi?.ApplyBroadcastDispatchFilter();

			if (cqi != null && cqi.Call != null && cqi.Call.HasAnyDispatches())
			{
				using var trace = DispatchTraceTelemetry.Begin(cqi.Call.DepartmentId, cqi.Call.CallId, cqi.QueueItem?.QueueItemId, Config.AdminAssistConfig.CaptureDispatchTraces);
				DispatchTraceTelemetry.Observe(DispatchTraceStage.BroadcastStarted);
				List<int> groupIds = new List<int>();

				/* Trying to see if I can eek out a little perf here now that profiles are in Redis. Previously the
					 * the parallel operation would cause EF errors. This shouldn't be the case now because profiles are
					 * cached and GetProfileForUser operations will hit that first.
					 */
				if (cqi.Profiles == null || !cqi.Profiles.Any())
				{
					var _userProfilesService = scope.Resolve<IUserProfileService>();

					cqi.Profiles = (await _userProfilesService.GetAllProfilesForDepartmentAsync(cqi.Call.DepartmentId)).Select(x => x.Value).ToList();
				}

				if (cqi.CallDispatchAttachmentId > 0)
				{
					//var callsService = Bootstrapper.GetKernel().Resolve<ICallsService>();
					cqi.Call.ShortenedAudioUrl = await _callsService.GetShortenedAudioUrlAsync(cqi.Call.CallId, cqi.CallDispatchAttachmentId);
				}

				try
				{
					cqi.Call.CallPriority = await _callsService.GetCallPrioritiesByIdAsync(cqi.Call.DepartmentId, cqi.Call.Priority, false);
				}
				catch {/* Doesn't matter */}

				var dispatchedUsers = new HashSet<string>();
				// Released ids compare case-insensitively (as Call.IsUserReleased does); dispatchedUsers keeps the resolver's own
				// exact-match deduplication.
				var releasedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

				// Members released (stood down) from the call are not paged again by a rebroadcast, however the call reaches them
				// (by name, group, role or unit crew): seeding them as already reached keeps every expanded route below from
				// selecting them, and the direct rows (which the resolver never deduplicates) check the set themselves.
				// Read now, not from the queued call: a release made while the broadcast waited in the queue still counts. A failed
				// read pages as before the release feature: an emergency page is not held back for a stand-down list.
				try
				{
					var releases = await scope.Resolve<Resgrid.Model.Repositories.ICallPersonnelReleasesRepository>().GetByCallIdAsync(cqi.Call.CallId);
					foreach (var release in releases ?? Enumerable.Empty<CallPersonnelRelease>())
						if (release != null && !String.IsNullOrWhiteSpace(release.UserId))
						{
							dispatchedUsers.Add(release.UserId);
							releasedUsers.Add(release.UserId);
						}
				}
				catch (Exception ex) { Logging.LogException(ex, $"Call {cqi.Call.CallId} broadcast: released members could not be read; sending to every dispatched member."); }

				// Everyone this broadcast reached, for dispatch re-notification (a no-op unless the department turned it on).
				var broadcastStartedUtc = DateTime.UtcNow;
				var steps = new BroadcastSteps($"Call {cqi.Call.CallId} broadcast");

				// Pages go out side by side, every channel in a lane of its own, while the rest of the recipients are still being
				// worked out: one that waits on a slow provider holds up neither the member's other channels nor anyone else.
				var lanes = new DispatchLanes($"Call {cqi.Call.CallId} broadcast", PlacesFor, Config.DispatchDeliveryConfig.SendLimit);
				using var sendScopes = new DispatchScopePool(() => root.BeginLifetimeScope());
				var pages = new List<Task<PageResult>>();

				void PageMember(string userId, CallDispatch dispatch, UserProfile profile, DispatchRenotifyRecipient recipient)
				{
					pages.Add(PageAsync(recipient, ChannelsFor(profile, userId).Select(channel => lanes.SendAsync(channel, $"member {userId}",
						() => sendScopes.UseAsync(s => s.Resolve<ICommunicationService>().SendCallChannelsAsync(cqi.Call, dispatch, cqi.DepartmentTextNumber,
							cqi.Call.DepartmentId, channel, profile, cqi.Address))))));
				}

				void PageUnit(CallDispatchUnit dispatch)
				{
					pages.Add(PageAsync(DispatchRenotifyRecipient.ForUnit(dispatch.UnitId), new[] { lanes.SendAsync(DispatchRenotifyChannels.Push, $"unit {dispatch.UnitId}",
						() => sendScopes.UseAsync(s => s.Resolve<ICommunicationService>().SendUnitCallPushAsync(cqi.Call, dispatch, cqi.Address))) }));
				}

				var _departmentsService = scope.Resolve<IDepartmentsService>();

				var department = await _departmentsService.GetDepartmentByIdAsync(cqi.Call.DepartmentId);
				cqi.Call.Department = department;

				StartDispatchVoicePreWarm(cqi, root);

				// Resolve one route at a time: first sends retain their existing position relative to database
				// reads. A preview supplies all routes to the same pure resolver without calling this sender.
				var routingTimeUtc = DateTime.UtcNow;
				// renotifySourceId: the call dispatch the re-notification sweep checks the member is still on, when that is not
				// the route's own source (a unit's station group is reached through the dispatched unit).
				void SendExpanded(DispatchRoute route, string renotifySourceId = null)
				{
					var selection = DispatchRecipientResolver.Resolve(routingTimeUtc, new[] { route }, dispatchedUsers);
					foreach (var decision in selection.Decisions)
						DispatchTraceTelemetry.Observe(decision.Selected ? DispatchTraceStage.Selected : DispatchTraceStage.Excluded, reason: !decision.Selected ? DispatchTraceReason.DuplicateRoute : decision.EmptyShiftFallback ? DispatchTraceReason.EmptyShiftFallback : DispatchTraceReason.None,
							recipientId: decision.UserId, routeKind: decision.Kind, sourceId: decision.SourceId, inputAsOfUtc: selection.AsOfUtc);
					foreach (var userId in selection.SelectedUserIds)
					{
						dispatchedUsers.Add(userId);
						if (releasedUsers.Contains(userId))
						{
							DispatchTraceTelemetry.Observe(DispatchTraceStage.Skipped, reason: DispatchTraceReason.MemberIneligible, recipientId: userId);
							continue;
						}

						PageMember(userId, new CallDispatch { UserId = userId }, cqi.Profiles.FirstOrDefault(x => x.UserId == userId),
							DispatchRenotifyRecipient.ForUser(userId, RenotifySourceFor(route.Kind), renotifySourceId ?? route.SourceId));
					}
				}

				if (cqi.Call.Dispatches != null)
					foreach (var dispatch in cqi.Call.Dispatches)
					{
						// A released member keeps their direct dispatch row on the record; it does not page them.
						if (dispatch != null && releasedUsers.Contains(dispatch.UserId ?? String.Empty))
						{
							DispatchTraceTelemetry.Observe(DispatchTraceStage.Skipped, reason: DispatchTraceReason.MemberIneligible, recipientId: dispatch.UserId);
							continue;
						}

						try
						{
							var selection = DispatchRecipientResolver.Resolve(routingTimeUtc,
								new[] { new DispatchRoute(DispatchRouteKind.Direct, "direct", new[] { dispatch.UserId }) }, dispatchedUsers);
							foreach (var decision in selection.Decisions)
								DispatchTraceTelemetry.Observe(decision.Selected ? DispatchTraceStage.Selected : DispatchTraceStage.Excluded, reason: !decision.Selected ? DispatchTraceReason.DuplicateRoute : decision.EmptyShiftFallback ? DispatchTraceReason.EmptyShiftFallback : DispatchTraceReason.None,
									recipientId: decision.UserId, routeKind: decision.Kind, sourceId: decision.SourceId, inputAsOfUtc: selection.AsOfUtc);
							foreach (var userId in selection.SelectedUserIds)
							{
								dispatchedUsers.Add(userId);
								var profile = cqi.Profiles.FirstOrDefault(x => x.UserId == userId);
								if (profile != null)
								{
									PageMember(userId, dispatch, profile, DispatchRenotifyRecipient.ForUser(userId, DispatchRenotifySourceTypes.User, userId));
								}
								else DispatchTraceTelemetry.Observe(DispatchTraceStage.Skipped, reason: DispatchTraceReason.ProfileMissing, recipientId: userId);
							}
						}
						catch (Exception ex) { Logging.LogException(ex); }
					}

				var _departmentGroupsService = scope.Resolve<IDepartmentGroupsService>();

				if (cqi.Call.GroupDispatches != null && cqi.Call.GroupDispatches.Any())
				{
					var _shiftsService = scope.Resolve<IShiftsService>();
					bool? useShift = null;
					Dictionary<int, List<string>> onDuty = null;
					foreach (var dispatch in cqi.Call.GroupDispatches)
					{
						if (!groupIds.Contains(dispatch.DepartmentGroupId)) groupIds.Add(dispatch.DepartmentGroupId);
						await steps.RunAsync($"group {dispatch.DepartmentGroupId}", async () =>
						{
							useShift ??= await _departmentSettingsService.GetDispatchShiftInsteadOfGroupAsync(cqi.Call.DepartmentId);
							if (useShift.Value && onDuty == null)
							{
								routingTimeUtc = DateTime.UtcNow;
								try
								{
									onDuty = await _shiftsService.GetOnDutyUserIdsForGroupsAsync(cqi.Call.DepartmentId, cqi.Call.GroupDispatches.Select(x => x.DepartmentGroupId), routingTimeUtc)
										?? new Dictionary<int, List<string>>();
								}
								catch (Exception ex) when (steps.IsLastPass)
								{
									// Nobody is known to be on duty: page the whole group, as for an empty shift, rather than no one.
									Logging.LogException(ex, $"Call {cqi.Call.CallId} broadcast: the on-duty roster could not be read; paging whole groups.");
									onDuty = new Dictionary<int, List<string>>();
								}
							}

							List<string> roster = null;
							onDuty?.TryGetValue(dispatch.DepartmentGroupId, out roster);
							roster ??= new List<string>();
							// Do not add a new group-members read when the resolved roster is sufficient.
							var members = useShift.Value && roster.Count > 0 ? Array.Empty<string>() :
								(await _departmentGroupsService.GetAllMembersForGroupAsync(dispatch.DepartmentGroupId)).Select(x => x.UserId).ToArray();
							SendExpanded(new DispatchRoute(DispatchRouteKind.Group, dispatch.DepartmentGroupId.ToString(), members, useShift.Value, roster));
						});
					}
				}

				// A unit released (stood down) from the call is not paged again by a rebroadcast of it, including one released
				// while this broadcast waited in the queue: the queued units are kept only while still live on the call now. A
				// failed read pages the queued units, as a failed release read does for members.
				var liveUnitDispatches = cqi.Call.GetActiveUnitDispatches();
				if (liveUnitDispatches.Any() && cqi.Call.CallId > 0)
				{
					try
					{
						var current = await scope.Resolve<Resgrid.Model.Repositories.ICallDispatchUnitRepository>().GetCallUnitDispatchesByCallIdAsync(cqi.Call.CallId);
						var stillLive = CallDispatchUnitReleases.ActiveUnitIds(current);
						liveUnitDispatches = liveUnitDispatches.Where(x => stillLive.Contains(x.UnitId)).ToList();
					}
					catch (Exception ex) { Logging.LogException(ex, $"Call {cqi.Call.CallId} broadcast: the call's units could not be re-read; paging the queued units."); }
				}
				if (liveUnitDispatches.Any())
				{
					// Every unit first: a unit's own page does not wait on, or fail with, what is read for its crew and station.
					foreach (var dispatch in liveUnitDispatches)
						PageUnit(dispatch);

					var _unitsService = scope.Resolve<IUnitsService>();
					bool? crew = null;
					bool? group = null;
					foreach (var dispatch in liveUnitDispatches)
					{
						await steps.RunAsync($"crew of unit {dispatch.UnitId}", async () =>
						{
							crew ??= await _departmentSettingsService.GetUnitDispatchAlsoDispatchToAssignedPersonnelAsync(cqi.Call.DepartmentId);
							if (!crew.Value) return;

							var members = await _unitsService.GetCurrentRolesForUnitAsync(dispatch.UnitId);
							if (members != null) SendExpanded(new DispatchRoute(DispatchRouteKind.UnitCrew, dispatch.UnitId.ToString(), members.Select(x => x.UserId).ToArray()));
						});

						await steps.RunAsync($"station of unit {dispatch.UnitId}", async () =>
						{
							var unit = await _unitsService.GetUnitByIdAsync(dispatch.UnitId);
							if (unit?.StationGroupId == null) return;
							if (!groupIds.Contains(unit.StationGroupId.Value)) groupIds.Add(unit.StationGroupId.Value);

							group ??= await _departmentSettingsService.GetUnitDispatchAlsoDispatchToGroupAsync(cqi.Call.DepartmentId);
							if (!group.Value) return;

							var members = await _departmentGroupsService.GetAllMembersForGroupAsync(unit.StationGroupId.Value);
							SendExpanded(new DispatchRoute(DispatchRouteKind.UnitGroup, unit.StationGroupId.Value.ToString(), members.Select(x => x.UserId).ToArray()),
									dispatch.UnitId.ToString());
						});
					}
				}

				if (cqi.Call.RoleDispatches != null && cqi.Call.RoleDispatches.Any())
				{
					var _rolesService = scope.Resolve<IPersonnelRolesService>();
					foreach (var dispatch in cqi.Call.RoleDispatches)
					{
						await steps.RunAsync($"role {dispatch.RoleId}", async () =>
						{
							var members = await _rolesService.GetAllMembersOfRoleAsync(dispatch.RoleId);
							SendExpanded(new DispatchRoute(DispatchRouteKind.Role, dispatch.RoleId.ToString(), members.Select(x => x.UserId).ToArray()));
						});
					}
				}

				// Only a broadcast that reached nobody may go back to the queue: there is no one it could page twice.
				var failedSteps = await steps.RetryFailedAsync();
				var results = await Task.WhenAll(pages);
				if ((failedSteps > 0 || results.Any(x => x.Failed)) && !results.Any(x => x.Sent))
					throw new InvalidOperationException($"Call {cqi.Call.CallId} broadcast reached nobody and had failed steps; the queue will try it again.");

				await RegisterRenotificationsAsync(scope, cqi, results.Where(x => x.Eligible).Select(x => x.Recipient).ToList(), broadcastStartedUtc);

				// Everyone has been paged: a print that fails must not send the broadcast back to the queue to page them all again.
				try { await PrintAsync(scope, cqi, groupIds); }
				catch (Exception ex) { Logging.LogException(ex, $"Call {cqi.Call.CallId} broadcast: the call could not be printed."); }
				DispatchTraceTelemetry.Observe(DispatchTraceStage.BroadcastCompleted);
			}

			return true;
		}

		private readonly record struct PageResult(DispatchRenotifyRecipient Recipient, bool Eligible, bool Sent, bool Failed);

		private static async Task<PageResult> PageAsync(DispatchRenotifyRecipient recipient, IEnumerable<Task<DispatchSendResult>> sends)
		{
			var results = await Task.WhenAll(sends);
			return new PageResult(recipient, results.Any(x => x.Eligible), results.Any(x => x.Outcome == DispatchSendOutcome.Sent),
				results.Any(x => x.Outcome == DispatchSendOutcome.Failed));
		}

		private static int PlacesFor(DispatchRenotifyChannels channel) => channel switch
		{
			DispatchRenotifyChannels.Push => Config.DispatchDeliveryConfig.PushInParallel,
			DispatchRenotifyChannels.Sms => Config.DispatchDeliveryConfig.SmsInParallel,
			DispatchRenotifyChannels.Voice => Config.DispatchDeliveryConfig.VoiceInParallel,
			DispatchRenotifyChannels.Email => Config.DispatchDeliveryConfig.EmailInParallel,
			_ => Config.DispatchDeliveryConfig.ChatInParallel
		};

		/// <summary>
		/// The channels worth a send for a member. Push always is, as it also settles whether the member is paged at all; the
		/// others only when the member has them on (or the profile is not known yet).
		/// </summary>
		private static List<DispatchRenotifyChannels> ChannelsFor(UserProfile profile, string userId)
		{
			var channels = new List<DispatchRenotifyChannels> { DispatchRenotifyChannels.Push };

			void Add(DispatchRenotifyChannels channel, DispatchTraceChannel traced, bool enabled)
			{
				if (enabled)
					channels.Add(channel);
				else
					DispatchTraceTelemetry.Observe(DispatchTraceStage.Skipped, traced, DispatchTraceReason.ChannelDisabled, userId);
			}

			Add(DispatchRenotifyChannels.Sms, DispatchTraceChannel.Sms, profile == null || profile.SendSms);
			Add(DispatchRenotifyChannels.Voice, DispatchTraceChannel.Voice, profile == null || profile.VoiceForCall);
			Add(DispatchRenotifyChannels.Email, DispatchTraceChannel.Email, profile == null || profile.SendEmail);
			channels.Add(DispatchRenotifyChannels.ChatPlatform);
			return channels;
		}

		/// <summary>Sends the call's printout to the printer of each station on it.</summary>
		private static async Task PrintAsync(ILifetimeScope scope, CallQueueItem cqi, List<int> groupIds)
		{
			var _callsService = scope.Resolve<ICallsService>();
			var _departmentGroupsService = scope.Resolve<IDepartmentGroupsService>();
			var _printerProvider = scope.Resolve<IPrinterProvider>();

			Dictionary<int, DepartmentGroup> fetchedGroups = new Dictionary<int, DepartmentGroup>();
			if (cqi.Call.Dispatches != null && cqi.Call.Dispatches.Any())
			{
				foreach (var d in cqi.Call.Dispatches)
				{
					DepartmentGroup group = null;
					// Everyone has been paged by now: a read that fails here costs a print, never a second page to them all.
					try { group = await _departmentGroupsService.GetGroupForUserAsync(d.UserId, cqi.Call.DepartmentId); }
					catch (Exception ex) { Logging.LogException(ex, $"Call {cqi.Call.CallId} broadcast: the station of member {d.UserId} could not be read for printing."); }

					if (group != null)
					{
						if (!groupIds.Contains(group.DepartmentGroupId))
							groupIds.Add(group.DepartmentGroupId);

						if (!fetchedGroups.ContainsKey(group.DepartmentGroupId))
							fetchedGroups.Add(group.DepartmentGroupId, group);
					}
				}
			}

			// An external station's printer is one more way of paging another organization; empty when they are paged.
			var heldBackGroupIds = groupIds.Any()
				? await scope.Resolve<IExternalResourcePagingService>().GetHeldBackGroupIdsAsync(cqi.Call.DepartmentId)
				: new HashSet<int>();

			foreach (var groupId in groupIds.Where(x => !heldBackGroupIds.Contains(x)))
			{
				try
				{
					DepartmentGroup group = null;

					if (fetchedGroups.ContainsKey(groupId))
						group = fetchedGroups[groupId];
					else
						group = await _departmentGroupsService.GetGroupByIdAsync(groupId);

					// A group that is gone, or another department's (group ids come with the call), has no printer here.
					if (group == null || group.DepartmentId != cqi.Call.DepartmentId)
						continue;

					if (!String.IsNullOrWhiteSpace(group.PrinterData) && group.DispatchToPrinter)
					{
						var printerData = JsonConvert.DeserializeObject<DepartmentGroupPrinter>(group.PrinterData);
						var apiKey = PrinterKeyProtection.Unprotect(printerData.ApiKey);
						// The signed link goes to the print service as it is: a shortener would only add one more service holding it.
						var callUrl = _callsService.GetCallPdfUrl(cqi.Call.CallId, true, groupId);

						if (!String.IsNullOrWhiteSpace(callUrl))
							_printerProvider.SubmitPrintJob(apiKey, printerData.PrinterId, "CallPrint", callUrl);
					}
				}
				catch (Exception ex)
				{
					Logging.LogException(ex);
				}
			}
		}

		/// <summary>
		/// Starts dispatch re-notification for everyone the broadcast reached, when the department has it on. A status set since
		/// the broadcast was queued acknowledges the dispatch. Never fails the broadcast.
		/// </summary>
		private static async Task RegisterRenotificationsAsync(ILifetimeScope scope, CallQueueItem cqi, List<DispatchRenotifyRecipient> recipients, DateTime broadcastStartedUtc)
		{
			if (recipients == null || recipients.Count == 0)
				return;

			try
			{
				var dispatchedOnUtc = cqi.EnqueuedOn.HasValue && cqi.EnqueuedOn.Value <= broadcastStartedUtc ? cqi.EnqueuedOn.Value : broadcastStartedUtc;
				var renotificationService = scope.Resolve<IDispatchRenotificationService>();
				await renotificationService.RegisterBroadcastAsync(cqi.Call, recipients, dispatchedOnUtc);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"Could not start dispatch re-notification for call {cqi.Call?.CallId}.");
			}
		}

		/// <summary>The call dispatch a routed member came through, so the sweep can tell when it is taken off the call.</summary>
		private static DispatchRenotifySourceTypes RenotifySourceFor(DispatchRouteKind kind)
		{
			switch (kind)
			{
				case DispatchRouteKind.Group:
				case DispatchRouteKind.Shift:
					return DispatchRenotifySourceTypes.Group;
				case DispatchRouteKind.Role:
					return DispatchRenotifySourceTypes.Role;
				case DispatchRouteKind.UnitCrew:
					return DispatchRenotifySourceTypes.UnitCrew;
				case DispatchRouteKind.UnitGroup:
					return DispatchRenotifySourceTypes.UnitGroup;
				default:
					return DispatchRenotifySourceTypes.User;
			}
		}

		/// <summary>
		/// Kicks off TTS generation for the dispatch voice prompt in the background,
		/// in parallel with placing the outbound calls. Cold generation (Piper model
		/// load + synthesis + normalization) takes longer than the voice webhook's
		/// per-request budget, so without this every recipient answering during the
		/// cold window hears "please wait" loops. Ring time (typically 10-30s) absorbs
		/// the generation, so by the time anyone answers the audio URL is a cache hit.
		/// Fire-and-forget: dialing must never wait on audio generation.
		/// </summary>
		private static void StartDispatchVoicePreWarm(CallQueueItem cqi, ILifetimeScope root)
		{
			try
			{
				// A recorded dispatch-audio attachment is played instead of TTS.
				if (cqi.CallDispatchAttachmentId > 0)
					return;

				// No recipient takes dispatches by phone; don't generate audio nobody will hear.
				if (cqi.Profiles == null || !cqi.Profiles.Any(x => x.VoiceForCall))
					return;

				var call = cqi.Call;

				_ = Task.Run(async () =>
				{
					try
					{
						// Fire-and-forget outlives the message's scope, so it takes its own.
						using var scope = root.BeginLifetimeScope();
						var ttsAudioService = scope.Resolve<ITtsAudioService>();
						var geoLocationProvider = scope.Resolve<IGeoLocationProvider>();
						var departmentSettingsService = scope.Resolve<IDepartmentSettingsService>();

						// Text and chunking must match the Twilio voice webhook exactly —
						// the TTS cache key is a hash of the chunk text. CallPriority was
						// already populated above, mirroring the webhook's own load.
						var address = await Resgrid.Services.DispatchVoicePromptBuilder.ResolveDispatchAddressAsync(call, geoLocationProvider);
						var ttsLanguage = await departmentSettingsService.GetTtsLanguageForDepartmentAsync(call.DepartmentId);
						// Protocols P4: the determinant sentence (setting 134, off by default), resolved exactly as the voice webhook does.
						var protocolSentence = await Resgrid.Services.DispatchVoicePromptBuilder.ResolveProtocolSentenceAsync(call, departmentSettingsService, scope.Resolve<ICallsService>());
						var dispatchText = Resgrid.Services.DispatchVoicePromptBuilder.BuildDispatchPrompt(call, address, protocolSentence);

						// Speed is part of the cache key too: the webhook reads the same DispatchSpeed.
						var dispatchSpeed = Resgrid.Services.DispatchVoicePromptBuilder.DispatchSpeed;

						foreach (var chunk in Resgrid.Services.DispatchVoicePromptBuilder.ChunkText(dispatchText))
						{
							await ttsAudioService.GenerateSpeechUrlAsync(chunk, ttsLanguage, dispatchSpeed);
						}
					}
					catch (Exception ex)
					{
						Logging.LogException(ex);
					}
				});
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}
		}
	}
}
