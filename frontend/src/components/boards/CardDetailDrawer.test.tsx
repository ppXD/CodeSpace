import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import type { ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type { BoardCardDto, BoardCardEventDto } from "@/api/boards";
import { ApiError } from "@/api/request";

// Stub the board detail query, permissions, mutations, and SSE stream so the test controls card/live event state directly.
const detailRefetch = vi.fn();
const dispatchCardMutate = vi.fn();
const closeCardDispatchMutate = vi.fn();
const confirmCardReviewMutate = vi.fn();
const returnCardReviewMutate = vi.fn();
const updateCardMutate = vi.fn();
const archiveCardMutate = vi.fn();
const openCardPullRequestMutate = vi.fn();
const openCardPullRequestState = { isPending: false };
const permissionsState = { canWrite: true };
const detailState: {
  data?: { card: BoardCardDto; timeline: BoardCardEventDto[] };
  error: unknown;
  isLoading: boolean;
  refetch: typeof detailRefetch;
} = {
  data: undefined,
  error: null,
  isLoading: false,
  refetch: detailRefetch,
};

let capturedStreamOnEvent: ((ev: BoardCardEventDto) => void) | null = null;
let mockStreamLive = false;

vi.mock("@/hooks/use-boards", () => ({
  useBoardCardDetail: () => detailState,
  useBoardMutations: () => ({
    dispatchCard: { mutateAsync: dispatchCardMutate, isPending: false },
    closeCardDispatch: { mutateAsync: closeCardDispatchMutate, isPending: false },
    confirmCardReview: { mutateAsync: confirmCardReviewMutate, isPending: false },
    returnCardReview: { mutateAsync: returnCardReviewMutate, isPending: false },
    updateCard: { mutateAsync: updateCardMutate, isPending: false },
    archiveCard: { mutateAsync: archiveCardMutate, isPending: false },
    openCardPullRequest: { mutateAsync: openCardPullRequestMutate, isPending: openCardPullRequestState.isPending },
    createAndDispatchCard: { mutateAsync: vi.fn(), isPending: false },
  }),
}));

vi.mock("@/hooks/use-team-management", () => ({
  TeamPermissions: { BoardsWrite: "boards.write" },
  useTeamPermissions: () => ({
    can: (perm: string) => perm === "boards.write" && permissionsState.canWrite,
  }),
}));

vi.mock("@/hooks/use-team-members", () => ({
  useTeamMembers: () => ({
    data: [{ userId: "u-1", name: "Alice", email: "alice@example.com", avatarUrl: null, isBot: false, role: "Admin", joinedAt: null }],
    isLoading: false,
    isError: false,
    error: null,
    refetch: vi.fn(),
  }),
}));

vi.mock("@/api/agentInstances", () => ({
  agentInstancesApi: {
    listInstances: vi.fn().mockResolvedValue({ items: [], nextCursor: null }),
  },
}));

vi.mock("@/hooks/use-board-card-stream", () => ({
  useBoardCardEventStream: (
    _cardId: string | undefined,
    opts: { enabled: boolean; afterSequence: number; onEvent: (ev: BoardCardEventDto) => void },
  ) => {
    capturedStreamOnEvent = opts.enabled ? opts.onEvent : null;
    return { live: opts.enabled && mockStreamLive };
  },
}));

import { CardDetailDrawer } from "./CardDetailDrawer";
import { makeCard as makeDispatchCard } from "./dispatchTestFixtures";

function renderDrawer(ui: ReactNode) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } });
  return render(<QueryClientProvider client={qc}>{ui}</QueryClientProvider>);
}

function makeCard(overrides: Partial<BoardCardDto> = {}): BoardCardDto {
  return makeDispatchCard({
    cardNumber: 7,
    title: "Review me",
    status: "PendingReview",
    labels: [],
    createdDate: "2026-01-01T00:00:00Z",
    lastModifiedDate: "2026-01-01T00:00:00Z",
    ...overrides,
  });
}

