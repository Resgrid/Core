using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Resgrid.Model;
using Resgrid.Model.Providers;
using Resgrid.Model.Repositories;
using Resgrid.Model.Repositories.Queries;
using Resgrid.Model.Search;
using Resgrid.Model.Services;
using Resgrid.Model.Identity;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Resgrid.Framework;

namespace Resgrid.Services
{
	public class CallsService : ICallsService
	{
		internal static string GetCallCacheKey(int callId) => $"Call_{callId}";
		internal static string GetCallNumberVersionKey(int callId) => $"CallNumberVersion_{callId}";
		private static string CallPrioritiesCacheKey = "CallPriosForDep_{0}";
		private static TimeSpan CacheLength = TimeSpan.FromDays(3);
		private static TimeSpan Day30CacheLength = TimeSpan.FromDays(30);

		private static List<DepartmentCallPriority> _callPriorities;

		private readonly ICallsRepository _callsRepository;
		private readonly ICallDispatchesRepository _callDispatchesRepository;
		private readonly ICallDispatchGroupRepository _callDispatchGroupRepository;
		private readonly ICallDispatchUnitRepository _callDispatchUnitRepository;
		private readonly ICallPersonnelReleasesRepository _callPersonnelReleasesRepository;
		private readonly ICallDispatchRoleRepository _callDispatchRoleRepository;
		private readonly ICommunicationService _communicationService;
		private readonly ICallTypesRepository _callTypesRepository;
		private readonly ICallEmailFactory _callEmailFactory;
		private readonly ICacheProvider _cacheProvider;
		private readonly ICallNotesRepository _callNotesRepository;
		private readonly ICallAttachmentRepository _callAttachmentRepository;
		private readonly IDepartmentCallPriorityRepository _departmentCallPriorityRepository;
		private readonly IShortenUrlProvider _shortenUrlProvider;
		private readonly ICallProtocolsRepository _callProtocolsRepository;
		private readonly IGeoLocationProvider _geoLocationProvider;
		private readonly IDepartmentsService _departmentsService;
		private readonly ICallReferencesRepository _callReferencesRepository;
		private readonly ICallContactsRepository _callContactsRepository;
		private readonly IIndoorMapService _indoorMapService;
		private readonly ICallVideoFeedRepository _callVideoFeedRepository;
		private readonly ICallNumberingService _callNumberingService;
		private readonly IUnitOfWork _numberingUnitOfWork;

		// Lazy: breaks any construction-time dependency cycle and defers the protected-write graph
		// (broker client) until a save actually needs it.
		private readonly Lazy<IProtectedWriteService> _protectedWriteService;

		private readonly Lazy<ISearchProjectionService> _searchProjections;
		// Lazy: the route services reach the units service, which reaches back here.
		private readonly Lazy<ICallRoutesService> _callRoutes;

		// Lazy: the destination rules service reads call types back through this service (plan D8).
		private readonly Lazy<IDestinationAutoFillService> _destinationAutoFill;

		// Lazy: only the Labeled Fields email format reads it (the department's labels).
		private readonly Lazy<IDepartmentSettingsService> _departmentSettings;

		// Lazy: the destination advisor reads the call and saves notes back through this service (plan D4).
		private readonly Lazy<IAiDestinationAdvisorService> _aiDestinationAdvisor;

		// Lazy: the location history service reads back through dispatch scope, which depends on this service.
		private readonly Lazy<ICallLocationHistoryService> _callLocationHistory;
		private readonly ITypeIconsRepository _typeIconsRepository;
		private readonly ICommandDefinitionRepository _commandDefinitionRepository;

		// Lazy: the status service reaches back here through the geo service. Only the "calls I'm on" reads use these two.
		private readonly Lazy<IActionLogsService> _actionLogs;
		private readonly Lazy<ICustomStateService> _customStates;

		public CallsService(ICallsRepository callsRepository, ICommunicationService communicationService,
			ICallDispatchesRepository callDispatchesRepository, ICallTypesRepository callTypesRepository, ICallEmailFactory callEmailFactory,
			ICacheProvider cacheProvider, ICallNotesRepository callNotesRepository,
			ICallAttachmentRepository callAttachmentRepository, ICallDispatchGroupRepository callDispatchGroupRepository,
			ICallDispatchUnitRepository callDispatchUnitRepository, ICallDispatchRoleRepository callDispatchRoleRepository,
			IDepartmentCallPriorityRepository departmentCallPriorityRepository, IShortenUrlProvider shortenUrlProvider,
			ICallProtocolsRepository callProtocolsRepository, IGeoLocationProvider geoLocationProvider, IDepartmentsService departmentsService,
			ICallReferencesRepository callReferencesRepository, ICallContactsRepository callContactsRepository,
			IIndoorMapService indoorMapService, ICallVideoFeedRepository callVideoFeedRepository, ICallNumberingService callNumberingService,
			Lazy<IProtectedWriteService> protectedWriteService, Lazy<ISearchProjectionService> searchProjections = null,
			Lazy<ICallLocationHistoryService> callLocationHistory = null, ITypeIconsRepository typeIconsRepository = null,
			ICallPersonnelReleasesRepository callPersonnelReleasesRepository = null, Lazy<ICallRoutesService> callRoutes = null,
			Lazy<IDestinationAutoFillService> destinationAutoFill = null, Lazy<IAiDestinationAdvisorService> aiDestinationAdvisor = null,
			Lazy<IDepartmentSettingsService> departmentSettings = null, ICommandDefinitionRepository commandDefinitionRepository = null, IUnitOfWork numberingUnitOfWork = null,
			Lazy<IActionLogsService> actionLogs = null, Lazy<ICustomStateService> customStates = null)
		{
			_actionLogs = actionLogs;
			_customStates = customStates;
			_commandDefinitionRepository = commandDefinitionRepository;
			_departmentSettings = departmentSettings;
			_callRoutes = callRoutes;
			_destinationAutoFill = destinationAutoFill;
			_aiDestinationAdvisor = aiDestinationAdvisor;
			_callPersonnelReleasesRepository = callPersonnelReleasesRepository;
			_protectedWriteService = protectedWriteService;
			_callLocationHistory = callLocationHistory;
			_typeIconsRepository = typeIconsRepository;
			_callsRepository = callsRepository;
			_communicationService = communicationService;
			_callDispatchesRepository = callDispatchesRepository;
			_callTypesRepository = callTypesRepository;
			_callEmailFactory = callEmailFactory;
			_cacheProvider = cacheProvider;
			_callNotesRepository = callNotesRepository;
			_callAttachmentRepository = callAttachmentRepository;
			_callDispatchGroupRepository = callDispatchGroupRepository;
			_callDispatchUnitRepository = callDispatchUnitRepository;
			_callDispatchRoleRepository = callDispatchRoleRepository;
			_departmentCallPriorityRepository = departmentCallPriorityRepository;
			_shortenUrlProvider = shortenUrlProvider;
			_callProtocolsRepository = callProtocolsRepository;
			_geoLocationProvider = geoLocationProvider;
			_departmentsService = departmentsService;
			_callReferencesRepository = callReferencesRepository;
			_callContactsRepository = callContactsRepository;
			_indoorMapService = indoorMapService;
			_callVideoFeedRepository = callVideoFeedRepository;
			_callNumberingService = callNumberingService;
			_numberingUnitOfWork = numberingUnitOfWork;
			_searchProjections = searchProjections;
		}

