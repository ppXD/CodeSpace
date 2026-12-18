import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type { AgentInstanceDto, AgentInstancePage } from "@/api/agentInstances";
import type { BoardCardDto } from "@/api/boards";
import { ApiError } from "@/api/request";
import type { TeamMemberSummary } from "@/api/teams";
import { TeamPermissions } from "@/hooks/use-team-management";

const {
  dispatchCardMutate,
  closeCardDispatchMutate,
  listInstancesMock,
  membersState,
} = vi.hoisted(() => ({
  dispatchCardMutate: vi.fn(),
  closeCardDispatchMutate: vi.fn(),
  listInstancesMock: vi.fn<(filters?: unknown, signal?: AbortSignal) => Promise<AgentInstancePage<AgentInstanceDto>>>(),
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

vi.mock("@/api/agentInstances", () => ({
  agentInstancesApi: {
    listInstances: (filters?: unknown, signal?: AbortSignal) => listInstancesMock(filters, signal),
  },
}));

import { CloseCardDispatchModal, DispatchCardModal } from "./BoardDispatchModals";

function renderWithQuery(ui: ReactNode) {
  const qc = new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
    },
  });
  return render(<QueryClientProvider client={qc}>{ui}</QueryClientProvider>);
}

function makeCard(overrides: Partial<BoardCardDto> = {}): BoardCardDto {
  return {
    id: "card-1",
    teamId: "team-1",
    boardId: "board-1",
    cardNumber: 42,
    title: "Implement WP5 dispatch UI",
    descriptionMd: "",
    status: "PendingDispatch",
    completionPolicy: "ExternalConfirm",
    labels: ["frontend"],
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
    dispatchManaged: false,
    currentExecutionRequestId: null,
    assignmentRevision: 0,
    dispatchMode: null,
    targetAgentInstanceId: null,
    targetAgentInstanceName: null,
    dispatchDeadlineAt: null,
    currentAgentRunId: null,
    deliveredAt: null,
    completedAt: null,
    archivedAt: null,
    createdDate: "2026-12-18T00:00:00Z",
    lastModifiedDate: "2026-12-18T00:00:00Z",
    ...overrides,
  };
}

function makeInstance(overrides: Partial<AgentInstanceDto> = {}): AgentInstanceDto {
  return {
    id: "inst-1",
    displayName: "Alice MacBook",
    deviceLabel: "mbp-16",
    agentHostType: "client",
    os: "macos",
    harness: "codex-cli",
    model: "gpt-5",
    lifecycleStatus: "Active",
    pauseReason: null,
    autoAcceptEnabled: true,
    lastSeenAt: "2026-12-18T01:00:00Z",
    connectionStatus: "Online",
    acceptanceStatus: "Auto",
    allowedActions: ["settings"],
    version: 1,
    ...overrides,
  };
}

