import { act, renderHook } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import type { BoardCardStreamCallbacks } from "@/api/board-stream";
import type { BoardCardEventDto } from "@/api/boards";

interface StreamCall {
  cardId: string;
  getAfter: () => number;
  onEvent: (ev: BoardCardEventDto) => void;
  signal: AbortSignal;
  callbacks?: BoardCardStreamCallbacks;
}

const streamCalls: StreamCall[] = [];

vi.mock("@/api/board-stream", () => ({
  streamBoardCardEvents: (
    cardId: string,
    getAfter: () => number,
    onEvent: (ev: BoardCardEventDto) => void,
    signal: AbortSignal,
    callbacks?: BoardCardStreamCallbacks,
  ) => {
    streamCalls.push({ cardId, getAfter, onEvent, signal, callbacks });
    return new Promise<void>((resolve) => {
      signal.addEventListener("abort", () => resolve(), { once: true });
    });
  },
}));

import { useBoardCardEventStream } from "./use-board-card-stream";

function makeEvent(seq: number): BoardCardEventDto {
  return {
    id: `ev-${seq}`,
    cardId: "card-1",
    sequence: seq,
    eventType: "Progress",
    actorType: "Agent",
    actorId: null,
    actorNameSnapshot: "Codex",
    bodyMd: `Step ${seq}`,
    payloadJson: "{}",
    createdDate: "2026-12-17T00:00:00Z",
  };
}

describe("useBoardCardEventStream", () => {
  beforeEach(() => {
    streamCalls.length = 0;
  });

  it("opens once when enabled, keeps connection across cursor/callback updates, resets on card change, and aborts on unmount", () => {
    const firstHandler = vi.fn();
    const secondHandler = vi.fn();

    const { result, rerender, unmount } = renderHook(
      ({ cardId, enabled, afterSequence, onEvent }) =>
        useBoardCardEventStream(cardId, { enabled, afterSequence, onEvent }),
      {
        initialProps: {
          cardId: "card-1" as string | undefined,
          enabled: false,
          afterSequence: 5,
          onEvent: firstHandler,
        },
      },
    );

    expect(streamCalls.length).toBe(0);
    expect(result.current.live).toBe(false);

    // Enabling opens one SSE stream starting from cursor=5.
    rerender({ cardId: "card-1", enabled: true, afterSequence: 5, onEvent: firstHandler });
    expect(streamCalls.length).toBe(1);
    expect(streamCalls[0].cardId).toBe("card-1");
    expect(streamCalls[0].getAfter()).toBe(5);
    expect(streamCalls[0].signal.aborted).toBe(false);

    act(() => {
      streamCalls[0].callbacks?.onOpen?.();
    });
    expect(result.current.live).toBe(true);

    // Advancing afterSequence and swapping callback identity must NOT reconnect.
    rerender({ cardId: "card-1", enabled: true, afterSequence: 8, onEvent: secondHandler });
    expect(streamCalls.length).toBe(1);
    expect(streamCalls[0].getAfter()).toBe(8);

    // Incoming event advances cursor and invokes latest callback ref.
    act(() => {
      streamCalls[0].onEvent(makeEvent(9));
    });
    expect(firstHandler).not.toHaveBeenCalled();
    expect(secondHandler).toHaveBeenCalledTimes(1);
    expect(streamCalls[0].getAfter()).toBe(9);

    // Switching cardId aborts the old stream and opens a fresh stream with the new card's cursor.
    rerender({ cardId: "card-2", enabled: true, afterSequence: 2, onEvent: secondHandler });
    expect(streamCalls[0].signal.aborted).toBe(true);
    expect(streamCalls.length).toBe(2);
    expect(streamCalls[1].cardId).toBe("card-2");
    expect(streamCalls[1].getAfter()).toBe(2);

    // Unmount aborts the active stream cleanly.
    unmount();
    expect(streamCalls[1].signal.aborted).toBe(true);
  });
});
