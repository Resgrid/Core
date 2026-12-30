import { useEffect, useState } from 'react';
import { getPins } from './chatApi';
import { setPinned } from './chatActions';
import { formatRelativeDay } from './chatFormat';
import type { ChatMessageDto } from './types';
import { screenText } from '../../runtime/screenText';

interface PinsPanelProps {
  channelId: string;
  canModerate: boolean;
}

export default function PinsPanel({ channelId, canModerate }: PinsPanelProps) {
  const [pins, setPins] = useState<ChatMessageDto[]>([]);
  const [loading, setLoading] = useState(true);

  const load = () => {
    setLoading(true);
    getPins(channelId)
      .then(setPins)
      .catch(() => setPins([]))
      .finally(() => setLoading(false));
  };

  useEffect(load, [channelId]);

  if (loading) {
    return (
      <div className="rgchat-aside__section" aria-hidden="true">
        {[0, 1].map((index) => (
          <div key={index} className="rgchat-skeletonrow">
            <span className="rgchat-skeleton rgchat-skeleton--bubble" style={{ width: '88%' }} />
          </div>
        ))}
      </div>
    );
  }

  if (pins.length === 0) {
    return <div className="rgchat-aside__section rgchat-convo__sub">{screenText('Chat.NoPins', 'No pinned messages.')}</div>;
  }

  return (
    <div className="rgchat-aside__section">
      {pins.map((pin) => (
        <div key={pin.ChatMessageId} className="rgchat-bubble rgchat-pin">
          <div className="rgchat-msg__meta rgchat-pin__meta">
            <span className="rgchat-msg__author">{pin.SenderDisplayName ?? screenText('Chat.UnknownSender', 'Unknown')}</span>
            <span>{formatRelativeDay(pin.SentOn)}</span>
          </div>
          <div>{pin.Body}</div>
          {canModerate && (
            <button
              type="button"
              className="rgchat-thread-link"
              onClick={() => {
                void setPinned(pin, false);
                setPins((current) => current.filter((item) => item.ChatMessageId !== pin.ChatMessageId));
              }}
            >
              {screenText('Chat.Unpin', 'Unpin')}
            </button>
          )}
        </div>
      ))}
    </div>
  );
}
