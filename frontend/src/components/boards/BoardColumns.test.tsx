import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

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

    fireEvent.click(screen.getByText("Login validation"));
    expect(onSelect).toHaveBeenCalledWith(cards[0]);
  });
});
