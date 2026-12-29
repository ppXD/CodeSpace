import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { BoardCardDto } from "@/api/boards";

import { BoardColumns } from "./BoardColumns";

function makeCard(overrides: Partial<BoardCardDto>): BoardCardDto {
  return {
    id: "card-1",
    teamId: "team-1",
    boardId: "board-1",
    cardNumber: 1,
    title: "Sample card",
    descriptionMd: "",
    status: "PendingDispatch",
    completionPolicy: "ExternalConfirm",
    labels: [],
    sourceType: null,
    sourceId: null,
    sourceUrl: null,
    splitBatchId: null,
    repositoryId: null,
    repositoryFullPath: null,
    prUrl: null,
    deliverySummary: null,
    assigneeUserId: null,
    assigneeUserName: null,
    activeLeaseId: null,
    activeLease: null,
    deliveredAt: null,
    completedAt: null,
    archivedAt: null,
    createdDate: "2026-12-11T00:00:00Z",
    lastModifiedDate: "2026-12-11T00:00:00Z",
    ...overrides,
  };
}

describe("BoardColumns", () => {
  it.each(["PendingDispatch", "InProgress", "PendingReview", "Done"] as const)(
    "shows the assigned Builtin snapshot instead of the old worker in %s", (status) => {
      const card = makeCard({
        status, dispatchManaged: true, dispatchMode: "Builtin", currentExecutionRequestId: "req-1",
        agentDefinitionId: "a1", agentDefinitionName: "API Reviewer", lastAgentName: "Previous worker",
      });
      render(<BoardColumns cards={[card]} selectedCardId={null} onSelectCard={vi.fn()} />);
      expect(screen.getByText("API Reviewer")).toBeInTheDocument();
      expect(screen.queryByText("Previous worker")).not.toBeInTheDocument();
    },
  );

  it("renders all 4 fixed columns and places cards by status without drag-and-drop", () => {
    const onSelect = vi.fn();
    const cards: BoardCardDto[] = [
      makeCard({ id: "c1", cardNumber: 12, title: "Login validation", status: "PendingDispatch", labels: ["frontend"] }),
      makeCard({
        id: "c2",
        cardNumber: 9,
        title: "Payment webhook",
        status: "InProgress",
        activeLease: {
          id: "l1",
          cardId: "c2",
          agentName: "Frontend agent",
          ownerUserId: "u1",
          ownerUserName: "Alice",
          clientInstanceId: "workstation-1",
          status: "Active",
          leasedAt: "2026-12-11T00:00:00Z",
          heartbeatAt: "2026-12-11T00:01:00Z",
          expiresAt: "2026-12-11T00:30:00Z",
          closedAt: null,
          closeReason: null,
        },
      }),
      makeCard({ id: "c3", cardNumber: 7, title: "Home redesign", status: "PendingReview", prUrl: "https://gitlab.example/org/app/-/merge_requests/318" }),
      makeCard({ id: "c4", cardNumber: 3, title: "Field validation", status: "Done" }),
    ];

    const { container } = render(<BoardColumns cards={cards} selectedCardId="c2" onSelectCard={onSelect} />);

    expect(screen.getByText("Pending dispatch")).toBeInTheDocument();
    expect(screen.getByText("In progress")).toBeInTheDocument();
    expect(screen.getByText("Pending review")).toBeInTheDocument();
    expect(screen.getAllByText("Done").length).toBeGreaterThanOrEqual(1);

    expect(screen.getByText("Login validation")).toBeInTheDocument();
    expect(screen.getByText("frontend")).toBeInTheDocument();
    expect(screen.getByText("Frontend agent")).toBeInTheDocument();
    expect(screen.getByText("PR #318")).toBeInTheDocument();
    expect(screen.getByText("Field validation")).toBeInTheDocument();

    // Cards must NOT be draggable (UI disallows drag-and-drop status changes).
    expect(container.querySelectorAll("[draggable='true']").length).toBe(0);

    // Card c1 (PendingDispatch, no assignee, not archived) has no footer chips so it omits .brd-card-foot.
    const c1Card = screen.getByText("Login validation").closest("button")!;
    expect(c1Card.querySelector(".brd-card-foot")).toBeNull();
    // Card c2 (InProgress with active lease) renders its footer chip.
    const c2Card = screen.getByText("Payment webhook").closest("button")!;
    expect(c2Card.querySelector(".brd-card-foot")).not.toBeNull();
    expect(c2Card).toHaveAttribute("data-working", "true");
    expect(c2Card.querySelector(".brd-card-activity")).not.toBeNull();
    expect(c2Card.querySelector(".brd-agent-avatar[data-working='true']")).not.toBeNull();

    fireEvent.click(screen.getByText("Login validation"));
    expect(onSelect).toHaveBeenCalledWith(cards[0]);
  });

  it("renders agent bot avatars across lifecycle states, queued agent labels, claim pulse, and unread red dots", () => {
    const cards: BoardCardDto[] = [
      makeCard({ id: "q1", cardNumber: 10, title: "Queued card", status: "PendingDispatch", assigneeUserName: "Alice" }),
      makeCard({
        id: "w1",
        cardNumber: 11,
        title: "Active card",
        status: "InProgress",
        activeLease: {
          id: "l1",
          cardId: "w1",
          agentName: "Codex Worker",
          ownerUserId: "u1",
          ownerUserName: "Alice",
          clientInstanceId: "mac-1",
          status: "Active",
          leasedAt: "2026-12-11T00:00:00Z",
          heartbeatAt: "2026-12-11T00:01:00Z",
          expiresAt: "2026-12-11T00:30:00Z",
          closedAt: null,
          closeReason: null,
        },
      }),
      makeCard({
        id: "r1",
        cardNumber: 12,
        title: "Delivered card",
        status: "PendingReview",
        lastAgentName: "Codex Worker",
        prUrl: "https://github.com/org/repo/pull/88",
      }),
      makeCard({
        id: "d1",
        cardNumber: 13,
        title: "Completed card",
        status: "Done",
        lastAgentName: "Review Bot",
      }),
    ];

    render(
      <BoardColumns
        cards={cards}
        selectedCardId="r1"
        unreadCardIds={new Set(["w1", "r1"])}
        justClaimedIds={new Set(["w1"])}
        onSelectCard={vi.fn()}
      />,
    );

    // PendingDispatch displays muted agent target instead of a human-user label.
    expect(screen.getByText("Alice's agent")).toBeInTheDocument();

    // Active card gets working state, claim pulse, and unread red dot.
    const activeCard = screen.getByText("Active card").closest("button")!;
    expect(activeCard).toHaveAttribute("data-working", "true");
    expect(activeCard).toHaveAttribute("data-just-claimed", "true");
    expect(activeCard).toHaveAttribute("data-unread", "true");
    expect(activeCard.querySelector(".brd-unread-dot")).not.toBeNull();
    expect(activeCard.querySelector(".brd-working-pill")).not.toBeNull();

    // Selected card suppresses the unread dot while open.
    const selectedCard = screen.getByText("Delivered card").closest("button")!;
    expect(selectedCard.querySelector(".brd-unread-dot")).toBeNull();
    expect(selectedCard.textContent).toContain("Codex Worker");
    expect(selectedCard.textContent).toContain("PR #88");

    // Done card still shows the agent that handled it.
    const doneCard = screen.getByText("Completed card").closest("button")!;
    expect(doneCard.textContent).toContain("Review Bot");
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("renders WP5 working animation, agent fallbacks, queued targets, expired badge, and live clock expiration flip", () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2026-12-18T10:00:00Z"));

    const cards: BoardCardDto[] = [
      makeCard({
        id: "wp5-pending-expiring",
        cardNumber: 20,
        title: "Expiring instance card",
        status: "PendingDispatch",
        dispatchManaged: true,
        currentExecutionRequestId: "req-exp",
        dispatchMode: "Instance",
        targetAgentInstanceName: "Alice MacBook",
        dispatchDeadlineAt: "2026-12-18T10:00:15Z",
      }),
      makeCard({
        id: "wp5-pending-builtin",
        cardNumber: 21,
        title: "Already expired builtin",
        status: "PendingDispatch",
        dispatchManaged: true,
        currentExecutionRequestId: "req-old",
        dispatchMode: "Builtin",
        dispatchDeadlineAt: "2026-12-18T09:59:00Z",
      }),
      makeCard({
        id: "wp5-closed-past",
        cardNumber: 22,
        title: "Closed WP5 dispatch",
        status: "PendingDispatch",
        dispatchManaged: true,
        currentExecutionRequestId: null,
        dispatchMode: "Member",
        assigneeUserName: "Alice",
        dispatchDeadlineAt: "2026-12-18T09:00:00Z",
      }),
      makeCard({
        id: "wp5-working-instance",
        cardNumber: 23,
        title: "Working WP5 instance",
        status: "InProgress",
        dispatchManaged: true,
        activeLease: null,
        dispatchMode: "Instance",
        targetAgentInstanceName: "Studio Runner",
      }),
      makeCard({
        id: "wp5-working-builtin",
        cardNumber: 24,
        title: "Working WP5 builtin",
        status: "InProgress",
        dispatchManaged: true,
        activeLease: null,
        dispatchMode: "Builtin",
      }),
      makeCard({
        id: "wp5-working-fallback",
        cardNumber: 25,
        title: "Working WP5 generic",
        status: "InProgress",
        dispatchManaged: true,
        activeLease: null,
      }),
      makeCard({
        id: "wp5-review-fallback",
        cardNumber: 26,
        title: "Review fallback",
        status: "PendingReview",
        dispatchManaged: true,
        lastAgentName: null,
        targetAgentInstanceName: "Fallback Runner",
      }),
    ];

    render(<BoardColumns cards={cards} selectedCardId={null} onSelectCard={vi.fn()} />);

    // Unexpired WP5 pending card shows target instance name with muted avatar, no expired badge yet.
    const expiringBtn = screen.getByText("Expiring instance card").closest("button")!;
    expect(expiringBtn.textContent).toContain("Alice MacBook");
    expect(expiringBtn).not.toHaveAttribute("data-dispatch-expired");
    expect(expiringBtn.querySelector(".brd-agent-avatar[data-muted='true']")).not.toBeNull();

    // Already expired builtin card shows Builtin agent + Dispatch expired badge.
    const expiredBuiltinBtn = screen.getByText("Already expired builtin").closest("button")!;
    expect(expiredBuiltinBtn.textContent).toContain("Builtin agent");
    expect(expiredBuiltinBtn.textContent).toContain("Dispatch expired");
    expect(expiredBuiltinBtn).toHaveAttribute("data-dispatch-expired", "true");

    // Closed WP5 dispatch (currentExecutionRequestId: null) must NOT show Dispatch expired or Queued for Alice's agent.
    const closedBtn = screen.getByText("Closed WP5 dispatch").closest("button")!;
    expect(closedBtn).not.toHaveAttribute("data-dispatch-expired");
    expect(closedBtn.textContent).not.toContain("Dispatch expired");
    expect(closedBtn.textContent).not.toContain("Alice's agent");
    expect(closedBtn.querySelector("[title^='Queued for']")).toBeNull();

    // InProgress WP5 cards get working animation, activity bar, Working pill, and exact name resolution.
    const workingInstanceBtn = screen.getByText("Working WP5 instance").closest("button")!;
    expect(workingInstanceBtn).toHaveAttribute("data-working", "true");
    expect(workingInstanceBtn.querySelector(".brd-card-activity")).not.toBeNull();
    expect(workingInstanceBtn.querySelector(".brd-agent-avatar[data-working='true']")).not.toBeNull();
    expect(workingInstanceBtn.textContent).toContain("Studio Runner");
    expect(workingInstanceBtn.textContent).toContain("Working");

    expect(screen.getByText("Working WP5 builtin").closest("button")!.textContent).toContain("Builtin agent");
    expect(screen.getByText("Working WP5 generic").closest("button")!.textContent).toContain("Dispatched agent");

    // PendingReview falls back to targetAgentInstanceName when lastAgentName is absent.
    expect(screen.getByText("Review fallback").closest("button")!.textContent).toContain("Fallback Runner");

    // Advance clock past 10:00:15Z -> expiring card flips automatically to Dispatch expired without reload!
    act(() => {
      vi.advanceTimersByTime(16_000);
    });
    expect(expiringBtn).toHaveAttribute("data-dispatch-expired", "true");
    expect(expiringBtn.textContent).toContain("Dispatch expired");
  });

  it("renders a returned or failed chip for WP5 cards whose dispatch closed without a live claim", () => {
    render(
      <BoardColumns
        cards={[
          makeCard({
            id: "wp5-returned-review",
            cardNumber: 40,
            title: "Returned after review",
            status: "PendingDispatch",
            dispatchManaged: true,
            currentExecutionRequestId: null,
            dispatchClosedReason: "ReviewReturned",
          }),
          makeCard({
            id: "wp5-returned-failed",
            cardNumber: 41,
            title: "Returned after failure",
            status: "PendingDispatch",
            dispatchManaged: true,
            currentExecutionRequestId: null,
            dispatchClosedReason: "Failed",
          }),
          makeCard({
            id: "wp5-neutral-close",
            cardNumber: 42,
            title: "Neutral close reason",
            status: "PendingDispatch",
            dispatchManaged: true,
            currentExecutionRequestId: null,
            dispatchClosedReason: "Delivered",
          }),
        ]}
        selectedCardId={null}
        onSelectCard={vi.fn()}
      />,
    );

    const returnedReview = screen.getByText("Returned after review").closest("button")!;
    expect(returnedReview.querySelector('[data-dispatch-resolution="returned_review"]')).not.toBeNull();
    expect(returnedReview.textContent).toContain("Returned");

    const returnedFailed = screen.getByText("Returned after failure").closest("button")!;
    expect(returnedFailed.querySelector('[data-dispatch-resolution="returned_failed"]')).not.toBeNull();
    expect(returnedFailed.textContent).toContain("Returned · failed");

    // A neutral close reason (delivery awaiting review) must not read as a returned dispatch.
    const neutral = screen.getByText("Neutral close reason").closest("button")!;
    expect(neutral.querySelector("[data-dispatch-resolution]")).toBeNull();
  });

  it("triggers justClaimed pulse when a WP5 card transitions from PendingDispatch into InProgress", () => {
    vi.useFakeTimers();
    const pendingCard = makeCard({
      id: "wp5-claim",
      cardNumber: 30,
      title: "Claimed by WP5",
      status: "PendingDispatch",
      dispatchManaged: true,
      dispatchMode: "Instance",
      targetAgentInstanceName: "Alice Mac",
    });

    const { rerender } = render(
      <BoardColumns cards={[pendingCard]} selectedCardId={null} onSelectCard={vi.fn()} />,
    );
    expect(screen.getByText("Claimed by WP5").closest("button")).not.toHaveAttribute("data-just-claimed");

    rerender(
      <BoardColumns
        cards={[{ ...pendingCard, status: "InProgress", currentAgentRunId: "run-1" }]}
        selectedCardId={null}
        onSelectCard={vi.fn()}
      />,
    );

    const tile = screen.getByText("Claimed by WP5").closest("button")!;
    expect(tile).toHaveAttribute("data-working", "true");
    expect(tile).toHaveAttribute("data-just-claimed", "true");

    act(() => {
      vi.advanceTimersByTime(1000);
    });
    expect(tile).not.toHaveAttribute("data-just-claimed");
  });

  it("renders optional project badge, produced branch, and changed files count chips", () => {
    render(
      <BoardColumns
        cards={[
          makeCard({
            id: "c-meta",
            cardNumber: 55,
            title: "Ship Phase 1",
            status: "PendingReview",
            projectName: "Solar",
            projectSlug: "solar",
            producedBranch: "codespace/card-55",
            changedFilesCount: 3,
          }),
        ]}
        selectedCardId={null}
        onSelectCard={vi.fn()}
      />,
    );

    expect(screen.getByText("Solar")).toBeInTheDocument();
    expect(screen.getByText("codespace/card-55")).toBeInTheDocument();
    expect(screen.getByText("3 files")).toBeInTheDocument();
  });
});
