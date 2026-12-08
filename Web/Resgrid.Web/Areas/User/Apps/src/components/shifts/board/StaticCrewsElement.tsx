import { useEffect, useState } from 'react';
import { loadBoard } from './api';
import { addDays } from './boardReducer';
import type { BoardStaticCrewDay, ShiftBoardData } from './boardTypes';
import { fillUrl, todayLocal, validDay } from './boardParts';
import { contrastOn, formatLocalDate, formatTime } from './format';
import { t, type Strings } from './strings';
import './board.css';

/*
 * rg-shift-crews (Shifts SM2): static (unit) shift crews for a week, read-only. Crews are changed on the static shift itself; this lists
 * who is on which unit with links to the static shift and its day. When the department does not count static crews as on duty
 * (roster policy StaticCrewsOnDuty off) it says so instead of listing them.
 */

export interface StaticCrewsElementProps {
  hostElement?: HTMLElement;
  strings?: Strings | null;
  /** First day of the week shown (yyyy-MM-dd); default today. */
  date?: string;
  departmentId?: number;
  culture?: string;
  canEdit?: boolean;
  /** The static shift editor; `{0}` or a workshiftId query parameter. */
  editUrl?: string;
  /** The static shift day; `{0}` or a workshiftDayId query parameter. */
  dayUrl?: string;
}

