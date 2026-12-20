using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Newtonsoft.Json;
using Resgrid.Config;
using Resgrid.Model;
using Resgrid.Model.Checklists;
using Resgrid.Model.Events;
using Resgrid.Model.Providers;
using Resgrid.Model.Queue;
using Resgrid.Model.Repositories;
using Resgrid.Model.Services;

namespace Resgrid.Providers.Bus
{
	/// <summary>
	/// Subscribes to all domain events and, for each active workflow whose trigger matches,
	/// creates a WorkflowRun (Pending) and enqueues a WorkflowQueueItem to RabbitMQ.
	/// Free-plan departments are subject to an aggressive, non-bypassable rate limit.
	///
	/// The scoped repositories and services are NOT constructor-injected: this is a singleton, and capturing
	/// InstancePerLifetimeScope dependencies in it would pin them to the root scope — one shared unit of work,
	/// and one shared DB connection, for every event the process ever handles. Events arrive concurrently
	/// (async listeners, and several worker jobs dispatching at once), and a Records run insert opens a
	/// transaction on that unit of work, so the other handlers' queries landed on the same connection
	/// ("The connection does not support MultipleActiveResultSets") and inside another event's transaction.
	/// Each event instead runs in its own child scope, as <c>ChatProvisioningEventService</c> does.
	/// </summary>
	public class WorkflowEventProvider : IWorkflowEventProvider
	{
		private readonly IEventAggregator _eventAggregator;
		private static IOutboundQueueProvider _outboundQueueProvider;
		private static ILifetimeScope _lifetimeScope;
		private static Task ProtectChecklistRunAsync(ILifetimeScope scope, WorkflowRun run) => scope.Resolve<IReadinessHistoryProtectionService>()
			.ProtectAsync(run.DepartmentId, run.WorkflowRunId, run, ReadinessHistoryFields.Runs);

		// Per-minute rate limit tracker: departmentId → (window start, count)
		private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (DateTime Window, int Count)> _rateLimitTracker
			= new System.Collections.Concurrent.ConcurrentDictionary<int, (DateTime, int)>();

		// Daily run tracker for free-plan departments: departmentId → (UTC date, count)
		private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (DateTime Date, int Count)> _dailyRunTracker
			= new System.Collections.Concurrent.ConcurrentDictionary<int, (DateTime, int)>();

		/// <summary>
		/// Event types exempt from the standard per-minute rate limit for PAID plans only.
		/// Free-plan departments are NEVER exempt — all event types count against their limit.
		/// </summary>
		private static readonly System.Collections.Generic.HashSet<WorkflowTriggerEventType> _rateLimitExemptEventTypes
			= new System.Collections.Generic.HashSet<WorkflowTriggerEventType>
			{
				WorkflowTriggerEventType.CallAdded,
				WorkflowTriggerEventType.CallUpdated,
				WorkflowTriggerEventType.CallClosed
			};

		public WorkflowEventProvider(
			IEventAggregator eventAggregator,
			IOutboundQueueProvider outboundQueueProvider,
			ILifetimeScope lifetimeScope)
		{
			_eventAggregator        = eventAggregator;
			_outboundQueueProvider  = outboundQueueProvider;
			_lifetimeScope          = lifetimeScope;

			RegisterListeners();
		}

