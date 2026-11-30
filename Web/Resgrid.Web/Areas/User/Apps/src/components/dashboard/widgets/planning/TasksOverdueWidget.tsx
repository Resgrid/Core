import { EmptyState, KpiGrid, Note } from '../../primitives';
import type { Tone } from '../../primitives';
import { useWidgetBadge } from '../hooks';
import type { WidgetProps } from '../types';

/** Core/Resgrid.Model/Dashboard/Widgets/Workforce/TasksWidgetData.cs */
export interface TasksOverdueWidgetData {
  CanManage: boolean;
  SeatMissing: boolean;
  ReadOnly: boolean;
  Open: number;
  Overdue: number;
  Blocked: number;
  NeedsOwner: number;
  AwaitingVerification: number;
}

const BOARD_URL = '/User/Tasks/Board';

function toneIf(count: number, tone: Tone): Tone | undefined {
  return count > 0 ? tone : undefined;
}

/** tasks.overdue (Workforce Pro SM10, managers): the task board's counts, each drilling to the filtered board. */
export default function TasksOverdueWidget({ data, t, ctx }: WidgetProps<TasksOverdueWidgetData>) {
  const k = 'W.tasks.overdue.';
  useWidgetBadge(ctx, data.CanManage && data.Overdue > 0 ? data.Overdue : null);

  if (!data.CanManage) {
    const text = data.ReadOnly ? t(`${k}ReadOnly`) : data.SeatMissing ? t(`${k}SeatMissing`) : t(`${k}NotManager`);
    return <EmptyState icon="fa-lock" text={text} linkText={t(`${k}OpenTasks`)} href="/User/Tasks" />;
  }

  if (!data.Open && !data.AwaitingVerification) {
    return <EmptyState icon="fa-check-circle-o" text={t(`${k}Empty`)} linkText={t(`${k}OpenBoard`)} href={BOARD_URL} />;
  }

  return (
    <>
      <KpiGrid
        columns={2}
        items={[
          { value: ctx.format.number(data.Overdue, 0), label: t(`${k}Overdue`), tone: toneIf(data.Overdue, 'bad'), href: `${BOARD_URL}?overdue=true` },
          { value: ctx.format.number(data.Blocked, 0), label: t(`${k}Blocked`), tone: toneIf(data.Blocked, 'warn'), href: `${BOARD_URL}?state=3` },
          { value: ctx.format.number(data.NeedsOwner, 0), label: t(`${k}NeedsOwner`), tone: toneIf(data.NeedsOwner, 'warn'), href: `${BOARD_URL}?needsOwner=true` },
          { value: ctx.format.number(data.AwaitingVerification, 0), label: t(`${k}AwaitingVerification`), href: `${BOARD_URL}?awaitingVerification=true` },
        ]}
      />
      <Note>
        <a href={BOARD_URL}>{t(`${k}OpenCount`, data.Open)}</a>
      </Note>
    </>
  );
}
