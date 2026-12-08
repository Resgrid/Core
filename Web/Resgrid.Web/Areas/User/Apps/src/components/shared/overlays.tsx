import { useEffect, useId, useRef, type KeyboardEvent, type MouseEvent as ReactMouseEvent, type ReactNode, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import './shared.css';

/*
 * Shared overlays (moved out of the dashboard's chrome/overlays.tsx for the Shifts workspace, shifts plan §5.1): a portal layer, the
 * focus trap and focus return, and a plain Dialog / ConfirmDialog whose button labels come from the caller (no dashboard i18n). The
 * dashboard keeps its own styled dialogs and imports FOCUSABLE, trapTab and useFocusReturn from here.
 */

/** Renders into document.body: a host inside a size container (container-type) would also contain position: fixed children. */
export function SharedLayer({ children }: { children: ReactNode }) {
  return createPortal(<div className="rg-shared-layer">{children}</div>, document.body);
}

export const FOCUSABLE =
  'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

/** Keeps Tab and Shift+Tab inside `container`. */
export function trapTab(event: KeyboardEvent, container: HTMLElement | null): void {
  if (event.key !== 'Tab' || !container) {
    return;
  }
  const items = Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE)).filter((item) => item.offsetParent !== null);
  if (items.length === 0) {
    return;
  }
  const first = items[0];
  const last = items[items.length - 1];
  if (event.shiftKey && document.activeElement === first) {
    event.preventDefault();
    last.focus();
  } else if (!event.shiftKey && document.activeElement === last) {
    event.preventDefault();
    first.focus();
  }
}

/** Keeps focus inside `container` while mounted and returns it to whatever had it before. */
export function useFocusReturn(container: RefObject<HTMLElement | null>, initialSelector?: string): void {
  useEffect(() => {
    const previous = document.activeElement as HTMLElement | null;
    const box = container.current;
    const initial =
      (initialSelector ? box?.querySelector<HTMLElement>(initialSelector) : null) ??
      box?.querySelector<HTMLElement>('[data-autofocus]') ??
      box?.querySelector<HTMLElement>(FOCUSABLE);
    initial?.focus();
    return () => {
      if (previous && previous.isConnected && typeof previous.focus === 'function') {
        previous.focus();
      }
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
}

export interface DialogProps {
  title: ReactNode;
  onClose: () => void;
  children: ReactNode;
  footer?: ReactNode;
  wide?: boolean;
  /** Accessible name of the corner close button; no button when empty. */
  closeLabel?: string;
}

export function Dialog({ title, onClose, children, footer, wide, closeLabel }: DialogProps) {
  const boxRef = useRef<HTMLDivElement | null>(null);
  const titleId = useId();
  useFocusReturn(boxRef);

  const onKeyDown = (event: KeyboardEvent) => {
    if (event.key === 'Escape') {
      event.stopPropagation();
      onClose();
      return;
    }
    trapTab(event, boxRef.current);
  };

  const onBackdrop = (event: ReactMouseEvent) => {
    if (event.target === event.currentTarget) {
      onClose();
    }
  };

  return (
    <SharedLayer>
      <div className="rg-sh-scrim" aria-hidden="true" />
      <div className="rg-sh-modal" role="dialog" aria-modal="true" aria-labelledby={titleId} onKeyDown={onKeyDown} onMouseDown={onBackdrop}>
        <div className={`rg-sh-modal-box${wide ? ' rg-sh-modal-wide' : ''}`} ref={boxRef}>
          <header>
            <span id={titleId}>{title}</span>
            {closeLabel ? (
              <button type="button" className="rg-sh-close" aria-label={closeLabel} title={closeLabel} onClick={onClose}>
                <i className="fa fa-times" aria-hidden="true" />
              </button>
            ) : null}
          </header>
          <div className="rg-sh-modal-body">{children}</div>
          {footer ? <footer>{footer}</footer> : null}
        </div>
      </div>
    </SharedLayer>
  );
}

export interface ConfirmDialogProps {
  title: string;
  message: ReactNode;
  confirmLabel: string;
  cancelLabel: string;
  danger?: boolean;
  onConfirm: () => void;
  onClose: () => void;
}

export function ConfirmDialog(props: ConfirmDialogProps) {
  return (
    <Dialog
      title={props.title}
      onClose={props.onClose}
      footer={
        <>
          <button type="button" className="btn btn-default btn-sm" onClick={props.onClose} data-autofocus>
            {props.cancelLabel}
          </button>
          <button type="button" className={`btn btn-sm ${props.danger ? 'btn-danger' : 'btn-primary'}`} onClick={props.onConfirm}>
            {props.confirmLabel}
          </button>
        </>
      }
    >
      <div className="rg-sh-modal-text">{props.message}</div>
    </Dialog>
  );
}
