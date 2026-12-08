/*
 * The board's keyboard path (Shifts SM2, §5.3: "a keyboard-reachable cell grid as the primary interaction and drag-and-drop as an
 * accelerator"). PURE: maps a key on the grid to a reducer action; the component calls preventDefault when an action comes back.
 */
import type { BoardAction } from './boardReducer';

export interface KeyInput {
  key: string;
  ctrlKey?: boolean;
  metaKey?: boolean;
  altKey?: boolean;
  shiftKey?: boolean;
}

export interface KeyContext {
  /** A member is picked up (moving with the arrows chooses where it goes). */
  picking: boolean;
  /** The focused item is a member chip. */
  onMember: boolean;
  /** A change waits for its scope or a reason (a dialog has the keyboard). */
  dialogOpen: boolean;
  /** The last change can be taken back. */
  canUndo: boolean;
}

export function keyToAction(event: KeyInput, context: KeyContext): BoardAction | null {
  if (context.dialogOpen || event.altKey) {
    return null;
  }

  if ((event.ctrlKey || event.metaKey) && (event.key === 'z' || event.key === 'Z')) {
    return context.canUndo && !context.picking ? { type: 'undo' } : null;
  }

  if (event.ctrlKey || event.metaKey) {
    return null;
  }

  switch (event.key) {
    case 'ArrowUp':
      return { type: 'moveCursor', direction: 'up' };
    case 'ArrowDown':
      return { type: 'moveCursor', direction: 'down' };
    case 'ArrowLeft':
      return { type: 'moveCursor', direction: 'left' };
    case 'ArrowRight':
      return { type: 'moveCursor', direction: 'right' };
    case 'Home':
      return { type: 'moveCursor', direction: 'home' };
    case 'End':
      return { type: 'moveCursor', direction: 'end' };
    case 'Enter':
    case ' ':
    case 'Spacebar':
      if (context.picking) {
        return { type: 'drop' };
      }
      return context.onMember ? { type: 'pickAtCursor' } : null;
    case 'Escape':
    case 'Esc':
      return context.picking ? { type: 'cancel' } : null;
    case 'Delete':
    case 'Backspace':
      return !context.picking && context.onMember ? { type: 'requestRemove' } : null;
    default:
      return null;
  }
}
