import { EmptyState, KpiGrid } from '../../primitives';
import type { WidgetProps } from '../types';
import { toneIf } from './readinessShared';

/** Core/Resgrid.Model/Dashboard/Widgets/Readiness/FireProtectionWidgetData.cs */
export interface EquipmentDueWidgetData {
  Classes: number;
  DueSoon: number;
  Overdue: number;
  Failed: number;
}

const LIST_URL = '/User/AssetLifecycle';

/** equipment.due (Industrial ERT G11 MR1): extinguisher and site equipment service due soon, overdue and failed. */
export default function EquipmentDueWidget({ data, t, ctx }: WidgetProps<EquipmentDueWidgetData>) {
  const k = 'W.equipment.due.';
  if (!data.Classes) {
    return <EmptyState icon="fa-calendar-check-o" text={t(`${k}Empty`)} linkText={t(`${k}OpenList`)} href={LIST_URL} />;
  }
  return (
    <KpiGrid
      columns={3}
      items={[
        { value: ctx.format.number(data.DueSoon, 0), label: t(`${k}DueSoon`), tone: toneIf(data.DueSoon, 'warn'), href: LIST_URL },
        { value: ctx.format.number(data.Overdue, 0), label: t(`${k}Overdue`), tone: toneIf(data.Overdue, 'bad'), href: LIST_URL },
        { value: ctx.format.number(data.Failed, 0), label: t(`${k}Failed`), tone: toneIf(data.Failed, 'bad'), href: LIST_URL },
      ]}
    />
  );
}
