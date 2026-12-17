import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import type { WorkflowRunWaitInfo } from "@/api/workflows";
import { SuspendedPanel } from "./RunDetailView";

/**
 * SuspendedPanel is the resume affordance shown on a Suspended run. These pin the behaviour the
 * human-in-the-loop flow depends on:
 *   1. an Approval wait renders the prompt + Approve/Reject;
 *   2. Approve / Reject post the correct decision (with the optional comment);
 *   3. a Timer wait shows a wake hint, NOT approval buttons.
 */

const { mutate, useWorkflowRunMock, useBoardCardDetailMock, reveal, permissions } = vi.hoisted(() => ({
  mutate: vi.fn(),
  useWorkflowRunMock: vi.fn(),
  useBoardCardDetailMock: vi.fn(),
  reveal: { mutateAsync: vi.fn(), reset: vi.fn(), isPending: false, error: null as unknown },
  permissions: { held: new Set<string>() },
}));

vi.mock("@/hooks/use-boards", () => ({
  useBoardCardDetail: (cardId: string | undefined) => useBoardCardDetailMock(cardId),
}));

vi.mock("@/hooks/use-workflows", () => ({
  useResumeRun: () => ({ mutate, isPending: false, isError: false }),
  useRevealCallbackUrl: () => reveal,
  isRunActive: (status: string) => !["Success", "Failure", "Cancelled"].includes(status),
  // Used by the embedded child RunDetailView for a Subworkflow wait.
  useWorkflowRun: (runId: string) => useWorkflowRunMock(runId),
  useWorkflowRunDetail: (runId: string) => useWorkflowRunMock(runId),
  useWorkflowRunPendingWait: (runId: string) => ({ isLoading: false, error: null, data: { runId, wait: { id: "wait-1", nodeId: "review", kind: "Approval", token: "ctok", wakeAt: null, promptState: "Exact", promptPrefix: "Approve the review?" } } }),
  useWorkflow: () => ({ data: undefined, isLoading: false }),
  useNodeManifests: () => ({ data: [] }),
  useRunPhases: () => ({ data: undefined }),   // the embedded child is nested → phases query is disabled anyway
}));

vi.mock("@/hooks/use-team-management", () => ({
  TeamPermissions: { RunsControl: "runs.control" },
  useTeamPermissions: () => ({ can: (permission: string) => permissions.held.has(permission), role: null, isPersonal: false }),
}));

vi.mock("@/hooks/use-workflow-run-view-metadata", () => ({
  useWorkflowRunViewMetadata: (runId: string) => ({ isLoading: false, error: null, data: {
    runId, runNumber: 1, workflowId: "w", workflowVersion: 1, sourceType: "workflow.child", parentRunId: null,
    status: "Suspended", hasError: false, startedAt: null, completedAt: null, createdDate: "2026-01-01T00:00:00Z",
    scope: "LineageMerged", cellsAvailability: "Available", linksAvailability: "Available", cells: [],
    topologyAvailability: "Available", topology: { nodes: [], edges: [] },
  } }),
}));

// The embedded child RunDetailView's node rows read each node's agent-run status for their badge; mock the
// hooks so they render without a QueryClient (these child nodes carry no agent run → no-op).
vi.mock("@/hooks/use-agents", () => ({
  useAgentRun: () => ({ data: undefined }),
  useAgentRunEventPreview: () => ({ data: [] }),
  useAgentRunEventWindow: () => ({ data: [], isLoading: false, isLoadingOlder: false, error: null, hasOlder: false, olderEventsOmitted: false, newerEventsOmitted: false, atLatest: true, loadOlder: vi.fn(), returnToLatest: vi.fn() }),
  useToolCallWindow: () => ({ data: [], hasLoaded: true, isLoading: false, isLoadingOlder: false, error: null, hasOlder: false, olderItemsOmitted: false, newerItemsOmitted: false, atLatest: true, loadOlder: vi.fn(), returnToLatest: vi.fn() }),
}));