		public async Task<Call> SaveCallAsync(Call call, CancellationToken cancellationToken = default(CancellationToken))
		{
			if (String.IsNullOrWhiteSpace(call.Name))
				call.Name = "New Call " + DateTime.UtcNow.ToShortDateString();

			// Got some bad data where geolocation is "," which passes some checks.
			if (!String.IsNullOrWhiteSpace(call.GeoLocationData) && call.GeoLocationData.Length == 1)
				call.GeoLocationData = "";

			call.CallTypeId = CallTypeLink.Resolve(call.Type, call.CallTypeId, await GetCallTypesForDepartmentAsync(call.DepartmentId));

			// One destination (a POI clears the free one); a blank location from the location POI or the route start, a missing
			// destination from the route end (M0322). Never overwrites what the call has.
			if (_callRoutes != null)
				await _callRoutes.Value.ApplyDefaultsAsync(call);
			else
				CallLocations.NormalizeDestination(call);

			// Enrich call with indoor zone data if an indoor zone is selected
			if (!String.IsNullOrWhiteSpace(call.IndoorMapZoneId))
			{
				var zone = await _indoorMapService.GetZoneByIdAsync(call.IndoorMapZoneId);
				if (zone != null && !await IsZoneInDepartmentAsync(zone, call.DepartmentId))
				{
					// Another department's zone: its name and position must not be copied onto this call.
					call.IndoorMapZoneId = null;
					call.IndoorMapFloorId = null;
				}
				else if (zone != null)
				{
					if (String.IsNullOrWhiteSpace(call.IndoorMapFloorId))
						call.IndoorMapFloorId = zone.IndoorMapFloorId;

					if (String.IsNullOrWhiteSpace(call.Address))
						call.Address = await _indoorMapService.GetZoneDisplayNameAsync(call.IndoorMapZoneId);

					if (String.IsNullOrWhiteSpace(call.GeoLocationData) && zone.CenterLatitude != 0 && zone.CenterLongitude != 0)
						call.GeoLocationData = $"{zone.CenterLatitude},{zone.CenterLongitude}";
				}
			}

			if (call.Dispatches != null && call.Dispatches.Any())
			{
				foreach (var dispatch in call.Dispatches)
				{
					if (dispatch.CallDispatchId == 0)
						dispatch.DispatchedOn = DateTime.UtcNow;
				}
			}

			if (call.GroupDispatches != null && call.GroupDispatches.Any())
			{
				foreach (var dispatch in call.GroupDispatches)
				{
					if (dispatch.CallDispatchGroupId == 0)
						dispatch.DispatchedOn = DateTime.UtcNow;
				}
			}

			if (call.RoleDispatches != null && call.RoleDispatches.Any())
			{
				foreach (var dispatch in call.RoleDispatches)
				{
					if (dispatch.CallDispatchRoleId == 0)
						dispatch.DispatchedOn = DateTime.UtcNow;
				}
			}

			if (call.UnitDispatches != null && call.UnitDispatches.Any())
			{
				foreach (var dispatch in call.UnitDispatches)
				{
					if (dispatch.CallDispatchUnitId == 0)
						dispatch.DispatchedOn = DateTime.UtcNow;
				}
			}

			if (call.References != null && call.References.Any())
			{
				foreach (var reference in call.References)
				{
					if (String.IsNullOrWhiteSpace(reference.CallReferenceId))
						reference.AddedOn = DateTime.UtcNow;
				}
			}

			// Plan D8: a new call nobody entered in a form, with no destination, takes the one the department's destination rules
			// suggest (setting 127 = Suggest and fill). Asked after every location default above; never throws, never blocks the save.
			DestinationAutoFillChoice autoFilledDestination = null;
			if (call.CallId == 0 && _destinationAutoFill != null)
			{
				try
				{
					autoFilledDestination = await _destinationAutoFill.Value.ChooseDestinationAsync(call, cancellationToken);
				}
				catch (Exception ex)
				{
					Logging.LogException(ex, $"Destination auto-fill could not run for a new call of department {call.DepartmentId}; the call is saved without it.");
				}

				if (autoFilledDestination != null)
					call.DestinationPoiId = autoFilledDestination.PoiId;
			}

			var savedCall = await PersistCallAsync(call, cancellationToken);

			if (autoFilledDestination != null)
				await AddDestinationAutoFillNoteAsync(savedCall, autoFilledDestination, cancellationToken);

			if (_searchProjections != null) await _searchProjections.Value.ProjectCallAsync(savedCall, cancellationToken);
			if (_callLocationHistory != null) await _callLocationHistory.Value.IndexCallAsync(savedCall, cancellationToken);
			await RollOpenCallCountsAsync(savedCall.DepartmentId);
			return savedCall;
		}

		private async Task<bool> IsZoneInDepartmentAsync(IndoorMapZone zone, int departmentId)
		{
			var floor = await _indoorMapService.GetFloorByIdAsync(zone.IndoorMapFloorId);
			var map = floor == null ? null : await _indoorMapService.GetIndoorMapByIdAsync(floor.IndoorMapId);

			return map != null && map.DepartmentId == departmentId;
		}

		/// <summary>
		/// Saves the call row and its child lists, but of the notes and attachments only the ones not stored yet. The
		/// repository deletes every stored child missing from a list and rewrites the rest, and these two lists are never
		/// the whole truth: restricted voice recordings are filtered out of them, and a note or file can be added by
		/// someone else while the call is being edited. Stored notes and attachments have their own save methods.
		/// </summary>
		private async Task<Call> SaveCallRowAsync(Call call, CancellationToken cancellationToken)
		{
			if (call.CallId <= 0)
				return await _callsRepository.SaveOrUpdateAsync(call, cancellationToken);

			var attachments = call.Attachments;
			var notes = call.CallNotes;
			var newAttachments = attachments?.Where(x => x != null && x.CallAttachmentId <= 0).ToList();
			var newNotes = notes?.Where(x => x != null && x.CallNoteId <= 0).ToList();

			call.Attachments = newAttachments?.Count > 0 ? newAttachments : null;
			call.CallNotes = newNotes?.Count > 0 ? newNotes : null;

			try
			{
				return await _callsRepository.SaveOrUpdateAsync(call, cancellationToken);
			}
			finally
			{
				call.Attachments = attachments;
				call.CallNotes = notes;
			}
		}

		private async Task<Call> PersistCallAsync(Call call, CancellationToken cancellationToken)
		{
			var creating = call.CallId == 0;
			var ownsTransaction = creating && _numberingUnitOfWork != null && _numberingUnitOfWork.Transaction == null;
			if (ownsTransaction)
				await _numberingUnitOfWork.CreateOrGetConnectionAsync(cancellationToken);
			try
			{
				if (creating)
					call.Number = await _callNumberingService.AllocateCallNumberAsync(call.DepartmentId, call.LoggedOn, cancellationToken);

				var saved = await PersistCallContentAsync(call, cancellationToken);
				if (ownsTransaction)
					await _numberingUnitOfWork.CommitChangesAsync(cancellationToken);
				return saved;
			}
			catch
			{
				if (ownsTransaction)
				{
					_numberingUnitOfWork.DiscardChanges();
					call.CallId = 0;
				}
				throw;
			}
		}

		private async Task<Call> PersistCallContentAsync(Call call, CancellationToken cancellationToken)
		{
			// A round-tripped REDACTED placeholder on an edit (a client that never saw the plaintext
			// posting the form back) means "unchanged" — fetch the stored row BEFORE it is
			// overwritten so the safety net below can restore the stored envelopes.
			Call existingCallForRestore = null;
			if (call.CallId > 0 &&
				Resgrid.Services.ProtectedReadService.CallFieldAccessors.Any(a => a.Value.Get(call) == ProtectedDataEnvelope.RedactionValue))
				existingCallForRestore = await _callsRepository.GetByIdAsync(call.CallId);

			var savedCall = await SaveCallRowAsync(call, cancellationToken);

			// ADP write safety net (plan 4.2/19.2): whatever path reached this service — API edge,
			// chatbot, workers, importers, weather attach — a protected department's cataloged
			// plaintext is workload-encrypted before it is left at rest. Attended step-up POLICY is
			// enforced at the API edge; this layer only guarantees no plaintext persists, and it
			// fails closed by throwing. Already-enveloped fields are skipped, so edge-encrypted
			// saves are a no-op here.
			var protectedWrite = await _protectedWriteService.Value.PrepareCallWriteAsync(savedCall.DepartmentId,
				savedCall, existingCallForRestore, null, null, workloadCaller: true, cancellationToken);
			if (existingCallForRestore != null && !protectedWrite.Changed && protectedWrite.Success)
			{
				// Sentinel restore alone doesn't flip Changed (no broker slots) — persist the
				// restored envelopes over the transiently-saved placeholder row.
				savedCall = await SaveCallRowAsync(savedCall, cancellationToken);
			}
			if (!protectedWrite.Success)
				throw new InvalidOperationException($"Protected write blocked ({protectedWrite.Reason}); call {savedCall.CallId} has transient plaintext pending re-encryption.");
			if (protectedWrite.Changed)
				savedCall = await SaveCallRowAsync(savedCall, cancellationToken);

			if (protectedWrite.IsProtected)
			{
				// The repository cascade (HandleChildObjects) also persisted any attached
				// Attachments/CallNotes collections — email import builds calls this way — so those
				// rows exist with real identity ids (valid AAD rowKeys) but still hold plaintext.
				if (savedCall.Attachments != null && savedCall.Attachments.Any())
				{
					foreach (var attachment in savedCall.Attachments)
					{
						var attachmentWrite = await _protectedWriteService.Value.PrepareCallAttachmentWriteAsync(savedCall.DepartmentId,
							attachment, null, null, workloadCaller: true, cancellationToken);
						if (!attachmentWrite.Success)
							throw new InvalidOperationException($"Protected write blocked ({attachmentWrite.Reason}); call attachment {attachment.CallAttachmentId} has transient plaintext pending re-encryption.");
						if (attachmentWrite.Changed)
							await _callAttachmentRepository.SaveOrUpdateAsync(attachment, cancellationToken);
					}
				}

				if (savedCall.CallNotes != null && savedCall.CallNotes.Any())
				{
					foreach (var note in savedCall.CallNotes)
					{
						var noteWrite = await _protectedWriteService.Value.PrepareCallNoteWriteAsync(savedCall.DepartmentId,
							note, null, null, workloadCaller: true, cancellationToken);
						if (!noteWrite.Success)
							throw new InvalidOperationException($"Protected write blocked ({noteWrite.Reason}); call note {note.CallNoteId} has transient plaintext pending re-encryption.");
						if (noteWrite.Changed)
							await _callNotesRepository.SaveOrUpdateAsync(note, cancellationToken);
					}
				}

				// ADP catalog 39: protocols attached with the call rode the same cascade, and their case record, questionnaire in words
				// and reasons are caller content.
				if (savedCall.Protocols != null && savedCall.Protocols.Any())
					await ProtectCallProtocolsAsync(savedCall, cancellationToken);
			}

			if (call.References != null && call.References.Any())
			{
				foreach (var reference in call.References)
				{
					reference.SourceCallId = savedCall.CallId;

					var savedReference = await _callReferencesRepository.SaveOrUpdateAsync(reference, cancellationToken);

					// ADP write safety net: callreferences.note is cataloged, and the linked-call
					// editor posts it back from a hidden input — so without this the note is stored
					// in plaintext, or the REDACTED placeholder overwrites it.
					var referenceWrite = await _protectedWriteService.Value.PrepareCallReferenceWriteAsync(
						savedCall.DepartmentId, savedReference, null, null, null, workloadCaller: true, cancellationToken);
					if (!referenceWrite.Success)
						throw new InvalidOperationException($"Protected write blocked ({referenceWrite.Reason}); call reference {savedReference.CallReferenceId} has transient plaintext pending re-encryption.");
					if (referenceWrite.Changed)
						await _callReferencesRepository.SaveOrUpdateAsync(savedReference, cancellationToken);
				}
			}

			return savedCall;
		}

