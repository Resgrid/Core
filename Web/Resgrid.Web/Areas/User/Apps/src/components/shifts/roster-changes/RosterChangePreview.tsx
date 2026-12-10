import { useEffect, useId, useRef } from 'react';
import { FindingsList, groupNameOf } from '../board/boardParts';
import type { ShiftBoardData } from '../board/boardTypes';
import { formatLocalDate } from '../board/format';
import { t, type Strings } from '../board/strings';
import { ReasonField } from './ScopeChoice';
import { ChangeKinds, ItemStates, RosterScopes, previewCounts, reasonKey, stateKey, type OutcomeSummary, type SummaryRow } from './rosterChanges';

/*
 * The preview of a roster change (copy, bulk, template): the counts, what each member and day would get (or why not), labor-rule
 * findings, and the reason field when a rule asks for one. The dialog owns the apply / back buttons.
 */

/** A reason or warning code as text; the code itself when there is no string for it. */
export function reasonText(strings: Strings | null, code: string): string {
  const key = reasonKey(code);
  const value = t(strings, key);
  return value === key ? code : value;
}

/** A refusal code (ErrorCode) as text. */
export function rosterErrorText(strings: Strings | null, code: string): string {
  const key = reasonKey(code);
  const value = t(strings, key);
  return value === key ? t(strings, 'Board.Rc.ErrorGeneric', code) : value;
}

function groupText(data: ShiftBoardData | null, strings: Strings | null, shiftId: number, groupId: number | null): string {
  return groupNameOf(data, shiftId, groupId) || t(strings, 'Board.NoGroup');
}

function changeText(row: SummaryRow, data: ShiftBoardData | null, strings: Strings | null): string {
  switch (row.kind) {
    case ChangeKinds.Add:
      return t(strings, 'Board.Rc.ChangeAdd', groupText(data, strings, row.shiftId, row.toGroupId));
    case ChangeKinds.Remove:
      return t(strings, 'Board.Rc.ChangeRemove', groupText(data, strings, row.shiftId, row.fromGroupId));
    default:
      return t(strings, 'Board.Rc.ChangeMove', groupText(data, strings, row.shiftId, row.fromGroupId), groupText(data, strings, row.shiftId, row.toGroupId));
  }
}

function stateTone(state: number): string {
  switch (state) {
    case ItemStates.Apply:
    case ItemStates.Applied:
      return 'ok';
    case ItemStates.NoChange:
      return 'muted';
    case ItemStates.Skipped:
      return 'warn';
    default:
      return 'bad';
  }
}

function stateIcon(state: number): string {
  switch (state) {
    case ItemStates.Apply:
      return 'fa-arrow-right';
    case ItemStates.Applied:
      return 'fa-check';
    case ItemStates.NoChange:
      return 'fa-minus';
    case ItemStates.Skipped:
      return 'fa-share';
    default:
      return 'fa-ban';
  }
}