function approvalWait(prompt: string): WorkflowRunWaitInfo {
  return { id: "wait-a", nodeId: "approval", kind: "Approval", token: "tok-1", payload: { prompt } };
}

// A run read never carries a Callback's token: the API sends this placeholder in its place (WorkflowWaitKinds.WithheldBearerToken).
const callbackWait: WorkflowRunWaitInfo = { id: "wait-cb", nodeId: "cb", kind: "Callback", token: "withheld-reload-the-page-to-reveal", payload: {} };

describe("SuspendedPanel", () => {
  it("approves with the typed comment", () => {
    render(<SuspendedPanel runId="run-1" wait={approvalWait("Deploy to production?")} />);

    expect(screen.getByText("Deploy to production?")).toBeTruthy();

    fireEvent.change(screen.getByPlaceholderText("Comment (optional)"), { target: { value: "  ship it  " } });
    fireEvent.click(screen.getByText("Approve"));

    expect(mutate).toHaveBeenCalledWith({ approved: true, comment: "ship it" });
  });

  it("rejects, and omits an empty comment", () => {
    mutate.mockClear();
    render(<SuspendedPanel runId="run-1" wait={approvalWait("OK?")} />);

    fireEvent.click(screen.getByText("Reject"));

    expect(mutate).toHaveBeenCalledWith({ approved: false, comment: undefined });
  });

  it("shows a wake hint for a Timer wait — no approval buttons", () => {
    const wait: WorkflowRunWaitInfo = { id: "wait-t", nodeId: "sleep", kind: "Timer", token: "tok-2", wakeAt: "2026-05-30T11:00:00Z", payload: {} };
    render(<SuspendedPanel runId="run-1" wait={wait} />);

    expect(screen.queryByText("Approve")).toBeNull();
    expect(screen.getByText(/Resumes around/)).toBeTruthy();
  });

  it("hides the callback URL until a member who can control runs reveals it — then shows the URL the run resumes on", async () => {
    permissions.held = new Set(["runs.control"]);
    reveal.mutateAsync.mockResolvedValueOnce({ waitId: "wait-cb", path: "/api/workflows/callbacks/0123456789abcdef0123456789abcdef" });
    render(<SuspendedPanel runId="run-1" wait={callbackWait} />);

    expect(screen.queryByText("Approve")).toBeNull();
    expect(screen.queryByDisplayValue(/\/api\/workflows\/callbacks\//)).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: /Reveal URL/ }));

    expect(await screen.findByDisplayValue(`${window.location.origin}/api/workflows/callbacks/0123456789abcdef0123456789abcdef`)).toBeTruthy();
    expect(reveal.mutateAsync).toHaveBeenCalledWith("wait-cb");
  });

  it("drops a revealed URL when the pending callback wait changes — the old URL resumes nothing", async () => {
    // Parallel callback branches, or a loop that re-parks: the run stays Suspended while the poll moves to another wait.
    permissions.held = new Set(["runs.control"]);
    reveal.mutateAsync.mockClear();
    reveal.reset.mockClear();
    reveal.mutateAsync.mockResolvedValueOnce({ waitId: "wait-cb", path: "/api/workflows/callbacks/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" });
    const { rerender } = render(<SuspendedPanel runId="run-1" wait={callbackWait} />);

    fireEvent.click(screen.getByRole("button", { name: /Reveal URL/ }));
    expect(await screen.findByDisplayValue(/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa$/)).toBeTruthy();

    rerender(<SuspendedPanel runId="run-1" wait={{ ...callbackWait, id: "wait-cb-2", nodeId: "cb2" }} />);

    expect(screen.queryByDisplayValue(/\/api\/workflows\/callbacks\//)).toBeNull();
    expect(screen.getByRole("button", { name: /Reveal URL/ })).toBeTruthy();
    expect(reveal.mutateAsync).toHaveBeenCalledTimes(1);
  });

  it("offers a viewer no reveal, and says who can", () => {
    permissions.held = new Set();
    reveal.mutateAsync.mockClear();
    render(<SuspendedPanel runId="run-1" wait={callbackWait} />);

    expect(screen.queryByRole("button", { name: /Reveal URL/ })).toBeNull();
    expect(screen.getByText(/Only members who can control runs can reveal it/)).toBeTruthy();
    expect(reveal.mutateAsync).not.toHaveBeenCalled();
  });

  it("shows the URL an API from before the reveal still projects — this page served first in a deploy, or the API rolled back alone", () => {
    // That API has no reveal route and hands every member the token itself, as it always did; asking it would answer 404.
    permissions.held = new Set(["runs.control"]);
    reveal.mutateAsync.mockClear();
    render(<SuspendedPanel runId="run-1" wait={{ ...callbackWait, token: "0123456789abcdef0123456789abcdef" }} />);

    expect(screen.getByDisplayValue(`${window.location.origin}/api/workflows/callbacks/0123456789abcdef0123456789abcdef`)).toBeTruthy();
    expect(reveal.mutateAsync).not.toHaveBeenCalled();
  });

  it("embeds the live child run for a Subworkflow wait, with its approval operable inline", () => {
    mutate.mockClear();
    // The child run is itself suspended on its own approval.
    useWorkflowRunMock.mockReturnValue({
      isLoading: false,
      error: null,
      data: {
        id: "child-1", workflowId: "w", workflowVersion: 1, sourceType: "workflow.child",
        normalizedPayload: {}, status: "Suspended", error: null, startedAt: null, completedAt: null,
        nodes: [{ nodeId: "review", iterationKey: "", status: "Suspended", inputs: {}, outputs: {}, error: null, startedAt: null, completedAt: null }],
        pendingWait: { id: "wait-review", nodeId: "review", kind: "Approval", token: "ctok", payload: { prompt: "Approve the review?" } },
      },
    });

    render(<SuspendedPanel runId="parent-1" wait={{ id: "wait-sub", nodeId: "sub", kind: "Subworkflow", token: "child-1", payload: {} }} />);

    // The embedded child's bounded pending action is visible…
    expect(screen.getByText("Approve the review?")).toBeTruthy(); // the child's approval prompt
    // …and approving the child resolves the CHILD run (which the engine then turns into a parent resume).
    fireEvent.click(screen.getByText("Approve"));
    expect(mutate).toHaveBeenCalledWith({ approved: true, comment: undefined });
  });

  it("stops embedding once nesting is too deep — shows the child run id instead of fetching", () => {
    useWorkflowRunMock.mockClear();

    render(<SuspendedPanel runId="p" wait={{ id: "wait-deep", nodeId: "sub", kind: "Subworkflow", token: "deep-child", payload: {} }} depth={3} />);

    expect(screen.getByText("deep-child")).toBeTruthy();
    expect(useWorkflowRunMock).not.toHaveBeenCalled();
  });

  it("renders live card status and active lease for a BoardCard wait", () => {
    useBoardCardDetailMock.mockReturnValue({
      isLoading: false,
      error: null,
      data: {
        card: {
          id: "card-99",
          cardNumber: 42,
          title: "Implement OAuth callback",
          status: "InProgress",
          activeLease: { agentName: "Local Agent", clientInstanceId: "workstation-1" },
        },
        timeline: [],
      },
    });

    render(
      <SuspendedPanel
        runId="run-board"
        wait={{ id: "wait-bc", nodeId: "wait_card", kind: "BoardCard", token: "card-99", wakeAt: "2026-12-15T12:00:00Z", payload: {} }}
      />,
    );

    expect(useBoardCardDetailMock).toHaveBeenCalledWith("card-99");
    expect(screen.getByText("Waiting for board card")).toBeTruthy();
    expect(screen.getByText("#42")).toBeTruthy();
    expect(screen.getByText(/Implement OAuth callback/)).toBeTruthy();
    expect(screen.getByText("Local Agent")).toBeTruthy();
    expect(screen.getByText(/Times out around/)).toBeTruthy();
  });
});
