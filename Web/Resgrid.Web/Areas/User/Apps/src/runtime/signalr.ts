import {
  HubConnectionBuilder,
  LogLevel,
  type HubConnection,
  type IRetryPolicy,
  type RetryContext,
} from '@microsoft/signalr';
import { getEventingToken } from './eventingToken';
import { getBrowserConfig } from './browserConfig';

export interface PersonnelLocationUpdate {
  userId: string;
  departmentId: number;
  latitude: number;
  longitude: number;
  recordId?: string;
  /** UTC ISO-8601 time of the fix; absent from servers that predate it. */
  timestamp?: string | null;
}

export interface UnitLocationUpdate {
  unitId: string;
  departmentId: number;
  latitude: number;
  longitude: number;
  recordId?: string;
  /** UTC ISO-8601 time of the fix; absent from servers that predate it. */
  timestamp?: string | null;
}

/** Department events from the eventing hub. Every id is the event's item id as a string. */
export interface EventingHandlers {
  /** A unit's seated crew changed; the id is the unit id, or "0" when several units changed at once. */
  onUnitActiveRolesUpdated?: (unitId: string) => void;
  /** A unit status was saved; the id is the unit state id, not the unit id. */
  onUnitStatusUpdated?: (unitStateId: string) => void;
  /** A personnel status was saved; the id is the action log id, not the user id. */
  onPersonnelStatusUpdated?: (actionLogId: string) => void;
  /** A call was added, changed or closed; the id is the call id. */
  onCallsChanged?: (callId: string) => void;
  /** A personnel staffing level was saved (EventingTypes 4); the id is the event's item id. */
  onPersonnelStaffingUpdated?: (id: string) => void;
  /** A unit status timer acknowledgement changed (EventingTypes 13); the id is the unit id. */
  onUnitStatusAlertUpdated?: (unitId: string) => void;
  /** A checklist changed (EventingTypes 11); the id is the event's item id. */
  onChecklistUpdated?: (id: string) => void;
  /** Calls awaiting resources changed (EventingTypes 14); the id is the call id, or "0" when several changed. */
  onOutstandingRequirementsUpdated?: (callId: string) => void;
  /** Incident command changed on a call (EventingTypes 9); the id is the event's item id. */
  onIncidentCommandUpdated?: (id: string) => void;
  /**
   * A shift roster changed (EventingTypes 22); the id is the shift day id ("" when the whole shift changed) and the payload is camel-cased
   * JSON { shiftId, shiftDayId, day, change } (no names). Use runtime/shiftRosterEvents.ts rather than this directly.
   */
  onShiftRosterUpdated?: (shiftDayId: string, payload: string) => void;
  /** Called after an automatic reconnect has re-joined the department group. Events sent while offline were missed. */
  onResubscribed?: () => void;
}

export interface GeolocationHandlers {
  onPersonnelLocationUpdated: (update: PersonnelLocationUpdate) => void;
  onUnitLocationUpdated: (update: UnitLocationUpdate) => void;
  /** Called after an automatic reconnect has re-joined the department group. Updates sent while offline were missed. */
  onResubscribed?: () => void;
}

// Retry forever: a live map stays open for hours, and the default policy gives up after four attempts.
class CappedRetryPolicy implements IRetryPolicy {
  private static readonly delays = [0, 2000, 5000, 10000, 30000];

  public nextRetryDelayInMilliseconds(retryContext: RetryContext): number {
    const index = Math.min(retryContext.previousRetryCount, CappedRetryPolicy.delays.length - 1);
    return CappedRetryPolicy.delays[index];
  }
}

