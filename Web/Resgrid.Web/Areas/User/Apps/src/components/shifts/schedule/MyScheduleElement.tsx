// <rg-shift-my-schedule>: the member's upcoming days in one list (shifts plan §5.3, SM2) — shift days they are on, pending or waitlisted
// for (including days traded to them), static shifts, open trades, time off and callback offers — with links to subscribe to their shifts
// (agent S) and their shift notification preferences (agent N). Department-local dates throughout; UTC rows are converted with the zone.
// Also (SM2 gap, smW4): the days the member was removed from or refused for (the classic Your shifts list, same server rule) and a History
// view of past days, paged backwards 30 days at a time.

import { useEffect, useId, useMemo, useRef, useState, type ReactNode } from 'react';
import LoadingIndicator from '../../shared/LoadingIndicator';
import { useAnnouncer } from '../../shared/LiveRegion';
import { loadMyHistory, loadMyOffers, loadMyRemoved, loadMyTimeOff, loadMyTrades, loadScheduleDays } from './api';
import { byDay } from './board';
import { appendHistory, EMPTY_HISTORY, historyByDay, historyHours, isUpcomingDay, removedRows, RUNNING_LOOKBACK_DAYS, type HistoryState } from './history';
import type { DaysResponse, RemovedDay, RemovedResponse, ScheduleConfig, ScheduleDay, V4Offer, V4TimeOffRow, V4Trade } from './model';
import { errorText, provisionalToday, StateBadge, useRosterRefresh, useSchedulePage, type ScheduleElementProps } from './parts';
import type { Translate } from './i18n';
import {
  addDays,
  contrastText,
  dayOf,
  ensureUtc,
  formatDay,
  formatTime,
  formatWindow,
  normalizeColor,
  routeFor,
  utcToLocal,
  wallHours,
  type FormatOptions,
  type LocalDate,
} from './time';
import './schedule.css';

export type MyScheduleElementProps = ScheduleElementProps;

type ItemKind = 'shift' | 'static' | 'timeoff' | 'trade' | 'offer';

type View = 'upcoming' | 'history';

export interface AgendaItem {
  key: string;
  LocalDay: LocalDate;
  sort: string;
  kind: ItemKind;
  title: string;
  when: string;
  color: string | null;
  href: string;
  badges: ReactNode;
  detail?: string;
}

const WINDOWS = [14, 30, 60];
const KIND_ICON: Record<ItemKind, string> = {
  shift: 'fa-calendar-check-o',
  static: 'fa-truck',
  timeoff: 'fa-plane',
  trade: 'fa-exchange',
  offer: 'fa-bullhorn',
};
const KIND_KEY: Record<ItemKind, string> = {
  shift: 'MySchedule.KindShift',
  static: 'MySchedule.KindStatic',
  timeoff: 'MySchedule.KindTimeOff',
  trade: 'MySchedule.KindTrade',
  offer: 'MySchedule.KindOffer',
};

interface Loaded {
  days: DaysResponse | null;
  trades: V4Trade[];
  timeOff: V4TimeOffRow[];
  offers: V4Offer[];
  failures: string[];
}