		public async Task ProtectStoredCallProtocolsAsync(int departmentId, IEnumerable<CallProtocol> rows, CancellationToken cancellationToken = default(CancellationToken))
		{
			// Read from the store, so a REDACTED placeholder here is not a reader's round trip: nothing restores it, and it is left alone.
			foreach (var row in (rows ?? Enumerable.Empty<CallProtocol>()).Where(p => p != null && p.CallProtocolId > 0 &&
				CallProtocolProtection.HasPlaintext(p) && !CallProtocolProtection.HasPlaceholder(p)))
				await CallProtocolProtection.ProtectAsync(_protectedWriteService.Value, _callProtocolsRepository, departmentId, row, null, cancellationToken);
		}

		/// <summary>ADP catalog 39 write net for the protocols that rode the call's save cascade (<see cref="CallProtocolProtection"/>).</summary>
		private async Task ProtectCallProtocolsAsync(Call savedCall, CancellationToken cancellationToken)
		{
			List<CallProtocol> stored = null;
			foreach (var row in savedCall.Protocols.Where(p => p != null && p.CallProtocolId > 0))
			{
				if (!CallProtocolProtection.HasPlaintext(row))
					continue;

				CallProtocol existing = null;
				if (CallProtocolProtection.HasPlaceholder(row))
				{
					stored ??= (await _callProtocolsRepository.GetCallProtocolsByCallIdAsync(savedCall.CallId))?.ToList() ?? new List<CallProtocol>();
					existing = stored.FirstOrDefault(s => s.CallProtocolId == row.CallProtocolId);
				}

				await CallProtocolProtection.ProtectAsync(_protectedWriteService.Value, _callProtocolsRepository, savedCall.DepartmentId, row, existing, cancellationToken);
			}
		}

		/// <summary>
		/// The system note saying the destination came from the department's destination rules (plan D8), so dispatchers can see
		/// nobody picked it. The call is already saved: a failed note is logged, never thrown.
		/// </summary>
		private async Task AddDestinationAutoFillNoteAsync(Call savedCall, DestinationAutoFillChoice choice, CancellationToken cancellationToken)
		{
			try
			{
				await SaveCallNoteAsync(new CallNote
				{
					CallId = savedCall.CallId,
					UserId = savedCall.ReportingUserId,
					Note = DestinationAutoFillService.BuildNoteText(choice.PoiName),
					Source = (int)CallNoteSources.System,
					Timestamp = DateTime.UtcNow
				}, cancellationToken);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex, $"The destination note of call {savedCall.CallId} could not be saved; the destination is set.");
			}
		}

		/// <summary>
		/// A call was created, changed, closed, reopened or deleted: every cached call badge count in its department (the
		/// department-wide one and each group-scoped member's) keys on this version, so the next request counts again.
		/// The realtime ping that makes the apps ask is sent after the save returns. A cache failure never fails the save.
		/// </summary>
		public Task InvalidateOpenCallCountsAsync(int departmentId)
		{
			return RollOpenCallCountsAsync(departmentId);
		}

		private async Task RollOpenCallCountsAsync(int departmentId)
		{
			if (_cacheProvider == null || !Config.SystemBehaviorConfig.CacheEnabled || departmentId <= 0)
				return;

			try
			{
				await _cacheProvider.SetStringAsync(BadgeCountCacheKeys.OpenCallsVersion(departmentId), Guid.NewGuid().ToString("N"), BadgeCountCacheKeys.VersionCacheLength);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
			}
		}

		public async Task<bool> RegenerateCallNumbersAsync(int departmentId, DateTime inYearUtc, CancellationToken cancellationToken = default(CancellationToken))
		{
			return (await _callNumberingService.RenumberCallsForYearAsync(departmentId, inYearUtc, cancellationToken)).Renumbered;
		}

		public async Task<string> GetCurrentCallNumberAsync(DateTime utcDate, int departmentId)
		{
			return (await _callNumberingService.GetNextAsync(departmentId, null, utcDate)).NextNumber;
		}

		public async Task<List<Call>> GetAllCallsByDepartmentAsync(int departmentId)
		{
			var calls = from c in (await _callsRepository.GetAllByDepartmentIdAsync(departmentId))
						where c.IsDeleted == false
						orderby c.State
						select c;

			return calls.ToList();
		}

		public async Task<List<Call>> GetAllCallsByDepartmentDateRangeAsync(int departmentId, DateTime startDate, DateTime endDate)
		{
			var calls = (from c in (await _callsRepository.GetAllCallsByDepartmentDateRangeAsync(departmentId, startDate, endDate))
						 orderby c.State
						 select c).ToList();

			foreach (var call in calls)
			{
				call.Dispatches = (await _callDispatchesRepository.GetCallDispatchesByCallIdAsync(call.CallId)).ToList();
				call.GroupDispatches = (await _callDispatchGroupRepository.GetAllCallDispatchGroupByCallIdAsync(call.CallId)).ToList();
				call.UnitDispatches = (await _callDispatchUnitRepository.GetCallUnitDispatchesByCallIdAsync(call.CallId)).ToList();
				call.RoleDispatches = (await _callDispatchRoleRepository.GetCallRoleDispatchesByCallIdAsync(call.CallId)).ToList();
			}

			return calls;
		}

		public async Task<List<Call>> GetActiveCallsByDepartmentAsync(int departmentId)
		{
			var items = await _callsRepository.GetAllOpenCallsByDepartmentAsync(departmentId);

			if (items != null && items.Any())
				return items.ToList();

			return new List<Call>();
		}

		public async Task<List<Call>> SearchCallCandidatesAsync(int departmentId, CallSearchQuery query)
		{
			return (await _callsRepository.SearchCallCandidatesAsync(departmentId, query)).ToList();
		}

		public async Task<List<Call>> GetLatest10ActiveCallsByDepartmentAsync(int departmentId)
		{
			var calls = (from c in await _callsRepository.GetAllOpenCallsByDepartmentAsync(departmentId)
						 orderby c.LoggedOn descending
						 select c).Take(10);

			return calls.ToList();
		}