describe("CardDetailDrawer", () => {
  beforeEach(() => {
    permissionsState.canWrite = true;
    detailState.data = { card: makeCard(), timeline: [] };
    detailState.error = null;
    detailState.isLoading = false;
    detailRefetch.mockReset();
    dispatchCardMutate.mockReset();
    closeCardDispatchMutate.mockReset();
    confirmCardReviewMutate.mockReset();
    returnCardReviewMutate.mockReset();
    updateCardMutate.mockReset();
    archiveCardMutate.mockReset();
    openCardPullRequestMutate.mockReset();
    openCardPullRequestState.isPending = false;
    capturedStreamOnEvent = null;
    mockStreamLive = false;
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("shows a not-found state with a Close button when the card query 404s", () => {
    detailState.data = undefined;
    detailState.error = new ApiError(404, "not_found", "Card not found");
    const onClose = vi.fn();
    render(<CardDetailDrawer cardId="card-1" onClose={onClose} />);

    expect(screen.getByText("Card not found")).toBeInTheDocument();
    fireEvent.click(screen.getByText("Close", { selector: "button" }));
    expect(onClose).toHaveBeenCalled();
  });

  it("stays strictly read-only for viewers with no status, archive or comment controls on web", () => {
    permissionsState.canWrite = false;
    renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);

    expect(screen.getByText("Review me")).toBeInTheDocument();
    expect(screen.getByText(/Read-only · managed by workflows & agents/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Confirm done/ })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Return to queue|Revoke lease/ })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Archive|Restore/ })).not.toBeInTheDocument();
    expect(screen.queryByPlaceholderText(/Add a comment/)).not.toBeInTheDocument();
  });

  it("renders the description as markdown with typography, safe external links and no unsafe anchors", () => {
    detailState.data = {
      card: makeCard({
        descriptionMd: "## Goals\n\n- first item\n- second item\n\n[docs](https://example.com/docs) and [bad](javascript:alert(1))",
      }),
      timeline: [],
    };
    render(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);

    const heading = screen.getByRole("heading", { level: 2, name: "Goals" });
    expect(heading.closest(".prd-markdown")).not.toBeNull();
    expect(screen.getAllByRole("listitem").map((li) => li.textContent)).toEqual(["first item", "second item"]);

    const link = screen.getByRole("link", { name: "docs" });
    expect(link).toHaveAttribute("href", "https://example.com/docs");
    expect(link).toHaveAttribute("target", "_blank");
    expect(link).toHaveAttribute("rel", "noopener noreferrer");

    expect(screen.getByText("bad")).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "bad" })).not.toBeInTheDocument();
  });

  it("only links http(s) PR and source URLs", () => {
    detailState.data = {
      card: makeCard({ prUrl: "javascript:alert(1)", sourceUrl: "https://tracker.example/1", sourceType: "issue", sourceId: "1" }),
      timeline: [],
    };
    render(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);

    expect(screen.getByText("javascript:alert(1)").closest("a")).toBeNull();
    const source = screen.getByRole("link", { name: "issue #1" });
    expect(source).toHaveAttribute("rel", "noopener noreferrer");
  });

  it("renders timeline bodies as markdown and describes status changes", () => {
    detailState.data = {
      card: makeCard(),
      timeline: [
        makeEvent({ id: "e1", eventType: "StatusChanged", payloadJson: JSON.stringify({ from: "InProgress", to: "PendingReview" }) }),
        makeEvent({ id: "e2", eventType: "StatusChanged", payloadJson: "not json" }),
        makeEvent({ id: "e3", eventType: "Commented", bodyMd: "Looks **good**" }),
      ],
    };
    render(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);

    expect(screen.getByText(/· moved to Pending review$/)).toBeInTheDocument();
    expect(screen.getByText(/· changed status$/)).toBeInTheDocument();
    expect(screen.getByText("good").tagName).toBe("STRONG");
  });

  it("streams live agent progress events into the open drawer, shows Live status, and refreshes on card transitions", () => {
    mockStreamLive = true;
    const onSeen = vi.fn();
    detailState.data = {
      card: makeCard({ status: "InProgress", lastAgentName: "Codex Local Agent", latestEventSequence: 2 }),
      timeline: [
        makeEvent({ id: "e1", sequence: 1, eventType: "Created", actorType: "Workflow", actorNameSnapshot: "Workflow" }),
        makeEvent({ id: "e2", sequence: 2, eventType: "Leased", actorType: "Agent", actorNameSnapshot: "Codex Local Agent" }),
      ],
    };

    render(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} onSeenSequence={onSeen} />);

    expect(screen.getByText("Live")).toBeInTheDocument();
    expect(screen.getAllByText("Codex Local Agent").length).toBeGreaterThanOrEqual(1);
    expect(onSeen).toHaveBeenCalledWith("card-1", 2);

    // Stream a live Progress event from SSE without reopening the drawer.
    act(() => {
      capturedStreamOnEvent?.(makeEvent({
        id: "e3",
        sequence: 3,
        eventType: "Progress",
        actorType: "Agent",
        actorNameSnapshot: "Codex Local Agent",
        bodyMd: "Running **integration tests**...",
        payloadJson: JSON.stringify({ phase: "testing", percent: 75 }),
      }));
    });

    expect(screen.getByText("Timeline (3)")).toBeInTheDocument();
    expect(screen.getByText("testing")).toBeInTheDocument();
    expect(screen.getByText("75%")).toBeInTheDocument();
    expect(screen.getByText("integration tests").tagName).toBe("STRONG");
    expect(onSeen).toHaveBeenCalledWith("card-1", 3);
    expect(detailRefetch).not.toHaveBeenCalled();

    // A Delivered event changes card status/PR metadata, so it triggers a detail refetch.
    act(() => {
      capturedStreamOnEvent?.(makeEvent({
        id: "e4",
        sequence: 4,
        eventType: "Delivered",
        actorType: "Agent",
        actorNameSnapshot: "Codex Local Agent",
        bodyMd: "PR #99 ready",
      }));
    });

    expect(screen.getByText("Timeline (4)")).toBeInTheDocument();
    expect(detailRefetch).toHaveBeenCalledTimes(1);
  });

  it("disables SSE for archived cards, shows queued target on reworked PendingDispatch cards, and neutralizes unsafe links in Progress", () => {
    mockStreamLive = true;

    // 1. Archived card must not open SSE stream or show Live pill.
    detailState.data = {
      card: makeCard({ archivedAt: "2026-12-17T01:00:00Z", status: "Done", lastAgentName: "OldBot" }),
      timeline: [],
    };
    const { rerender } = render(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    expect(capturedStreamOnEvent).toBeNull();
    expect(screen.queryByText("Live")).not.toBeInTheDocument();

    // 2. Reworked PendingDispatch card with stale lastAgentName must show current queued target (Bob's agent), not OldBot.
    detailState.data = {
      card: makeCard({
        status: "PendingDispatch",
        assigneeUserName: "Bob",
        lastAgentName: "OldBot",
        activeLease: null,
        archivedAt: null,
      }),
      timeline: [],
    };
    rerender(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    expect(screen.getByText("Bob's agent")).toBeInTheDocument();
    expect(screen.queryByText("OldBot")).not.toBeInTheDocument();

    // 3. Progress event with unsafe javascript: link must render as plain text, not an anchor; scrolled-up view shows New updates button.
    const body = document.querySelector(".brd-drawer-body") as HTMLDivElement;
    Object.defineProperty(body, "scrollHeight", { configurable: true, value: 1200 });
    Object.defineProperty(body, "clientHeight", { configurable: true, value: 400 });
    Object.defineProperty(body, "scrollTop", { configurable: true, writable: true, value: 0 });

    act(() => {
      capturedStreamOnEvent?.(makeEvent({
        id: "e-unsafe",
        sequence: 9,
        eventType: "Progress",
        actorType: "Agent",
        actorNameSnapshot: "Codex Local Agent",
        bodyMd: "Check [bad](javascript:alert(1))",
        payloadJson: JSON.stringify({ phase: "audit", percent: 50 }),
      }));
    });

    expect(screen.getByText("bad")).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "bad" })).not.toBeInTheDocument();
    const jumpBtn = screen.getByRole("button", { name: /New updates/ });
    fireEvent.click(jumpBtn);
    expect(screen.queryByRole("button", { name: /New updates/ })).not.toBeInTheDocument();
  });

  it("formats WP5 dispatch lifecycle events and triggers detail refetch when streamed over SSE", () => {
    mockStreamLive = true;
    detailState.data = {
      card: makeCard({ status: "PendingDispatch", latestEventSequence: 1 }),
      timeline: [
        makeEvent({ id: "e-disp-1", sequence: 1, eventType: "Dispatched", actorType: "User", actorNameSnapshot: "Alice" }),
      ],
    };

    render(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    expect(screen.getByText(/· dispatched the card$/)).toBeInTheDocument();

    act(() => {
      capturedStreamOnEvent?.(makeEvent({
        id: "e-disp-2",
        sequence: 2,
        eventType: "DispatchExpired",
        actorType: "System",
        actorNameSnapshot: "System",
      }));
      capturedStreamOnEvent?.(makeEvent({
        id: "e-disp-3",
        sequence: 3,
        eventType: "DispatchClosed",
        actorType: "User",
        actorNameSnapshot: "Alice",
      }));
    });

    expect(screen.getByText(/Dispatch expired — re-dispatch required$/)).toBeInTheDocument();
    expect(screen.getByText(/· closed dispatch$/)).toBeInTheDocument();
    expect(detailRefetch).toHaveBeenCalledTimes(2);
  });

  it.each(["Failed", "Cancelled", "ForceReleased", "ReleasedBeforeStart", "PullRequestOpened"])(
    "refreshes the card when a %s event arrives over SSE",
    (eventType) => {
      mockStreamLive = true;
      detailState.data = {
        card: makeCard({
          status: "PendingDispatch",
          dispatchManaged: true,
          currentExecutionRequestId: "req-live",
          assignmentRevision: 2,
          latestEventSequence: 1,
        }),
        timeline: [
          makeEvent({ id: "e0", sequence: 1, eventType: "Dispatched", actorType: "User", actorNameSnapshot: "Alice" }),
        ],
      };

      render(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
      expect(capturedStreamOnEvent).not.toBeNull();

      // These closing events release the card back to PendingDispatch, so the row-level dispatch
      // state changes and the drawer must refetch instead of only appending a timeline entry.
      act(() => {
        capturedStreamOnEvent?.(makeEvent({
          id: `e-${eventType}`,
          sequence: 2,
          eventType,
          actorType: "System",
          actorNameSnapshot: "WP5",
          payloadJson: JSON.stringify({ reason: `${eventType} over SSE` }),
        }));
      });

      expect(detailRefetch).toHaveBeenCalledTimes(1);
      expect(screen.getByText("Timeline (2)")).toBeInTheDocument();
    },
  );

  it("shows the assigned Builtin snapshot in the agent row and dispatch target", () => {
    detailState.data = {
      card: makeCard({
        status: "PendingDispatch", dispatchManaged: true, currentExecutionRequestId: "req-1",
        dispatchMode: "Builtin", agentDefinitionId: "a1", agentDefinitionName: "API Reviewer",
      }),
      timeline: [],
    };
    renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    expect(screen.getAllByText("API Reviewer")).toHaveLength(2);
    expect(screen.queryByText("Builtin agent")).not.toBeInTheDocument();
  });

  it("renders WP5 dispatch banner with mode, target, real instance route link, run ID reference, and automatic deadline expiration", () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2026-12-18T10:00:00Z"));
    const onNavInstance = vi.fn();

    detailState.data = {
      card: makeCard({
        status: "PendingDispatch",
        dispatchManaged: true,
        currentExecutionRequestId: "req-42",
        assignmentRevision: 3,
        dispatchMode: "Instance",
        targetAgentInstanceId: "inst-abc",
        targetAgentInstanceName: "Alice MacBook",
        dispatchDeadlineAt: "2026-12-18T10:00:10Z",
        currentAgentRunId: "99999999-8888-4777-8666-555555555555",
      }),
      timeline: [],
    };

    renderDrawer(
      <CardDetailDrawer
        cardId="card-1"
        teamSlug="acme"
        onNavigateToInstance={onNavInstance}
        onClose={vi.fn()}
      />,
    );

    expect(screen.getByText(/WP5 dispatch · Awaiting claim/)).toBeInTheDocument();
    expect(screen.getByText("Rev #3")).toBeInTheDocument();
    expect(screen.getByText("Instance")).toBeInTheDocument();
    expect(screen.getByText("99999999-8888-4777-8666-555555555555")).toBeInTheDocument();

    // The single agent-run link targets the dedicated agent-run route, never the workflow Run number route.
    const runLink = screen.getByRole("link", { name: /View agent run/i });
    expect(runLink.getAttribute("href")).toBe("/teams/acme/agents/runs/99999999-8888-4777-8666-555555555555");
    expect(runLink.getAttribute("href")).not.toBe("/teams/acme/runs/99999999-8888-4777-8666-555555555555");
    expect(screen.getByRole("link", { name: /View instance/i }).getAttribute("href")).toBe(
      "/teams/acme/agents/instances/inst-abc",
    );
    fireEvent.click(screen.getByRole("link", { name: /View instance/i }));
    expect(onNavInstance).toHaveBeenCalledWith("inst-abc");

    // Before deadline: Close dispatch is available, Re-dispatch is not yet shown.
    expect(screen.getByRole("button", { name: "Close dispatch" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Re-dispatch" })).not.toBeInTheDocument();

    // Advance past 10:00:10Z -> drawer flips automatically to Dispatch expired and exposes Re-dispatch!
    act(() => {
      vi.advanceTimersByTime(12_000);
    });
    expect(screen.getAllByText(/Dispatch expired — re-dispatch required/).length).toBeGreaterThanOrEqual(1);
    expect(screen.getByText(/Dispatch deadline expired without a claim/i)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Re-dispatch" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Close dispatch" })).toBeInTheDocument();
  });

  it("gates dispatch actions by BoardsWrite permission, hides them on archived/Done cards, and keeps status/archive/comment read-only", () => {
    const onClose = vi.fn();
    detailState.data = {
      card: makeCard({ status: "PendingDispatch", dispatchManaged: false, currentExecutionRequestId: null }),
      timeline: [],
    };

    // 1. Writer on actionable PendingDispatch card sees Dispatch + truthful subtitle, still zero status/archive/comment controls.
    const { rerender } = renderDrawer(<CardDetailDrawer cardId="card-1" onClose={onClose} />);
    expect(screen.getByText(/Card actions available/i)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Dispatch" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Edit" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Archive" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Confirm done|Restore/ })).not.toBeInTheDocument();
    expect(screen.queryByPlaceholderText(/Add a comment/)).not.toBeInTheDocument();

    // Opening Dispatch modal layers Escape cleanly: first Escape closes modal only, drawer stays open.
    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));
    expect(screen.getByRole("dialog", { name: "Dispatch #7" })).toBeInTheDocument();
    fireEvent.keyDown(window, { key: "Escape" });
    expect(screen.queryByRole("dialog", { name: "Dispatch #7" })).toBeNull();
    expect(onClose).not.toHaveBeenCalled();

    // 2. Viewer sees strictly read-only subtitle and ZERO dispatch controls.
    permissionsState.canWrite = false;
    rerender(
      <QueryClientProvider client={new QueryClient()}>
        <CardDetailDrawer cardId="card-1" onClose={onClose} />
      </QueryClientProvider>,
    );
    expect(screen.getByText(/Read-only · managed by workflows & agents/)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Dispatch|Close dispatch/i })).not.toBeInTheDocument();

    // 3. Writer on archived or Done card sees ZERO dispatch controls.
    permissionsState.canWrite = true;
    detailState.data = {
      card: makeCard({ status: "Done", dispatchManaged: true, currentExecutionRequestId: "req-1" }),
      timeline: [],
    };
    rerender(
      <QueryClientProvider client={new QueryClient()}>
        <CardDetailDrawer cardId="card-1" onClose={onClose} />
      </QueryClientProvider>,
    );
    expect(screen.queryByRole("button", { name: /Dispatch|Close dispatch/i })).not.toBeInTheDocument();

    detailState.data = {
      card: makeCard({ status: "PendingDispatch", archivedAt: "2026-12-18T00:00:00Z", dispatchManaged: true, currentExecutionRequestId: "req-1" }),
      timeline: [],
    };
    rerender(
      <QueryClientProvider client={new QueryClient()}>
        <CardDetailDrawer cardId="card-1" onClose={onClose} />
      </QueryClientProvider>,
    );
    expect(screen.queryByRole("button", { name: /Dispatch|Close dispatch/i })).not.toBeInTheDocument();
  });

  it("shows clipboard feedback only on real writeText success and warns to copy manually when unavailable or rejected", async () => {
    const originalClipboard = Object.getOwnPropertyDescriptor(navigator, "clipboard");
    detailState.data = {
      card: makeCard({
        status: "InProgress",
        dispatchManaged: true,
        currentExecutionRequestId: "req-99",
        dispatchMode: "Builtin",
        currentAgentRunId: "12345678-1234-4123-8123-1234567890ab",
      }),
      timeline: [],
    };

    try {
      // 1. Missing navigator.clipboard must NOT report Copied and must prompt manual copy.
      Object.defineProperty(navigator, "clipboard", { configurable: true, value: undefined });
      const { unmount } = renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
      fireEvent.click(screen.getByRole("button", { name: "Copy agent run ID" }));
      expect(await screen.findByText(/Clipboard unavailable — copy manually/i)).toBeInTheDocument();
      expect(screen.queryByText("Copied")).not.toBeInTheDocument();
      unmount();

      // 2. Rejected writeText must NOT report Copied and must prompt manual copy.
      const rejectWriteText = vi.fn().mockRejectedValueOnce(new Error("Permission denied"));
      Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText: rejectWriteText } });
      const second = renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
      fireEvent.click(screen.getByRole("button", { name: "Copy agent run ID" }));
      expect(await screen.findByText(/Clipboard unavailable — copy manually/i)).toBeInTheDocument();
      expect(rejectWriteText).toHaveBeenCalledWith("12345678-1234-4123-8123-1234567890ab");
      expect(screen.queryByText("Copied")).not.toBeInTheDocument();
      second.unmount();

      // 3. Resolved writeText reports Copied without showing failure notice.
      const okWriteText = vi.fn().mockResolvedValueOnce(undefined);
      Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText: okWriteText } });
      renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
      fireEvent.click(screen.getByRole("button", { name: "Copy agent run ID" }));
      expect(await screen.findByText("Copied")).toBeInTheDocument();
      expect(okWriteText).toHaveBeenCalledWith("12345678-1234-4123-8123-1234567890ab");
      expect(screen.queryByText(/Clipboard unavailable/i)).not.toBeInTheDocument();
    } finally {
      if (originalClipboard) {
        Object.defineProperty(navigator, "clipboard", originalClipboard);
      } else {
        Object.defineProperty(navigator, "clipboard", { configurable: true, value: undefined });
      }
    }
  });

  it("confirms or returns a PendingReview delivery with assignment revision and deliveredAt guards", async () => {
    const reviewCard = makeCard({
      status: "PendingReview",
      assignmentRevision: 4,
      deliveredAt: "2026-12-18T01:00:00Z",
      deliverySummary: "Implemented and verified",
      prUrl: null,
    });
    detailState.data = { card: reviewCard, timeline: [] };
    confirmCardReviewMutate.mockResolvedValueOnce({
      card: { ...reviewCard, status: "Done" },
      previousStatus: "PendingReview",
      alreadyCompleted: false,
    });
    returnCardReviewMutate.mockResolvedValueOnce({
      card: { ...reviewCard, status: "PendingDispatch" },
      previousStatus: "PendingReview",
      alreadyReturned: false,
    });

    renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole("button", { name: "Confirm done" }));
    const confirmDialog = screen.getByRole("dialog", { name: /Confirm completion #7/i });
    fireEvent.click(within(confirmDialog).getByRole("button", { name: "Confirm done" }));
    await waitFor(() => {
      expect(confirmCardReviewMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: { expectedAssignmentRevision: 4, expectedDeliveredAt: "2026-12-18T01:00:00Z" },
      });
    });
    expect(screen.queryByRole("dialog", { name: /Confirm completion #7/i })).toBeNull();
    expect(detailRefetch).toHaveBeenCalled();

    fireEvent.click(screen.getByRole("button", { name: "Return to Pending dispatch" }));
    const returnDialog = screen.getByRole("dialog", { name: /Return to Pending dispatch #7/i });
    // The reason field must be editable for a healthy pending-review card (only a blocked card disables it).
    const reasonField = within(returnDialog).getByLabelText(/Return reason/i) as HTMLTextAreaElement;
    expect(reasonField.disabled).toBe(false);
    const returnSubmit = within(returnDialog).getByRole("button", { name: "Return to Pending dispatch" }) as HTMLButtonElement;
    expect(returnSubmit.disabled).toBe(true);
    fireEvent.change(within(returnDialog).getByLabelText(/Return reason/i), { target: { value: "  Needs regression test  " } });
    expect(returnSubmit.disabled).toBe(false);
    fireEvent.click(returnSubmit);
    await waitFor(() => {
      expect(returnCardReviewMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          expectedAssignmentRevision: 4,
          expectedDeliveredAt: "2026-12-18T01:00:00Z",
          reason: "Needs regression test",
        },
      });
    });
  });

  it("shows card owner separately from the dispatch target and links every agent run to agent-run details", () => {
    const onNavRun = vi.fn();
    detailState.data = {
      card: makeCard({
        status: "PendingDispatch",
        dispatchManaged: true,
        currentExecutionRequestId: null,
        assignmentRevision: 2,
        dispatchMode: "Member",
        assigneeUserId: "u-alice",
        assigneeUserName: "Alice",
        targetAssigneeUserId: "u-bob",
        targetAssigneeUserName: "Bob",
        lastAgentRunId: "run-last",
        dispatchClosedReason: "Failed",
      }),
      timeline: [
        makeEvent({
          id: "e-run-1",
          sequence: 1,
          eventType: "Dispatched",
          payloadJson: JSON.stringify({ agentRunId: "run-1" }),
          createdDate: "2026-12-18T00:00:00Z",
        }),
        makeEvent({
          id: "e-run-2",
          sequence: 2,
          eventType: "Failed",
          payloadJson: JSON.stringify({ agentRunId: "run-2", outcome: "blocked", reason: "Missing API key" }),
          bodyMd: "Missing API key",
          createdDate: "2026-12-18T00:01:00Z",
        }),
      ],
    };

    renderDrawer(
      <CardDetailDrawer
        cardId="card-1"
        teamSlug="acme"
        onNavigateToAgentRun={onNavRun}
        onClose={vi.fn()}
      />,
    );

    expect(within(screen.getByText("Card owner").parentElement!).getByText("Alice")).toBeInTheDocument();
    expect(screen.getAllByText("Bob").length).toBeGreaterThanOrEqual(1);
    expect(screen.getByText("WP5 dispatch · Returned (blocked)")).toBeInTheDocument();
    expect(screen.getAllByText("Missing API key").length).toBeGreaterThanOrEqual(1);
    expect(screen.getByText(/Review the blocker, update the card, and dispatch again/i)).toBeInTheDocument();
    expect(screen.getByText(/reported failure \(blocked\)/i)).toBeInTheDocument();

    const runLinks = screen.getAllByRole("link", { name: /View agent run/i });
    const hrefs = runLinks.map((link) => link.getAttribute("href"));
    expect(hrefs).toEqual(expect.arrayContaining([
      "/teams/acme/agents/runs/run-last",
      "/teams/acme/agents/runs/run-1",
      "/teams/acme/agents/runs/run-2",
    ]));
    for (const href of hrefs) {
      expect(href).not.toMatch(/^\/teams\/acme\/runs\//);
    }

    fireEvent.click(screen.getAllByRole("link", { name: /View agent run details/i })[0]);
    expect(onNavRun).toHaveBeenCalledWith("run-1");
  });

  it("refetches card detail when Claimed, StartGranted, or RunStarted live events arrive", () => {
    detailState.data = {
      card: makeCard({ status: "PendingDispatch", dispatchManaged: true }),
      timeline: [],
    };
    renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);

    expect(capturedStreamOnEvent).not.toBeNull();
    for (const [index, eventType] of (["Claimed", "StartGranted", "RunStarted"] as const).entries()) {
      act(() => {
        capturedStreamOnEvent!(makeEvent({
          id: `ev-${eventType}`,
          sequence: index + 1,
          eventType,
        }));
      });
    }

    expect(detailRefetch).toHaveBeenCalledTimes(3);
  });

  it("shows project, produced branch, changed files count, and triggers Create PR fallback when missing prUrl", async () => {
    openCardPullRequestMutate.mockResolvedValueOnce({
      prUrl: "https://github.com/acme/web/pull/99",
      number: 99,
      targetBranch: "main",
      sourceBranch: "codespace/card-7",
      reused: false,
    });
    detailState.data = {
      card: makeCard({
        projectId: "proj-1",
        projectSlug: "solar",
        projectName: "Solar",
        repositoryId: "repo-1",
        repositoryFullPath: "acme/web",
        repositoryDefaultBranch: "main",
        producedBranch: "codespace/card-7",
        changedFilesCount: 4,
        prUrl: null,
      }),
      timeline: [],
    };
    renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);

    expect(screen.getByText("Solar")).toBeInTheDocument();
    expect(screen.getByText("codespace/card-7")).toBeInTheDocument();
    expect(screen.getByText("4 files")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: /Create PR/i }));
    await waitFor(() => {
      expect(openCardPullRequestMutate).toHaveBeenCalledWith({ cardId: "card-1" });
    });
    expect(await screen.findByText(/PR #99/i)).toBeInTheDocument();
  });

  it("hides Create PR button when prUrl already exists, repositoryId is missing, or changedFilesCount is 0/null, and displays server errors verbatim", async () => {
    detailState.data = {
      card: makeCard({ repositoryId: "repo-1", producedBranch: "codespace/card-7", changedFilesCount: 1, prUrl: "https://github.com/acme/web/pull/1" }),
      timeline: [],
    };
    const v1 = renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    expect(screen.queryByRole("button", { name: /Create PR/i })).toBeNull();
    v1.unmount();

    detailState.data = {
      card: makeCard({ repositoryId: null, producedBranch: "codespace/card-7", changedFilesCount: 1, prUrl: null }),
      timeline: [],
    };
    const v2 = renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    expect(screen.queryByRole("button", { name: /Create PR/i })).toBeNull();
    v2.unmount();

    detailState.data = {
      card: makeCard({ repositoryId: "repo-1", producedBranch: "codespace/card-blocked", changedFilesCount: 0, prUrl: null }),
      timeline: [],
    };
    const v3 = renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    expect(screen.queryByRole("button", { name: /Create PR/i })).toBeNull();
    v3.unmount();

    detailState.data = {
      card: makeCard({ repositoryId: "repo-1", producedBranch: "codespace/card-unknown", changedFilesCount: null, prUrl: null }),
      timeline: [],
    };
    const v4 = renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    expect(screen.queryByRole("button", { name: /Create PR/i })).toBeNull();
    v4.unmount();

    openCardPullRequestMutate.mockRejectedValueOnce(new ApiError(403, "forbidden", "仓库凭据缺少 PR 写权限，请在设置中更新凭据。"));
    detailState.data = {
      card: makeCard({ repositoryId: "repo-1", producedBranch: "codespace/card-7", changedFilesCount: 1, prUrl: null }),
      timeline: [],
    };
    renderDrawer(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole("button", { name: /Create PR/i }));
    expect(await screen.findByText("仓库凭据缺少 PR 写权限，请在设置中更新凭据。")).toBeInTheDocument();
  });

  it("isolates in-flight Create PR state and stale completions when switching cardId without unmounting", async () => {
    let resolveCardA!: (val: { prUrl: string; number: number; targetBranch: string; sourceBranch: string; reused: boolean }) => void;
    openCardPullRequestMutate.mockImplementationOnce(
      () => new Promise((resolve) => { resolveCardA = resolve; }),
    );

    const cardA = makeCard({ id: "card-a", cardNumber: 1, repositoryId: "repo-1", producedBranch: "codespace/card-a", changedFilesCount: 2, prUrl: null });
    const cardB = makeCard({ id: "card-b", cardNumber: 2, repositoryId: "repo-1", producedBranch: "codespace/card-b", changedFilesCount: 1, prUrl: null });

    detailState.data = { card: cardA, timeline: [] };
    const { rerender } = renderDrawer(<CardDetailDrawer cardId="card-a" onClose={vi.fn()} />);

    fireEvent.click(screen.getByRole("button", { name: /Create PR/i }));
    expect(screen.getByRole("button", { name: /Creating PR…/i })).toBeDisabled();

    // Switch drawer to card-b while card-a request is still in flight
    detailState.data = { card: cardB, timeline: [] };
    rerender(<CardDetailDrawer cardId="card-b" onClose={vi.fn()} />);

    const cardBButton = screen.getByRole("button", { name: /^Create PR$/i });
    expect(cardBButton).not.toBeDisabled();

    // Card A resolves late — must NOT overwrite card B's banner or trigger refetch
    await act(async () => {
      resolveCardA({
        prUrl: "https://github.com/acme/web/pull/101",
        number: 101,
        targetBranch: "main",
        sourceBranch: "codespace/card-a",
        reused: false,
      });
    });

    expect(screen.queryByText(/PR #101/i)).toBeNull();
    expect(detailRefetch).not.toHaveBeenCalled();
  });
});

function makeEvent(overrides: Partial<BoardCardEventDto> = {}): BoardCardEventDto {
  return {
    id: "event-1",
    cardId: "card-1",
    sequence: 1,
    eventType: "Commented",
    actorType: "User",
    actorId: null,
    actorNameSnapshot: "Alice",
    bodyMd: null,
    payloadJson: "{}",
    createdDate: "2026-01-01T00:00:00Z",
    ...overrides,
  } as BoardCardEventDto;
}