/** Builds the list (exported for tests and W1). */
export function buildAgenda(loaded: Loaded, config: ScheduleConfig, t: Translate, fmt: FormatOptions, from: LocalDate, to: LocalDate): AgendaItem[] {
  const zone = loaded.days?.IanaTimeZone || config.IanaTimeZone;
  const offset = loaded.days?.OffsetMinutes ?? config.OffsetMinutes;
  const items: AgendaItem[] = [];
  const inRange = (day: LocalDate) => day >= from && day <= to;

  for (const day of loaded.days?.Days ?? []) {
    const mine = day.Mine || day.MyState === 2 || day.MyState === 4 || day.MyState === 5;
    // A day that started before the window and has not ended (a 24/48 h tour) is still upcoming duty.
    if (!mine || !isUpcomingDay(day, to)) continue;
    items.push(shiftItem(day, config, t, fmt));
  }

  for (const row of loaded.timeOff) {
    if (row.State !== 1 && row.State !== 2) continue;
    const first = row.FirstLocalDate?.slice(0, 10) ?? '';
    const last = row.LastLocalDate?.slice(0, 10) ?? first;
    if (!first || last < from || first > to) continue;
    const startLocal = utcToLocal(row.StartsOnUtc, zone, offset);
    const endLocal = utcToLocal(row.EndsOnUtc, zone, offset);
    const shown = first < from ? from : first;
    items.push({
      key: `t:${row.TimeOffRequestId}`,
      LocalDay: shown,
      sort: row.IsPartial && startLocal ? startLocal : `${shown}T00:00:00`,
      kind: 'timeoff',
      title: row.TypeName || t('MySchedule.KindTimeOff'),
      when: row.IsPartial && startLocal && endLocal ? formatWindow(startLocal, endLocal, fmt) : first === last ? t('Schedule.AllDay') : `${formatDay(first, fmt)} – ${formatDay(last, fmt)}`,
      color: row.TypeColor ?? null,
      href: routeFor(config.TimeOffDetailUrl, row.TimeOffRequestId),
      badges: (
        <span className={`rg-ss-badge ${row.State === 1 ? 'rg-ss-state-2' : 'rg-ss-state-1'}`}>
          <i className={`fa ${row.State === 1 ? 'fa-hourglass-half' : 'fa-check'}`} aria-hidden="true" /> {row.State === 1 ? t('Schedule.State2') : t('MySchedule.Approved')}
        </span>
      ),
      detail: row.IsPartial ? t('MySchedule.Partial') : undefined,
    });
  }

  for (const trade of loaded.trades) {
    if (trade.IsOver || (trade.Status !== 0 && trade.Status !== 1)) continue;
    const start = trade.Start || trade.ShiftDay;
    const localDay = dayOf(start);
    if (!localDay || !inRange(localDay)) continue;
    const outgoing = trade.Direction === 0;
    items.push({
      key: `x:${trade.ShiftSignupTradeId}`,
      LocalDay: localDay,
      sort: start,
      kind: 'trade',
      title: trade.ShiftName,
      when: trade.Start && trade.End ? formatWindow(trade.Start, trade.End, fmt) : '',
      color: null,
      href: routeFor(outgoing ? config.FinishTradeUrl : config.TradeUrl, trade.ShiftSignupTradeId),
      badges: (
        <span className={`rg-ss-badge ${trade.Status === 1 ? 'rg-ss-state-2' : 'rg-ss-badge-muted'}`}>
          <i className={`fa ${trade.Status === 1 ? 'fa-hourglass-half' : 'fa-exchange'}`} aria-hidden="true" />{' '}
          {trade.Status === 1 ? t('MySchedule.TradePending') : t('MySchedule.TradeOpen')}
        </span>
      ),
      detail: outgoing ? t('MySchedule.TradeMine') : t('MySchedule.TradeAsked', trade.SourceUserName || '?'),
    });
  }

  for (const offer of loaded.offers) {
    const startLocal = utcToLocal(offer.StartsOnUtc, zone, offset);
    const endLocal = utcToLocal(offer.EndsOnUtc, zone, offset);
    const localDay = dayOf(startLocal);
    if (!localDay || !inRange(localDay)) continue;
    const expires = offer.ExpiresOn ? utcToLocal(ensureUtc(offer.ExpiresOn), zone, offset) : '';
    items.push({
      key: `o:${offer.VacancyOfferId}`,
      LocalDay: localDay,
      sort: startLocal,
      kind: 'offer',
      title: [offer.ShiftName, offer.RoleName, offer.GroupName].filter(Boolean).join(' · ') || t('MySchedule.KindOffer'),
      when: formatWindow(startLocal, endLocal, fmt),
      color: null,
      href: config.OffersUrl,
      badges: expires ? (
        <span className="rg-ss-badge rg-ss-state-2">
          <i className="fa fa-clock-o" aria-hidden="true" /> {t('MySchedule.OfferExpires', `${formatDay(expires, fmt)} ${formatTime(expires, fmt)}`)}
        </span>
      ) : null,
    });
  }

  return items.sort((a, b) => (a.sort < b.sort ? -1 : a.sort > b.sort ? 1 : a.title.localeCompare(b.title)));
}

export function shiftItem(day: ScheduleDay, config: ScheduleConfig, t: Translate, fmt: FormatOptions, past = false): AgendaItem {
  const traded = day.MySource === 3;
  return {
    key: day.Key,
    LocalDay: day.LocalDay,
    sort: day.Start,
    kind: day.Kind === 2 ? 'static' : 'shift',
    title: day.Name,
    when: formatWindow(day.Start, day.End, fmt, day.AllDay, t('Schedule.AllDay')),
    color: day.Color,
    href: day.Kind === 2 ? routeFor(config.StaticDayUrl, day.WorkshiftDayId) : routeFor(config.DayUrl, day.ShiftDayId),
    badges: (
      <>
        {past && day.MyState === 1 ? null : <StateBadge t={t} state={day.MyState} />}
        {traded ? (
          <span className="rg-ss-badge rg-ss-badge-muted">
            <i className="fa fa-exchange" aria-hidden="true" /> {t('MySchedule.TradeDone')}
          </span>
        ) : null}
      </>
    ),
  };
}

