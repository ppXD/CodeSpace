import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type { AgentPoolDetailDto, AgentPoolSummaryDto } from "@/api/agentPools";
import type { TeamMemberSummary } from "@/api/teams";

const {
  dispatchCardMutate,
  closeCardDispatchMutate,
  listPoolsMock,
  getPoolMock,
  membersState,
} = vi.hoisted(() => ({
  dispatchCardMutate: vi.fn(),
  closeCardDispatchMutate: vi.fn(),
  listPoolsMock: vi.fn<(signal?: AbortSignal) => Promise<AgentPoolSummaryDto[]>>(),
  getPoolMock: vi.fn<(id: string, signal?: AbortSignal) => Promise<AgentPoolDetailDto>>(),
  membersState: {
    data: [] as TeamMemberSummary[] | undefined,
    isLoading: false,
    isError: false,
    error: null as unknown,
    refetch: vi.fn(),
  },
}));

vi.mock("@/hooks/use-boards", () => ({
  useBoardMutations: () => ({
    dispatchCard: { mutateAsync: dispatchCardMutate, isPending: false },
    closeCardDispatch: { mutateAsync: closeCardDispatchMutate, isPending: false },
  }),
}));

vi.mock("@/hooks/use-team-members", () => ({
  useTeamMembers: () => membersState,
}));

vi.mock("@/api/agentPools", async () => {
  const actual = await vi.importActual<typeof import("@/api/agentPools")>("@/api/agentPools");
  return {
    ...actual,
    agentPoolsApi: {
      ...actual.agentPoolsApi,
      list: (signal?: AbortSignal) => listPoolsMock(signal),
      get: (id: string, signal?: AbortSignal) => getPoolMock(id, signal),
    },
  };
});

import { DispatchCardModal } from "./BoardDispatchModals";
import { resolveDispatchTargetLabel, resolveQueuedTargetLabel, formatDispatchMode } from "./boardDispatchUtils";
import { makeCard } from "./dispatchTestFixtures";
import { executorKindFromCard, executorValueFromCard } from "./ExecutorPicker";

function renderWithQuery(ui: ReactNode) {
  const qc = new QueryClient({
    defaultOptions: { queries: { retry: false, gcTime: 0 } },
  });
  return render(<QueryClientProvider client={qc}>{ui}</QueryClientProvider>);
}

const frontendPool: AgentPoolSummaryDto = {
  id: "pool-fe",
  name: "Frontend Pool",
  slug: "frontend-pool",
  description: "React & UI runners",
  routingStrategy: "least_busy",
  defaultSelector: {
    strategy: "least_busy",
    requiredLabels: ["react"],
    preferredHarness: "codex-cli",
    requiredCapabilities: null,
  },
  memberCount: 3,
  effectiveMemberCount: 2,
  onlineAutoMemberCount: 2,
  version: 2,
  createdDate: "2026-12-30T00:00:00Z",
  lastModifiedDate: "2026-12-30T00:00:00Z",
};

const emptyOnlinePool: AgentPoolSummaryDto = {
  id: "pool-idle",
  name: "Nightly Pool",
  slug: "nightly-pool",
  description: null,
  routingStrategy: "least_busy",
  defaultSelector: null,
  memberCount: 1,
  effectiveMemberCount: 1,
  onlineAutoMemberCount: 0,
  version: 1,
  createdDate: "2026-12-30T00:00:00Z",
  lastModifiedDate: "2026-12-30T00:00:00Z",
};