export async function connectGeolocationHub(handlers: GeolocationHandlers): Promise<HubConnection | null> {
  const { channelUrl } = getBrowserConfig();
  const connection = new HubConnectionBuilder()
	.withUrl(`${channelUrl}/geolocationHub`, { accessTokenFactory: getEventingToken })
    .withAutomaticReconnect(new CappedRetryPolicy())
    .configureLogging(LogLevel.Information)
    .build();

  connection.on('onPersonnelLocationUpdated', handlers.onPersonnelLocationUpdated);
  connection.on('onUnitLocationUpdated', handlers.onUnitLocationUpdated);

  // Group membership belongs to the connection id and a reconnect gets a new one, so the
  // department group has to be re-joined or the map silently stops receiving updates.
  connection.onreconnected(async () => {
    try {
      await connection.invoke('geolocationConnect');
      handlers.onResubscribed?.();
    } catch (error) {
      console.error('Unable to re-join realtime geolocation updates after reconnecting.', error);
    }
  });

  try {
    await connection.start();
    await connection.invoke('geolocationConnect');
  } catch (error) {
    await connection.stop().catch(() => undefined);
    throw error;
  }

  return connection;
}

export async function connectEventingHub(departmentId: number, handlers: EventingHandlers): Promise<HubConnection> {
  const { channelUrl } = getBrowserConfig();
  const connection = new HubConnectionBuilder()
    .withUrl(`${channelUrl}/eventingHub`, { accessTokenFactory: getEventingToken })
    .withAutomaticReconnect(new CappedRetryPolicy())
    .configureLogging(LogLevel.Information)
    .build();

  // The server sends ids as strings or numbers depending on the publisher; hand them on as strings.
  const asId = (value: unknown) => (value === null || value === undefined ? '' : String(value));

  connection.on('unitActiveRolesUpdated', (id: unknown) => handlers.onUnitActiveRolesUpdated?.(asId(id)));
  connection.on('unitStatusUpdated', (id: unknown) => handlers.onUnitStatusUpdated?.(asId(id)));
  connection.on('personnelStatusUpdated', (id: unknown) => handlers.onPersonnelStatusUpdated?.(asId(id)));
  connection.on('callsUpdated', (id: unknown) => handlers.onCallsChanged?.(asId(id)));
  connection.on('callAdded', (id: unknown) => handlers.onCallsChanged?.(asId(id)));
  connection.on('callClosed', (id: unknown) => handlers.onCallsChanged?.(asId(id)));

  // Registered only when asked for, so elements that predate these events see no change in hub traffic handling.
  if (handlers.onPersonnelStaffingUpdated) {
    connection.on('personnelStaffingUpdated', (id: unknown) => handlers.onPersonnelStaffingUpdated?.(asId(id)));
  }
  if (handlers.onUnitStatusAlertUpdated) {
    connection.on('unitStatusAlertUpdated', (id: unknown) => handlers.onUnitStatusAlertUpdated?.(asId(id)));
  }
  if (handlers.onChecklistUpdated) {
    connection.on('checklistUpdated', (id: unknown) => handlers.onChecklistUpdated?.(asId(id)));
  }
  if (handlers.onOutstandingRequirementsUpdated) {
    connection.on('outstandingRequirementsUpdated', (id: unknown) => handlers.onOutstandingRequirementsUpdated?.(asId(id)));
  }
  if (handlers.onIncidentCommandUpdated) {
    connection.on('incidentCommandUpdated', (id: unknown) => handlers.onIncidentCommandUpdated?.(asId(id)));
  }
  if (handlers.onShiftRosterUpdated) {
    connection.on('shiftRosterUpdated', (id: unknown, payload: unknown) =>
      handlers.onShiftRosterUpdated?.(asId(id), typeof payload === 'string' ? payload : JSON.stringify(payload ?? {})));
  }

  // As with the geolocation hub, a reconnect gets a new connection id that is in no group yet.
  connection.onreconnected(async () => {
    try {
      await connection.invoke('connect', departmentId);
      handlers.onResubscribed?.();
    } catch (error) {
      console.error('Unable to re-join realtime department events after reconnecting.', error);
    }
  });

  try {
    await connection.start();
    await connection.invoke('connect', departmentId);
  } catch (error) {
    await connection.stop().catch(() => undefined);
    throw error;
  }

  return connection;
}
