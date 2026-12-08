// The coverage strip (shifts plan §5.3): one cell per department-local day, filled / short / open by icon AND text (never color alone), with
// a full spoken description per cell. Exported for W1's board: `import CoverageStrip from '.../schedule/CoverageStrip'` with cells from
// `summarizeCoverage(days, from, to)` (coverage.ts).

import { makeT, type Strings, type Translate } from './i18n';
import { coverageTotals, type CoverageDay, type CoverageLevel } from './coverage';
import { formatDay, wallDate, type FormatOptions } from './time';
import './schedule.css';

export interface CoverageStripProps {
  days: readonly CoverageDay[];
  /** Page strings (Coverage.* keys); English when missing. */
  strings?: Strings | null;
  /** A translator from the host page instead of `strings`. */
  t?: Translate;
  /** The selected department-local day (aria-pressed). */
  selected?: string;
  /** Makes the cells buttons. */
  onSelectDay?: (day: string) => void;
  format?: FormatOptions;
  /** Hide the totals line and the legend (compact hosts). */
  compact?: boolean;
}

const LEVEL_ICON: Record<CoverageLevel, string> = {
  filled: 'fa-check-circle',
  short: 'fa-exclamation-triangle',
  open: 'fa-circle-o',
  none: 'fa-minus',
};

/** "Mon 7 Dec: 1 filled, 1 short, 2 people needed, coverage alert: 2 short, 1 yours". */
export function describeCell(t: Translate, cell: CoverageDay, format: FormatOptions = {}): string {
  const parts: string[] = [];
  if (cell.total === 0 || cell.total === cell.untracked) {
    parts.push(t('Coverage.CellNone'));
  } else {
    if (cell.filled > 0) parts.push(t('Coverage.CellFilled', cell.filled));
    if (cell.short > 0) parts.push(t('Coverage.CellShort', cell.short));
    if (cell.open > 0) parts.push(t('Coverage.CellOpen', cell.open));
    if (cell.needed > 0) parts.push(t('Coverage.CellNeeded', cell.needed));
  }
  if (cell.alerts > 0) parts.push(t('Coverage.CellAlerts', cell.alerts));
  if (cell.mine > 0) parts.push(t('Coverage.CellMine', cell.mine));
  return `${formatDay(cell.day, format)}: ${parts.join(', ')}`;
}

function shortCount(cell: CoverageDay): string {
  if (cell.level === 'none') return '';
  if (cell.level === 'filled') return String(cell.filled);
  return String(cell.needed);
}

function weekdayLabel(day: string, format: FormatOptions): string {
  try {
    return new Intl.DateTimeFormat(format.locale || undefined, { weekday: 'narrow', timeZone: 'UTC' }).format(wallDate(day));
  } catch {
    return '';
  }
}

export default function CoverageStrip({ days, strings, t: hostT, selected, onSelectDay, format = {}, compact }: CoverageStripProps) {
  const t = hostT ?? makeT(strings);
  if (days.length === 0) {
    return null;
  }
  const totals = coverageTotals(days);

  return (
    <div className="rg-ss-strip">
      <ol className="rg-ss-strip-cells" aria-label={t('Coverage.Label')}>
        {days.map((cell) => {
          const description = describeCell(t, cell, format);
          const visual = (
            <>
              <span className="rg-ss-strip-day" aria-hidden="true">
                <span className="rg-ss-strip-wd">{weekdayLabel(cell.day, format)}</span>
                <span className="rg-ss-strip-num">{Number(cell.day.slice(8, 10))}</span>
              </span>
              <span className="rg-ss-strip-level" aria-hidden="true">
                <i className={`fa ${LEVEL_ICON[cell.level]}`} /> {shortCount(cell)}
              </span>
              {cell.mine > 0 ? <i className="fa fa-user rg-ss-strip-mine" aria-hidden="true" /> : null}
              {cell.alerts > 0 ? <i className="fa fa-bell rg-ss-strip-alert" aria-hidden="true" /> : null}
              <span className="rg-sr-only">{description}</span>
            </>
          );
          return (
            <li key={cell.day} className={`rg-ss-strip-cell rg-ss-level-${cell.level}${selected === cell.day ? ' rg-ss-strip-selected' : ''}`}>
              {onSelectDay ? (
                <button type="button" className="rg-ss-strip-btn" aria-pressed={selected === cell.day} title={description} onClick={() => onSelectDay(cell.day)}>
                  {visual}
                </button>
              ) : (
                <span className="rg-ss-strip-btn" title={description}>
                  {visual}
                </span>
              )}
            </li>
          );
        })}
      </ol>
      {compact ? null : (
        <div className="rg-ss-strip-foot">
          <span className="rg-ss-strip-summary">{t('Coverage.Summary', totals.filled, totals.short, totals.open, totals.needed)}</span>
          <span className="rg-ss-strip-legend" aria-hidden="true">
            <span className="rg-ss-level-filled">
              <i className={`fa ${LEVEL_ICON.filled}`} /> {t('Coverage.LegendFilled')}
            </span>
            <span className="rg-ss-level-short">
              <i className={`fa ${LEVEL_ICON.short}`} /> {t('Coverage.LegendShort')}
            </span>
            <span className="rg-ss-level-open">
              <i className={`fa ${LEVEL_ICON.open}`} /> {t('Coverage.LegendOpen')}
            </span>
            <span className="rg-ss-level-none">
              <i className={`fa ${LEVEL_ICON.none}`} /> {t('Coverage.LegendNone')}
            </span>
          </span>
        </div>
      )}
    </div>
  );
}