		public async Task<List<Call>> GetClosedCallsByDepartmentAsync(int departmentId)
		{
			var calls = await _callsRepository.GetAllClosedCallsByDepartmentAsync(departmentId);

			return calls.ToList();
		}

		public async Task<List<Call>> GetClosedCallsByDepartmentYearAsync(int departmentId, string year)
		{
			var calls = await _callsRepository.GetAllClosedCallsByDepartmentYearAsync(departmentId, year);

			return calls.ToList();
		}

		public async Task<bool> DeleteCallByIdAsync(int callId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var call = await GetCallByIdAsync(callId);
			var deleted = await _callsRepository.DeleteAsync(call, cancellationToken);
			if (deleted && call != null && _searchProjections != null) await _searchProjections.Value.RemoveAsync(call.DepartmentId, SearchEntityTypes.Call, call.CallId.ToString(), cancellationToken);
			if (deleted && call != null) await RollOpenCallCountsAsync(call.DepartmentId);
			return deleted;
		}

		public async Task<Call> ReOpenCallByIdAsync(int callId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var call = await GetCallByIdAsync(callId);
			call.State = (int)CallStates.Active;
			call.ClosedByUser = null;
			call.ClosedByUserId = null;
			call.ClosedOn = null;
			call.CompletedNotes = null;

			var softDeleted = await SaveCallRowAsync(call, cancellationToken);
			if (_searchProjections != null) await _searchProjections.Value.ProjectCallAsync(softDeleted, cancellationToken);
			await RollOpenCallCountsAsync(call.DepartmentId);
			return softDeleted;
		}

		public Task<List<Call>> GetCallRowsByIdsAsync(int departmentId, int[] callIds, CancellationToken cancellationToken)
			=> _callsRepository.GetCallRowsByIdsAsync(departmentId, callIds, cancellationToken);

		public async Task<Call> GetCallByIdAsync(int callId, bool bypassCache = true)
		{
			async Task<Call> getCall()
			{
				return await _callsRepository.GetByIdAsync(callId);
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				var (succeeded, version) = await _cacheProvider.TryGetStringAsync(GetCallNumberVersionKey(callId));
				if (!succeeded)
					return await getCall();
				var baseKey = GetCallCacheKey(callId);
				var cacheKey = version == null ? baseKey : $"{baseKey}_{version}";
				return await _cacheProvider.RetrieveAsync(cacheKey, getCall, CacheLength);
			}

			return await getCall();
		}

		public async Task<int> GetTodayCallsCountAsync(int departmentId)
		{
			var date = DateTime.UtcNow.Date;
			return (await _callsRepository.GetAllCallsByDepartmentIdLoggedOnAsync(departmentId, date)).Count();
		}

		public async Task<int> GetActiveCallsCountDispatchedToUserAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return 0;

