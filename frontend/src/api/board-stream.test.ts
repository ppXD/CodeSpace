import { afterEach, describe, expect, it, vi } from "vitest";

import type { BoardCardEventDto } from "@/api/boards";

import { parseEventFrame, streamBoardCardEvents } from "./board-stream";

function makeEvent(overrides: Partial<BoardCardEventDto> = {}): BoardCardEventDto {
  return {
    id: "ev-1",
    cardId: "card-1",
    sequence: 12,
    eventType: "Progress",
    actorType: "Agent",
    actorId: "u-1",
    actorNameSnapshot: "Local Agent",
    bodyMd: "Step 1 done",
    payloadJson: "{}",
    createdDate: "2026-12-17T00:00:00Z",
    ...overrides,
  };
}

describe("board-stream", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.useRealTimers();
    localStorage.clear();
  });

  it("parses valid single-line and multiline SSE data frames and ignores comment frames", () => {
    expect(parseEventFrame(": connected")).toBeNull();
    expect(parseEventFrame(": keepalive")).toBeNull();
    expect(parseEventFrame("event: Progress\ndata: not-json")).toBeNull();

    const ev = makeEvent();
    const singleLine = `id: 12\nevent: Progress\ndata: ${JSON.stringify(ev)}`;
    expect(parseEventFrame(singleLine)).toEqual(ev);

    // True multiline `data:` payload split across multiple SSE data lines.
    const prettyJson = JSON.stringify(ev, null, 2);
    const multiline = `id: 12\nevent: Progress\n${prettyJson.split("\n").map((l) => `data: ${l}`).join("\n")}`;
    expect(parseEventFrame(multiline)).toEqual(ev);
  });

  it("handles cross-chunk CRLF splits, sends X-Team-Id, ignores comments, and notifies open/disconnect", async () => {
    localStorage.setItem("codespace.activeTeamId", "team-42");
    const ev = makeEvent({ id: "ev-5", cardId: "card-9", sequence: 5, bodyMd: "Compiling..." });
    const encoder = new TextEncoder();

    // Split `\r\n\r\n` and JSON payload right across chunk boundaries.
    const raw = `: connected\r\n\r\nid: 5\r\nevent: Progress\r\ndata: ${JSON.stringify(ev)}\r\n\r\n`;
    const splitA = raw.indexOf("\r\n\r\n") + 1; // right between `\r` and `\n`
    const splitB = splitA + 25;
    const chunks = [
      encoder.encode(raw.slice(0, splitA)),
      encoder.encode(raw.slice(splitA, splitB)),
      encoder.encode(raw.slice(splitB)),
    ];
    let idx = 0;

    const mockFetch = vi.spyOn(globalThis, "fetch").mockResolvedValue({
      ok: true,
      status: 200,
      body: {
        getReader: () => ({
          read: async () => (idx < chunks.length ? { value: chunks[idx++], done: false } : { value: undefined, done: true }),
          cancel: async () => {},
        }),
      },
    } as unknown as Response);

    const received: BoardCardEventDto[] = [];
    const onOpen = vi.fn();
    const onDisconnect = vi.fn();
    await streamBoardCardEvents("card-9", () => 4, (e) => received.push(e), new AbortController().signal, { onOpen, onDisconnect });

    expect(mockFetch).toHaveBeenCalledTimes(1);
    const [url, init] = mockFetch.mock.calls[0];
    expect(String(url)).toContain("/api/board-cards/card-9/events/stream?after=4");
    const headers = init?.headers as Headers;
    expect(headers.get("X-Team-Id")).toBe("team-42");
    expect(headers.get("Accept")).toBe("text/event-stream");
    expect(onOpen).toHaveBeenCalledTimes(1);
    expect(onDisconnect).toHaveBeenCalledTimes(1);
    expect(received).toEqual([ev]);
  });

  it("reconnects across transient mid-stream errors and 503 responses with advanced cursor", async () => {
    vi.useFakeTimers();
    const encoder = new TextEncoder();
    const ev1 = makeEvent({ id: "ev-1", sequence: 10 });
    const ev2 = makeEvent({ id: "ev-2", sequence: 11 });

    let cursor = 9;
    let call = 0;
    const mockFetch = vi.spyOn(globalThis, "fetch").mockImplementation(async () => {
      call += 1;
      if (call === 1) {
        let step = 0;
        return {
          ok: true,
          status: 200,
          body: {
            getReader: () => ({
              read: async () => {
                step += 1;
                if (step === 1) return { value: encoder.encode(`id: 10\nevent: Progress\ndata: ${JSON.stringify(ev1)}\n\n`), done: false };
                throw new Error("network dropped");
              },
              cancel: async () => {},
            }),
          },
        } as unknown as Response;
      }
      if (call === 2) {
        // Rolling deploy transient 503 — must keep retrying because stream had previously opened.
        return { ok: false, status: 503, body: null } as unknown as Response;
      }
      let sent = false;
      return {
        ok: true,
        status: 200,
        body: {
          getReader: () => ({
            read: async () => {
              if (!sent) {
                sent = true;
                return { value: encoder.encode(`id: 11\nevent: Progress\ndata: ${JSON.stringify(ev2)}\n\n`), done: false };
              }
              return { value: undefined, done: true };
            },
            cancel: async () => {},
          }),
        },
      } as unknown as Response;
    });

    const received: BoardCardEventDto[] = [];
    const runPromise = streamBoardCardEvents(
      "card-1",
      () => cursor,
      (e) => {
        cursor = Math.max(cursor, e.sequence);
        received.push(e);
      },
      new AbortController().signal,
    );

    await vi.advanceTimersByTimeAsync(1500);
    await vi.advanceTimersByTimeAsync(3000);
    await runPromise;

    expect(mockFetch).toHaveBeenCalledTimes(3);
    expect(String(mockFetch.mock.calls[0][0])).toContain("?after=9");
    expect(String(mockFetch.mock.calls[1][0])).toContain("?after=10");
    expect(String(mockFetch.mock.calls[2][0])).toContain("?after=10");
    expect(received).toEqual([ev1, ev2]);
  });

  it("stops cleanly on 404 without hot-looping", async () => {
    const mockFetch = vi.spyOn(globalThis, "fetch").mockResolvedValue({
      ok: false,
      status: 404,
      body: null,
    } as unknown as Response);

    const onDisconnect = vi.fn();
    await streamBoardCardEvents("missing", () => 0, vi.fn(), new AbortController().signal, { onDisconnect });

    expect(mockFetch).toHaveBeenCalledTimes(1);
    expect(onDisconnect).toHaveBeenCalledTimes(1);
  });
});
