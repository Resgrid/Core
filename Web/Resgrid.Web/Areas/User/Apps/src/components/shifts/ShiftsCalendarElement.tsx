// <rg-shifts-calendar>: the one shift calendar (shifts plan §5.3, SM2) — month, week, day and list views over GET /User/ShiftSchedule/Days,
// fill state (filled / short / open) and the caller's own days, filters by shift and group, a coverage strip, and live refresh. Every time is
// the department's wall clock (SF-17): the feed sends wall-clock strings and the calendar draws "floating" dates, so the browser's zone never
// moves a shift. Hosts: ShiftSchedule/Calendar (workspace), Shifts/ShiftCalendar (shiftid = one shift) and Shifts/Index (no attributes:
// English defaults, the feed supplies the zone and today).

import { cloneElement, isValidElement, useCallback, useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react';
import { Calendar, dateFnsLocalizer, type EventProps, type EventWrapperProps, type View } from 'react-big-calendar';
import format from 'date-fns/format';
import getDay from 'date-fns/getDay';
import parse from 'date-fns/parse';
import startOfWeekFns from 'date-fns/startOfWeek';
import 'react-big-calendar/lib/css/react-big-calendar.css';
import LoadingIndicator from '../shared/LoadingIndicator';
import { useAnnouncer } from '../shared/LiveRegion';
import { failureCode, loadScheduleDays } from './schedule/api';
import { matchesFilter, NO_FILTER, type DayFilter } from './schedule/board';
import CoverageStrip from './schedule/CoverageStrip';
import { summarizeCoverage } from './schedule/coverage';
import type { Strings } from './schedule/i18n';
import { cultureKey, DATE_FNS_LOCALES, weekStartFor } from './schedule/locale';
import type { DaysResponse, ScheduleConfig, ScheduleDay } from './schedule/model';
import { errorText, FillBadge, fillText, provisionalToday, stateText, useRosterRefresh, useSchedulePage } from './schedule/parts';
import {
  contrastText,
  endOfMonth,
  floatingDay,
  formatDay,
  formatWindow,
  navigate,
  normalizeColor,
  offsetLabel,
  routeFor,
  startOfMonth,
  toFloating,
  visibleRange,
  wallDate,
  zoneDiffers,
  type CalendarView,
  type LocalDate,
} from './schedule/time';
import './schedule/schedule.css';

const localizer = dateFnsLocalizer({
  format,
  parse,
  startOfWeek: startOfWeekFns,
  getDay,
  locales: DATE_FNS_LOCALES,
});

const AGENDA_DAYS = 30;
const VIEWS: CalendarView[] = ['month', 'week', 'day', 'agenda'];
const VIEW_KEY: Record<CalendarView, string> = { month: 'Calendar.Month', week: 'Calendar.Week', day: 'Calendar.Day', agenda: 'Calendar.Agenda' };

interface CalendarEvent {
  title: string;
  start: Date;
  end: Date;
  allDay: boolean;
  resource: ScheduleDay;
}

export interface ShiftsCalendarElementProps {
  strings?: Strings | null;
  config?: Partial<ScheduleConfig> | null;
  /** One shift only (Shifts/ShiftCalendar). */
  shiftId?: number;
  hostElement?: HTMLElement;
}

export function dayHref(config: ScheduleConfig, day: ScheduleDay): string {
  if (day.Kind === 2) {
    return routeFor(config.StaticDayUrl, day.WorkshiftDayId);
  }
  if (day.Kind === 1 && day.MyState === 0 && day.CanSignup && config.SignupDayUrl) {
    return routeFor(config.SignupDayUrl, day.ShiftDayId);
  }
  return routeFor(config.DayUrl, day.ShiftDayId);
}

function monthLabel(anchor: LocalDate, locale: string | undefined): string {
  try {
    return new Intl.DateTimeFormat(locale, { month: 'long', year: 'numeric', timeZone: 'UTC' }).format(wallDate(startOfMonth(anchor)));
  } catch {
    return anchor.slice(0, 7);
  }
}

function initialView(): CalendarView {
  return typeof window !== 'undefined' && window.innerWidth < 640 ? 'agenda' : 'month';
}

// react-big-calendar's "+N more" Popup unconditionally sets draggable=true and wires onDragStart -> handleDragStart(event)
// on every EventCell, even without the drag-and-drop addon. Strip those drag props on this read-only calendar so popup events
// cannot start a native drag, invoke an undefined handleDragStart, or dismiss the overlay on dragend.
const NOOP_DRAG_START = () => {};

function StaticEventWrapper({ children }: EventWrapperProps<CalendarEvent> & { children?: ReactNode }) {
  if (!isValidElement<{ draggable?: boolean; onDragStart?: unknown; onDragEnd?: unknown }>(children)) {
    return null;
  }
  if (children.props.draggable || children.props.onDragStart || children.props.onDragEnd) {
    return cloneElement(children, {
      draggable: undefined,
      onDragStart: undefined,
      onDragEnd: undefined,
    });
  }
  return children;
}

export default function ShiftsCalendarElement({ strings, config: rawConfig, shiftId: shiftAttribute }: ShiftsCalendarElementProps) {
  const { t, config, format: pageFormat } = useSchedulePage(strings, rawConfig);
  const shiftId = shiftAttribute && shiftAttribute > 0 ? shiftAttribute : config.ShiftId > 0 ? config.ShiftId : undefined;
  const culture = cultureKey(config.Culture);
  const weekStartsOn = weekStartFor(config.Culture);
  const [announce, liveRegion] = useAnnouncer();
  const filterId = useId();

  const [view, setView] = useState<CalendarView>(initialView);
  // Department-local today from the page; on hosts without a config the feed's TodayLocal replaces the placeholder on first load.
  const [anchor, setAnchor] = useState<LocalDate>(() => config.TodayLocal || provisionalToday());
  const anchorFromServer = useRef(!!config.TodayLocal);
  const [data, setData] = useState<DaysResponse | null>(null);
  const [loadedAt, setLoadedAt] = useState(() => Date.now());
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [filter, setFilter] = useState<DayFilter>(NO_FILTER);
  const [reload, setReload] = useState(0);
  const quietReload = useRef(false);

  const range = useMemo(() => visibleRange(view, anchor, weekStartsOn, AGENDA_DAYS), [view, anchor, weekStartsOn]);
  // The feed carries the department's clock setting, so a host without a config still shows 24-hour times where the department does.
  const hour24 = data?.Use24HourTime ?? config.Use24HourTime;
  const fmt = useMemo(() => ({ ...pageFormat, hour12: hour24 ? false : undefined }), [pageFormat, hour24]);
  const today = data?.TodayLocal || config.TodayLocal || anchor;

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    loadScheduleDays(config.DaysUrl, range.from, range.to, shiftId, controller.signal)
      .then((response) => {
        setData(response);
        setLoadedAt(Date.now());
        setError(null);
        if (!anchorFromServer.current && response.TodayLocal) {
          anchorFromServer.current = true;
          if (response.TodayLocal !== anchor) {
            setAnchor(response.TodayLocal);
          }
        }
        if (quietReload.current) {
          quietReload.current = false;
          announce(t('Schedule.Updated'));
        }
      })
      .catch((reason) => {
        if (controller.signal.aborted) {
          return;
        }
        setError(failureCode(reason));
      })
      .finally(() => {
        if (!controller.signal.aborted) {
          setLoading(false);
        }
      });
    return () => controller.abort();
    // anchor is read only for the first-load correction above
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [config.DaysUrl, range.from, range.to, shiftId, reload]);

  useRosterRefresh(config.DepartmentId, () => {
    quietReload.current = true;
    setReload((n) => n + 1);
  }, shiftId);

  const ianaZone = data?.IanaTimeZone || config.IanaTimeZone;
  const offset = data?.OffsetMinutes ?? config.OffsetMinutes;
  const nowLocal = data?.NowLocal || config.NowLocal;
  const getNow = useCallback(() => {
    const base = toFloating(nowLocal || `${today}T00:00:00`);
    return Number.isNaN(base.getTime()) ? new Date() : new Date(base.getTime() + (Date.now() - loadedAt));
  }, [nowLocal, today, loadedAt]);

  const days = useMemo(() => (data?.Days ?? []).filter((day) => matchesFilter(day, filter)), [data, filter]);
  const events = useMemo<CalendarEvent[]>(
    () =>
      days.map((day) => ({
        title: day.Name,
        start: toFloating(day.Start),
        end: toFloating(day.End),
        allDay: day.AllDay,
        resource: day,
      })),
    [days],
  );
  const myDays = useMemo(() => new Set(days.filter((day) => day.Mine).map((day) => day.LocalDay)), [days]);

  // The strip covers the month itself in month view (not the grid's spill-over days) and the visible range otherwise.
  const stripRange = useMemo(() => {
    if (view === 'month') {
      return { from: startOfMonth(anchor), to: endOfMonth(anchor) };
    }
    if (view === 'day') {
      return visibleRange('week', anchor, weekStartsOn);
    }
    return range;
  }, [view, anchor, weekStartsOn, range]);
  const cells = useMemo(() => summarizeCoverage(days, stripRange.from, stripRange.to), [days, stripRange]);

  const describe = useCallback(
    (day: ScheduleDay) => {
      const parts = [day.Name, formatDay(day.Start, fmt), formatWindow(day.Start, day.End, fmt, day.AllDay, t('Schedule.AllDay'))];
      if (day.Fill !== 'none') parts.push(fillText(t, day.Fill, day.Needed));
      if (day.MyState > 0) parts.push(stateText(t, day.MyState));
      else if (day.Mine) parts.push(t('Schedule.Mine'));
      if (day.Kind === 2) parts.push(t('Schedule.KindStatic'));
      return parts.filter(Boolean).join(' · ');
    },
    [fmt, t],
  );

  const open = useCallback(
    (day: ScheduleDay) => {
      const href = dayHref(config, day);
      if (href) {
        window.location.assign(href);
      }
    },
    [config],
  );

  const EventBody = useMemo(
    () =>
      function EventBody({ event }: EventProps<CalendarEvent>) {
        const day = event.resource;
        return (
          <span className="rg-ss-ev-body">
            {day.Mine || day.MyState > 0 ? <i className={`fa ${day.MyState === 2 ? 'fa-hourglass-half' : day.MyState === 4 ? 'fa-list-ol' : 'fa-user'}`} aria-hidden="true" /> : null}
            <span className="rg-ss-ev-title">{event.title}</span>
            {day.Fill !== 'none' && day.Fill !== 'filled' ? <FillBadge t={t} fill={day.Fill} needed={day.Needed} compact /> : null}
            {day.Fill === 'filled' ? <i className="fa fa-check-circle rg-ss-ev-filled" aria-hidden="true" /> : null}
            <span className="rg-sr-only">{describe(day)}</span>
          </span>
        );
      },
    [t, describe],
  );

  const onNavigate = (date: Date) => {
    const day = floatingDay(date);
    if (/^\d{4}-\d{2}-\d{2}$/.test(day)) {
      setAnchor(day);
    }
  };

  const step = (action: 'PREV' | 'NEXT' | 'TODAY') => setAnchor(navigate(view, anchor, action, today, AGENDA_DAYS));

  const rangeLabel =
    view === 'month'
      ? monthLabel(anchor, fmt.locale)
      : view === 'day'
        ? formatDay(anchor, fmt, 'long')
        : t('Calendar.Showing', formatDay(range.from, fmt), formatDay(range.to, fmt));

  const showZoneNote = !!data && zoneDiffers(offset);
  const shiftOptions = data?.Shifts ?? [];
  const groupOptions = data?.Groups ?? [];

  if (!data && loading) {
    return <LoadingIndicator label={t('Schedule.Loading')} />;
  }

  return (
    <div className="rg-ss rg-ss-calendar" dir={config.Rtl ? 'rtl' : undefined}>
      {liveRegion}
      <div className="rg-ss-toolbar">
        <div className="btn-group" role="group" aria-label={t('Calendar.Navigation')}>
          <button type="button" className="btn btn-default btn-sm" onClick={() => step('PREV')} aria-label={t('Calendar.Previous')} title={t('Calendar.Previous')}>
            <i className={`fa ${config.Rtl ? 'fa-chevron-right' : 'fa-chevron-left'}`} aria-hidden="true" />
          </button>
          <button type="button" className="btn btn-default btn-sm" onClick={() => step('TODAY')}>
            {t('Calendar.Today')}
          </button>
          <button type="button" className="btn btn-default btn-sm" onClick={() => step('NEXT')} aria-label={t('Calendar.Next')} title={t('Calendar.Next')}>
            <i className={`fa ${config.Rtl ? 'fa-chevron-left' : 'fa-chevron-right'}`} aria-hidden="true" />
          </button>
        </div>
        <h2 className="rg-ss-range" aria-live="polite">
          {rangeLabel}
          {loading ? <i className="fa fa-spinner fa-spin rg-ss-busy" aria-hidden="true" /> : null}
        </h2>
        <div className="btn-group" role="group" aria-label={t('Calendar.Views')}>
          {VIEWS.map((key) => (
            <button key={key} type="button" className={`btn btn-sm ${view === key ? 'btn-primary' : 'btn-default'}`} aria-pressed={view === key} onClick={() => setView(key)}>
              {t(VIEW_KEY[key])}
            </button>
          ))}
        </div>
      </div>

      <div className="rg-ss-filters" role="group" aria-label={t('Calendar.Filters')}>
        {!shiftId && shiftOptions.length > 1 ? (
          <div className="rg-ss-field">
            <label htmlFor={`${filterId}-shift`}>{t('Calendar.FilterShift')}</label>
            <select id={`${filterId}-shift`} className="form-control input-sm" value={filter.shift} onChange={(event) => setFilter({ ...filter, shift: event.target.value })}>
              <option value="">{t('Calendar.AllShifts')}</option>
              {shiftOptions.map((option) => (
                <option key={option.Id} value={option.Id}>
                  {option.Name}
                </option>
              ))}
            </select>
          </div>
        ) : null}
        {groupOptions.length > 1 ? (
          <div className="rg-ss-field">
            <label htmlFor={`${filterId}-group`}>{t('Calendar.FilterGroup')}</label>
            <select id={`${filterId}-group`} className="form-control input-sm" value={filter.group} onChange={(event) => setFilter({ ...filter, group: event.target.value })}>
              <option value="">{t('Calendar.AllGroups')}</option>
              {groupOptions.map((option) => (
                <option key={option.Id} value={option.Id}>
                  {option.Name}
                </option>
              ))}
            </select>
          </div>
        ) : null}
        <div className="checkbox rg-ss-check">
          <label>
            <input type="checkbox" checked={filter.mineOnly} onChange={(event) => setFilter({ ...filter, mineOnly: event.target.checked })} /> {t('Calendar.MineOnly')}
          </label>
        </div>
        {config.SubscribeUrl ? (
          <a className="btn btn-default btn-sm rg-ss-subscribe" href={config.SubscribeUrl}>
            <i className="fa fa-calendar-plus-o" aria-hidden="true" /> {t('Calendar.Subscribe')}
          </a>
        ) : null}
      </div>

      {showZoneNote ? (
        <p className="rg-ss-zone">
          <i className="fa fa-globe" aria-hidden="true" /> {t('Schedule.ZoneNote', ianaZone || data?.TimeZone || '', offsetLabel(offset))}
        </p>
      ) : null}

      {error ? (
        <div className="rg-ss-alert rg-ss-alert-danger" role="alert">
          <i className="fa fa-exclamation-circle" aria-hidden="true" /> {t('Schedule.LoadError')} ({errorText(t, error === 'network' ? 'network' : error)}){' '}
          <button type="button" className="btn btn-default btn-xs" onClick={() => setReload((n) => n + 1)}>
            {t('Schedule.Retry')}
          </button>
        </div>
      ) : null}

      {view !== 'agenda' ? (
        <CoverageStrip
          days={cells}
          t={t}
          format={fmt}
          selected={view === 'day' ? anchor : undefined}
          onSelectDay={(day) => {
            setAnchor(day);
            setView('day');
          }}
        />
      ) : null}

      <div className="rg-ss-cal" aria-busy={loading || undefined}>
        <Calendar<CalendarEvent>
          localizer={localizer}
          culture={culture}
          rtl={config.Rtl}
          events={events}
          view={view as View}
          views={VIEWS as View[]}
          date={toFloating(anchor)}
          onNavigate={onNavigate}
          onView={(next) => setView(next as CalendarView)}
          toolbar={false}
          length={AGENDA_DAYS}
          getNow={getNow}
          popup
          showMultiDayTimes
          handleDragStart={NOOP_DRAG_START}
          scrollToTime={toFloating(`${anchor}T06:00:00`)}
          tooltipAccessor={(event) => describe(event.resource)}
          components={{ event: EventBody, eventWrapper: StaticEventWrapper }}
          formats={
            hour24
              ? {
                  timeGutterFormat: 'HH:mm',
                  eventTimeRangeFormat: ({ start, end }, c, l) => `${l?.format(start, 'HH:mm', c)} – ${l?.format(end, 'HH:mm', c)}`,
                  agendaTimeRangeFormat: ({ start, end }, c, l) => `${l?.format(start, 'HH:mm', c)} – ${l?.format(end, 'HH:mm', c)}`,
                  agendaTimeFormat: 'HH:mm',
                }
              : undefined
          }
          messages={{
            date: t('Calendar.Date'),
            time: t('Calendar.Time'),
            event: t('Calendar.Event'),
            allDay: t('Schedule.AllDay'),
            week: t('Calendar.Week'),
            day: t('Calendar.Day'),
            month: t('Calendar.Month'),
            previous: t('Calendar.Previous'),
            next: t('Calendar.Next'),
            today: t('Calendar.Today'),
            agenda: t('Calendar.Agenda'),
            noEventsInRange: t('Calendar.NoEvents'),
            showMore: (total: number) => t('Calendar.ShowMore', total),
          }}
          eventPropGetter={(event) => {
            const day = event.resource;
            const background = normalizeColor(day.Color);
            return {
              className: `rg-ss-ev rg-ss-fill-${day.Fill}${day.Mine ? ' rg-ss-ev-mine' : ''}${day.Kind === 2 ? ' rg-ss-ev-static' : ''}${day.IsOver ? ' rg-ss-ev-over' : ''}`,
              style: { backgroundColor: background, borderColor: background, color: contrastText(background) },
            };
          }}
          dayPropGetter={(date) => (myDays.has(floatingDay(date)) ? { className: 'rg-ss-myday' } : {})}
          onSelectEvent={(event) => open(event.resource)}
          onKeyPressEvent={(event, keyEvent) => {
            const key = (keyEvent as unknown as { key?: string }).key;
            if (key === 'Enter' || key === ' ') {
              keyEvent.preventDefault();
              open(event.resource);
            }
          }}
        />
      </div>
    </div>
  );
}