/** One agenda row (upcoming and history share it). */
function AgendaRow({ item, t }: { item: AgendaItem; t: Translate }) {
  const color = item.color ? normalizeColor(item.color) : null;
  return (
    <li className={`rg-ss-agenda-item rg-ss-kind-${item.kind}`}>
      <span className="rg-ss-swatch" style={color ? { backgroundColor: color, color: contrastText(color) } : undefined} aria-hidden="true">
        <i className={`fa ${KIND_ICON[item.kind]}`} />
      </span>
      <div className="rg-ss-agenda-main">
        <span className="rg-ss-agenda-kind">{t(KIND_KEY[item.kind])}</span>
        {item.href ? (
          <a className="rg-ss-agenda-title" href={item.href}>
            {item.title}
          </a>
        ) : (
          <span className="rg-ss-agenda-title">{item.title}</span>
        )}
        <span className="rg-ss-when">{item.when}</span>
        {item.detail ? <span className="rg-ss-muted">{item.detail}</span> : null}
      </div>
      <div className="rg-ss-badges">{item.badges}</div>
    </li>
  );
}

/** Days a supervisor took the member off or turned down their request (the classic Your shifts list); hidden when there are none. */
function RemovedSection({ rows, daysAhead, config, t, fmt }: { rows: RemovedDay[]; daysAhead: number; config: ScheduleConfig; t: Translate; fmt: FormatOptions }) {
  const headingId = useId();
  if (rows.length === 0) {
    return null;
  }
  return (
    <section className="rg-ss-removed" aria-labelledby={headingId}>
      <h2 id={headingId} className="rg-ss-section-title">
        {t('MySchedule.Removed')}
      </h2>
      <p className="rg-ss-muted">{t('MySchedule.RemovedHelp', daysAhead)}</p>
      <ul className="rg-ss-agenda">
        {rows.map((row) => {
          const color = row.Color ? normalizeColor(row.Color) : null;
          const href = routeFor(config.DayUrl, row.ShiftDayId);
          const icon = row.Removed ? 'fa-user-times' : 'fa-ban';
          return (
            <li key={`${row.Key}:${row.ShiftSignupId}`} className="rg-ss-agenda-item rg-ss-kind-removed">
              <span className="rg-ss-swatch" style={color ? { backgroundColor: color, color: contrastText(color) } : undefined} aria-hidden="true">
                <i className={`fa ${icon}`} />
              </span>
              <div className="rg-ss-agenda-main">
                <span className="rg-ss-agenda-kind">{formatDay(row.LocalDay, fmt, 'long')}</span>
                {href ? (
                  <a className="rg-ss-agenda-title" href={href}>
                    {row.Name}
                  </a>
                ) : (
                  <span className="rg-ss-agenda-title">{row.Name}</span>
                )}
                <span className="rg-ss-when">{formatWindow(row.Start, row.End, fmt, row.AllDay, t('Schedule.AllDay'))}</span>
                {row.GroupName ? <span className="rg-ss-muted">{row.GroupName}</span> : null}
                {row.Note ? <span className="rg-ss-muted">{t('MySchedule.RemovedNote', row.Note)}</span> : null}
              </div>
              <div className="rg-ss-badges">
                <span className="rg-ss-badge rg-ss-state-3">
                  <i className={`fa ${icon}`} aria-hidden="true" /> {row.Removed ? t('MySchedule.RemovedBadge') : t('MySchedule.RefusedBadge')}
                </span>
              </div>
            </li>
          );
        })}
      </ul>
    </section>
  );
}

