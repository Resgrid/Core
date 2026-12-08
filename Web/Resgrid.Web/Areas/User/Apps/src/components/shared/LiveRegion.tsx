import { useCallback, useRef, useState, type ReactElement } from 'react';
import './shared.css';

/**
 * A polite live region for screen readers (keyboard paths on boards and lists announce each step). Returns the announce function and the
 * region element to render once. Repeating the same text still announces: the text is cleared and set again on the next frame.
 */
export function useAnnouncer(): [(text: string) => void, ReactElement] {
  const [text, setText] = useState('');
  const frame = useRef<number | null>(null);

  const announce = useCallback((next: string) => {
    if (frame.current !== null) {
      cancelAnimationFrame(frame.current);
    }
    setText('');
    frame.current = requestAnimationFrame(() => {
      frame.current = null;
      setText(next);
    });
  }, []);

  const region = (
    <div className="rg-sr-only" role="status" aria-live="polite" aria-atomic="true">
      {text}
    </div>
  );

  return [announce, region];
}

export default function LiveRegion({ text }: { text: string }) {
  return (
    <div className="rg-sr-only" role="status" aria-live="polite" aria-atomic="true">
      {text}
    </div>
  );
}