			return await _callsRepository.GetActiveCallsCountDispatchedToUserAsync(departmentId, userId, await GetStatusCallIdAsync(departmentId, userId));
		}

		public async Task<HashSet<int>> GetActiveCallIdsDispatchedToUserAsync(int departmentId, string userId)
		{
			if (string.IsNullOrWhiteSpace(userId))
				return new HashSet<int>();

			return new HashSet<int>(await _callsRepository.GetActiveCallIdsDispatchedToUserAsync(departmentId, userId, await GetStatusCallIdAsync(departmentId, userId)) ?? Enumerable.Empty<int>());
		}

		/// <summary>
		/// The call the member's current status is committed to, 0 for none: they pressed respond on a call nobody dispatched
		/// them to. Current as the personnel board has it (auto-available ages a status out), and not a status that clears the
		/// member. The query it goes to checks that the call is open, theirs to be on and in the department.
		/// </summary>
		private async Task<int> GetStatusCallIdAsync(int departmentId, string userId)
		{
			if (_actionLogs == null || _customStates == null)
				return 0;

			var status = await _actionLogs.Value.GetLastActionLogForUserAsync(userId, departmentId);

			if (status == null || status.DepartmentId != departmentId || status.DestinationType != (int)DestinationEntityTypes.Call || status.DestinationId.GetValueOrDefault() <= 0)
				return 0;

			var baseTypes = CallStatusLinkage.BuildBaseTypeMap(await _customStates.Value.GetAllCustomStatesForDepartmentAsync(departmentId), CustomStateTypes.Personnel);

			return CallStatusLinkage.IsClearingPersonnelStatus(status.ActionTypeId, baseTypes) ? 0 : status.DestinationId.Value;
		}

		public async Task<int> GetActiveCallsForDepartmentAsync(int departmentId)
		{
			// One COUNT, not every active call row loaded to count them.
			return await _callsRepository.GetActiveCallsCountByDepartmentIdAsync(departmentId);
		}

		public async Task<bool> DeleteDispatchesAsync(List<CallDispatch> dispatches, CancellationToken cancellationToken = default(CancellationToken))
		{
			foreach (var callDispatch in dispatches)
			{
				await _callDispatchesRepository.DeleteAsync(callDispatch, cancellationToken);
			}

			return true;
		}

		public async Task<bool> DeleteGroupDispatchesAsync(List<CallDispatchGroup> dispatches, CancellationToken cancellationToken = default(CancellationToken))
		{
			foreach (var callDispatch in dispatches)
			{
				await _callDispatchGroupRepository.DeleteAsync(callDispatch, cancellationToken);
			}

			return true;
		}

		public async Task<bool> DeleteRoleDispatchesAsync(List<CallDispatchRole> dispatches, CancellationToken cancellationToken = default(CancellationToken))
		{
			foreach (var callDispatch in dispatches)
			{
				await _callDispatchRoleRepository.DeleteAsync(callDispatch, cancellationToken);
			}

			return true;
		}

		public async Task<bool> DeleteUnitDispatchesAsync(List<CallDispatchUnit> dispatches, CancellationToken cancellationToken = default(CancellationToken))
		{
			foreach (var callDispatch in dispatches)
			{
				await _callDispatchUnitRepository.DeleteAsync(callDispatch, cancellationToken);
			}

			return true;
		}

		public async Task<List<Call>> GetLast2MonthCallsByDepartmentAsync(int departmentId)
		{
			var date = DateTime.Now.AddMonths(-2).ToUniversalTime();
			var calls = await _callsRepository.GetAllCallsByDepartmentIdLoggedOnAsync(departmentId, date);

			return calls.ToList();
		}

		public async Task<List<CallType>> GetCallTypesForDepartmentAsync(int departmentId)
		{
			var callTypes = await _callTypesRepository.GetAllByDepartmentIdAsync(departmentId);

			return callTypes.ToList();
		}

		public async Task<List<CommandDefinition>> GetCommandDefinitionsForCallTypeAsync(int departmentId, int callTypeId)
		{
			if (_commandDefinitionRepository == null)
				return new List<CommandDefinition>();

			var definitions = await _commandDefinitionRepository.GetAllByDepartmentIdAsync(departmentId);

			return definitions?.Where(x => x.CallTypeId == callTypeId).ToList() ?? new List<CommandDefinition>();
		}

		public async Task<bool> DeleteCallTypeAsync(int callTypeId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var callType = await _callTypesRepository.GetByIdAsync(callTypeId);

			// A command definition keyed to the type holds a no-cascade foreign key to it, so the delete would throw: refuse it
			// instead. The Types page names the definitions; an import rollback leaves the type for manual reconciliation.
			if (callType != null && (await GetCommandDefinitionsForCallTypeAsync(callType.DepartmentId, callType.CallTypeId)).Any())
				return false;

			var deleted = await _callTypesRepository.DeleteAsync(callType, cancellationToken);

			// TypeIcons has no foreign key to the type, so its uploaded icon goes with it once the type is gone.
			if (deleted && callType != null && _typeIconsRepository != null)
				await _typeIconsRepository.DeleteForTypeAsync(callType.DepartmentId, TypeIconKinds.CallType, callType.CallTypeId, null, cancellationToken);

			return deleted;
		}

		public async Task<CallType> GetCallTypeByIdAsync(int callTypeId)
		{
			return await _callTypesRepository.GetByIdAsync(callTypeId);
		}

		public async Task<CallType> SaveCallTypeAsync(CallType callType, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await _callTypesRepository.SaveOrUpdateAsync(callType, cancellationToken);
		}

		public async Task<Call> GenerateCallFromEmail(int type, CallEmail email, string managingUser, List<IdentityUser> users, Department department, List<Call> activeCalls, List<Unit> units, int priority, List<DepartmentCallPriority> activePriorities, List<CallType> callTypes)
		{
			// Labeled Fields reads nothing without the department's labels (intake, Twilio and SignalWire text-to-call come through here).
			if (type == (int)CallEmailTypes.LabeledFields && department != null && _departmentSettings != null)
			{
				var labels = await _departmentSettings.Value.GetEmailLabeledFieldsConfigAsync(department.DepartmentId);
				var parsed = await _callEmailFactory.ParseCallEmailAsync(CallEmailTypes.LabeledFields, email, managingUser, users, department, units, priority,
					activePriorities, callTypes, _geoLocationProvider, labels);
				return parsed?.Call;
			}

			return await _callEmailFactory.GenerateCallFromEmailText((CallEmailTypes)type, email, managingUser, users, department, activeCalls, units, priority, activePriorities, callTypes, _geoLocationProvider);
		}

		public async Task<CallNote> SaveCallNoteAsync(CallNote note, CancellationToken cancellationToken = default(CancellationToken))
		{
			var existingNoteForRestore = await GetStoredNoteForSentinelRestoreAsync(note);

			var saved = await _callNotesRepository.SaveOrUpdateAsync(note, cancellationToken);

			// ADP write safety net — see SaveCallAsync. The department comes through the parent call,
			// so an unresolvable parent means an unknown protection state: fail closed rather than
			// leaving cataloged plaintext at rest while reporting success.
			var call = await GetCallByIdAsync(saved.CallId);
			if (call == null)
			{
				Logging.LogError($"ADP write safety net could not resolve parent call {saved.CallId} for call note {saved.CallNoteId}; blocking the write.");
				throw new InvalidOperationException($"Protected write blocked (parent call {saved.CallId} not found); call note {saved.CallNoteId} has transient plaintext pending re-encryption.");
			}

			var restored = RestoreNoteSentinels(saved, existingNoteForRestore);

			var protectedWrite = await _protectedWriteService.Value.PrepareCallNoteWriteAsync(call.DepartmentId,
				saved, null, null, workloadCaller: true, cancellationToken);
			if (!protectedWrite.Success)
				throw new InvalidOperationException($"Protected write blocked ({protectedWrite.Reason}); call note {saved.CallNoteId} has transient plaintext pending re-encryption.");
			if (protectedWrite.Changed || restored)
				saved = await _callNotesRepository.SaveOrUpdateAsync(saved, cancellationToken);

			// The note text is part of the call's search projection; refresh it so the catch-up sweep re-indexes the call.
			if (_searchProjections != null) await _searchProjections.Value.ProjectCallAsync(call, cancellationToken);

			// A person's note can change what the patient needs, so Enhanced AI re-checks the destination (plan D4). System notes,
			// the advisor's own among them, never do. Queues at most one debounced review; never throws.
			if (_aiDestinationAdvisor != null && saved.Source != (int)CallNoteSources.System && !saved.IsDeleted)
			{
				try { await _aiDestinationAdvisor.Value.RequestReviewAsync(call.DepartmentId, call.CallId, AiDestinationReviewTriggers.NoteAdded, cancellationToken); }
				catch (Exception ex) when (ex is not OperationCanceledException) { Logging.LogException(ex); }
			}
			return saved;
		}

		/// <summary>
		/// A round-tripped REDACTED placeholder on an edit means "unchanged" (the client never saw
		/// the plaintext). The stored row is fetched BEFORE the save so the placeholder can be
		/// replaced with the stored envelope — persisting the literal sentinel would destroy the
		/// value. Returns null when no cataloged field carries the sentinel (the common case).
		/// </summary>
		private async Task<CallNote> GetStoredNoteForSentinelRestoreAsync(CallNote note)
		{
			if (note == null || note.CallNoteId <= 0)
				return null;

			if (!ProtectedReadService.NoteFieldAccessors.Any(a => a.Value.Get(note) == ProtectedDataEnvelope.RedactionValue))
				return null;

			return await _callNotesRepository.GetByIdAsync(note.CallNoteId);
		}

		private static bool RestoreNoteSentinels(CallNote note, CallNote stored)
		{
			if (note == null || stored == null)
				return false;

			var restored = false;
			foreach (var accessor in ProtectedReadService.NoteFieldAccessors)
			{
				if (accessor.Value.Get(note) != ProtectedDataEnvelope.RedactionValue)
					continue;

				accessor.Value.Set(note, accessor.Value.Get(stored));
				restored = true;
			}

			return restored;
		}

		public async Task<List<CallNote>> GetFlaggedCallNotesByDepartmentIdAsync(int departmentId)
		{
			var notes = await _callNotesRepository.GetFlaggedCallNotesByDepartmentIdAsync(departmentId);

			if (notes != null && notes.Any())
				return notes.ToList();

			return new List<CallNote>();
		}

		public async Task<List<CallAttachment>> GetFlaggedCallImagesByDepartmentIdAsync(int departmentId)
		{
			var images = await _callAttachmentRepository.GetFlaggedCallImagesByDepartmentIdAsync(departmentId);

			if (images != null && images.Any())
				return images.ToList();

			return new List<CallAttachment>();
		}

		public async Task<List<CallAttachment>> GetFlaggedCallFilesByDepartmentIdAsync(int departmentId)
		{
			var files = await _callAttachmentRepository.GetFlaggedCallFilesByDepartmentIdAsync(departmentId);

			if (files != null && files.Any())
				return files.ToList();

			return new List<CallAttachment>();
		}

		public async Task<CallAttachment> GetCallAttachmentAsync(int callAttachmentId)
		{
			var attachment = await _callAttachmentRepository.GetByIdAsync(callAttachmentId);

			if (attachment is { IsRestrictedVoiceFile: true })
				return null;

			if (attachment != null && attachment.Call == null)
				attachment.Call = await GetCallByIdAsync(attachment.CallId);

			return attachment;
		}

		public async Task<CallAttachment> SaveCallAttachmentAsync(CallAttachment attachment, CancellationToken cancellationToken = default(CancellationToken))
		{
			var existingAttachmentForRestore = await GetStoredAttachmentForSentinelRestoreAsync(attachment);

			var saved = await _callAttachmentRepository.SaveOrUpdateAsync(attachment, cancellationToken);

			// ADP write safety net — see SaveCallAsync. Fail closed when the parent call (and so the
			// department's protection state) cannot be resolved.
			var call = await GetCallByIdAsync(saved.CallId);
			if (call == null)
			{
				Logging.LogError($"ADP write safety net could not resolve parent call {saved.CallId} for call attachment {saved.CallAttachmentId}; blocking the write.");
				throw new InvalidOperationException($"Protected write blocked (parent call {saved.CallId} not found); call attachment {saved.CallAttachmentId} has transient plaintext pending re-encryption.");
			}

			var restored = RestoreAttachmentSentinels(saved, existingAttachmentForRestore);

			var protectedWrite = await _protectedWriteService.Value.PrepareCallAttachmentWriteAsync(call.DepartmentId,
				saved, null, null, workloadCaller: true, cancellationToken);
			if (!protectedWrite.Success)
				throw new InvalidOperationException($"Protected write blocked ({protectedWrite.Reason}); call attachment {saved.CallAttachmentId} has transient plaintext pending re-encryption.");
			if (protectedWrite.Changed || restored)
				saved = await _callAttachmentRepository.SaveOrUpdateAsync(saved, cancellationToken);

			return saved;
		}

		/// <summary>See <see cref="GetStoredNoteForSentinelRestoreAsync"/> — same contract for attachments.</summary>
		private async Task<CallAttachment> GetStoredAttachmentForSentinelRestoreAsync(CallAttachment attachment)
		{
			if (attachment == null || attachment.CallAttachmentId <= 0)
				return null;

			if (!ProtectedReadService.AttachmentFieldAccessors.Any(a => a.Value.Get(attachment) == ProtectedDataEnvelope.RedactionValue))
				return null;

			return await _callAttachmentRepository.GetByIdAsync(attachment.CallAttachmentId);
		}

		private static bool RestoreAttachmentSentinels(CallAttachment attachment, CallAttachment stored)
		{
			if (attachment == null || stored == null)
				return false;

			var restored = false;
			foreach (var accessor in ProtectedReadService.AttachmentFieldAccessors)
			{
				if (accessor.Value.Get(attachment) != ProtectedDataEnvelope.RedactionValue)
					continue;

				accessor.Value.Set(attachment, accessor.Value.Get(stored));
				restored = true;
			}

			return restored;
		}

		public async Task<bool> MarkCallDispatchesAsSentAsync(int callId, List<Guid> usersToMark)
		{
			return await _callDispatchesRepository.MarkCallDispatchesAsSentByCallIdUsersAsync(callId, usersToMark);
		}

		public async Task<List<DepartmentCallPriority>> GetAllCallPrioritiesAsync()
		{
			var items = await _departmentCallPriorityRepository.GetAllAsync();

			if (items != null && items.Any())
				return items.ToList();

			return new List<DepartmentCallPriority>();
		}

		public async Task<DepartmentCallPriority> GetCallPrioritiesByIdAsync(int departmentId, int priorityId, bool bypassCache = false)
		{
			// The department's own priority first: the oldest departments own priority ids 0 to 3, which are also the
			// built-in priority values, and treating every id up to 3 as built-in made their priorities uneditable.
			var departmentPriority = (await GetCallPrioritiesForDepartmentAsync(departmentId, bypassCache))?
				.FirstOrDefault(x => x.DepartmentId == departmentId && x.DepartmentCallPriorityId == priorityId);

			if (departmentPriority != null)
				return departmentPriority;

			return priorityId <= 3 ? GetDefaultCallPriorities().FirstOrDefault(x => x.DepartmentCallPriorityId == priorityId) : null;
		}

		public async Task<List<DepartmentCallPriority>> GetCallPrioritiesForDepartmentAsync(int departmentId, bool bypassCache = false)
		{
			async Task<List<DepartmentCallPriority>> getCallPriorities()
			{
				var items = await _departmentCallPriorityRepository.GetAllByDepartmentIdAsync(departmentId);

				if (items != null && items.Any())
					return items.ToList();

				return new List<DepartmentCallPriority>();
			}

			if (!bypassCache && Config.SystemBehaviorConfig.CacheEnabled)
			{
				var departmentPriorities = await _cacheProvider.RetrieveAsync(string.Format(CallPrioritiesCacheKey, departmentId), getCallPriorities, Day30CacheLength);

				if (departmentPriorities == null || !departmentPriorities.Any())
					return GetDefaultCallPriorities();

				// Read-only copies without the stored sounds (they are not cached): an edit reads with bypassCache.
				return departmentPriorities;
			}

			var departmentPriorities2 = await getCallPriorities();
			if (departmentPriorities2 == null || !departmentPriorities2.Any())
				return GetDefaultCallPriorities();

			return departmentPriorities2;
		}

		public async Task<List<DepartmentCallPriority>> GetActiveCallPrioritiesForDepartmentAsync(int departmentId, bool bypassCache = false)
		{
			var priorities = await GetCallPrioritiesForDepartmentAsync(departmentId, bypassCache);

			if (priorities == null || !priorities.Any())
				return GetDefaultCallPriorities();

			var activePriorities = priorities.Where(x => x.IsDeleted == false).ToList();

			if (activePriorities == null || !activePriorities.Any())
				return GetDefaultCallPriorities();

			return activePriorities;
		}

		public async Task<Call> PopulateCallData(Call call, bool getDispatches, bool getAttachments, bool getNotes, bool getGroupDispatches, bool getUnitDispatches, bool getRoleDispatches, bool getProtocols, bool getReferences, bool getContacts, bool getVideoFeeds = false)
		{
			if (call == null)
				return null;

			if (getDispatches && call.Dispatches == null)
			{
				var items = await _callDispatchesRepository.GetCallDispatchesByCallIdAsync(call.CallId);

				if (items != null)
					call.Dispatches = items.ToList();
				else
					call.Dispatches = new List<CallDispatch>();
			}

			// Who was released from the call goes with whoever was dispatched to it (directly or through a group or role).
			if ((getDispatches || getGroupDispatches || getRoleDispatches) && call.PersonnelReleases == null && _callPersonnelReleasesRepository != null && call.CallId > 0)
				call.PersonnelReleases = ((await _callPersonnelReleasesRepository.GetByCallIdAsync(call.CallId)) ?? Enumerable.Empty<CallPersonnelRelease>()).ToList();

			if (getAttachments && call.Attachments == null)
			{
				var items = await _callAttachmentRepository.GetCallDispatchesByCallIdAsync(call.CallId);

				if (items != null)
					call.Attachments = items.ToList();
				else
					call.Attachments = new List<CallAttachment>();
			}
			if (call.Attachments?.Any(attachment => attachment.IsRestrictedVoiceFile) == true)
				call.Attachments = call.Attachments.Where(attachment => !attachment.IsRestrictedVoiceFile).ToList();

			if (getNotes && call.CallNotes == null)
			{
				var items = await _callNotesRepository.GetCallNotesByCallIdAsync(call.CallId);

				if (items != null)
					call.CallNotes = items.ToList();
				else
					call.CallNotes = new List<CallNote>();
			}
			if (getGroupDispatches && call.GroupDispatches == null)
			{
				var items = await _callDispatchGroupRepository.GetAllCallDispatchGroupByCallIdAsync(call.CallId);

				if (items != null)
					call.GroupDispatches = items.ToList();
				else
					call.GroupDispatches = new List<CallDispatchGroup>();
			}
			if (getUnitDispatches && call.UnitDispatches == null)
			{
				var items = await _callDispatchUnitRepository.GetCallUnitDispatchesByCallIdAsync(call.CallId);

				if (items != null)
					call.UnitDispatches = items.ToList();
				else
					call.UnitDispatches = new List<CallDispatchUnit>();
			}
			if (getRoleDispatches && call.RoleDispatches == null)
			{
				var items = await _callDispatchRoleRepository.GetCallRoleDispatchesByCallIdAsync(call.CallId);

				if (items != null)
					call.RoleDispatches = items.ToList();
				else
					call.RoleDispatches = new List<CallDispatchRole>();
			}
			if (getProtocols && (call.Protocols == null || !call.Protocols.Any()))
			{
				var items = await _callProtocolsRepository.GetCallProtocolsByCallIdAsync(call.CallId);

				if (items != null)
					call.Protocols = items.ToList();
				else
					call.Protocols = new List<CallProtocol>();
			}
			if (getReferences && call.References == null)
			{
				var items = await _callReferencesRepository.GetCallReferencesBySourceCallIdAsync(call.CallId);

				if (items != null)
					call.References = items.ToList();
				else
					call.References = new List<CallReference>();
			}
			if (getContacts && call.Contacts == null)
			{
				var items = await _callContactsRepository.GetCallContactsByCallIdAsync(call.CallId);

				if (items != null)
					call.Contacts = items.ToList();
				else
					call.Contacts = new List<CallContact>();
			}
			if (getVideoFeeds && call.VideoFeeds == null)
			{
				var items = await _callVideoFeedRepository.GetByCallIdAsync(call.CallId);

				if (items != null)
					call.VideoFeeds = items.OrderBy(f => f.SortOrder).ToList();
				else
					call.VideoFeeds = new List<CallVideoFeed>();
			}

			return call;
		}

		public async Task<List<CallContact>> GetCallContactsByCallIdAsync(int callId)
		{
			var callContacts = await _callContactsRepository.GetCallContactsByCallIdAsync(callId);

			if (callContacts == null)
				return new List<CallContact>();

			return callContacts.ToList();
		}

		public async Task<bool> DeleteCallContactsAsync(int callId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var callContacts = await _callContactsRepository.GetCallContactsByCallIdAsync(callId);

			if (callContacts != null || callContacts.Any())
			{
				foreach (var contact in callContacts)
				{
					await _callContactsRepository.DeleteAsync(contact, cancellationToken);
				}

				return true;
			}

			return false;
		}

		public List<DepartmentCallPriority> GetDefaultCallPriorities()
		{
			var builtIn = _callPriorities;
			if (builtIn == null)
			{
				// Published only once complete: every request shares it, and one that found it half filled missed priorities.
				builtIn = new List<DepartmentCallPriority>();

				builtIn.Add(new DepartmentCallPriority()
				{
					DepartmentCallPriorityId = 0,
					DepartmentId = 0,
					Name = "Low",
					Color = "#028602",
					Sort = 0,
					IsDeleted = false,
					IsDefault = false,
					PushNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "Low_call.wav"),
					IOSPushNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "Low_call.caf"),
					ShortNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "New_Call.wav"),
					DispatchPersonnel = true,
					DispatchUnits = true,
					ForceNotifyAllPersonnel = false,
					IsSystemPriority = true
				});

				builtIn.Add(new DepartmentCallPriority()
				{
					DepartmentCallPriorityId = 1,
					DepartmentId = 0,
					Name = "Medium",
					Color = "#DBDB2E",
					Sort = 1,
					IsDeleted = false,
					IsDefault = false,
					PushNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "Medium_call.wav"),
					IOSPushNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "Medium_call.caf"),
					ShortNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "New_Call.wav"),
					DispatchPersonnel = true,
					DispatchUnits = true,
					ForceNotifyAllPersonnel = false,
					IsSystemPriority = true
				});

				builtIn.Add(new DepartmentCallPriority()
				{
					DepartmentCallPriorityId = 2,
					DepartmentId = 0,
					Name = "High",
					Color = "#F9A203",
					Sort = 1,
					IsDeleted = false,
					IsDefault = false,
					PushNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "High_call.wav"),
					IOSPushNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "High_call.caf"),
					ShortNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "New_Call.wav"),
					DispatchPersonnel = true,
					DispatchUnits = true,
					ForceNotifyAllPersonnel = false,
					IsSystemPriority = true
				});

				builtIn.Add(new DepartmentCallPriority()
				{
					DepartmentCallPriorityId = 3,
					DepartmentId = 0,
					Name = "Emergency",
					Color = "#FD0303",
					Sort = 1,
					IsDeleted = false,
					IsDefault = true,
					PushNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "Emergency_call.wav"),
					IOSPushNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "Emergency_call.caf"),
					ShortNotificationSound = FileHelper.ExtractResource(typeof(DepartmentCallPriority), "New_Call.wav"),
					DispatchPersonnel = true,
					DispatchUnits = true,
					ForceNotifyAllPersonnel = false,
					IsSystemPriority = true
				});

				// A built-in priority is its own base type (DepartmentCallPriority.BaseType).
				foreach (var priority in builtIn)
					priority.BaseType = priority.DepartmentCallPriorityId;

				_callPriorities = builtIn;
			}

			// Copies, because callers change what they get (the settings page clears the sounds).
			return builtIn.Select(x => new DepartmentCallPriority
			{
				DepartmentCallPriorityId = x.DepartmentCallPriorityId,
				DepartmentId = x.DepartmentId,
				Name = x.Name,
				Color = x.Color,
				Sort = x.Sort,
				IsDeleted = x.IsDeleted,
				IsDefault = x.IsDefault,
				PushNotificationSound = x.PushNotificationSound,
				IOSPushNotificationSound = x.IOSPushNotificationSound,
				ShortNotificationSound = x.ShortNotificationSound,
				DispatchPersonnel = x.DispatchPersonnel,
				DispatchUnits = x.DispatchUnits,
				ForceNotifyAllPersonnel = x.ForceNotifyAllPersonnel,
				Tone = x.Tone,
				BaseType = x.BaseType,
				IsSystemPriority = x.IsSystemPriority
			}).ToList();
		}

		public async Task<DepartmentCallPriority> SaveCallPriorityAsync(DepartmentCallPriority callPriority, CancellationToken cancellationToken = default(CancellationToken))
		{
			var saved = await _departmentCallPriorityRepository.SaveOrUpdateAsync(callPriority, cancellationToken);
			InvalidateCallPrioritiesForDepartmentInCache(callPriority.DepartmentId);

			return saved;
		}

		public async Task<List<CallProtocol>> GetCallProtocolsByCallIdAsync(int callId)
		{
			var items = await _callProtocolsRepository.GetCallProtocolsByCallIdAsync(callId);

			if (items != null && items.Any())
				return items.ToList();

			return new List<CallProtocol>();
		}

		public async Task<List<string>> GetCallYearsByDeptartmentAsync(int departmentId)
		{
			var items = await _callsRepository.SelectCallYearsByDeptAsync(departmentId);

			if (items != null && items.Any())
				return items.ToList();

			return new List<string>();
		}

		public void InvalidateCallPrioritiesForDepartmentInCache(int departmentId)
		{
			_cacheProvider.Remove(string.Format(CallPrioritiesCacheKey, departmentId));
		}

		public async Task<string> GetShortenedAudioUrlAsync(int callId, int callAttachmentId)
		{
			try
			{
				if (callAttachmentId > 0)
				{
					var file = await _callAttachmentRepository.GetByIdAsync(callAttachmentId);
					if (file == null || callId > 0 && file.CallId != callId || file.IsRestrictedVoiceFile || file.IsDeleted)
						return string.Empty;
					var encryptedQuery =
						Convert.ToBase64String(Encoding.UTF8.GetBytes(SymmetricEncryption.Encrypt(callAttachmentId.ToString(), Config.SystemBehaviorConfig.ExternalAudioUrlParamPasshprase)));
					string shortenedUrl =
						await _shortenUrlProvider.Shorten(
							$"{Config.SystemBehaviorConfig.ResgridApiBaseUrl}/api/v3/calls/getcallaudio?query={encryptedQuery}");

					if (String.IsNullOrWhiteSpace(shortenedUrl))
						return String.Empty;

					return shortenedUrl;
				}
				else
				{
					var attachment = await
						_callAttachmentRepository.GetCallAttachmentByCallIdAndTypeAsync(callId, CallAttachmentTypes.DispatchAudio);

					if (attachment == null)
						return String.Empty;

					var encryptedQuery =
						Convert.ToBase64String(Encoding.UTF8.GetBytes(SymmetricEncryption.Encrypt(attachment.CallAttachmentId.ToString(), Config.SystemBehaviorConfig.ExternalAudioUrlParamPasshprase)));
					string shortenedUrl =
						await _shortenUrlProvider.Shorten(
							$"{Config.SystemBehaviorConfig.ResgridApiBaseUrl}/api/v3/calls/getcallaudio?query={encryptedQuery}");

					if (String.IsNullOrWhiteSpace(shortenedUrl))
						return String.Empty;

					return shortenedUrl;
				}
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return String.Empty;
			}
		}

		public async Task<string> GetShortenedCallLinkUrl(int callId, bool pdf = false, int? stationId = null)
		{
			try
			{
				string encryptedQuery = "";

				if (!stationId.HasValue && !pdf)
				{
					encryptedQuery = Convert.ToBase64String(Encoding.UTF8.GetBytes(SymmetricEncryption.Encrypt(callId.ToString(), Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase)));
				}
				else
				{
					string type = pdf ? "pdf" : "web";
					string station = stationId.HasValue ? stationId.Value.ToString() : "0";

					encryptedQuery = Convert.ToBase64String(Encoding.UTF8.GetBytes(SymmetricEncryption.Encrypt($"{callId.ToString()}|{type}|{station}", Config.SystemBehaviorConfig.ExternalLinkUrlParamPassphrase)));
				}


				string shortenedUrl =
					await _shortenUrlProvider.Shorten(
						$"{Config.SystemBehaviorConfig.ResgridBaseUrl}/User/Dispatch/CallExportEx?query={encryptedQuery}");

				if (String.IsNullOrWhiteSpace(shortenedUrl))
					return String.Empty;

				return shortenedUrl;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return String.Empty;
			}
		}

		public async Task<string> GetShortenedCallPdfUrl(int callId, bool pdf = false, int? stationId = null)
		{
			try
			{
				var url = GetCallPdfUrl(callId, pdf, stationId);
				if (String.IsNullOrWhiteSpace(url))
					return String.Empty;

				string shortenedUrl = await _shortenUrlProvider.Shorten(url);

				if (String.IsNullOrWhiteSpace(shortenedUrl))
					return String.Empty;

				return shortenedUrl;
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return String.Empty;
			}
		}

		public string GetCallPdfUrl(int callId, bool pdf = false, int? stationId = null)
		{
			try
			{
				// A signed, expiring link: the print service downloads it without signing in, so it must name exactly one call's
				// printout and stop working once the printout is stale.
				var token = CallPrintLinks.CreateToken(callId, Math.Max(0, stationId ?? 0));
				if (token == null)
				{
					Logging.LogError($"No print link for call {callId}: ExternalLinkUrlParamPassphrase is not set to a private value, so links cannot be signed.");
					return String.Empty;
				}

				return CallPrintLinks.BuildUrl(token);
			}
			catch (Exception ex)
			{
				Logging.LogException(ex);
				return String.Empty;
			}
		}

		public async Task<bool> ClearGroupForDispatchesAsync(int departmentGroupId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var groupDispatches = await _callDispatchGroupRepository.GetAllCallDispatchGroupByGroupIdAsync(departmentGroupId);

			foreach (var groupDispatch in groupDispatches)
			{
				await _callDispatchGroupRepository.DeleteAsync(groupDispatch, cancellationToken);
			}

			return true;
		}

		public async Task<List<Call>> GetAllNonDispatchedScheduledCallsWithinDateRange(DateTime startDate, DateTime endDate)
		{
			var calls = await _callsRepository.GetAllNonDispatchedScheduledCallsWithinDateRange(startDate, endDate);

			if (calls != null && calls.Any())
				return calls.ToList();

			return new List<Call>();
		}

		public async Task<List<Call>> GetAllNonDispatchedScheduledCallsByDepartmentIdAsync(int departmentId)
		{
			var calls = await _callsRepository.GetAllNonDispatchedScheduledCallsByDepartmentIdAsync(departmentId);

			if (calls != null && calls.Any())
				return calls.ToList();

			return new List<Call>();
		}

		public async Task<List<Call>> GetPendingCallsByDepartmentIdAsync(int departmentId)
		{
			var calls = await _callsRepository.GetPendingCallsByDepartmentIdAsync(departmentId);

			if (calls != null && calls.Any())
				return calls.OrderBy(x => x.LoggedOn).ToList();

			return new List<Call>();
		}

		public async Task<DateTime?> TryClaimCallForDispatchAsync(int callId, int departmentId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var claimedOn = DateTime.UtcNow;

			return await _callsRepository.TryClaimCallForDispatchAsync(callId, departmentId, claimedOn, claimedOn - CallDispatchClaims.Lease, cancellationToken)
				? claimedOn
				: (DateTime?)null;
		}

		public Task<bool> ReleaseCallDispatchClaimAsync(int callId, int departmentId, DateTime claimedOn, int state, DateTime? dispatchOn, bool? hasBeenDispatched,
			CancellationToken cancellationToken = default(CancellationToken))
		{
			return _callsRepository.ReleaseCallDispatchClaimAsync(callId, departmentId, claimedOn, state, dispatchOn, hasBeenDispatched, cancellationToken);
		}

		public Task<bool> CompleteCallDispatchClaimAsync(int callId, int departmentId, DateTime claimedOn, CancellationToken cancellationToken = default(CancellationToken))
		{
			return _callsRepository.CompleteCallDispatchClaimAsync(callId, departmentId, claimedOn, cancellationToken);
		}

		public async Task<List<CallReference>> GetChildCallsForCallAsync(int callId)
		{
			var calls = await _callReferencesRepository.GetCallReferencesByTargetCallIdAsync(callId);

			if (calls != null && calls.Any())
				return calls.ToList();

			return new List<CallReference>();
		}

		public async Task<bool> DeleteCallReferenceAsync(CallReference callReference, CancellationToken cancellationToken = default(CancellationToken))
		{
			return await _callReferencesRepository.DeleteAsync(callReference, cancellationToken);
		}

		public string CallStateToString(CallStates state)
		{
			switch (state)
			{
				case CallStates.Active:
					return "Active";
				case CallStates.Closed:
					return "Closed";
				case CallStates.Cancelled:
					return "Cancelled";
				case CallStates.Unfounded:
					return "Unfounded";
				case CallStates.Founded:
					return "Founded";
				case CallStates.Minor:
					return "Minor";
				case CallStates.Transferred:
					return "Transferred";
				case CallStates.FalseAlarm:
					return "False Alarm";
				case CallStates.Pending:
					return "Pending";
				default:
					return "Unknown";
			}
		}

		public string CallStateToColor(CallStates state)
		{
			switch (state)
			{
				case CallStates.Active:
					return "#008000";
				case CallStates.Closed:
					return "#808080";
				case CallStates.Cancelled:
					return "#000000";
				case CallStates.Unfounded:
					return "#000000";
				case CallStates.Pending:
					return "#f8ac59";
				default:
					return "#000000";
			}
		}

		public async Task<string> CallPriorityToStringAsync(int priority, int departmentId)
		{
			var departmentPriority = await GetDepartmentOwnPriorityAsync(priority, departmentId);
			if (departmentPriority != null)
				return departmentPriority.Name;

			switch (priority)
			{
				case (int)CallPriority.Medium:
					return "Medium";
				case (int)CallPriority.High:
					return "High";
				case (int)CallPriority.Emergency:
					return "Emergency";
				default:
					return "Low";
			}
		}

		public async Task<string> CallPriorityToColorAsync(int priority, int departmentId)
		{
			var departmentPriority = await GetDepartmentOwnPriorityAsync(priority, departmentId);
			if (departmentPriority != null)
				return departmentPriority.Color;

			switch (priority)
			{
				case (int)CallPriority.Medium:
					return "#DBDB2E";
				case (int)CallPriority.High:
					return "#FFA500";
				case (int)CallPriority.Emergency:
					return "#FF0000";
				default:
					return "#008000";
			}
		}

		// The oldest departments own priority ids 0 to 3, which are also the built-in priority values (see GetCallPrioritiesByIdAsync).
		private async Task<DepartmentCallPriority> GetDepartmentOwnPriorityAsync(int priority, int departmentId)
			=> (await GetCallPrioritiesForDepartmentAsync(departmentId))?
				.FirstOrDefault(x => x.DepartmentId == departmentId && x.DepartmentCallPriorityId == priority);

		public async Task<List<Call>> GetCallsByContactIdAsync(string contactId, int departmentId)
		{
			var calls = await _callsRepository.GetAllCallsByContactIdAsync(contactId, departmentId);

			if (calls != null && calls.Any())
				return calls.ToList();

			return new List<Call>();
		}

		public async Task<CallVideoFeed> SaveCallVideoFeedAsync(CallVideoFeed feed, CancellationToken cancellationToken = default(CancellationToken))
		{
			var saved = await _callVideoFeedRepository.SaveOrUpdateAsync(feed, cancellationToken);
			return saved;
		}

		public async Task<CallVideoFeed> GetCallVideoFeedByIdAsync(string callVideoFeedId)
		{
			var feed = await _callVideoFeedRepository.GetByIdAsync(callVideoFeedId);
			return feed;
		}

		public async Task<List<CallVideoFeed>> GetCallVideoFeedsByCallIdAsync(int callId)
		{
			var feeds = await _callVideoFeedRepository.GetByCallIdAsync(callId);

			if (feeds != null && feeds.Any())
				return feeds.OrderBy(f => f.SortOrder).ToList();

			return new List<CallVideoFeed>();
		}

		public async Task<bool> DeleteCallVideoFeedAsync(CallVideoFeed feed, string deletedByUserId, CancellationToken cancellationToken = default(CancellationToken))
		{
			feed.IsDeleted = true;
			feed.DeletedByUserId = deletedByUserId;
			feed.DeletedOn = DateTime.UtcNow;

			await _callVideoFeedRepository.SaveOrUpdateAsync(feed, cancellationToken);

			return true;
		}

		public async Task<List<(int DepartmentId, int CallId)>> GetOpenCallIdsWithCheckInTimersAsync(CancellationToken cancellationToken = default(CancellationToken)) =>
			(await _callsRepository.GetOpenCallIdsWithCheckInTimersAsync(cancellationToken)).ToList();

		public async Task<List<Call>> GetActiveCallsWithCheckInTimersForUserAsync(string userId, int departmentId)
		{
			var calls = await _callsRepository.GetActiveCallsWithCheckInTimersForUserAsync(userId, departmentId);
			return calls?.ToList() ?? new List<Call>();
		}

		public async Task<Dictionary<int, CallDispatchCounts>> GetActiveCallDispatchCountsAsync(int departmentId, CancellationToken cancellationToken = default(CancellationToken))
		{
			var counts = await _callsRepository.GetActiveCallDispatchCountsAsync(departmentId, DateTime.UtcNow, cancellationToken);

			var result = new Dictionary<int, CallDispatchCounts>();
			foreach (var count in counts ?? Enumerable.Empty<CallDispatchCounts>())
			{
				if (count != null)
					result[count.CallId] = count;
			}

			return result;
		}

		public async Task<Dictionary<int, CallContentCounts>> GetCallContentCountsAsync(int departmentId, IEnumerable<int> callIds, CancellationToken cancellationToken = default(CancellationToken))
		{
			var result = new Dictionary<int, CallContentCounts>();
			var ids = (callIds ?? Enumerable.Empty<int>()).Distinct().ToList();
			if (ids.Count == 0)
				return result;

			// In parts: SQL Server takes at most 2100 parameters, and a long date range can hold more calls than that.
			foreach (var part in ids.Chunk(1000))
			{
				foreach (var count in await _callsRepository.GetCallContentCountsAsync(departmentId, part, cancellationToken) ?? Enumerable.Empty<CallContentCounts>())
				{
					if (count != null)
						result[count.CallId] = count;
				}
			}

			return result;
		}
	}
}
