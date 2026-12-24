import type { TypingEntry } from '../chatStore';
import { screenText } from '../../../runtime/screenText';

interface TypingRowProps {
  entries: TypingEntry[];
  botTyping?: boolean;
}

function describe(entries: TypingEntry[]): string {
  const names = entries.map((entry) => entry.displayName).filter((name) => name.length > 0);
  if (names.length === 0) {
    return screenText('Chat.TypingSomeone', 'Someone is typing');
  }
  if (names.length === 1) {
    return screenText('Chat.TypingOne', '{0} is typing', names[0]);
  }
  if (names.length === 2) {
    return screenText('Chat.TypingTwo', '{0} and {1} are typing', names[0], names[1]);
  }
  return screenText('Chat.TypingOthers', '{0} and {1} others are typing', names[0], names.length - 1);
}

export default function TypingRow({ entries, botTyping }: TypingRowProps) {
  const active = botTyping || entries.length > 0;
  return (
    <div className="rgchat-typing" aria-live="polite">
      {active && (
        <>
          <span className="rgchat-dots">
            <span />
            <span />
            <span />
          </span>{' '}
          {botTyping ? screenText('Chat.TypingAssistant', 'Assistant is typing') : describe(entries)}
        </>
      )}
    </div>
  );
}