export default function StaticCrewsElement(props: StaticCrewsElementProps) {
  const strings = props.strings ?? null;
  const culture = props.culture || undefined;
  const [start, setStart] = useState(validDay(props.date) ?? todayLocal());
  const [data, setData] = useState<ShiftBoardData | null>(null);
  const [loading, setLoading] = useState(true);
  const [failed, setFailed] = useState(false);
  const [token, setToken] = useState(0);

  useEffect(() => {
    let live = true;
    setLoading(true);
    setFailed(false);
    loadBoard(start, addDays(start, 6))
      .then((result) => {
        if (!live) {
          return;
        }
        setData(result?.Data ?? null);
        setFailed(!result?.Data);
        setLoading(false);
      })
      .catch(() => {
        if (live) {
          setFailed(true);
          setLoading(false);
        }
      });
    return () => {
      live = false;
    };
  }, [start, token]);

  const crews = [...(data?.StaticCrews ?? [])].sort((a, b) => a.Date.localeCompare(b.Date) || a.StartsOnUtc.localeCompare(b.StartsOnUtc));
  const byDate = new Map<string, BoardStaticCrewDay[]>();
  for (const crew of crews) {
    byDate.set(crew.Date, [...(byDate.get(crew.Date) ?? []), crew]);
  }

  return (
    <div className="rg-sb rg-sb-crews">
      <div className="rg-sb-toolbar" role="group" aria-label={t(strings, 'Crews.Title')}>
        <div className="btn-group">
          <button type="button" className="btn btn-default btn-sm" onClick={() => setStart(addDays(start, -7))} aria-label={t(strings, 'Board.Previous')}>
            <i className="fa fa-chevron-left" aria-hidden="true" />
          </button>
          <button type="button" className="btn btn-default btn-sm" onClick={() => setStart(data?.Today ?? todayLocal())}>
            {t(strings, 'Board.Today')}
          </button>
          <button type="button" className="btn btn-default btn-sm" onClick={() => setStart(addDays(start, 7))} aria-label={t(strings, 'Board.Next')}>
            <i className="fa fa-chevron-right" aria-hidden="true" />
          </button>
        </div>
        <h3 className="rg-sb-range">{t(strings, 'Crews.Week', formatLocalDate(start, culture, 'long'))}</h3>
      </div>
      <p className="help-block">{t(strings, 'Crews.ReadOnly')}</p>

      {loading && !data ? (
        <p className="rg-sb-loading" role="status">
          <i className="fa fa-spinner fa-spin" aria-hidden="true" /> {t(strings, 'Crews.Loading')}
        </p>
      ) : null}

      {failed && !loading ? (
        <div className="alert alert-danger rg-sb-alert" role="alert">
          <span>{t(strings, 'Crews.LoadFailed')}</span>
          <button type="button" className="btn btn-default btn-xs" onClick={() => setToken((x) => x + 1)}>
            {t(strings, 'Board.Retry')}
          </button>
        </div>
      ) : null}

      {data && !data.StaticCrewsOnDuty ? (
        <div className="rg-sb-empty-state" role="status">
          <i className="fa fa-info-circle" aria-hidden="true" /> {t(strings, 'Crews.NotCounted')}
        </div>
      ) : null}

      {data && data.StaticCrewsOnDuty && crews.length === 0 && !loading ? <p className="rg-sb-empty">{t(strings, 'Crews.Empty')}</p> : null}

      {data && data.StaticCrewsOnDuty
        ? [...byDate.entries()].map(([date, list]) => (
            <section key={date} className="rg-sb-crewday" aria-labelledby={`crew-${date}`}>
              <h4 id={`crew-${date}`} className={date === data.Today ? 'rg-sb-today' : ''}>
                {formatLocalDate(date, culture, 'long')}
              </h4>
              <div className="rg-sb-crewlist">
                {list.map((crew) => {
                  const color = crew.Color || '#1c84c6';
                  const edit = props.canEdit ? fillUrl(props.editUrl, 'workshiftId', crew.WorkshiftId) : '';
                  const view = fillUrl(props.dayUrl, 'workshiftDayId', crew.WorkshiftDayId);
                  return (
                    <article key={crew.WorkshiftDayId} className="rg-sb-crew">
                      <header>
                        <span className="rg-sb-swatch" style={{ background: color, color: contrastOn(color).text }} aria-hidden="true" />
                        <strong>{crew.Name}</strong>
                        <span className="rg-sb-cell-time">
                          {formatTime(crew.StartsOnUtc, data.TimeZone, culture)}–{formatTime(crew.EndsOnUtc, data.TimeZone, culture)}
                        </span>
                        <span className="rg-sb-crew-links">
                          {view ? (
                            <a href={view} className="btn btn-default btn-xs">
                              <i className="fa fa-eye" aria-hidden="true" /> {t(strings, 'Crews.ViewDay')}
                            </a>
                          ) : null}
                          {edit ? (
                            <a href={edit} className="btn btn-default btn-xs">
                              <i className="fa fa-pencil" aria-hidden="true" /> {t(strings, 'Crews.Edit')}
                            </a>
                          ) : null}
                        </span>
                      </header>
                      {crew.Units.length === 0 ? (
                        <p className="rg-sb-empty">{t(strings, 'Crews.NoCrew')}</p>
                      ) : (
                        <table className="table table-condensed rg-sb-crewtable">
                          <thead>
                            <tr>
                              <th scope="col">{t(strings, 'Crews.Unit')}</th>
                              <th scope="col">{t(strings, 'Board.ColMember')}</th>
                            </tr>
                          </thead>
                          <tbody>
                            {crew.Units.map((unit) => (
                              <tr key={unit.UnitId}>
                                <th scope="row">{unit.Name || t(strings, 'Crews.NoUnit')}</th>
                                <td>
                                  {unit.Members.length === 0
                                    ? t(strings, 'Crews.NoCrew')
                                    : unit.Members.map((member, index) => (
                                        <span key={member.UserId} className={member.OnLeave ? 'rg-sb-chip-off' : ''}>
                                          {index > 0 ? ', ' : ''}
                                          {member.Name}
                                          {member.OnLeave ? (
                                            <span className="rg-sb-badge rg-sb-badge-muted">
                                              <i className="fa fa-plane" aria-hidden="true" /> {t(strings, 'Crews.Off')}
                                            </span>
                                          ) : null}
                                        </span>
                                      ))}
                                </td>
                              </tr>
                            ))}
                          </tbody>
                        </table>
                      )}
                    </article>
                  );
                })}
              </div>
            </section>
          ))
        : null}
    </div>
  );
}
