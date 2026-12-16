import { fireEvent, render, screen } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import type { BoardCardDto, BoardCardEventDto } from "@/api/boards";
import { ApiError } from "@/api/request";

// Stub the board detail query so the test controls card/error state directly.
const detailState: { data?: { card: BoardCardDto; timeline: BoardCardEventDto[] }; error: unknown; isLoading: boolean } = {
  data: undefined,
  error: null,
  isLoading: false,
};

vi.mock("@/hooks/use-boards", () => ({
  useBoardCardDetail: () => detailState,
}));

import { CardDetailDrawer } from "./CardDetailDrawer";

function makeCard(overrides: Partial<BoardCardDto> = {}): BoardCardDto {
  return {
    id: "card-1",
    teamId: "team-1",
    boardId: "board-1",
    cardNumber: 7,
    title: "Review me",
    descriptionMd: "",
    status: "PendingReview",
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
    createdDate: "2026-01-01T00:00:00Z",
    lastModifiedDate: "2026-01-01T00:00:00Z",
    ...overrides,
  };
}

describe("CardDetailDrawer", () => {
  beforeEach(() => {
    detailState.data = { card: makeCard(), timeline: [] };
    detailState.error = null;
    detailState.isLoading = false;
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

  it("stays strictly read-only with no status, archive or comment controls on web", () => {
    render(<CardDetailDrawer cardId="card-1" onClose={vi.fn()} />);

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
