import type { HubConnection } from '@microsoft/signalr';
import { connectEventingHub } from './signalr';

/**
 * Shifts SM1 realtime (EventingTypes 22, hub event `shiftRosterUpdated`): a refetch hint for anything that shows a roster (the board,
 * the calendar, the sign-up board, My schedule). One shared eventing hub connection per page, opened by the first subscriber and closed
 * when the last one leaves. Ids, the department-local day and a change code only, never names.
 */
export interface ShiftRosterUpdate {
  /** The changed shift day; 0 when the whole shift changed (definition, times, standing roster, days, groups, delete). */
  shiftDayId: number;
  shiftId: number;
  /** The changed day's department-local date ("yyyy-MM-dd"); null for a shift-wide change. */
  day: string | null;
  /**
   * signup, assigned, removed, reviewed, trade, created, updated, times, standing, days, groups, deleted, bulk, template; and
   * "resubscribed" after a reconnect (events may have been missed: refetch everything shown).
   */
  change: string;
}

export interface ShiftRosterSubscriptionOptions {
  /** Only this shift (shift-wide changes of it included). */
  shiftId?: number;
  /** Only this day (changes to its whole shift included when shiftId is also given). */
  shiftDayId?: number;
  /** Several changes in one action arrive together: the handler runs once per window. Default 750 ms; 0 calls it for every event. */
  debounceMs?: number;
}

type Listener = (update: ShiftRosterUpdate) => void;

const listeners = new Set<Listener>();
let connection: HubConnection | null = null;
let connecting: Promise<void> | null = null;
let connectedDepartmentId = 0;
let retryTimer: ReturnType<typeof setTimeout> | null = null;
let attempt = 0;
const RETRY_DELAYS_MS = [2000, 5000, 10000, 30000, 60000];

export function parseShiftRosterUpdate(id: string, payload: string): ShiftRosterUpdate {
  let data: Record<string, unknown> = {};
  try {
    data = payload ? (JSON.parse(payload) as Record<string, unknown>) : {};
  } catch {
    data = {};
  }

  const shiftDayId = Number(data.shiftDayId ?? id ?? 0) || 0;
  return {
    shiftDayId,
    shiftId: Number(data.shiftId ?? 0) || 0,
    day: typeof data.day === 'string' && shiftDayId > 0 ? data.day : null,
    change: typeof data.change === 'string' && data.change ? data.change : 'updated',
  };
}

/** Whether an update concerns what a subscriber shows. */
export function matchesShiftRosterUpdate(update: ShiftRosterUpdate, options: ShiftRosterSubscriptionOptions | undefined): boolean {
  if (update.change === 'resubscribed') {
    return true;
  }
  if (options?.shiftId && update.shiftId && options.shiftId !== update.shiftId) {
    return false;
  }
  if (options?.shiftDayId && update.shiftDayId && options.shiftDayId !== update.shiftDayId) {
    return false;
  }
  return true;
}

function emit(update: ShiftRosterUpdate): void {
  for (const listener of Array.from(listeners)) {
    try {
      listener(update);
    } catch (error) {
      console.error(error);
    }
  }
}

function scheduleRetry(departmentId: number): void {
  if (retryTimer || listeners.size === 0) {
    return;
  }
  const delay = RETRY_DELAYS_MS[Math.min(attempt, RETRY_DELAYS_MS.length - 1)];
  attempt++;
  retryTimer = setTimeout(() => {
    retryTimer = null;
    void connect(departmentId);
  }, delay);
}

async function connect(departmentId: number): Promise<void> {
  if (connection || connecting || listeners.size === 0) {
    return;
  }

  connectedDepartmentId = departmentId;
  connecting = (async () => {
    try {
      const opened = await connectEventingHub(departmentId, {
        onShiftRosterUpdated: (id, payload) => emit(parseShiftRosterUpdate(id, payload)),
        onResubscribed: () => emit({ shiftDayId: 0, shiftId: 0, day: null, change: 'resubscribed' }),
      });
      if (listeners.size === 0) {
        await opened.stop().catch(() => undefined);
        return;
      }
      connection = opened;
      if (attempt > 0) {
        // A late first connection: anything sent before it was missed.
        emit({ shiftDayId: 0, shiftId: 0, day: null, change: 'resubscribed' });
      }
      attempt = 0;
      opened.onclose(() => {
        connection = null;
        scheduleRetry(departmentId);
      });
    } catch (error) {
      console.error('Unable to connect to realtime shift roster updates.', error);
      scheduleRetry(departmentId);
    } finally {
      connecting = null;
    }
  })();

  await connecting;
}

/**
 * Calls `handler` when a shift roster changes (debounced; the last update of the window is passed). Returns the unsubscribe function.
 * `departmentId` is the signed-in member's department (the hub group to join).
 */
export function subscribeShiftRosterUpdates(
  departmentId: number,
  handler: Listener,
  options?: ShiftRosterSubscriptionOptions,
): () => void {
  const wait = options?.debounceMs !== undefined && options.debounceMs >= 0 ? options.debounceMs : 750;
  let timer: ReturnType<typeof setTimeout> | null = null;
  let last: ShiftRosterUpdate | null = null;

  const listener: Listener = (update) => {
    if (!matchesShiftRosterUpdate(update, options)) {
      return;
    }
    if (wait === 0) {
      handler(update);
      return;
    }
    last = update;
    if (timer) {
      clearTimeout(timer);
    }
    timer = setTimeout(() => {
      timer = null;
      if (last) {
        handler(last);
      }
    }, wait);
  };

  listeners.add(listener);
  if (departmentId > 0 && (connectedDepartmentId === 0 || connectedDepartmentId === departmentId)) {
    void connect(departmentId);
  }

  return () => {
    listeners.delete(listener);
    if (timer) {
      clearTimeout(timer);
      timer = null;
    }
    if (listeners.size === 0) {
      if (retryTimer) {
        clearTimeout(retryTimer);
        retryTimer = null;
      }
      const open = connection;
      connection = null;
      connectedDepartmentId = 0;
      attempt = 0;
      if (open) {
        void open.stop().catch(() => undefined);
      }
    }
  };
}
