import { beforeEach, describe, expect, it, vi } from "vitest";

const fetchJsonMock = vi.fn();

vi.mock("./request", () => ({
  fetchJson: (...args: unknown[]) => fetchJsonMock(...args),
}));

import { boardsApi } from "./boards";

describe("boardsApi WP5 dispatch endpoints", () => {
  beforeEach(() => {
    fetchJsonMock.mockReset();
  });

  it("POSTs dispatch payload to /api/board-cards/{cardId}/dispatch", async () => {
    const response = {
      card: { id: "card-1" },
      executionRequestId: "req-1",
      assignmentRevision: 1,
      dispatchMode: "Instance",
      targetAssigneeUserId: "user-1",
      targetAgentInstanceId: "inst-1",
      dispatchDeadlineAt: "2026-12-19T00:00:00Z",
      commitSha: "abcdef1",
      acceptanceCriteria: "All tests pass",
      agentRunId: null,
    };
    fetchJsonMock.mockResolvedValueOnce(response);

    const input = {
      targetMode: "Instance" as const,
      targetAgentInstanceId: "inst-1",
      executionRequestId: "req-1",
      dispatchTimeoutSeconds: 86400,
      commitSha: "abcdef1",
      acceptanceCriteria: "All tests pass",
    };

    const result = await boardsApi.dispatchCard("card-1", input);
    expect(result).toEqual(response);
    expect(fetchJsonMock).toHaveBeenCalledWith("/api/board-cards/card-1/dispatch", {
      method: "POST",
      body: JSON.stringify(input),
    });
  });

  it("POSTs close dispatch payload to /api/board-cards/{cardId}/dispatch/close", async () => {
    const response = {
      card: { id: "card-1" },
      executionRequestId: "req-1",
      assignmentRevision: 1,
      closedAt: "2026-12-18T12:00:00Z",
      closeReason: "Reassigning",
    };
    fetchJsonMock.mockResolvedValueOnce(response);

    const input = {
      executionRequestId: "req-1",
      reason: "Reassigning",
      returnToPending: true,
    };

    const result = await boardsApi.closeCardDispatch("card-1", input);
    expect(result).toEqual(response);
    expect(fetchJsonMock).toHaveBeenCalledWith("/api/board-cards/card-1/dispatch/close", {
      method: "POST",
      body: JSON.stringify(input),
    });
  });
});
