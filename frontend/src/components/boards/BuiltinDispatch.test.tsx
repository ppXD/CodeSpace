import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { agentsApi, type AgentDefinitionSummary } from "@/api/agents";
import type { BoardCardDto, DispatchBoardCardInput, DispatchBoardCardResult } from "@/api/boards";

import { DispatchCardModal } from "./BoardDispatchModals";
import { isCardDispatchExpired } from "./boardDispatchUtils";
import { makeCard } from "./dispatchTestFixtures";

const dispatch = vi.fn<({ input }: { input: DispatchBoardCardInput }) => Promise<unknown>>();

vi.mock("@/hooks/use-boards", () => ({
  useBoardMutations: () => ({ dispatchCard: { mutateAsync: dispatch, isPending: false } }),
}));
vi.mock("@/hooks/use-team-members", () => ({
  useTeamMembers: () => ({ data: [{ userId: "member", role: "Member", name: "Sam", isBot: false }] }),
}));

const reviewer: AgentDefinitionSummary = {
  id: "a1", teamId: "team-1", slug: "review", name: "API Reviewer", description: null,
  systemPrompt: "Review", model: "team-model", defaultAutonomy: null, tools: null,
  origin: "Authored", packName: null, boundSkills: [], createdDate: "2026-01-01T00:00:00Z",
};
const writer = { ...reviewer, id: "a2", slug: "write", name: "Writer" };
const expired = makeCard({
  dispatchMode: "Builtin", dispatchManaged: true, agentDefinitionId: "a1", agentDefinitionName: "Old name",
  currentExecutionRequestId: "req-1", assignmentRevision: 1, dispatchDeadlineAt: "2020-01-01T00:00:00Z",
});

function open(card = makeCard({ dispatchMode: "Builtin" })) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000 } } });
  const onClose = vi.fn();
  const onDispatched = vi.fn();
  function modal(current: BoardCardDto) {
    return (
      <QueryClientProvider client={client}>
        <DispatchCardModal card={current} isRedispatch={isCardDispatchExpired(current)}
          onClose={onClose} onDispatched={onDispatched} />
      </QueryClientProvider>
    );
  }
  const view = render(modal(card));
  return { client, onClose, onDispatched, update: (next: BoardCardDto) => view.rerender(modal(next)) };
}

const submit = () => screen.getByRole("button", { name: /^(Re-dispatch|Dispatch)$/ });
const switchTo = (name: string) => fireEvent.click(screen.getByRole("radio", { name }));

async function beginRedispatch() {
  let finish!: (result: DispatchBoardCardResult) => void;
  dispatch.mockReturnValueOnce(new Promise<DispatchBoardCardResult>((resolve) => { finish = resolve; }));
  const view = open(expired);
  await screen.findByText("API Reviewer");
  fireEvent.click(submit());
  const executionRequestId = dispatch.mock.calls[0][0].input.executionRequestId!;
  const card = {
    ...expired, assignmentRevision: 2, currentExecutionRequestId: executionRequestId,
    dispatchDeadlineAt: "2099-01-01T00:00:00Z",
  };
  const result: DispatchBoardCardResult = {
    card, executionRequestId, assignmentRevision: 2, dispatchMode: "Builtin",
    targetAssigneeUserId: null, targetAgentInstanceId: null, dispatchDeadlineAt: card.dispatchDeadlineAt,
    commitSha: null, acceptanceCriteria: null, agentRunId: "run-1",
  };
  return { ...view, card, result, finish };
}

async function pick(name: RegExp) {
  fireEvent.focus(await screen.findByRole("textbox", { name: /pick an agent/i }));
  fireEvent.mouseDown(screen.getByRole("option", { name }));
}

