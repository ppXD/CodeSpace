import type { BoardCardEventDto } from "@/api/boards";
import { applySessionHeaders } from "@/api/session";

const baseUrl = import.meta.env.VITE_API_URL ?? "";
const BASE_RECONNECT_MS = 1500;
const MAX_RECONNECT_MS = 15_000;

export interface BoardCardStreamCallbacks {
  onOpen?: () => void;
  onDisconnect?: () => void;
}

/**
 * Subscribe to a single board card's live timeline over Server-Sent Events
 * (`GET /api/board-cards/{cardId}/events/stream?after={seq}`). Uses `fetch` +
 * `ReadableStream` (matching `streamRunRecords`) because native `EventSource`
 * cannot send `Authorization` or `X-Team-Id` headers.
 *
 * Reconnects with `?after={lastSeenSequence}` using bounded exponential backoff
 * on transient mid-stream drops or 5xx responses; stops immediately on 4xx
 * (401/403/404), clean server close (e.g. card deleted / standing lapsed), or
 * AbortSignal cancellation. React Query polling remains the automatic fallback
 * whenever the stream is unavailable.
 */
export async function streamBoardCardEvents(
  cardId: string,
  getAfter: () => number,
  onEvent: (event: BoardCardEventDto) => void,
  signal: AbortSignal,
  callbacks?: BoardCardStreamCallbacks,
): Promise<void> {
  if (typeof fetch !== "function") return;

  let everOpened = false;
  let retryAttempt = 0;

  while (!signal.aborted) {
    let reader: ReadableStreamDefaultReader<Uint8Array> | null = null;
    try {
      const headers = new Headers({ Accept: "text/event-stream" });
      applySessionHeaders(headers);
      const teamId = readActiveTeamId();
      if (teamId) headers.set("X-Team-Id", teamId);

      const url = `${baseUrl}/api/board-cards/${encodeURIComponent(cardId)}/events/stream?after=${Math.max(0, getAfter())}`;
      const response = await fetch(url, { headers, signal, credentials: "include" });
      if (!response.ok || !response.body) {
        callbacks?.onDisconnect?.();
        const isTransientServerError = response.status >= 500;
        if (!everOpened || !isTransientServerError) return;
        const delayMs = Math.min(MAX_RECONNECT_MS, BASE_RECONNECT_MS * 2 ** retryAttempt);
        retryAttempt += 1;
        await waitAbortable(delayMs, signal);
        continue;
      }

      everOpened = true;
      retryAttempt = 0;
      callbacks?.onOpen?.();

      reader = response.body.getReader();
      const decoder = new TextDecoder();
      let buffer = "";

      while (true) {
        const { value, done } = await reader.read();
        if (done) {
          callbacks?.onDisconnect?.();
          return;
        }

        // Append before normalizing CRLF so `\r\n` split across chunk boundaries is collapsed cleanly.
        buffer = (buffer + decoder.decode(value, { stream: true })).replace(/\r\n/g, "\n");

        let boundary: number;
        while ((boundary = buffer.indexOf("\n\n")) >= 0) {
          const frame = buffer.slice(0, boundary);
          buffer = buffer.slice(boundary + 2);
          const parsed = parseEventFrame(frame);
          if (parsed) onEvent(parsed);
        }
      }
    } catch {
      callbacks?.onDisconnect?.();
      if (signal.aborted || !everOpened) return;
      const delayMs = Math.min(MAX_RECONNECT_MS, BASE_RECONNECT_MS * 2 ** retryAttempt);
      retryAttempt += 1;
      await waitAbortable(delayMs, signal);
    } finally {
      if (reader) {
        void reader.cancel?.().catch(() => {});
      }
    }
  }
}

/** Parse one SSE frame into a `BoardCardEventDto`; ignores keepalive/connected comments (`: ...`). */
export function parseEventFrame(frame: string): BoardCardEventDto | null {
  const dataLines: string[] = [];
  for (const rawLine of frame.split("\n")) {
    if (!rawLine || rawLine.startsWith(":")) continue;
    if (rawLine.startsWith("data:")) {
      dataLines.push(rawLine.slice(5).trimStart());
    }
  }
  if (dataLines.length === 0) return null;

  try {
    const parsed: unknown = JSON.parse(dataLines.join("\n"));
    if (!parsed || typeof parsed !== "object") return null;
    const candidate = parsed as Partial<BoardCardEventDto>;
    if (typeof candidate.id !== "string" || typeof candidate.eventType !== "string") return null;
    return candidate as BoardCardEventDto;
  } catch {
    return null;
  }
}

function readActiveTeamId(): string | null {
  try {
    return typeof localStorage !== "undefined" ? localStorage.getItem("codespace.activeTeamId") : null;
  } catch {
    return null;
  }
}

function waitAbortable(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    if (signal.aborted) {
      resolve();
      return;
    }
    const timer = setTimeout(() => {
      signal.removeEventListener("abort", onAbort);
      resolve();
    }, ms);
    const onAbort = () => {
      clearTimeout(timer);
      resolve();
    };
    signal.addEventListener("abort", onAbort, { once: true });
  });
}