const frontendPoolDetail: AgentPoolDetailDto = {
  ...frontendPool,
  members: [
    {
      agentInstanceId: "inst-1",
      displayName: "Alice MBP",
      agentHostType: "client",
      harness: "codex-cli",
      model: "gpt-5",
      lifecycleStatus: "Active",
      autoAcceptEnabled: true,
      dispatchScope: "TeamPool",
      connectionStatus: "Online",
      lastSeenAt: "2026-12-30T01:00:00Z",
      maxConcurrentRuns: 3,
      activeRunCount: 1,
      weight: 100,
      effectiveInPool: true,
      autoDispatchEligible: true,
      ineligibleReason: null,
      addedAt: "2026-12-30T00:00:00Z",
    },
    {
      agentInstanceId: "inst-2",
      displayName: "Cloud Runner",
      agentHostType: "cloud",
      harness: "codex-cli",
      model: null,
      lifecycleStatus: "Active",
      autoAcceptEnabled: true,
      dispatchScope: "TeamPool",
      connectionStatus: "Online",
      lastSeenAt: "2026-12-30T01:00:00Z",
      maxConcurrentRuns: 2,
      activeRunCount: 0,
      weight: 100,
      effectiveInPool: true,
      autoDispatchEligible: true,
      ineligibleReason: null,
      addedAt: "2026-12-30T00:00:00Z",
    },
    {
      agentInstanceId: "inst-3",
      displayName: "Offline Box",
      agentHostType: "client",
      harness: "codex-cli",
      model: null,
      lifecycleStatus: "Active",
      autoAcceptEnabled: true,
      dispatchScope: "OwnerAssignedOnly",
      connectionStatus: "Offline",
      lastSeenAt: null,
      maxConcurrentRuns: 2,
      activeRunCount: 0,
      weight: 100,
      effectiveInPool: false,
      autoDispatchEligible: false,
      ineligibleReason: "PoolScopeDisabled",
      addedAt: "2026-12-30T00:00:00Z",
    },
  ],
};

