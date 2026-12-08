import { EmptyState, HeroNumber, ItemList, Note } from '../../primitives';
import { useWidgetBadge } from '../hooks';
import type { WidgetProps } from '../types';
import { calendarDayLabel, timeRange } from './planningTime';

/** Core/Resgrid.Model/Dashboard/Widgets/Planning/ShiftSeatsWidgetData.cs */
export interface ShiftSeatsWidgetData {
  Enabled: boolean;
  CanView: boolean;
  Days: number;
  AlertCount: number;
  SeatsShort: number;
  ShiftDayCount: number;
  Items: Array<{
    AlertId: number;
    ShiftId: number;
    ShiftDayId: number;
    ShiftName?: string | null;
    /** Department-local "YYYY-MM-DD". */
    Day: string;
    StartUtc: string;
    EndUtc: string;
    Kind: 'position' | 'complement' | string;
    ShiftPositionId?: number | null;
    SeatName?: string | null;
    GroupName?: string | null;
    Required: number;
    Filled: number;
    Shortfall: number;
    Url: string;
  }>;
  AlertsUrl: string;
}

/** shifts.seats (shifts plan SM3, §4.5): open SM4 coverage alerts on SM3 seats (positions, minimum complements), soonest first. */
export default function ShiftSeatsWidget({ data, size, t, ctx }: WidgetProps<ShiftSeatsWidgetData>) {
  const k = 'W.shifts.seats.';
  useWidgetBadge(ctx, data.Enabled && data.CanView && data.SeatsShort > 0 ? data.SeatsShort : null);

  if (!data.Enabled) {
    return <EmptyState icon="fa-user-times" text={t(`${k}Disabled`)} />;
  }
  if (!data.CanView) {
    return <EmptyState icon="fa-users" text={t(`${k}NotScheduler`)} />;
  }
  if (data.AlertCount === 0 || data.Items.length === 0) {
    return <EmptyState icon="fa-check" text={t(`${k}Empty`)} linkText={t(`${k}ViewAll`)} href={data.AlertsUrl} />;
  }

  const items = size === 's' ? data.Items.slice(0, 2) : data.Items;
  const hidden = data.AlertCount - items.length;

  return (
    <>
      <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8, marginBottom: 6 }}>
        <HeroNumber value={ctx.format.number(data.SeatsShort, 0)} label={t(`${k}OpenSeats`)} size="md" />
        {size !== 's' ? <span className="rg-tag">{t(`${k}ShiftsAffected`, ctx.format.number(data.ShiftDayCount, 0))}</span> : null}
      </div>
      <ItemList
        items={items.map((item) => {
          const kind = item.Kind === 'complement' ? t(`${k}Complement`) : t(`${k}Position`);
          const day = calendarDayLabel(item.Day, t, ctx.format.timeZone, `${k}Today`, `${k}Tomorrow`);
          return {
            key: String(item.AlertId),
            icon: item.Kind === 'complement' ? 'fa-users' : 'fa-user-times',
            tone: 'bad' as const,
            title: item.SeatName || kind,
            href: item.Url,
            meta: [day, item.ShiftName || '—', size === 'l' ? timeRange(ctx.format, item.StartUtc, item.EndUtc) : null, item.GroupName]
              .filter(Boolean)
              .join(' · '),
            right: <span className="rg-tag">{t(`${k}Short`, ctx.format.number(item.Shortfall, 0))}</span>,
          };
        })}
      />
      <Note style={{ marginTop: 6 }}>
        <a href={data.AlertsUrl}>{hidden > 0 ? t(`${k}ViewAllMore`, ctx.format.number(hidden, 0)) : t(`${k}ViewAll`)}</a>
      </Note>
    </>
  );
}