describe("DispatchCardModal", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    membersState.data = [
      { userId: "u-alice", name: "Alice Chen", email: "alice@example.com", avatarUrl: null, isBot: false, role: "Admin", joinedAt: "2026-01-01T00:00:00Z" },
      { userId: "u-bob", name: "Bob Lin", email: "bob@example.com", avatarUrl: null, isBot: false, role: "Member", joinedAt: "2026-01-01T00:00:00Z" },
    ];
    membersState.isLoading = false;
    membersState.isError = false;
    membersState.error = null;
    listInstancesMock.mockResolvedValue({
      items: [
        makeInstance({ id: "inst-1", displayName: "Alice MacBook", connectionStatus: "Online", acceptanceStatus: "Auto" }),
        makeInstance({ id: "inst-2", displayName: "Build Box", connectionStatus: "Offline", acceptanceStatus: "Manual", autoAcceptEnabled: false }),
        makeInstance({ id: "inst-revoked", displayName: "Revoked Box", lifecycleStatus: "Revoked", acceptanceStatus: "Revoked" }),
      ],
      nextCursor: null,
    });
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("uses custom warm Combo controls (no native select) and dispatches in Member mode with normalized commitSha and timeout preset", async () => {
    const onClose = vi.fn();
    const onDispatched = vi.fn();
    vi.spyOn(crypto, "randomUUID").mockReturnValue("11111111-1111-4111-8111-111111111111");
    dispatchCardMutate.mockResolvedValueOnce({ executionRequestId: "11111111-1111-4111-8111-111111111111" });

    renderWithQuery(<DispatchCardModal card={makeCard()} onClose={onClose} onDispatched={onDispatched} />);

    expect(document.querySelector("select")).toBeNull();
    const submitBtn = screen.getByRole("button", { name: "Dispatch" }) as HTMLButtonElement;
    expect(submitBtn.disabled).toBe(true);

    // Search and select Bob via member Combo.
    fireEvent.click(screen.getByRole("button", { name: "Target member" }));
    fireEvent.change(screen.getByPlaceholderText("Search"), { target: { value: "bob@example" } });
    fireEvent.click(screen.getByRole("option", { name: /Bob Lin/i }));

    // Choose 72h timeout preset.
    fireEvent.click(screen.getByRole("button", { name: "Dispatch timeout" }));
    fireEvent.click(screen.getByRole("option", { name: "72 hours" }));

    fireEvent.change(screen.getByLabelText("Acceptance criteria"), { target: { value: "  Unit tests green  " } });
    fireEvent.change(screen.getByLabelText("Commit SHA"), { target: { value: "  ABCDEF123  " } });

    expect(submitBtn.disabled).toBe(false);
    fireEvent.click(submitBtn);

    await waitFor(() => {
      expect(dispatchCardMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          targetMode: "Member",
          targetUserId: "u-bob",
          executionRequestId: "11111111-1111-4111-8111-111111111111",
          dispatchTimeoutSeconds: 259200,
          commitSha: "abcdef123",
          acceptanceCriteria: "Unit tests green",
        },
      });
    });
    expect(onDispatched).toHaveBeenCalledTimes(1);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("loads paginated non-revoked instances with connection/acceptance status, handles errors/empty gracefully, and dispatches in Instance mode", async () => {
    const onClose = vi.fn();
    vi.spyOn(crypto, "randomUUID").mockReturnValue("22222222-2222-4222-8222-222222222222");
    listInstancesMock
      .mockRejectedValueOnce(new ApiError(503, "unavailable", "Instances temporarily unavailable"))
      .mockResolvedValueOnce({
        items: [
          makeInstance({ id: "inst-1", displayName: "Alice MacBook", connectionStatus: "Online", acceptanceStatus: "Auto" }),
          makeInstance({ id: "inst-revoked", displayName: "Old Revoked", lifecycleStatus: "Revoked", acceptanceStatus: "Revoked" }),
        ],
        nextCursor: "page-2",
      })
      .mockResolvedValueOnce({
        items: [
          makeInstance({ id: "inst-2", displayName: "Cloud Runner", connectionStatus: "Offline", acceptanceStatus: "Manual", autoAcceptEnabled: false, deviceLabel: "runner-02" }),
        ],
        nextCursor: null,
      });
    dispatchCardMutate.mockResolvedValueOnce({ executionRequestId: "22222222-2222-4222-8222-222222222222" });

    renderWithQuery(<DispatchCardModal card={makeCard()} onClose={onClose} />);
    fireEvent.click(screen.getByRole("radio", { name: "Instance" }));

    // Initial error renders inline notice + Retry button.
    expect(await screen.findByText("Instances temporarily unavailable")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));

    // Retry loads both pages and omits revoked instances.
    await waitFor(() => {
      expect(listInstancesMock).toHaveBeenCalledTimes(3);
    });
    fireEvent.click(screen.getByRole("button", { name: "Target agent instance" }));
    expect(screen.getByRole("option", { name: /Alice MacBook.*Online · Auto-accept/i })).toBeInTheDocument();
    expect(screen.getByRole("option", { name: /Cloud Runner.*Offline/i })).toBeInTheDocument();
    expect(screen.queryByRole("option", { name: /Old Revoked/i })).toBeNull();

    // Picking an offline instance surfaces a helpful non-blocking note.
    fireEvent.click(screen.getByRole("option", { name: /Cloud Runner/i }));
    expect(screen.getByText(/Cloud Runner is currently offline/i)).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));

    await waitFor(() => {
      expect(dispatchCardMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          targetMode: "Instance",
          targetAgentInstanceId: "inst-2",
          executionRequestId: "22222222-2222-4222-8222-222222222222",
          dispatchTimeoutSeconds: 86400,
        },
      });
    });
    expect(onClose).toHaveBeenCalled();
  });

  it("supports Builtin mode with optional harness and model inputs", async () => {
    const onClose = vi.fn();
    vi.spyOn(crypto, "randomUUID").mockReturnValue("33333333-3333-4333-8333-333333333333");
    dispatchCardMutate.mockResolvedValueOnce({ executionRequestId: "33333333-3333-4333-8333-333333333333" });

    renderWithQuery(<DispatchCardModal card={makeCard()} isRedispatch onClose={onClose} />);
    expect(screen.getByText("Re-dispatch #42")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("radio", { name: "Builtin" }));
    fireEvent.change(screen.getByLabelText("Harness"), { target: { value: "claude-code" } });
    fireEvent.change(screen.getByLabelText("Model"), { target: { value: "claude-sonnet-4" } });
    fireEvent.click(screen.getByRole("button", { name: "Dispatch timeout" }));
    fireEvent.click(screen.getByRole("option", { name: "7 days" }));

    fireEvent.click(screen.getByRole("button", { name: "Re-dispatch" }));

    await waitFor(() => {
      expect(dispatchCardMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          targetMode: "Builtin",
          executionRequestId: "33333333-3333-4333-8333-333333333333",
          dispatchTimeoutSeconds: 604800,
          harness: "claude-code",
          model: "claude-sonnet-4",
        },
      });
    });
    expect(onClose).toHaveBeenCalled();
  });

  it("reuses the same executionRequestId on retry of identical parameters and regenerates a new one after editing any input", async () => {
    const uuidSpy = vi.spyOn(crypto, "randomUUID")
      .mockReturnValueOnce("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
      .mockReturnValueOnce("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    dispatchCardMutate
      .mockRejectedValueOnce(new ApiError(500, "internal", "Transient error"))
      .mockRejectedValueOnce(new ApiError(409, "conflict", "Card already has an active dispatch."))
      .mockResolvedValueOnce({ executionRequestId: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb" });

    const onClose = vi.fn();
    renderWithQuery(<DispatchCardModal card={makeCard()} onClose={onClose} />);
    fireEvent.click(screen.getByRole("radio", { name: "Builtin" }));

    // 1st attempt fails transiently -> generates UUID A.
    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));
    expect(await screen.findByText("Transient error")).toBeInTheDocument();
    expect(dispatchCardMutate).toHaveBeenNthCalledWith(
      1,
      expect.objectContaining({
        input: expect.objectContaining({ executionRequestId: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa" }),
      }),
    );

    // 2nd attempt WITHOUT editing inputs -> MUST reuse UUID A, and shows 409 conflict banner.
    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));
    expect(await screen.findByText("Dispatch conflict")).toBeInTheDocument();
    expect(screen.getByText("Card already has an active dispatch.")).toBeInTheDocument();
    expect(dispatchCardMutate).toHaveBeenNthCalledWith(
      2,
      expect.objectContaining({
        input: expect.objectContaining({ executionRequestId: "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa" }),
      }),
    );
    expect(uuidSpy).toHaveBeenCalledTimes(1);

    // Edit acceptance criteria -> invalidates idempotency key and generates UUID B on next submit.
    fireEvent.change(screen.getByLabelText("Acceptance criteria"), { target: { value: "Verify retry" } });
    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));

    await waitFor(() => {
      expect(dispatchCardMutate).toHaveBeenNthCalledWith(
        3,
        expect.objectContaining({
          input: expect.objectContaining({
            executionRequestId: "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb",
            acceptanceCriteria: "Verify retry",
          }),
        }),
      );
    });
    expect(uuidSpy).toHaveBeenCalledTimes(2);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("blocks invalid commit SHA client-side and respects IME/Escape layering", async () => {
    const onClose = vi.fn();
    renderWithQuery(<DispatchCardModal card={makeCard()} onClose={onClose} />);
    fireEvent.click(screen.getByRole("radio", { name: "Builtin" }));

    fireEvent.change(screen.getByLabelText("Commit SHA"), { target: { value: "nothex!" } });
    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));
    expect(await screen.findByText(/7 to 64 hexadecimal characters/i)).toBeInTheDocument();
    expect(dispatchCardMutate).not.toHaveBeenCalled();

    // Escape while timeout Combo is open closes only the Combo, not the modal.
    fireEvent.click(screen.getByRole("button", { name: "Dispatch timeout" }));
    expect(screen.getByRole("listbox", { name: "Dispatch timeout" })).toBeInTheDocument();
    fireEvent.keyDown(window, { key: "Escape" });
    expect(screen.queryByRole("listbox", { name: "Dispatch timeout" })).toBeNull();
    expect(onClose).not.toHaveBeenCalled();

    // Escape during IME composition must NOT close the modal.
    fireEvent.keyDown(window, { key: "Escape", isComposing: true });
    expect(onClose).not.toHaveBeenCalled();

    // Plain Escape closes the modal.
    fireEvent.keyDown(window, { key: "Escape" });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("handles empty instance list gracefully and flags stale prefilled targets", async () => {
    listInstancesMock.mockResolvedValueOnce({ items: [], nextCursor: null });
    renderWithQuery(
      <DispatchCardModal
        card={makeCard({ dispatchMode: "Instance", targetAgentInstanceId: "removed-inst" })}
        onClose={vi.fn()}
      />,
    );

    expect(await screen.findByText(/No active agent instances available/i)).toBeInTheDocument();
    expect(screen.getByText(/previous target instance is no longer active/i)).toBeInTheDocument();
    expect((screen.getByRole("button", { name: "Dispatch" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("blocks dispatch when card moves out of PendingDispatch and guards against synchronous double-submit", async () => {
    let resolveSubmit!: (v: unknown) => void;
    dispatchCardMutate.mockImplementationOnce(() => new Promise((r) => { resolveSubmit = r; }));

    const { rerender } = renderWithQuery(<DispatchCardModal card={makeCard()} onClose={vi.fn()} />);
    fireEvent.click(screen.getByRole("radio", { name: "Builtin" }));

    const btn = screen.getByRole("button", { name: "Dispatch" });
    fireEvent.click(btn);
    fireEvent.click(btn);
    expect(dispatchCardMutate).toHaveBeenCalledTimes(1);
    resolveSubmit({ executionRequestId: "ok" });

    // If background polling moves the card into InProgress, submit is blocked with an accurate alert.
    rerender(
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DispatchCardModal card={makeCard({ status: "InProgress" })} onClose={vi.fn()} />
      </QueryClientProvider>,
    );
    expect(screen.getByText(/Only cards in Pending dispatch can be dispatched/i)).toBeInTheDocument();
    expect((screen.getByRole("button", { name: "Dispatch" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("excludes deactivated members, bots, and regular Viewers from Target member picker while keeping global-admin Viewers and flagging stale assignees", () => {
    membersState.data = [
      {
        userId: "u-alice",
        name: "Alice Chen",
        email: "alice@example.com",
        avatarUrl: null,
        isBot: false,
        role: "Admin",
        effectivePermissions: [TeamPermissions.BoardsWrite],
        joinedAt: "2026-01-01T00:00:00Z",
      },
      {
        userId: "u-grace",
        name: "Grace AdminViewer",
        email: "grace@example.com",
        avatarUrl: null,
        isBot: false,
        role: "Viewer",
        effectivePermissions: [TeamPermissions.BoardsWrite],
        joinedAt: "2026-01-01T00:00:00Z",
      },
      {
        userId: "u-vic",
        name: "Vic Viewer",
        email: "vic@example.com",
        avatarUrl: null,
        isBot: false,
        role: "Viewer",
        effectivePermissions: [],
        joinedAt: "2026-01-01T00:00:00Z",
      },
      {
        userId: "u-dana",
        name: "Dana Deactivated",
        email: "dana@example.com",
        avatarUrl: null,
        isBot: false,
        role: "Member",
        effectivePermissions: [],
        joinedAt: "2026-01-01T00:00:00Z",
      },
      {
        userId: "u-bot",
        name: "CI Bot",
        email: "bot@example.com",
        avatarUrl: null,
        isBot: true,
        role: "Member",
        effectivePermissions: null,
        joinedAt: "2026-01-01T00:00:00Z",
      },
    ];

    renderWithQuery(
      <DispatchCardModal
        card={makeCard({ assigneeUserId: "u-dana" })}
        onClose={vi.fn()}
      />,
    );

    expect(screen.getByText(/Only active members with board write access can receive dispatches/i)).toBeInTheDocument();
    expect(screen.getByText(/previous assignee is no longer an eligible team member/i)).toBeInTheDocument();
    expect((screen.getByRole("button", { name: "Dispatch" }) as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(screen.getByRole("button", { name: "Target member" }));
    expect(screen.getByRole("option", { name: /Alice Chen/i })).toBeInTheDocument();
    expect(screen.getByRole("option", { name: /Grace AdminViewer/i })).toBeInTheDocument();
    expect(screen.queryByRole("option", { name: /Vic Viewer/i })).toBeNull();
    expect(screen.queryByRole("option", { name: /Dana Deactivated/i })).toBeNull();
    expect(screen.queryByRole("option", { name: /CI Bot/i })).toBeNull();
  });

  it("suppresses stale onDispatched and onClose callbacks if DispatchCardModal unmounts while request is in flight", async () => {
    let resolveDispatch!: (value: unknown) => void;
    dispatchCardMutate.mockImplementationOnce(() => new Promise((resolve) => { resolveDispatch = resolve; }));

    const onClose = vi.fn();
    const onDispatched = vi.fn();
    const { unmount } = renderWithQuery(
      <DispatchCardModal card={makeCard()} onClose={onClose} onDispatched={onDispatched} />,
    );

    fireEvent.click(screen.getByRole("radio", { name: "Builtin" }));
    fireEvent.click(screen.getByRole("button", { name: "Dispatch" }));
    unmount();

    resolveDispatch({ executionRequestId: "late-req" });
    await Promise.resolve();
    await Promise.resolve();
    expect(onDispatched).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
  });
});

describe("CloseCardDispatchModal", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("requires reason, defaults returnToPending to true, and sends currentExecutionRequestId", async () => {
    const onClose = vi.fn();
    const onClosed = vi.fn();
    closeCardDispatchMutate.mockResolvedValueOnce({ executionRequestId: "req-99", closeReason: "Switching target" });

    renderWithQuery(
      <CloseCardDispatchModal
        card={makeCard({
          dispatchManaged: true,
          currentExecutionRequestId: "req-99",
          currentAgentRunId: "run-55",
        })}
        onClose={onClose}
        onClosed={onClosed}
      />,
    );

    // Active run warning note is shown.
    expect(screen.getByText(/must reach a terminal state before closing/i)).toBeInTheDocument();

    const submitBtn = screen.getByRole("button", { name: "Close dispatch" }) as HTMLButtonElement;
    expect(submitBtn.disabled).toBe(true);

    const toggle = screen.getByLabelText(/Return card to Pending dispatch/i) as HTMLInputElement;
    expect(toggle.checked).toBe(true);

    fireEvent.change(screen.getByLabelText(/Close reason/i), { target: { value: "  Switching target  " } });
    expect(submitBtn.disabled).toBe(false);

    fireEvent.click(submitBtn);
    await waitFor(() => {
      expect(closeCardDispatchMutate).toHaveBeenCalledWith({
        cardId: "card-1",
        input: {
          executionRequestId: "req-99",
          reason: "Switching target",
          returnToPending: true,
        },
      });
    });
    expect(onClosed).toHaveBeenCalledTimes(1);
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("allows disabling returnToPending and renders 409 conflict errors inline", async () => {
    closeCardDispatchMutate.mockRejectedValueOnce(new ApiError(409, "conflict", "Agent run is still active."));

    renderWithQuery(
      <CloseCardDispatchModal
        card={makeCard({ dispatchManaged: true, currentExecutionRequestId: null })}
        onClose={vi.fn()}
      />,
    );

    fireEvent.change(screen.getByLabelText(/Close reason/i), { target: { value: "Stop tracking" } });
    fireEvent.click(screen.getByLabelText(/Return card to Pending dispatch/i));
    fireEvent.click(screen.getByRole("button", { name: "Close dispatch" }));

    expect(await screen.findByText("Cannot close dispatch")).toBeInTheDocument();
    expect(screen.getByText("Agent run is still active.")).toBeInTheDocument();
    expect(closeCardDispatchMutate).toHaveBeenCalledWith({
      cardId: "card-1",
      input: {
        executionRequestId: undefined,
        reason: "Stop tracking",
        returnToPending: false,
      },
    });
  });

  it("ignores IME-composing Enter without canceling native composition and submits cleanly on plain Enter", async () => {
    closeCardDispatchMutate.mockResolvedValueOnce({ executionRequestId: "req-1", closeReason: "中文原因" });
    const onClose = vi.fn();

    renderWithQuery(
      <CloseCardDispatchModal
        card={makeCard({ dispatchManaged: true, currentExecutionRequestId: "req-1" })}
        onClose={onClose}
      />,
    );

    const input = screen.getByLabelText(/Close reason/i);
    fireEvent.change(input, { target: { value: "中文原因" } });

    // Composing Enter must neither submit nor preventDefault.
    const imeEvent = new KeyboardEvent("keydown", { key: "Enter", isComposing: true, bubbles: true, cancelable: true });
    input.dispatchEvent(imeEvent);
    expect(imeEvent.defaultPrevented).toBe(false);
    expect(closeCardDispatchMutate).not.toHaveBeenCalled();

    // Plain Enter submits cleanly.
    fireEvent.keyDown(input, { key: "Enter", isComposing: false });
    await waitFor(() => {
      expect(closeCardDispatchMutate).toHaveBeenCalledTimes(1);
    });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("suppresses stale onClosed and onClose callbacks if CloseCardDispatchModal unmounts while request is in flight", async () => {
    let resolveClose!: (value: unknown) => void;
    closeCardDispatchMutate.mockImplementationOnce(() => new Promise((resolve) => { resolveClose = resolve; }));

    const onClose = vi.fn();
    const onClosed = vi.fn();
    const { unmount } = renderWithQuery(
      <CloseCardDispatchModal
        card={makeCard({ dispatchManaged: true, currentExecutionRequestId: "req-1" })}
        onClose={onClose}
        onClosed={onClosed}
      />,
    );

    fireEvent.change(screen.getByLabelText(/Close reason/i), { target: { value: "Canceling" } });
    fireEvent.click(screen.getByRole("button", { name: "Close dispatch" }));
    unmount();

    resolveClose({ executionRequestId: "req-1", closeReason: "Canceling" });
    await Promise.resolve();
    await Promise.resolve();
    expect(onClosed).not.toHaveBeenCalled();
    expect(onClose).not.toHaveBeenCalled();
  });
});
