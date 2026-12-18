import { useEffect, useRef, useState } from "react";

import { streamBoardCardEvents } from "@/api/board-stream";
import type { BoardCardEventDto } from "@/api/boards";

/**
 * Subscribe to a board card's live SSE timeline while its detail drawer is open.
 * Keeps the stream stable across parent re-renders via refs and advances the
 * resume cursor monotonically as either poll snapshots or SSE events arrive.
 */
export function useBoardCardEventStream(
  cardId: string | undefined,
  opts: {
    enabled: boolean;
    afterSequence: number;
    onEvent: (event: BoardCardEventDto) => void;
  },
): { live: boolean } {
  const { enabled, afterSequence, onEvent } = opts;
  const [live, setLive] = useState(false);

  const onEventRef = useRef(onEvent);
  const cursorRef = useRef(afterSequence);
  const prevCardIdRef = useRef<string | undefined>(cardId);

  useEffect(() => {
    onEventRef.current = onEvent;
  }, [onEvent]);

  useEffect(() => {
    if (prevCardIdRef.current !== cardId) {
      prevCardIdRef.current = cardId;
      cursorRef.current = afterSequence;
    } else if (afterSequence > cursorRef.current) {
      cursorRef.current = afterSequence;
    }
  }, [cardId, afterSequence]);

  useEffect(() => {
    if (!enabled || !cardId) {
      return undefined;
    }

    const controller = new AbortController();
    if (afterSequence > cursorRef.current) {
      cursorRef.current = afterSequence;
    }

    void streamBoardCardEvents(
      cardId,
      () => cursorRef.current,
      (ev) => {
        if (ev.sequence > cursorRef.current) {
          cursorRef.current = ev.sequence;
        }
        onEventRef.current(ev);
      },
      controller.signal,
      {
        onOpen: () => {
          if (!controller.signal.aborted) setLive(true);
        },
        onDisconnect: () => {
          if (!controller.signal.aborted) setLive(false);
        },
      },
    );

    return () => {
      controller.abort();
      setLive(false);
    };
    // Deliberately exclude `afterSequence`: advancing the cursor must not tear down
    // and reopen an already-open SSE stream; `cursorRef` supplies the latest sequence on reconnect.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [cardId, enabled]);

  return { live: enabled && Boolean(cardId) && live };
}