		private void RegisterListeners()
		{
			_eventAggregator.AddListener<CallAddedEvent>(e =>
			{
				if (IsLiveCallAdded(e))
					HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CallAdded, e);
			});
			_eventAggregator.AddListener<CallUpdatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CallUpdated, e));
			_eventAggregator.AddListener<CallClosedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CallClosed, e));
			_eventAggregator.AddListener<UnitStatusEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UnitStatusChanged, e));
			_eventAggregator.AddListener<UserStaffingEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.PersonnelStaffingChanged, e));
			_eventAggregator.AddListener<UserStatusEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.PersonnelStatusChanged, e));
			_eventAggregator.AddListener<UserCreatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UserCreated, e));
			_eventAggregator.AddListener<UserAssignedToGroupEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UserAssignedToGroup, e));
			_eventAggregator.AddListener<DocumentAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.DocumentAdded, e));
			_eventAggregator.AddListener<NoteAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.NoteAdded, e));
			_eventAggregator.AddListener<UnitAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UnitAdded, e));
			_eventAggregator.AddListener<LogAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.LogAdded, e));
			_eventAggregator.AddListener<CalendarEventAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CalendarEventAdded, e));
			_eventAggregator.AddListener<CalendarEventUpdatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CalendarEventUpdated, e));
			_eventAggregator.AddListener<ShiftCreatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.ShiftCreated, e));
			_eventAggregator.AddListener<ShiftUpdatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.ShiftUpdated, e));
			_eventAggregator.AddListener<ResourceOrderAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.ResourceOrderAdded, e));
			_eventAggregator.AddListener<ShiftTradeRequestedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.ShiftTradeRequested, e));
			_eventAggregator.AddListener<ShiftTradeFilledEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.ShiftTradeFilled, e));
			_eventAggregator.AddListener<MessageSentEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.MessageSent, e));
			_eventAggregator.AddListener<TrainingAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.TrainingAdded, e));
			_eventAggregator.AddListener<TrainingUpdatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.TrainingUpdated, e));
			_eventAggregator.AddListener<InventoryAdjustedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.InventoryAdjusted, e));
			_eventAggregator.AddListener<CertificationExpiringEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CertificationExpiring, e));
			// Workforce & Business Operations plan Phase D (triggers 87-93).
			_eventAggregator.AddListener<CertificationAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CertificationAdded, e));
			_eventAggregator.AddListener<CertificationRenewedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CertificationRenewed, e));
			_eventAggregator.AddListener<CertificationExpiredEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CertificationExpired, e));
			_eventAggregator.AddListener<CertificationRoleRemovedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CertificationRoleRemoved, e));
			_eventAggregator.AddListener<CertificationStatusChangedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CertificationStatusChanged, e));
			_eventAggregator.AddListener<UnitCertificationExpiringEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UnitCertificationExpiring, e));
			_eventAggregator.AddListener<UnitCertificationExpiredEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UnitCertificationExpired, e));
			// Lifecycle completion (registry 180-184).
			_eventAggregator.AddListener<UnitCertificationAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UnitCertificationAdded, e));
			_eventAggregator.AddListener<UnitCertificationStatusChangedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UnitCertificationStatusChanged, e));
			_eventAggregator.AddListener<UnitCertificationRemovedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.UnitCertificationRemoved, e));
			_eventAggregator.AddListener<CertificationRemovedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CertificationRemoved, e));
			_eventAggregator.AddListener<CertificationCreditAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CertificationCreditAdded, e));
			_eventAggregator.AddListener<FormSubmittedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.FormSubmitted, e));
			_eventAggregator.AddListener<PersonnelRoleChangedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.PersonnelRoleChanged, e));
			_eventAggregator.AddListener<GroupAddedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.GroupAdded, e));
			_eventAggregator.AddListener<GroupUpdatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.GroupUpdated, e));

			// Incident Command (§3.12)
			_eventAggregator.AddListener<CommandEstablishedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CommandEstablished, e));
			_eventAggregator.AddListener<CommandTransferredEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CommandTransferred, e));
			_eventAggregator.AddListener<IncidentObjectiveCompletedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.ObjectiveCompleted, e));
			_eventAggregator.AddListener<IncidentClosedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.IncidentClosed, e));
			_eventAggregator.AddListener<IncidentResourceAssignedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.ResourceAssigned, e));
			_eventAggregator.AddListener<IncidentResourceReleasedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.ResourceReleased, e));
			_eventAggregator.AddListener<IncidentRoleAssignedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.IncidentRoleAssigned, e));
			_eventAggregator.AddListener<AdHocResourceCreatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.AdHocResourceCreated, e));
			_eventAggregator.AddListener<IncidentChannelOpenedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.IncidentChannelOpened, e));
			_eventAggregator.AddListener<CriticalParDetectedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CriticalParDetected, e));
			_eventAggregator.AddListener<IncidentNoteAddedEvent>(e => HandleEvent(e.DepartmentId,
				e.Visibility == (int)IncidentContentVisibility.Public ? WorkflowTriggerEventType.PublicIncidentNoteAdded : WorkflowTriggerEventType.InternalIncidentNoteAdded, e));
			_eventAggregator.AddListener<IncidentAttachmentAddedEvent>(e => HandleEvent(e.DepartmentId,
				e.Visibility == (int)IncidentContentVisibility.Public ? WorkflowTriggerEventType.PublicIncidentDocumentAdded : WorkflowTriggerEventType.InternalIncidentDocumentAdded, e));
			_eventAggregator.AddListener<IncidentNoteRemovedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.IncidentNoteRemoved, e));
			_eventAggregator.AddListener<IncidentAttachmentRemovedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.IncidentDocumentRemoved, e));
			_eventAggregator.AddListener<IncidentActionPlanUpdatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.IncidentActionPlanUpdated, e));
			_eventAggregator.AddListener<IncidentCommandPostUpdatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.IncidentCommandPostUpdated, e));
			_eventAggregator.AddListener<IncidentPublicSharingChangedEvent>(e => HandleEvent(e.DepartmentId,
				e.Enabled ? WorkflowTriggerEventType.IncidentPublicSharingEnabled : WorkflowTriggerEventType.IncidentPublicSharingDisabled, e));

			// Run card dispatch system
			_eventAggregator.AddListener<RunCardActivatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.RunCardActivated, e));
			_eventAggregator.AddListener<CallAlarmEscalatedEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.CallAlarmEscalated, e));
			_eventAggregator.AddListener<DispatchShortfallEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.DispatchShortfallDetected, e));
			_eventAggregator.AddListener<StationCoverageGapEvent>(e => HandleEvent(e.DepartmentId, WorkflowTriggerEventType.StationCoverageGapDetected, e));

			// Recurring calls (208-217): one event class per family, the trigger chosen by what happened.
			_eventAggregator.AddListener<RecurringCallScheduleEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<RecurringCallOccurrenceEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<RecurringCallAlertEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));

			// e-Signature S2 (220-223): requested, completed, declined, expired. The payload carries no signer contact details.
			_eventAggregator.AddListener<SignatureRequestEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));

			// Training T3 (224-229): LMS assigned, completed, failed, overdue, at risk and enforced. No contact data in the payload.
			_eventAggregator.AddListener<TrainingWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));

			// e-Signature S4 (236-239): approval requested, granted, rejected and escalated. No contact data in the payload.
			_eventAggregator.AddListener<ApprovalWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));

			// Protocols, Training/LMS, signing and knowledge (round 7C: 218-219, 230-235, 248-269). Producers use SendMessage, so these
			// are on the synchronous rail. No contact, protected, wellness or answer-key data in any of the payloads.
			_eventAggregator.AddListener<ProtocolWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<ProtocolAcknowledgmentWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<DispatchCaseWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<ExchangeListingWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<KnowledgeGapWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<DocumentSealingWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<CourseWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<SkillWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<RequirementEnforcementWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<TrainingRequestWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<TrainingAdminWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<SignatureStepWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Round 9A (275-278): certifications issued, renewed, taken back by a void, and requirements due. No contact data in the payload.
			_eventAggregator.AddListener<CertificationTrainingWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Round 7B (240-247): class sessions scheduled, cancelled, signed off and waitlist promotions; completions recorded by an instructor;
			// external learners registered, enrolled and completed. No contact data in the payloads.
			_eventAggregator.AddListener<TrainingClassWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<TrainingCompletionRecordedEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<ExternalLearnerWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Round 9B (280-285): training hours submissions received, approved, denied, sent back or resubmitted, and recorded completions
			// voided. Produced with SendMessage; ids, titles, hours and states only.
			_eventAggregator.AddListener<TrainingSubmissionWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<TrainingCompletionVoidedWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Round 10 A3 (286-295): protocol and course sets over Department Links, LMS sponsorship and mutual-aid countersignature. Produced with
			// SendMessage; ids, names of sets, items and departments, labels and states only.
			_eventAggregator.AddListener<ContentSetWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<LmsSponsorshipWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<MutualAidCountersignWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<RecordDeploymentPartnerWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Workforce Pro (shifts plan §12.2): F12 task_event (307-311) and F15 workforce_pro_admin (312-315). Produced with SendMessage
			// after the change is stored; ids, category names, states, dates and counts only (never task text).
			_eventAggregator.AddListener<DepartmentTaskWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<WorkforceProAdminWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// SM11 F13 checklist_review (316-320), same rules.
			_eventAggregator.AddListener<ChecklistReviewWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// SM12 F14 shift_log_event (321-323), same rules.
			_eventAggregator.AddListener<ShiftLogWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// People Counts capacity crossings (324-326). Produced with SendMessage after the count is stored; area/station ids, names and counts.
			_eventAggregator.AddListener<PeopleCountWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Shifts SM4 time off (327-329): ids, instants, states and counts only.
			_eventAggregator.AddListener<TimeOffWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Workforce Pro SM7 time and pay F10 timecard_event (330-336): ids, states, dates, hours and counts; never notes, rates or amounts.
			_eventAggregator.AddListener<TimecardWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Shifts SM4 trade ledger F7 trade_ledger_event (337): ids, hours and dates; never the trade note.
			_eventAggregator.AddListener<ShiftTradeLedgerWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Shifts SM3 rotations rotation_event (338-339): ids, the crew label, counts and dates only.
			_eventAggregator.AddListener<RotationWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<ShiftCoverageWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<AvailabilityWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<LaborRuleWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			_eventAggregator.AddListener<VacancyWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Shifts SM0/SM1 F1 shift_event (351-356): ids, names, counts, kinds and instants; never a trade note or reason.
			_eventAggregator.AddListener<ShiftWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Workforce Pro SM8 bids F11 bid_event (358-361): ids, kinds, reason codes, counts and instants; never a name or a note. Raised only while
			// the add-on is licensed.
			_eventAggregator.AddListener<ShiftBidWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));
			// Workforce Pro SM6 F9 callback_event (362-364): ids, list version and ordering, counts and instants; never a reason or hours.
			_eventAggregator.AddListener<CallbackWorkflowEvent>(e => HandleEvent(e.DepartmentId, e.Trigger, e));

			// Records (RMS) lifecycle triggers 100-107 arrive through the DomainEventOutbox dispatcher (post-commit in
			// the producing process, or worker command 40's sweep), never straight from the Records transaction
			// (plan section 5.6). The legacy LogAdded compatibility projection rides the same road with
			// TriggerEventType = LogAdded and a LogAddedEvent-shaped payload, so existing LogAdded workflows keep
			// their exact log.* contract without a legacy Logs row ever being written.
			_eventAggregator.AddAsyncListener<DomainEventDispatchedEvent>(HandleDomainEventAsync);
		}

		private static async Task HandleDomainEventAsync(DomainEventDispatchedEvent dispatched)
		{
			if (dispatched == null || !dispatched.TriggerEventType.HasValue ||
				!Enum.IsDefined(typeof(WorkflowTriggerEventType), dispatched.TriggerEventType.Value))
				return;

			// Replays (activation, legacy indexing, operator re-drives) must never flood workflows.
			if (dispatched.IsReplay && !ChecklistWorkflowPayload.IsReadinessProducer(dispatched.ProducerSubsystem))
				return;

			var trigger = (WorkflowTriggerEventType)dispatched.TriggerEventType.Value;
			var evt = RecordsWorkflowEvent.From(dispatched);

			if (trigger == WorkflowTriggerEventType.LogAdded)
			{
				LogAddedEvent compatibility;
				try
				{
					compatibility = evt.Payload?.ToObject<LogAddedEvent>();
				}
				catch (Exception ex)
				{
					Framework.Logging.LogException(ex, $"LogAdded compatibility payload for event {dispatched.EventId} could not be read.");
					return;
				}

				if (compatibility?.Log == null)
					return;

				compatibility.DepartmentId = dispatched.DepartmentId;
				await HandleEventAsync(dispatched.DepartmentId, trigger, compatibility, dispatched);
				return;
			}

			await HandleEventAsync(dispatched.DepartmentId, trigger, evt, dispatched);
		}

		/// <summary>
		/// Creates one Pending run per matching workflow and enqueues it. For Records events (an envelope is
		/// present) the plan section 5.6 contract applies on top: the run carries the event envelope, one initial
		/// run exists per (WorkflowId, EventId), and a rate- or daily-limited event is persisted as a Skipped run
		/// with its reason rather than dropped. Legacy in-process events keep today's behaviour.
		/// </summary>
		/// <summary>
		/// Whether a Call Added event is for a live call. An archived call (Add Archived Call on the web, v4 SaveArchivedCall) is
		/// saved already closed (states 1-7) and still raises CallAddedEvent for the realtime and search consumers, but a Call Added
		/// workflow means "a new call came in": its emails, texts and webhooks must not go out for a call entered after the fact
		/// (owner decision 2026-12-06, PR #598). The v4 endpoint also marks its event <see cref="CallAddedEvent.IsArchived"/>, which holds
		/// even when a retry finishes a call that was reopened in between.
		/// </summary>
		public static bool IsLiveCallAdded(CallAddedEvent e) =>
			e?.IsArchived != true && (e?.Call == null || e.Call.State < (int)CallStates.Closed || e.Call.State > (int)CallStates.FalseAlarm);

		private static async void HandleEvent(int departmentId, WorkflowTriggerEventType eventType, object eventObj, DomainEventDispatchedEvent envelope = null)
		{
			await HandleEventAsync(departmentId, eventType, eventObj, envelope);
		}

		private static async Task HandleEventAsync(int departmentId, WorkflowTriggerEventType eventType, object eventObj, DomainEventDispatchedEvent envelope = null)
		{
			try
			{
				// Own scope per event: fresh repositories and services with their own unit of work (see the class summary).
				using var scope = _lifetimeScope.BeginLifetimeScope();
				var workflowRepository = scope.Resolve<IWorkflowRepository>();
				var runRepository = scope.Resolve<IWorkflowRunRepository>();

				// Workflows before the plan: most departments have none for most event types, and the plan read below
				// is a Billing API round trip, so an event nothing listens to must stop here without one. Records skip
				// rows need the list too, so for those events it is the list the limits record against.
				var workflows = (await workflowRepository.GetAllActiveByDepartmentAndEventTypeAsync(departmentId, (int)eventType))?.ToList();
				if (workflows == null || workflows.Count == 0)
					return;

				string payloadJson = null;

				if (envelope != null)
				{
					var protectedProjectionService = scope.Resolve<IProtectedProjectionService>();
					payloadJson = ChecklistWorkflowPayload.IsReadinessProducer(envelope.ProducerSubsystem)
						? await ChecklistWorkflowPayload.ProjectAsync(departmentId, eventObj, protectedProjectionService, wrapped: true)
						: await protectedProjectionService.BuildSafeWorkflowPayloadAsync(departmentId, eventObj);
					if (ChecklistWorkflowPayload.IsReadinessProducer(envelope.ProducerSubsystem))
					{
						// Retry a run whose database insert succeeded but whose queue send did not.
						// Its stable run ID is claimed atomically by the worker before executing actions.
						var existingRuns = (await runRepository.GetByWorkflowsAndEventAsync(departmentId, workflows.Select(w => w.WorkflowId).ToArray(), envelope.EventId))
							.GroupBy(r => r.WorkflowId).ToDictionary(g => g.Key, g => g.OrderBy(r => r.StartedOn).First());
						foreach (var workflow in workflows.ToList())
						{
							if (!existingRuns.TryGetValue(workflow.WorkflowId, out var existing)) continue;
							if (existing.DepartmentId != departmentId) throw new InvalidOperationException("Workflow event tenant mismatch.");
							if (existing.Status == (int)WorkflowRunStatus.Pending) await RequeueChecklistRunAsync(existing, payloadJson);
							workflows.Remove(workflow);
						}
						if (workflows.Count == 0) return;
					}
				}

				// ── Plan-aware rate limiting ─────────────────────────────────────────
				var plan     = await scope.Resolve<ISubscriptionsService>().GetCurrentPlanForDepartmentAsync(departmentId);
				var isFreePlan = plan?.IsFree ?? false;

				if (isFreePlan)
				{
					// Free plan: aggressive per-minute limit with NO event-type exemptions
					if (!IsWithinRateLimit(departmentId, WorkflowConfig.FreePlanRateLimitPerDepartmentPerMinute))
					{
						await RecordSkippedAsync(scope, workflows, departmentId, eventType, envelope, payloadJson, WorkflowRunSkipReasons.RateLimit);
						return;
					}

					// Free plan: daily run cap
					if (!IsWithinDailyLimit(departmentId, WorkflowConfig.FreePlanDailyRunLimit))
					{
						await RecordSkippedAsync(scope, workflows, departmentId, eventType, envelope, payloadJson, WorkflowRunSkipReasons.DailyLimit);
						return;
					}

					// The counters above are this process's own (they reset on restart and each web, API and worker process keeps
					// its own); the shared cache holds the same caps across every process. A cache outage lets the runs through.
					// The skip reason names the cap that refused, as the per-process checks above do.
					var sharedCap = await scope.Resolve<IDepartmentAbuseLimiter>().AcquireFreePlanWorkflowRunsAsync(departmentId, workflows.Count);
					if (sharedCap != FreePlanWorkflowCapResult.Allowed)
					{
						await RecordSkippedAsync(scope, workflows, departmentId, eventType, envelope, payloadJson,
							sharedCap == FreePlanWorkflowCapResult.PerMinuteCap ? WorkflowRunSkipReasons.RateLimit : WorkflowRunSkipReasons.DailyLimit);
						return;
					}
				}
				else
				{
					// Paid plan: standard limit; call/update/close events are exempt
					if (!_rateLimitExemptEventTypes.Contains(eventType) &&
					    !IsWithinRateLimit(departmentId, WorkflowConfig.RateLimitPerDepartmentPerMinute))
					{
						await RecordSkippedAsync(scope, workflows, departmentId, eventType, envelope, payloadJson, WorkflowRunSkipReasons.RateLimit);
						return;
					}
				}
				// ── End rate limiting ────────────────────────────────────────────────

				// ADP safe projection (plan section 8): for protected departments the payload is
				// redacted HERE, before it reaches WorkflowRun.InputPayload, the queue, retries,
				// dead letters, history, or designer previews.
				if (payloadJson == null)
					payloadJson = await scope.Resolve<IProtectedProjectionService>().BuildSafeWorkflowPayloadAsync(departmentId, eventObj);
				var department  = await scope.Resolve<IDepartmentsService>().GetDepartmentByIdAsync(departmentId);
				var deptCode    = department?.Code ?? string.Empty;

				foreach (var workflow in workflows)
				{
					if (!ChecklistWorkflowPayload.IsReadinessProducer(envelope?.ProducerSubsystem) && await IsDuplicateAsync(runRepository, workflow.WorkflowId, envelope)) continue;

					var run = WorkflowRunEnvelope.Apply(new WorkflowRun
					{
						WorkflowRunId    = Guid.NewGuid().ToString(),
						WorkflowId       = workflow.WorkflowId,
						DepartmentId     = departmentId,
						Status           = (int)WorkflowRunStatus.Pending,
						TriggerEventType = (int)eventType,
						InputPayload     = payloadJson,
						StartedOn        = DateTime.UtcNow,
						QueuedOn         = DateTime.UtcNow,
						AttemptNumber    = 1
					}, envelope);

					try
					{
						if (ChecklistWorkflowPayload.IsReadinessProducer(envelope?.ProducerSubsystem)) await ProtectChecklistRunAsync(scope, run);
						run = await runRepository.InsertAsync(run, CancellationToken.None);
					}
					catch (Exception ex) when (envelope != null && WorkflowRunEnvelope.IsDuplicateKeyViolation(ex))
					{
						if (ChecklistWorkflowPayload.IsReadinessProducer(envelope.ProducerSubsystem))
						{
							var existing = await runRepository.GetByWorkflowAndEventAsync(workflow.WorkflowId, envelope.EventId);
							if (existing == null || existing.DepartmentId != departmentId) throw;
							if (existing.Status == (int)WorkflowRunStatus.Pending) await RequeueChecklistRunAsync(existing, payloadJson);
						}
						// Two dispatchers (post-commit and the worker sweep) raced on the same event; the index is the backstop.
						Framework.Logging.LogInfo($"Workflow {workflow.WorkflowId} already has a run for event {envelope.EventId}; duplicate dispatch ignored.");
						continue;
					}

					var queueItem = new WorkflowQueueItem
					{
						WorkflowId       = workflow.WorkflowId,
						WorkflowRunId    = run.WorkflowRunId,
						DepartmentId     = departmentId,
						DepartmentCode   = deptCode,
						TriggerEventType = (int)eventType,
						EventPayloadJson = payloadJson,
						AttemptNumber    = 1,
						EnqueuedOn       = DateTime.UtcNow
					};

					if (envelope != null)
					{
						if (!await _outboundQueueProvider.EnqueueWorkflow(queueItem))
							throw new InvalidOperationException("Workflow queue did not accept the event run.");
					}
					else if (!await TryEnqueueEnvelopeFreeAsync(queueItem))
					{
						// An in-process event has no durable dispatcher to retry it and nothing re-enqueues a Pending run without an envelope: the run is
						// closed as Failed (visible in run history and health) instead of sitting Pending forever. The other workflows still run.
						// The send outcome is not known (a publish can fail after the broker took the message), so the close only applies while the run
						// is still Pending, and a worker that does receive the message may still claim it (WorkflowRunErrors.Unqueued).
						await FailUnqueuedRunAsync(runRepository, run);
						continue;
					}

					// Increment free-plan daily counter after each successful enqueue
					if (isFreePlan)
						IncrementDailyCount(departmentId);
				}
			}
			catch (Exception ex)
			{
				if (envelope != null) throw; // The durable dispatcher owns retries and value-free failure recording.
				Framework.Logging.LogException(ex);
			}
		}

		/// <summary>The message <see cref="FailUnqueuedRunAsync"/> records on a run the queue refused (<see cref="WorkflowRunErrors.Unqueued"/>).</summary>
		public const string UnqueuedRunError = WorkflowRunErrors.Unqueued;

		/// <summary>Enqueues a run of an in-process (envelope-free) event: false when the queue refused it or the send threw (logged).</summary>
		private static async Task<bool> TryEnqueueEnvelopeFreeAsync(WorkflowQueueItem queueItem)
		{
			try
			{
				return await _outboundQueueProvider.EnqueueWorkflow(queueItem);
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Workflow run {queueItem.WorkflowRunId} could not be queued.");
				return false;
			}
		}

		/// <summary>
		/// Moves an inserted run whose enqueue failed to Failed, only while it is still Pending (one conditional update, never the whole row):
		/// a worker that already claimed it keeps its progress, and a worker that receives the message later may still claim it from Failed
		/// (<see cref="WorkflowRunErrors.Unqueued"/>). A failed update is logged and leaves the run as it was.
		/// </summary>
		private static async Task FailUnqueuedRunAsync(IWorkflowRunRepository runRepository, WorkflowRun run)
		{
			try
			{
				if (await runRepository.TryFailUnqueuedRunAsync(run.WorkflowRunId, run.DepartmentId, DateTime.UtcNow))
					Framework.Logging.LogError($"Workflow run {run.WorkflowRunId} for workflow {run.WorkflowId} in department {run.DepartmentId} was not queued; it is recorded as failed.");
				else
					Framework.Logging.LogInfo($"Workflow run {run.WorkflowRunId} reported a failed enqueue but is no longer Pending (a worker has it); it is left as it is.");
			}
			catch (Exception ex)
			{
				Framework.Logging.LogException(ex, $"Workflow run {run.WorkflowRunId} could not be recorded as failed.");
			}
		}

		private static async Task RequeueChecklistRunAsync(WorkflowRun run, string safePayload)
		{
			if (!await _outboundQueueProvider.EnqueueWorkflow(new WorkflowQueueItem
			{
				WorkflowId = run.WorkflowId, WorkflowRunId = run.WorkflowRunId, DepartmentId = run.DepartmentId,
				TriggerEventType = run.TriggerEventType, EventPayloadJson = safePayload, AttemptNumber = 1, EnqueuedOn = DateTime.UtcNow
			})) throw new InvalidOperationException("Workflow queue did not accept the event run.");
		}

		/// <summary>One initial run per (WorkflowId, EventId): a retry or a second dispatcher reuses the existing run.</summary>
		private static async Task<bool> IsDuplicateAsync(IWorkflowRunRepository runRepository, string workflowId, DomainEventDispatchedEvent envelope)
		{
			if (envelope == null || string.IsNullOrWhiteSpace(envelope.EventId))
				return false;

			var existing = await runRepository.GetByWorkflowAndEventAsync(workflowId, envelope.EventId);
			if (existing == null)
				return false;

			Framework.Logging.LogInfo($"Workflow {workflowId} already has run {existing.WorkflowRunId} for event {envelope.EventId}; duplicate dispatch ignored.");
			return true;
		}

		/// <summary>
		/// A Records event that a plan or rate limit suppresses is persisted as a Skipped run per workflow, with the
		/// reason, so it shows in run history and health instead of vanishing (plan section 5.6). Legacy events
		/// (no envelope) are still dropped silently, as before.
		/// </summary>
		private static async Task RecordSkippedAsync(ILifetimeScope scope, System.Collections.Generic.List<Workflow> workflows, int departmentId, WorkflowTriggerEventType eventType,
			DomainEventDispatchedEvent envelope, string payloadJson, string reason)
		{
			if (envelope == null || workflows == null)
				return;

			var runRepository = scope.Resolve<IWorkflowRunRepository>();
			var now = DateTime.UtcNow;
			foreach (var workflow in workflows)
			{
				if (await IsDuplicateAsync(runRepository, workflow.WorkflowId, envelope))
					continue;

				var run = WorkflowRunEnvelope.MarkSkipped(WorkflowRunEnvelope.Apply(new WorkflowRun
				{
					WorkflowRunId    = Guid.NewGuid().ToString(),
					WorkflowId       = workflow.WorkflowId,
					DepartmentId     = departmentId,
					TriggerEventType = (int)eventType,
					InputPayload     = payloadJson,
					StartedOn        = now,
					QueuedOn         = now,
					AttemptNumber    = 1
				}, envelope), reason, now);

				try
				{
					if (ChecklistWorkflowPayload.IsReadinessProducer(envelope.ProducerSubsystem)) await ProtectChecklistRunAsync(scope, run);
					await runRepository.InsertAsync(run, CancellationToken.None);
					Framework.Logging.LogError($"Records event {envelope.EventId} ({eventType}) was skipped for workflow {workflow.WorkflowId} in department {departmentId}: {reason}.");
				}
				catch (Exception ex) when (WorkflowRunEnvelope.IsDuplicateKeyViolation(ex))
				{
					// Already recorded by the other dispatcher.
				}
			}
		}

		private static bool IsWithinRateLimit(int departmentId, int limit)
		{
			var now = DateTime.UtcNow;

			_rateLimitTracker.AddOrUpdate(
				departmentId,
				_ => (now, 1),
				(_, existing) =>
				{
					if ((now - existing.Window).TotalMinutes >= 1)
						return (now, 1);
					return (existing.Window, existing.Count + 1);
				});

			var (_, count) = _rateLimitTracker[departmentId];
			return count <= limit;
		}

		private static bool IsWithinDailyLimit(int departmentId, int dailyLimit)
		{
			var today = DateTime.UtcNow.Date;

			_dailyRunTracker.AddOrUpdate(
				departmentId,
				_ => (today, 0),  // 0 — will be incremented after successful enqueue
				(_, existing) =>
				{
					// Reset counter when the UTC date rolls over
					if (existing.Date != today)
						return (today, 0);
					return existing;
				});

			var (_, count) = _dailyRunTracker[departmentId];
			return count < dailyLimit;
		}

		private static void IncrementDailyCount(int departmentId)
		{
			var today = DateTime.UtcNow.Date;
			_dailyRunTracker.AddOrUpdate(
				departmentId,
				_ => (today, 1),
				(_, existing) =>
				{
					if (existing.Date != today) return (today, 1);
					return (existing.Date, existing.Count + 1);
				});
		}
	}
}