describe("ExecutorPicker Pool mode", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    membersState.data = [];
    listPoolsMock.mockResolvedValue([frontendPool, emptyOnlinePool]);
    getPoolMock.mockImplementation(async (id) => {
      if (id === "pool-fe") return frontendPoolDetail;
      return { ...emptyOnlinePool, members: [] };
    });
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("dispatches in Pool mode with online count, available slots, and omits dispatchSelector when overrides are empty", async () => {
    const onClose = vi.fn();
    vi.spyOn(crypto, "randomUUID").mockReturnValue("44444444-4444-4444-8444-444444444444");
    dispatchCardMutate.mockResolvedValueOnce({ executionRequestId: "44444444-4444-4444-8444-444444444444" });

    renderWithQuery(<DispatchCardModal card={makeCard()} teamSlug="acme" onClose={onClose} />);
    fireEvent.click(screen.getByRole("radio", { name: "Agent pool" }));

    const poolTrigger = screen.getByRole("button", { name: "Target agent pool" });
    await waitFor(() => expect(poolTrigger).toHaveTextContent("Select an agent pool"));
    fireEvent.click(poolTrigger);
    expect(screen.getByRole("option", { name: /Frontend Pool.*2 online auto.*2\/3 effective/i })).toBeInTheDocument();
    fireEvent.click(screen.getByRole("option", { name: /Frontend Pool/i }));

    expect(await screen.findByText(/4\/5 available slots/i)).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));
    await waitFor(() => {
      expect(dispatchCardMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          targetMode: "Pool",
          targetAgentPoolId: "pool-fe",
          executionRequestId: "44444444-4444-4444-8444-444444444444",
          dispatchTimeoutSeconds: 86400,
        },
      });
    });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("includes normalized dispatchSelector overrides when advanced fields are set", async () => {
    vi.spyOn(crypto, "randomUUID").mockReturnValue("55555555-5555-4555-8555-555555555555");
    dispatchCardMutate.mockResolvedValueOnce({ executionRequestId: "55555555-5555-4555-8555-555555555555" });

    renderWithQuery(<DispatchCardModal card={makeCard()} teamSlug="acme" onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole("radio", { name: "Agent pool" }));

    const poolTrigger = screen.getByRole("button", { name: "Target agent pool" });
    await waitFor(() => expect(poolTrigger).toHaveTextContent("Select an agent pool"));
    fireEvent.click(poolTrigger);
    fireEvent.click(screen.getByRole("option", { name: /Nightly Pool/i }));

    expect(await screen.findByText(/No online auto-accept instances in Nightly Pool/i)).toBeInTheDocument();

    fireEvent.click(screen.getByText("Advanced routing overrides"));
    fireEvent.change(screen.getByLabelText("Required labels override"), {
      target: { value: " UI, react, ui " },
    });
    fireEvent.change(screen.getByLabelText("Preferred harness override"), {
      target: { value: "  claude-code  " },
    });

    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));
    await waitFor(() => {
      expect(dispatchCardMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          targetMode: "Pool",
          targetAgentPoolId: "pool-idle",
          dispatchSelector: {
            requiredLabels: ["react", "ui"],
            preferredHarness: "claude-code",
          },
          executionRequestId: "55555555-5555-4555-8555-555555555555",
          dispatchTimeoutSeconds: 86400,
        },
      });
    });
  });

  it("flags stale prefilled pools and maps Pool card metadata cleanly", async () => {
    const poolCard = makeCard({
      dispatchManaged: true,
      currentExecutionRequestId: "req-pool-1",
      dispatchMode: "Pool",
      targetAgentPoolId: "pool-deleted",
      targetAgentPoolName: "Removed Pool",
      dispatchSelector: { requiredLabels: ["backend"], preferredHarness: "codex-cli" },
    });

    expect(executorKindFromCard(poolCard)).toBe("Pool");
    expect(executorValueFromCard(poolCard)).toMatchObject({
      kind: "Pool",
      targetAgentPoolId: "pool-deleted",
      poolRequiredLabels: "backend",
      poolPreferredHarness: "codex-cli",
    });
    expect(formatDispatchMode("Pool")).toBe("Pool");
    expect(resolveDispatchTargetLabel(poolCard)).toBe("Removed Pool");
    expect(resolveQueuedTargetLabel(poolCard)).toBe("Removed Pool");

    renderWithQuery(<DispatchCardModal card={poolCard} teamSlug="acme" onClose={vi.fn()} />);
    expect(await screen.findByText(/previous agent pool is no longer available/i)).toBeInTheDocument();
    expect((screen.getByRole("button", { name: "Dispatch" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("preserves requiredCapabilities on Pool re-dispatch and clears them when switching to another pool", async () => {
    vi.spyOn(crypto, "randomUUID").mockReturnValue("66666666-6666-4666-8666-666666666666");
    dispatchCardMutate.mockResolvedValue({ executionRequestId: "66666666-6666-4666-8666-666666666666" });

    const poolCard = makeCard({
      dispatchManaged: true,
      dispatchMode: "Pool",
      targetAgentPoolId: "pool-fe",
      targetAgentPoolName: "Frontend Pool",
      dispatchSelector: {
        requiredLabels: ["react"],
        preferredHarness: "codex-cli",
        requiredCapabilities: ["skill:git"],
      },
    });

    expect(executorValueFromCard(poolCard).poolRequiredCapabilities).toEqual(["skill:git"]);

    const first = renderWithQuery(<DispatchCardModal card={poolCard} isRedispatch teamSlug="acme" onClose={vi.fn()} />);
    expect(await screen.findByText(/4\/5 available slots/i)).toBeInTheDocument();

    fireEvent.click(screen.getByText("Advanced routing overrides"));
    expect(screen.getByText(/Leave any field empty to inherit the pool's default rule/i)).toBeInTheDocument();
    expect(screen.getByText(/skill:git/i)).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Re-dispatch" }));
    await waitFor(() => {
      expect(dispatchCardMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          targetMode: "Pool",
          targetAgentPoolId: "pool-fe",
          dispatchSelector: {
            requiredLabels: ["react"],
            preferredHarness: "codex-cli",
            requiredCapabilities: ["skill:git"],
          },
          executionRequestId: "66666666-6666-4666-8666-666666666666",
          dispatchTimeoutSeconds: 86400,
        },
      });
    });
    first.unmount();

    // Switching to another pool must not leak the previous pool's preserved requiredCapabilities.
    dispatchCardMutate.mockClear();
    renderWithQuery(<DispatchCardModal card={poolCard} isRedispatch teamSlug="acme" onClose={vi.fn()} />);
    const poolTrigger = screen.getByRole("button", { name: "Target agent pool" });
    await waitFor(() => expect(poolTrigger).toHaveTextContent("Frontend Pool"));
    fireEvent.click(poolTrigger);
    fireEvent.click(screen.getByRole("option", { name: /Nightly Pool/i }));
    fireEvent.click(screen.getByRole("button", { name: "Re-dispatch" }));

    await waitFor(() => {
      expect(dispatchCardMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          targetMode: "Pool",
          targetAgentPoolId: "pool-idle",
          dispatchSelector: {
            requiredLabels: ["react"],
            preferredHarness: "codex-cli",
          },
          executionRequestId: "66666666-6666-4666-8666-666666666666",
          dispatchTimeoutSeconds: 86400,
        },
      });
    });
  });
});
