import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { agentInstancesApi, type AgentInstanceDto, type AgentInstancePage } from "@/api/agentInstances";
import type { BoardCardDto } from "@/api/boards";
import { ApiError } from "@/api/request";

import { CloseCardDispatchModal, DispatchCardModal } from "./BoardDispatchModals";
import { makeCard } from "./dispatchTestFixtures";

const dispatchMock = vi.fn();
const closeMock = vi.fn();

vi.mock("@/hooks/use-boards", () => ({
  useBoardMutations: () => ({
    dispatchCard: { mutateAsync: dispatchMock, isPending: false },
    closeCardDispatch: { mutateAsync: closeMock, isPending: false },
  }),
}));
vi.mock("@/hooks/use-team-members", () => ({
  useTeamMembers: () => ({
    data: [{ userId: "member-1", role: "Member", name: "Sam", isBot: false }],
    isLoading: false,
    isError: false,
  }),
}));

function makeInstance(overrides: Partial<AgentInstanceDto> = {}): AgentInstanceDto {
  return {
    id: "inst-1",
    displayName: "Mac Mini Runner",
    deviceLabel: "mac-mini",
    agentHostType: "client",
    os: "macos",
    harness: "codex-cli",
    model: null,
    lifecycleStatus: "Active",
    pauseReason: null,
    autoAcceptEnabled: true,
    lastSeenAt: "2026-12-21T07:00:00Z",
    connectionStatus: "Online",
    acceptanceStatus: "Auto",
    allowedActions: [],
    version: 1,
    ...overrides,
  };
}

describe("BoardDispatchModals hardening", () => {
  beforeEach(() => {
    dispatchMock.mockReset();
    closeMock.mockReset();
    vi.spyOn(agentInstancesApi, "listInstances").mockReset();
    vi.spyOn(agentInstancesApi, "getInstance").mockReset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("blocks stale cached instances and displays retry banner when refetch fails on reopen", async () => {
    const client = new QueryClient({
      defaultOptions: { queries: { retry: false, gcTime: 5 * 60_000 } },
    });
    const card = makeCard({
      dispatchMode: "Instance",
      targetAgentInstanceId: "inst-1",
      targetAgentInstanceName: "Mac Mini Runner",
    });
    const page: AgentInstancePage<AgentInstanceDto> = { items: [makeInstance()], nextCursor: null };
    vi.mocked(agentInstancesApi.listInstances).mockResolvedValueOnce(page);

    const view = render(
      <QueryClientProvider client={client}>
        <DispatchCardModal card={card} onClose={vi.fn()} />
      </QueryClientProvider>,
    );
    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Dispatch" })).toBeEnabled();
    });
    view.unmount();

    vi.mocked(agentInstancesApi.listInstances).mockRejectedValueOnce(new ApiError(503, "SERVICE_UNAVAILABLE", "Service unavailable"));
    render(
      <QueryClientProvider client={client}>
        <DispatchCardModal card={card} onClose={vi.fn()} />
      </QueryClientProvider>,
    );

    const alert = await screen.findByRole("alert");
    expect(alert).toHaveTextContent("Service unavailable");
    expect(screen.getByRole("button", { name: "Retry" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Dispatch" })).toBeDisabled();
  });

  it("warns without blocking when selected instance lacks repository grant or card labels", async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const card = makeCard({
      dispatchMode: "Instance",
      repositoryId: "repo-1",
      labels: ["backend", "urgent"],
      targetAgentInstanceId: "inst-1",
    });
    vi.mocked(agentInstancesApi.listInstances).mockResolvedValue({
      items: [makeInstance({ repositoryIds: ["repo-other"], labels: ["Backend"] })],
      nextCursor: null,
    });

    render(
      <QueryClientProvider client={client}>
        <DispatchCardModal card={card} onClose={vi.fn()} />
      </QueryClientProvider>,
    );

    expect(await screen.findByText(/not granted access to this card's repository/i)).toBeInTheDocument();
    expect(screen.getByText(/missing required card label: urgent/i)).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Dispatch" })).toBeEnabled();
  });

  it("stays silent on repo and label eligibility when instance fields are omitted", async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const card = makeCard({
      dispatchMode: "Instance",
      repositoryId: "repo-1",
      labels: ["backend"],
      targetAgentInstanceId: "inst-1",
    });
    vi.mocked(agentInstancesApi.listInstances).mockResolvedValue({
      items: [makeInstance({ repositoryIds: undefined, labels: undefined })],
      nextCursor: null,
    });

    render(
      <QueryClientProvider client={client}>
        <DispatchCardModal card={card} onClose={vi.fn()} />
      </QueryClientProvider>,
    );

    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Dispatch" })).toBeEnabled();
    });
    expect(screen.queryByText(/not granted access/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/missing required card label/i)).not.toBeInTheDocument();
  });

  it("resets close modal state cleanly across team and card switches", () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const cardA: BoardCardDto = makeCard({ id: "card-a", teamId: "team-1", currentExecutionRequestId: "req-a" });
    const cardB: BoardCardDto = makeCard({ id: "card-b", teamId: "team-2", currentExecutionRequestId: "req-b" });

    const { rerender } = render(
      <QueryClientProvider client={client}>
        <CloseCardDispatchModal card={cardA} onClose={vi.fn()} />
      </QueryClientProvider>,
    );

    fireEvent.change(screen.getByLabelText(/close reason/i), { target: { value: "Old reason" } });
    expect(screen.getByLabelText(/close reason/i)).toHaveValue("Old reason");

    rerender(
      <QueryClientProvider client={client}>
        <CloseCardDispatchModal card={cardB} onClose={vi.fn()} />
      </QueryClientProvider>,
    );

    expect(screen.getByLabelText(/close reason/i)).toHaveValue("");
    expect(screen.getByRole("button", { name: "Close dispatch" })).toBeDisabled();
  });
});