describe("Builtin dispatch", () => {
  beforeEach(() => {
    dispatch.mockReset().mockResolvedValue({});
    vi.spyOn(agentsApi, "listAgentDefinitions").mockResolvedValue([reviewer, writer]);
  });
  afterEach(() => vi.restoreAllMocks());

  it("defaults to custom, sends only the chosen definition and keys retries on the effective payload", async () => {
    dispatch.mockRejectedValue(new Error("Network"));
    open();
    fireEvent.change(screen.getByLabelText("Harness"), { target: { value: "custom-cli" } });
    fireEvent.change(screen.getByLabelText("Model"), { target: { value: "custom-model" } });
    expect(agentsApi.listAgentDefinitions).not.toHaveBeenCalled();
    switchTo("Agent");
    expect(submit()).toBeDisabled();
    expect(screen.queryByLabelText("Model")).toBeNull();
    await pick(/API Reviewer/);
    fireEvent.click(submit());
    await screen.findByRole("alert");
    const first = dispatch.mock.calls[0][0].input;
    expect(first).toEqual({ targetMode: "Builtin", dispatchTimeoutSeconds: 86400,
      agentDefinitionId: "a1", executionRequestId: expect.any(String) });
    switchTo("Custom execution");
    fireEvent.change(screen.getByLabelText("Model"), { target: { value: "edited-model" } });
    switchTo("Agent");
    await waitFor(() => expect(submit()).toBeEnabled());
    fireEvent.click(submit());
    await screen.findByRole("alert");
    expect(dispatch.mock.calls[1][0].input).toEqual(first);
    await pick(/Writer/);
    fireEvent.click(submit());
    await screen.findByRole("alert");
    const second = dispatch.mock.calls[2][0].input;
    expect(second.agentDefinitionId).toBe("a2");
    expect(second.executionRequestId).not.toBe(first.executionRequestId);
    switchTo("Custom execution");
    fireEvent.click(submit());
    await screen.findByRole("alert");
    expect(dispatch.mock.calls[3][0].input).toEqual({ targetMode: "Builtin", dispatchTimeoutSeconds: 86400,
      harness: "custom-cli", model: "edited-model", executionRequestId: expect.any(String) });
  });

  it("prefills Custom execution with the harness and model frozen into the last dispatch", () => {
    open(makeCard({
      dispatchMode: "Builtin",
      dispatchHarness: "claude-code",
      dispatchModel: "claude-sonnet-4",
    }));
    expect(screen.getByLabelText("Harness")).toHaveValue("claude-code");
    expect(screen.getByLabelText("Model")).toHaveValue("claude-sonnet-4");
  });

  it("closes only the open agent picker on first Escape and requires a valid selection after removal", async () => {
    const { onClose } = open(expired);
    const picker = await screen.findByRole("textbox", { name: /pick an agent/i });
    fireEvent.focus(picker);
    expect(screen.getByRole("listbox")).toBeInTheDocument();
    fireEvent.keyDown(picker, { key: "Escape" });
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(onClose).not.toHaveBeenCalled();
    fireEvent.click(screen.getByRole("button", { name: "Remove API Reviewer" }));
    expect(submit()).toBeDisabled();
    fireEvent.keyDown(picker, { key: "Escape" });
    expect(onClose).toHaveBeenCalledOnce();
  });

  it("requires explicit replacement when the previous definition is missing, even with another team's data", async () => {
    vi.mocked(agentsApi.listAgentDefinitions).mockResolvedValue([{ ...reviewer, teamId: "other" }, writer]);
    open(expired);
    expect(submit()).toBeDisabled();
    expect(await screen.findByText(/no longer available/i)).toBeInTheDocument();
    expect(screen.queryByText("API Reviewer")).toBeNull();
    expect(submit()).toBeDisabled();
    await pick(/Writer/);
    fireEvent.click(submit());
    await waitFor(() => expect(dispatch).toHaveBeenCalledOnce());
    expect(dispatch.mock.calls[0][0].input.agentDefinitionId).toBe("a2");
  });

  it("revalidates the prefilled target, blocks stale cache on failure and supports retry or empty roster", async () => {
    const { client } = open(expired);
    await screen.findByText("API Reviewer");
    expect(submit()).toBeEnabled();
    vi.mocked(agentsApi.listAgentDefinitions).mockRejectedValueOnce(new Error("Offline")).mockResolvedValueOnce([]);
    await act(async () => { await client.invalidateQueries({ queryKey: ["agents"] }); });
    const retry = await screen.findByRole("button", { name: /retry/i });
    expect(submit()).toBeDisabled();
    fireEvent.click(retry);
    expect(submit()).toBeDisabled();
    await screen.findByText(/no team agents/i);
    expect(submit()).toBeDisabled();
    switchTo("Custom execution");
    fireEvent.click(submit());
    await waitFor(() => expect(dispatch).toHaveBeenCalledOnce());
    expect(dispatch.mock.calls[0][0].input).not.toHaveProperty("agentDefinitionId");
  });

  it("ignores late lists and resets selection when switching teams and cards", async () => {
    let resolveList!: (agents: AgentDefinitionSummary[]) => void;
    vi.mocked(agentsApi.listAgentDefinitions)
      .mockReturnValueOnce(new Promise((resolve) => { resolveList = resolve; }))
      .mockResolvedValueOnce([{ ...writer, teamId: "team-2" }]);
    const { update } = open(expired);
    expect(submit()).toBeDisabled();
    update({ ...expired, teamId: "team-2", agentDefinitionId: "a2" });
    await screen.findByText("Writer");
    await act(async () => resolveList([reviewer]));
    expect(screen.queryByText("API Reviewer")).toBeNull();
    expect(screen.getByText("Writer")).toBeInTheDocument();
    update(makeCard({ id: "next", teamId: "team-2", dispatchMode: "Builtin" }));
    expect(screen.getByLabelText("Harness")).toHaveValue("");
    expect(screen.queryByText("Writer")).toBeNull();
  });

  it("does not send the Builtin target in Member mode", async () => {
    open({ ...expired, assigneeUserId: "member" });
    await screen.findByText("API Reviewer");
    switchTo("Team member");
    fireEvent.click(submit());
    await waitFor(() => expect(dispatch).toHaveBeenCalledOnce());
    expect(dispatch.mock.calls[0][0].input).toEqual({ targetMode: "Member", targetUserId: "member",
      executionRequestId: expect.any(String), dispatchTimeoutSeconds: 86400 });
  });

  it("keeps the submitted request current when Dispatched refreshes the card before HTTP success", async () => {
    const { update, card, result, finish, onClose, onDispatched } = await beginRedispatch();
    update(card);
    expect(screen.queryByRole("alert")).toBeNull();
    update({ ...card, status: "InProgress" });
    expect(screen.queryByRole("alert")).toBeNull();
    expect(screen.getByRole("button", { name: "Cancel" })).toBeDisabled();
    expect(onDispatched).not.toHaveBeenCalled();
    await act(async () => finish(result));
    expect(onDispatched).toHaveBeenCalledExactlyOnceWith(result);
    expect(onClose).toHaveBeenCalledOnce();
  });

  it("accepts a fast terminal refresh only once HTTP ties the cleared revision to this request", async () => {
    const { update, card, result, finish, onClose, onDispatched } = await beginRedispatch();
    update({ ...card, status: "Done", currentExecutionRequestId: null });
    expect(screen.queryByRole("alert")).toBeNull();
    expect(onDispatched).not.toHaveBeenCalled();
    await act(async () => finish(result));
    expect(onDispatched).toHaveBeenCalledExactlyOnceWith(result);
    expect(onClose).toHaveBeenCalledOnce();
  });

  it.each(["wrong response ID", "newer revision", "external dispatch", "different card"])(
    "does not accept a cleared request on insufficient evidence: %s", async (scenario) => {
      const { update, card, result, finish, onClose, onDispatched } = await beginRedispatch();
      if (scenario === "external dispatch") update({ ...card, currentExecutionRequestId: "other" });
      update({
        ...card, status: "PendingReview", currentExecutionRequestId: null,
        id: scenario === "different card" ? "other-card" : card.id,
        assignmentRevision: scenario === "newer revision" ? 3 : 2,
      });
      await act(async () => finish(scenario === "wrong response ID" ? { ...result, executionRequestId: "other" } : result));
      expect(onDispatched).not.toHaveBeenCalled();
      expect(onClose).not.toHaveBeenCalled();
      expect(submit()).toBeDisabled();
    },
  );

  it("blocks a superseded assignment and ignores its in-flight completion", async () => {
    const { update, onClose, onDispatched, card, result, finish } = await beginRedispatch();
    expect(dispatch.mock.calls[0][0].input.agentDefinitionId).toBe("a1");
    expect(screen.getByRole("radio", { name: "Custom execution" })).toBeDisabled();
    update(card);
    update({ ...card, assignmentRevision: 3, currentExecutionRequestId: "req-3" });
    await act(async () => finish(result));
    expect(onClose).not.toHaveBeenCalled();
    expect(onDispatched).not.toHaveBeenCalled();
    expect(submit()).toBeDisabled();
    expect(screen.getByRole("button", { name: "Cancel" })).toBeEnabled();
    expect(screen.getByRole("alert")).toHaveTextContent(/dispatch changed/i);
  });
});
