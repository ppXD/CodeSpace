import { screen } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";

import { agentsApi, type AgentRunSummary } from "@/api/agents";
import { ApiError } from "@/api/request";
import { renderRoute, stubFetch } from "@/test/route-harness";

vi.mock("@/components/workflows/AgentRunTimeline", () => ({
  AgentRunTimeline: () => <div>Agent run timeline</div>,
}));
vi.mock("@/components/workflows/AgentToolCalls", () => ({
  AgentToolCalls: () => <div>Agent run tool calls</div>,
}));

const me = {
  id: "u",
  email: "u@test.local",
  name: "U",
  teams: [{ slug: "acme", id: "team-1", name: "Acme", kind: "Workspace", role: "Member", permissions: [] }],
  permissions: [],
  passwordMustChange: false,
};

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  localStorage.clear();
});

it("explains missing permission with the agent run ID and team name", async () => {
  stubFetch({ "/api/users/me": me });
  vi.spyOn(agentsApi, "getRun").mockRejectedValue(new ApiError(403, "forbidden", "Forbidden"));

  await renderRoute("/teams/acme/agents/runs/run-123");

  expect(await screen.findByText(/You don't have permission to view this agent run/i)).toBeVisible();
  expect(screen.getAllByText(/run-123/).length).toBeGreaterThanOrEqual(1);
  expect(screen.getByText(/team Acme/i)).toBeVisible();
});

it("renders a single agent run with its goal and run timeline", async () => {
  stubFetch({ "/api/users/me": me });
  const run: AgentRunSummary = {
    id: "run-123",
    status: "Succeeded",
    harness: "codex-cli",
    goal: "Fix the flaky test",
    error: null,
    startedAt: null,
    heartbeatAt: null,
    completedAt: null,
    createdDate: "2026-01-01T00:00:00Z",
  };
  vi.spyOn(agentsApi, "getRun").mockResolvedValue(run);

  await renderRoute("/teams/acme/agents/runs/run-123");

  expect(await screen.findByText("Succeeded")).toBeVisible();
  expect(screen.getByText("Fix the flaky test")).toBeVisible();
  expect(screen.getByText("Agent run timeline")).toBeVisible();
  expect(screen.getByText("Agent run tool calls")).toBeVisible();
});