export default function MyScheduleElement({ strings, config: rawConfig }: MyScheduleElementProps) {
  const { t, config, format: fmt } = useSchedulePage(strings, rawConfig);
  const [announce, liveRegion] = useAnnouncer();
  const windowId = useId();
  const [view, setView] = useState<View>('upcoming');
  const [windowDays, setWindowDays] = useState(30);
  const [loaded, setLoaded] = useState<Loaded | null>(null);
  const [loading, setLoading] = useState(true);
  const [reload, setReload] = useState(0);
  const quietReload = useRef(false);
  const [removed, setRemoved] = useState<RemovedResponse | null>(null);
  const [removedFailed, setRemovedFailed] = useState(false);
  const [history, setHistory] = useState<HistoryState>(EMPTY_HISTORY);
  const [historyLoading, setHistoryLoading] = useState(false);
  const [historyFailed, setHistoryFailed] = useState(false);
  const historyAbort = useRef<AbortController | null>(null);
  const historyEnd = useRef<HTMLParagraphElement | null>(null);
  const focusHistoryEnd = useRef(false);

  const today = loaded?.days?.TodayLocal || config.TodayLocal || provisionalToday();
  const from = today;
  const to = addDays(from, windowDays - 1);
  // The days feed selects by start day: read far enough back to catch a tour that started earlier and is still running.
  const readFrom = addDays(from, -RUNNING_LOOKBACK_DAYS);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    Promise.allSettled([
      loadScheduleDays(config.DaysUrl, from, to, undefined, controller.signal),
      loadMyTrades(),
      config.TimeOff ? loadMyTimeOff(from, to) : Promise.resolve([] as V4TimeOffRow[]),
      config.Vacancies ? loadMyOffers() : Promise.resolve([] as V4Offer[]),
      // A separate read keeps each request inside the feed's 62-day cap; a failure only loses the running tours.
      loadScheduleDays(config.DaysUrl, readFrom, addDays(from, -1), undefined, controller.signal),
    ]).then(([days, trades, timeOff, offers, earlier]) => {
      if (controller.signal.aborted) return;
      if (days.status === 'fulfilled' && earlier.status === 'fulfilled') {
        const keys = new Set(days.value.Days.map((day) => day.Key));
        const running = earlier.value.Days.filter((day) => !day.IsOver && !keys.has(day.Key));
        days.value.Days = [...running, ...days.value.Days];
      }
      const failures: string[] = [];
      if (days.status === 'rejected') failures.push(t('MySchedule.KindShift'));
      if (trades.status === 'rejected') failures.push(t('MySchedule.KindTrade'));
      if (timeOff.status === 'rejected') failures.push(t('MySchedule.KindTimeOff'));
      if (offers.status === 'rejected') failures.push(t('MySchedule.KindOffer'));
      setLoaded({
        days: days.status === 'fulfilled' ? days.value : null,
        trades: trades.status === 'fulfilled' ? trades.value : [],
        timeOff: timeOff.status === 'fulfilled' ? timeOff.value : [],
        offers: offers.status === 'fulfilled' ? offers.value : [],
        failures,
      });
      setLoading(false);
      if (quietReload.current) {
        quietReload.current = false;
        announce(t('Schedule.Updated'));
      }
    });
    return () => controller.abort();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [config.DaysUrl, config.TimeOff, config.Vacancies, readFrom, from, to, reload]);

  // Removed or refused days: their own read (a week back to 90 days ahead), refreshed with the rest; a failure is a partial error.
  useEffect(() => {
    const controller = new AbortController();
    loadMyRemoved(config.RemovedUrl, controller.signal).then(
      (value) => {
        if (controller.signal.aborted) return;
        setRemoved(value);
        setRemovedFailed(false);
      },
      () => {
        if (controller.signal.aborted) return;
        setRemovedFailed(true);
      },
    );
    return () => controller.abort();
  }, [config.RemovedUrl, reload]);

  /** Loads the first history page (end null) or the next older one; a first page replaces what was loaded. */
  const loadHistoryPage = (end: string | null) => {
    historyAbort.current?.abort();
    const controller = new AbortController();
    historyAbort.current = controller;
    setHistoryLoading(true);
    setHistoryFailed(false);
    loadMyHistory(config.HistoryUrl, end, controller.signal).then(
      (page) => {
        if (controller.signal.aborted) return;
        setHistory((current) => appendHistory(end ? current : EMPTY_HISTORY, page));
        setHistoryLoading(false);
        if (end) {
          announce(t('MySchedule.HistoryLoaded', formatDay(page.From, fmt), formatDay(page.To, fmt)));
          // The Older button goes away on the oldest page: keep the keyboard on the line that replaces it.
          focusHistoryEnd.current = !page.Older;
        }
      },
      () => {
        if (controller.signal.aborted) return;
        setHistoryLoading(false);
        setHistoryFailed(true);
      },
    );
  };

  useEffect(() => () => historyAbort.current?.abort(), []);

  useEffect(() => {
    if (view === 'history' && history.oldest === null && !historyLoading && !historyFailed) {
      loadHistoryPage(null);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [view]);

  useEffect(() => {
    if (focusHistoryEnd.current && historyEnd.current) {
      focusHistoryEnd.current = false;
      historyEnd.current.focus();
    }
  }, [history]);

  useRosterRefresh(config.DepartmentId, () => {
    quietReload.current = true;
    setReload((n) => n + 1);
  });

  const items = useMemo(() => (loaded ? buildAgenda(loaded, config, t, fmt, from, to) : []), [loaded, config, t, fmt, from, to]);
  const grouped = useMemo(() => byDay(items), [items]);
  const hours = useMemo(
    () =>
      Math.round(
        (loaded?.days?.Days ?? [])
          .filter((day) => day.MyState === 1 && isUpcomingDay(day, to))
          .reduce((sum, day) => sum + Math.max(0, wallHours(day.Start, day.End)), 0) * 10,
      ) / 10,
    [loaded, from, to],
  );
  const removedList = useMemo(() => removedRows(removed?.Days ?? []), [removed]);
  const historyGroups = useMemo(() => historyByDay(history.days), [history]);
  const pastHours = useMemo(() => historyHours(history.days), [history]);

  if (!loaded && loading) {
    return <LoadingIndicator label={t('Schedule.Loading')} />;
  }

  const allFailed = !!loaded && loaded.failures.length > 0 && !loaded.days;
  const failures = [...(loaded?.failures ?? []), ...(removedFailed ? [t('MySchedule.Removed')] : [])];

  return (
    <div className="rg-ss rg-ss-mine" dir={config.Rtl ? 'rtl' : undefined}>
      {liveRegion}
      <div className="rg-ss-filters">
        <div className="btn-group" role="group" aria-label={t('MySchedule.Views')}>
          {(['upcoming', 'history'] as View[]).map((key) => (
            <button
              key={key}
              type="button"
              className={`btn btn-sm ${view === key ? 'btn-primary' : 'btn-default'}`}
              aria-pressed={view === key}
              onClick={() => setView(key)}
            >
              {key === 'upcoming' ? t('MySchedule.Upcoming') : t('MySchedule.History')}
            </button>
          ))}
        </div>
        {view === 'upcoming' ? (
          <div className="rg-ss-field">
            <label htmlFor={windowId}>{t('MySchedule.Window')}</label>
            <select id={windowId} className="form-control input-sm" value={windowDays} onChange={(event) => setWindowDays(Number(event.target.value))}>
              {WINDOWS.map((days) => (
                <option key={days} value={days}>
                  {t('MySchedule.WindowDays', days)}
                </option>
              ))}
            </select>
          </div>
        ) : null}
        <nav className="rg-ss-links" aria-label={t('MySchedule.Actions')}>
          {config.SubscribeUrl ? (
            <a className="btn btn-default btn-sm" href={config.SubscribeUrl}>
              <i className="fa fa-calendar-plus-o" aria-hidden="true" /> {t('MySchedule.Subscribe')}
            </a>
          ) : null}
          {config.NotificationsUrl ? (
            <a className="btn btn-default btn-sm" href={config.NotificationsUrl}>
              <i className="fa fa-bell-o" aria-hidden="true" /> {t('MySchedule.Notifications')}
            </a>
          ) : null}
          {config.TimeOff && config.TimeOffNewUrl ? (
            <a className="btn btn-default btn-sm" href={config.TimeOffNewUrl}>
              <i className="fa fa-plane" aria-hidden="true" /> {t('MySchedule.RequestTimeOff')}
            </a>
          ) : null}
          {config.SignupsUrl ? (
            <a className="btn btn-default btn-sm" href={config.SignupsUrl}>
              <i className="fa fa-search" aria-hidden="true" /> {t('MySchedule.FindShifts')}
            </a>
          ) : null}
        </nav>
        {loading || historyLoading ? <i className="fa fa-spinner fa-spin rg-ss-busy" aria-hidden="true" /> : null}
      </div>

      {failures.length > 0 ? (
        <div className="rg-ss-alert rg-ss-alert-danger" role="alert">
          <i className="fa fa-exclamation-circle" aria-hidden="true" />{' '}
          {allFailed ? `${t('Schedule.LoadError')} (${errorText(t, 'network')})` : t('Schedule.PartError', failures.join(', '))}{' '}
          <button type="button" className="btn btn-default btn-xs" onClick={() => setReload((n) => n + 1)}>
            {t('Schedule.Retry')}
          </button>
        </div>
      ) : null}

      {view === 'upcoming' ? (
        <>
          {hours > 0 ? (
            <p className="rg-ss-summary">
              <i className="fa fa-clock-o" aria-hidden="true" /> {t('MySchedule.Hours', hours.toLocaleString(fmt.locale), windowDays)}
            </p>
          ) : null}

          <h2 className="rg-ss-section-title">{t('MySchedule.Upcoming')}</h2>
          {grouped.length === 0 && !loading ? (
            <p className="rg-ss-empty">
              <i className="fa fa-calendar-o" aria-hidden="true" /> {t('MySchedule.Empty', windowDays)}
            </p>
          ) : null}

          {grouped.map(({ day, items: dayItems }) => (
            <section key={day} className="rg-ss-dayblock" aria-label={formatDay(day, fmt, 'long')}>
              <h3 className="rg-ss-dayhead">
                {formatDay(day, fmt, 'long')}
                {day === today ? <span className="rg-ss-badge rg-ss-badge-today">{t('Schedule.Today')}</span> : null}
              </h3>
              <ul className="rg-ss-agenda">
                {dayItems.map((item) => (
                  <AgendaRow key={item.key} item={item} t={t} />
                ))}
              </ul>
            </section>
          ))}

          <RemovedSection rows={removedList} daysAhead={removed?.DaysAhead ?? 90} config={config} t={t} fmt={fmt} />
        </>
      ) : (
        <>
          <h2 className="rg-ss-section-title">{t('MySchedule.History')}</h2>
          {history.oldest ? (
            <p className="rg-ss-muted">{t('MySchedule.HistoryRange', formatDay(history.oldest, fmt, 'long'), formatDay(today, fmt, 'long'))}</p>
          ) : null}
          {pastHours > 0 ? (
            <p className="rg-ss-summary">
              <i className="fa fa-clock-o" aria-hidden="true" /> {t('MySchedule.HistoryHours', pastHours.toLocaleString(fmt.locale))}
            </p>
          ) : null}

          {historyFailed ? (
            <div className="rg-ss-alert rg-ss-alert-danger" role="alert">
              <i className="fa fa-exclamation-circle" aria-hidden="true" /> {t('Schedule.LoadError')}{' '}
              <button
                type="button"
                className="btn btn-default btn-xs"
                onClick={() => loadHistoryPage(history.oldest === null ? null : history.older)}
              >
                {t('Schedule.Retry')}
              </button>
            </div>
          ) : null}

          {history.oldest === null && historyLoading ? <LoadingIndicator label={t('Schedule.Loading')} /> : null}

          {history.oldest !== null && history.days.length === 0 ? (
            <p className="rg-ss-empty">
              <i className="fa fa-history" aria-hidden="true" /> {t('MySchedule.HistoryEmpty', formatDay(history.oldest, fmt), formatDay(today, fmt))}
            </p>
          ) : null}

          {historyGroups.map(({ day, items: pastDays }) => (
            <section key={day} className="rg-ss-dayblock" aria-label={formatDay(day, fmt, 'long')}>
              <h3 className="rg-ss-dayhead">
                {formatDay(day, fmt, 'long')}
                {day === today ? <span className="rg-ss-badge rg-ss-badge-today">{t('Schedule.Today')}</span> : null}
              </h3>
              <ul className="rg-ss-agenda">
                {pastDays.map((past) => (
                  <AgendaRow key={past.Key} item={shiftItem(past, config, t, fmt, true)} t={t} />
                ))}
              </ul>
            </section>
          ))}

          {history.oldest !== null ? (
            history.older ? (
              <p className="rg-ss-more">
                <button
                  type="button"
                  className="btn btn-default btn-sm"
                  aria-disabled={historyLoading || undefined}
                  aria-busy={historyLoading || undefined}
                  onClick={() => {
                    if (!historyLoading) loadHistoryPage(history.older);
                  }}
                >
                  <i className={`fa ${historyLoading ? 'fa-spinner fa-spin' : 'fa-chevron-down'}`} aria-hidden="true" /> {t('MySchedule.HistoryOlder')}
                </button>
              </p>
            ) : (
              <p className="rg-ss-muted rg-ss-more" tabIndex={-1} ref={historyEnd}>
                {t('MySchedule.HistoryEnd', history.maxDaysBack)}
              </p>
            )
          ) : null}
        </>
      )}
    </div>
  );
}