export function RosterChangePreview({
  summary,
  data,
  strings,
  culture,
  reason,
  onReason,
}: {
  summary: OutcomeSummary;
  data: ShiftBoardData | null;
  strings: Strings | null;
  culture?: string;
  reason: string;
  onReason: (reason: string) => void;
}) {
  const headingRef = useRef<HTMLHeadingElement | null>(null);
  const sectionRef = useRef<HTMLElement | null>(null);
  const ids = useId();
  const counts = previewCounts(summary);
  const shiftName = (shiftId: number) => data?.Shifts.find((s) => s.ShiftId === shiftId)?.Name ?? '';
  const multipleShifts = new Set(summary.rows.map((row) => row.shiftId)).size > 1;

  // A new preview moves focus to its heading (or to the reason field when a rule asks for one) so the result is read out.
  useEffect(() => {
    const field = summary.needsReason && !summary.blocked ? sectionRef.current?.querySelector<HTMLElement>('textarea') : null;
    (field ?? headingRef.current)?.focus();
  }, [summary]);

  return (
    <section className="rg-rc-preview" aria-labelledby={`${ids}-h`} ref={sectionRef}>
      <h4 id={`${ids}-h`} ref={headingRef} tabIndex={-1} className="rg-rc-heading">
        {t(strings, 'Board.Rc.PreviewHeading')}
      </h4>
      <p className="rg-rc-counts">{t(strings, counts.key, ...counts.args)}</p>
      {summary.counts.Failed > 0 ? <p className="rg-rc-counts">{t(strings, 'Board.Rc.CountsFailed', summary.counts.Failed)}</p> : null}

      {summary.nothingToDo ? (
        <p className="rg-rc-note" role="status">
          <i className="fa fa-info-circle" aria-hidden="true" /> {t(strings, 'Board.Rc.NothingToDo')}
        </p>
      ) : null}

      {summary.blocked ? (
        <div className="rg-rc-note rg-rc-note-bad" role="alert">
          <p>
            <i className="fa fa-ban" aria-hidden="true" /> {t(strings, 'Board.Rc.BlockedNote')}
          </p>
          <FindingsList findings={summary.findings} strings={strings} />
        </div>
      ) : summary.needsReason ? (
        <div className="rg-rc-note rg-rc-note-warn">
          <p>
            <i className="fa fa-exclamation-triangle" aria-hidden="true" /> {t(strings, 'Board.ReasonHint')}
          </p>
          <FindingsList findings={summary.findings} strings={strings} />
          <ReasonField reason={reason} strings={strings} onChange={onReason} />
        </div>
      ) : summary.findings.length > 0 ? (
        <FindingsList findings={summary.findings} strings={strings} />
      ) : null}

      {summary.rows.length > 0 ? (
        <div className="rg-rc-table-wrap">
          <table className="table table-condensed rg-rc-table">
            <caption>{t(strings, 'Board.Rc.TableCaption')}</caption>
            <thead>
              <tr>
                <th scope="col">{t(strings, 'Board.ColMember')}</th>
                <th scope="col">{t(strings, 'Board.ColDate')}</th>
                <th scope="col">{t(strings, 'Board.Rc.ColChange')}</th>
                <th scope="col">{t(strings, 'Board.Rc.ColResult')}</th>
                <th scope="col">{t(strings, 'Board.Rc.ColNotes')}</th>
              </tr>
            </thead>
            <tbody>
              {summary.rows.map((row) => {
                const date = row.date ? formatLocalDate(row.date, culture) : '';
                const notes = [row.reason && !row.reasonRequired ? reasonText(strings, row.reason) : '', ...row.warnings.map((w) => reasonText(strings, w))].filter(Boolean);
                const badgeState = row.reasonRequired ? ItemStates.Skipped : row.state;
                return (
                  <tr key={row.key} className={row.conflict ? 'rg-rc-conflict' : undefined}>
                    <th scope="row">{row.name}</th>
                    <td>
                      {row.scope === RosterScopes.FromThisDayOn ? t(strings, 'Board.Rc.FromDate', date) : date}
                      {multipleShifts ? <small className="rg-rc-sub">{shiftName(row.shiftId)}</small> : null}
                    </td>
                    <td>{changeText(row, data, strings)}</td>
                    <td>
                      <span className={`rg-rc-state rg-rc-state-${stateTone(badgeState)}`}>
                        <i className={`fa ${stateIcon(badgeState)}`} aria-hidden="true" /> {t(strings, stateKey(row.state, row.reasonRequired))}
                      </span>
                    </td>
                    <td>
                      {notes.length > 0 ? (
                        <ul className="rg-rc-notes">
                          {notes.map((note, index) => (
                            <li key={index}>
                              {index === 0 && row.reason && !row.reasonRequired ? null : <i className="fa fa-exclamation-triangle" aria-hidden="true" />} {note}
                            </li>
                          ))}
                        </ul>
                      ) : null}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      ) : null}
    </section>
  );
}
