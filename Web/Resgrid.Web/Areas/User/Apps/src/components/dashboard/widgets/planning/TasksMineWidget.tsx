import { EmptyState, ItemList, Note } from '../../primitives';
import { useWidgetBadge } from '../hooks';
import type { WidgetProps } from '../types';

/** Core/Resgrid.Model/Dashboard/Widgets/Workforce/TasksWidgetData.cs */
export interface TasksMineItem {
  Id: string;
  Number?: string | null;
  Title?: string | null;
  /** DepartmentTaskStates 1–6. */
  State: number;
  /** DepartmentTaskPriorities 1–4. */
  Priority: number;
  DueOn?: string | null;
  Overdue: boolean;
  Unclaimed: boolean;
  CategoryName?: string | null;
  /** #rrggbb or null (validated by the provider). */
  CategoryColor?: string | null;
}

export interface TasksMineWidgetData {
  Open: number;
  Overdue: number;
  HasMore: boolean;
  ReadOnly: boolean;
  Items: TasksMineItem[];
}

const MINE_URL = '/User/Tasks';

function compact(size: string): boolean {
  return size === 'xs' || size === 's';
}

function join(...parts: Array<string | null | undefined | false>): string {
  return parts.filter((part): part is string => typeof part === 'string' && part.length > 0).join(' · ');
}

/** tasks.mine (Workforce Pro SM10): the member's open tasks, overdue first; unclaimed audience tasks say so. */
export default function TasksMineWidget({ data, size, t, ctx }: WidgetProps<TasksMineWidgetData>) {
  const k = 'W.tasks.mine.';
  useWidgetBadge(ctx, data.Overdue > 0 ? data.Overdue : null);

  if (!data.Open) {
    return <EmptyState icon="fa-check-square-o" text={t(`${k}Empty`)} linkText={t(`${k}OpenTasks`)} href={MINE_URL} />;
  }

  const items = compact(size) ? data.Items.slice(0, 3) : data.Items;
  return (
    <>
      <ItemList
        items={items.map((task) => ({
          key: task.Id,
          title: task.Title || task.Number || t(`${k}Untitled`),
          href: `/User/Tasks/View/${encodeURIComponent(task.Id)}`,
          meta: join(
            task.Number && task.Title ? task.Number : null,
            t(`${k}State${task.State}`),
            task.Priority >= 3 ? t(`${k}Priority${task.Priority}`) : null,
            task.Unclaimed ? t(`${k}Unclaimed`) : null,
            task.CategoryName,
          ),
          tone: task.Overdue ? 'bad' : task.State === 3 ? 'warn' : undefined,
          icon: task.Overdue || task.State === 3 ? undefined : 'fa-check-square-o',
          accentColor: task.CategoryColor || undefined,
          right: task.DueOn ? (
            <span className={task.Overdue ? undefined : 'rg-mu'}>
              {task.Overdue ? t(`${k}OverdueOn`, ctx.format.dateTime(task.DueOn)) : t(`${k}DueOn`, ctx.format.dateTime(task.DueOn))}
            </span>
          ) : null,
        }))}
      />
      {data.ReadOnly || data.HasMore || data.Items.length > items.length ? (
        <Note>
          {data.ReadOnly ? t(`${k}ReadOnly`) : ''}
          {data.ReadOnly && (data.HasMore || data.Items.length > items.length) ? ' · ' : ''}
          {data.HasMore || data.Items.length > items.length ? <a href={MINE_URL}>{t(`${k}SeeAll`)}</a> : null}
        </Note>
      ) : null}
    </>
  );
}
