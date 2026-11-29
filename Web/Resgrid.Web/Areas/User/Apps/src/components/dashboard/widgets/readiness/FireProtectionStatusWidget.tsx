import { EmptyState, KpiGrid, Note } from '../../primitives';
import type { WidgetProps } from '../types';
import { toneIf } from './readinessShared';

/** Core/Resgrid.Model/Dashboard/Widgets/Readiness/FireProtectionWidgetData.cs */
export interface FireProtectionStatusWidgetData {
  ActiveImpairments: number;
  ImpairedSystems: number;
  NeedsMeasure: number;
  OverThreshold: number;
  ActiveWatches: number;
  OverdueWatches: number;
  WatchesWithoutWatcher: number;
  MyWatches: number;
}

const BOARD_URL = '/User/FireProtection';

/** fireProtection.status (Industrial ERT G11 MR1): impaired systems and fire watches in progress. */
export default function FireProtectionStatusWidget({ data, t, ctx }: WidgetProps<FireProtectionStatusWidgetData>) {
  const k = 'W.fireProtection.status.';
  // A suspended impairment can still need a measure: keep that warning visible rather than the empty state.
  if (!data.ActiveImpairments && !data.ActiveWatches && !data.NeedsMeasure) {
    return <EmptyState icon="fa-fire-extinguisher" text={t(`${k}Empty`)} linkText={t(`${k}OpenBoard`)} href={BOARD_URL} />;
  }
  return (
    <>
      <KpiGrid
        columns={2}
        items={[
          { value: ctx.format.number(data.ImpairedSystems, 0), label: t(`${k}ImpairedSystems`), href: BOARD_URL },
          { value: ctx.format.number(data.NeedsMeasure, 0), label: t(`${k}NeedsMeasure`), tone: toneIf(data.NeedsMeasure, 'bad'), href: BOARD_URL },
          { value: ctx.format.number(data.ActiveWatches, 0), label: t(`${k}ActiveWatches`), href: BOARD_URL },
          { value: ctx.format.number(data.OverdueWatches, 0), label: t(`${k}OverdueWatches`), tone: toneIf(data.OverdueWatches, 'bad'), href: BOARD_URL },
        ]}
      />
      {data.WatchesWithoutWatcher > 0 || data.MyWatches > 0 ? (
        <Note>
          {data.WatchesWithoutWatcher > 0 ? t(`${k}NoWatcher`, data.WatchesWithoutWatcher) : ''}
          {data.WatchesWithoutWatcher > 0 && data.MyWatches > 0 ? ' · ' : ''}
          {data.MyWatches > 0 ? <a href={BOARD_URL}>{t(`${k}Mine`, data.MyWatches)}</a> : null}
        </Note>
      ) : null}
    </>
  );
}
