import { Outlet } from "@tanstack/react-router";
import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import { agentInstancesApi, type AgentInstanceDto } from "@/api/agentInstances";
import { agentPoolsApi, type AgentPoolDetailDto, type AgentPoolSummaryDto } from "@/api/agentPools";
import { ApiError } from "@/api/request";
import { DialogProvider } from "@/components/dialog";
import { renderRoute, stubFetch } from "@/test/route-harness";

vi.mock("@/components/AppShell", () => ({
  AppShell: () => (
    <DialogProvider>
      <Outlet />
    </DialogProvider>
  ),
}));

const me = {
  id: "u-owner",
  email: "owner@test.local",
  name: "Owner",
  teams: [
    {
      id: "acme",
      slug: "acme",
      name: "Acme",
      kind: "Workspace",
      role: "Owner",
      permissions: ["agents.write", "boards.write"],
    },
  ],
  permissions: [],
  passwordMustChange: false,
};

const ownedClient: AgentInstanceDto = {
  id: "inst-owned",
  displayName: "Owner MacBook",
  deviceLabel: "mbp-1",
  agentHostType: "client",
  os: "macos",
  harness: "codex-cli",
  model: "gpt-5",
  lifecycleStatus: "Active",
  pauseReason: null,
  autoAcceptEnabled: true,
  maxConcurrentRuns: 4,
  activeRunCount: 1,
  dispatchScope: "OwnerAssignedOnly",
  sourceOrigin: "manual",
  mappedRepositoryIds: ["repo-1", "repo-2"],
  lastSeenAt: "2026-12-30T01:00:00Z",
  connectionStatus: "Online",
  acceptanceStatus: "Auto",
  labels: ["react"],
  repositoryIds: ["repo-1"],
  allowedActions: ["labels", "repository-grants", "settings", "pause", "revoke"],
  version: 3,
};

const otherInstance: AgentInstanceDto = {
  id: "inst-other",
  displayName: "Teammate Box",
  deviceLabel: "linux-box",
  agentHostType: "cloud",
  os: "linux",
  harness: "claude-code",
  model: null,
  lifecycleStatus: "Active",
  pauseReason: null,
  autoAcceptEnabled: true,
  maxConcurrentRuns: 2,
  activeRunCount: 0,
  dispatchScope: "OwnerAssignedOnly",
  sourceOrigin: "cloud",
  lastSeenAt: "2026-12-30T01:00:00Z",
  connectionStatus: "Online",
  acceptanceStatus: "Auto",
  allowedActions: [],
  version: 5,
};

const basePool: AgentPoolSummaryDto = {
  id: "pool-1",
  name: "Frontend Pool",
  slug: "frontend-pool",
  description: "Handles frontend tasks",
  routingStrategy: "least_busy",
  defaultSelector: {
    strategy: "least_busy",
    requiredLabels: ["react"],
    preferredHarness: "codex-cli",
    requiredCapabilities: null,
  },
  memberCount: 1,
  effectiveMemberCount: 0,
  onlineAutoMemberCount: 0,
  version: 2,
  createdDate: "2026-12-30T00:00:00Z",
  lastModifiedDate: "2026-12-30T00:00:00Z",
};

const basePoolDetail: AgentPoolDetailDto = {
  ...basePool,
  members: [
    {
      agentInstanceId: "inst-owned",
      displayName: "Owner MacBook",
      agentHostType: "client",
      harness: "codex-cli",
      model: "gpt-5",
      lifecycleStatus: "Active",
      autoAcceptEnabled: true,
      dispatchScope: "OwnerAssignedOnly",
      connectionStatus: "Online",
      lastSeenAt: "2026-12-30T01:00:00Z",
      maxConcurrentRuns: 4,
      activeRunCount: 1,
      weight: 100,
      effectiveInPool: false,
      autoDispatchEligible: false,
      ineligibleReason: "PoolScopeDisabled",
      addedAt: "2026-12-30T00:00:00Z",
    },
  ],
};

function setupDefaultFetch() {
  stubFetch({
    "/api/users/me": me,
    "/api/repositories": [{ id: "repo-1", fullPath: "acme/web", status: "Active", teamId: "acme" }],
    "/api/agent-pools/pool-1": basePoolDetail,
    "/api/agent-pools": [basePool],
    "/api/agent-instances/inst-owned/runs": { items: [], nextCursor: null },
    "/api/agent-instances/inst-owned": ownedClient,
    "/api/agent-instances": { items: [ownedClient, otherInstance], nextCursor: null },
  });
}

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe("AgentPools route and split-authority controls", () => {
  it("creates and edits pools with read-only slug on edit and inherit capability note", async () => {
    setupDefaultFetch();
    const createSpy = vi.spyOn(agentPoolsApi, "create").mockResolvedValue({
      ...basePoolDetail,
      id: "pool-new",
      name: "Backend Pool",
      slug: "backend-pool",
    });
    const updateSpy = vi.spyOn(agentPoolsApi, "update").mockResolvedValue({
      ...basePoolDetail,
      description: null,
      version: 3,
    });

    await renderRoute("/teams/acme/agents/pools");
    expect(await screen.findByText("Frontend Pool")).toBeVisible();
    expect(screen.getByText("0/1 effective")).toBeVisible();

    // Create pool modal
    fireEvent.click(screen.getByRole("button", { name: "New pool" }));
    const createDialog = await screen.findByRole("dialog", { name: "Create agent pool" });
    expect(within(createDialog).getByText(/Default inherit profiles will not match/i)).toBeVisible();
    expect(within(createDialog).queryByLabelText(/weight/i)).toBeNull();

    fireEvent.change(within(createDialog).getByLabelText(/Pool name/i), {
      target: { value: "Backend Pool" },
    });
    expect((within(createDialog).getByLabelText(/Slug/i) as HTMLInputElement).value).toBe("backend-pool");
    fireEvent.change(within(createDialog).getByLabelText(/Default required labels/i), {
      target: { value: "DotNet, api" },
    });
    fireEvent.change(within(createDialog).getByLabelText(/Default required capabilities/i), {
      target: { value: "SqlMcp" },
    });
    fireEvent.click(within(createDialog).getByRole("button", { name: "Create pool" }));

    await waitFor(() => {
      expect(createSpy).toHaveBeenCalledWith({
        name: "Backend Pool",
        slug: "backend-pool",
        routingStrategy: "least_busy",
        defaultSelector: {
          strategy: "least_busy",
          requiredLabels: ["api", "dotnet"],
          preferredHarness: "",
          requiredCapabilities: ["sqlmcp"],
        },
      });
    });

    // Edit pool modal: slug must be read-only
    fireEvent.click(screen.getByRole("button", { name: "Edit" }));
    const editDialog = await screen.findByRole("dialog", { name: /Edit pool/i });
    expect((within(editDialog).getByLabelText(/Slug/i) as HTMLInputElement).readOnly).toBe(true);
    fireEvent.change(within(editDialog).getByLabelText(/Description/i), { target: { value: "" } });
    fireEvent.click(within(editDialog).getByRole("button", { name: "Save changes" }));

    await waitFor(() => {
      expect(updateSpy).toHaveBeenCalledWith("pool-1", {
        version: 2,
        name: "Frontend Pool",
        description: "",
        routingStrategy: "least_busy",
        defaultSelector: {
          strategy: "least_busy",
          requiredLabels: ["react"],
          preferredHarness: "codex-cli",
          requiredCapabilities: [],
        },
      });
    });
  });

  it("manages pool members without any weight input and lets owner toggle dispatchScope inline", async () => {
    setupDefaultFetch();
    const updatedOwned: AgentInstanceDto = {
      ...ownedClient,
      dispatchScope: "TeamPool",
      version: 4,
    };
    const updateSettingsSpy = vi.spyOn(agentInstancesApi, "updateSettings").mockResolvedValue(updatedOwned);
    const getPoolSpy = vi.spyOn(agentPoolsApi, "get").mockResolvedValue(basePoolDetail);
    const replaceMembersSpy = vi.spyOn(agentPoolsApi, "replaceMembers").mockResolvedValue({
      ...basePoolDetail,
      memberCount: 2,
      version: 3,
    });

    await renderRoute("/teams/acme/agents/pools");
    await screen.findByText("Frontend Pool");
    fireEvent.click(screen.getByRole("button", { name: "Members" }));

    const drawer = await screen.findByRole("dialog", { name: "Manage pool members" });
    expect(await within(drawer).findByText("Owner MacBook")).toBeVisible();
    expect(within(drawer).getByText("Teammate Box")).toBeVisible();
    expect(within(drawer).getByText("1 / 4 runs")).toBeVisible();
    expect(within(drawer).getByText("Team pool disabled")).toBeVisible();
    expect(within(drawer).getByText(/Instance owner must enable Team pool/i)).toBeVisible();

    // No weight inputs anywhere in Phase 2 UI
    expect(within(drawer).queryByLabelText(/weight/i)).toBeNull();
    expect(within(drawer).queryByPlaceholderText(/weight/i)).toBeNull();
    expect(within(drawer).queryByRole("spinbutton")).toBeNull();

    // Check Teammate Box first (unsaved draft), then toggle owned instance scope inline
    const teammateCheckbox = within(drawer).getByLabelText("Include Teammate Box in pool") as HTMLInputElement;
    fireEvent.click(teammateCheckbox);
    expect(teammateCheckbox.checked).toBe(true);

    getPoolSpy.mockResolvedValue({
      ...basePoolDetail,
      effectiveMemberCount: 1,
      onlineAutoMemberCount: 1,
      members: [
        {
          ...basePoolDetail.members[0],
          dispatchScope: "TeamPool",
          effectiveInPool: true,
          autoDispatchEligible: true,
          ineligibleReason: null,
        },
      ],
    });

    const scopeSwitch = within(drawer).getByRole("switch", { name: "Toggle Team pool scope for Owner MacBook" });
    fireEvent.click(scopeSwitch);

    await waitFor(() => {
      expect(updateSettingsSpy).toHaveBeenCalledWith("inst-owned", {
        version: 3,
        dispatchScope: "TeamPool",
      });
    });

    // Unsaved checkbox draft stays intact after quick scope toggle
    expect(teammateCheckbox.checked).toBe(true);
    expect(await within(drawer).findByText("Auto-dispatch ready")).toBeVisible();

    // Only Owner MacBook gets a quick toggle switch
    expect(within(drawer).queryByRole("switch", { name: /Teammate Box/i })).toBeNull();

    // Save sends version + agentInstanceIds
    fireEvent.click(within(drawer).getByRole("button", { name: "Save members" }));
    await waitFor(() => {
      expect(replaceMembersSpy).toHaveBeenCalledWith("pool-1", {
        version: 2,
        agentInstanceIds: ["inst-owned", "inst-other"],
      });
    });
  });

  it("serializes replaceMembers as { version, members: [{ agentInstanceId }] } and confirms deletion", async () => {
    const capturedRequests: Array<{ url: string; method: string; body: unknown }> = [];
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === "string" ? input : input.toString();
      const method = init?.method ?? "GET";
      if (init?.body) {
        capturedRequests.push({ url, method, body: JSON.parse(String(init.body)) });
      } else {
        capturedRequests.push({ url, method, body: undefined });
      }
      if (url.includes("/api/agent-pools/pool-1/members") && method === "PUT") {
        return new Response(JSON.stringify({ ...basePoolDetail, version: 3 }), {
          status: 200,
          headers: { "Content-Type": "application/json" },
        });
      }
      if (url.includes("/api/agent-pools/pool-1") && method === "DELETE") {
        return new Response(null, { status: 204 });
      }
      const routes: Record<string, unknown> = {
        "/api/users/me": me,
        "/api/agent-pools/pool-1": basePoolDetail,
        "/api/agent-pools": [basePool],
        "/api/agent-instances": { items: [ownedClient, otherInstance], nextCursor: null },
      };
      const key = Object.keys(routes).find((k) => url.includes(k));
      return new Response(key ? JSON.stringify(routes[key]) : "", {
        status: key ? 200 : 404,
        headers: { "Content-Type": "application/json" },
      });
    }));

    await renderRoute("/teams/acme/agents/pools");
    await screen.findByText("Frontend Pool");
    fireEvent.click(screen.getByRole("button", { name: "Members" }));
    const drawer = await screen.findByRole("dialog", { name: "Manage pool members" });
    await within(drawer).findByText("Owner MacBook");
    fireEvent.click(within(drawer).getByRole("button", { name: "Save members" }));

    await waitFor(() => {
      const putReq = capturedRequests.find(
        (r) => r.url.includes("/api/agent-pools/pool-1/members") && r.method === "PUT",
      );
      expect(putReq?.body).toEqual({
        version: 2,
        members: [{ agentInstanceId: "inst-owned" }],
      });
    });

    fireEvent.click(screen.getByRole("button", { name: "Delete Frontend Pool" }));
    const confirmBtn = await screen.findByRole("button", { name: "Delete" });
    fireEvent.click(confirmBtn);
    await waitFor(() => {
      expect(
        capturedRequests.some((r) => r.url.includes("/api/agent-pools/pool-1") && r.method === "DELETE"),
      ).toBe(true);
    });
  });

  it("keeps maxConcurrentRuns read-only for client instances while allowing owner dispatchScope toggle", async () => {
    setupDefaultFetch();
    const updateSettingsSpy = vi.spyOn(agentInstancesApi, "updateSettings").mockResolvedValue({
      ...ownedClient,
      dispatchScope: "TeamPool",
      version: 4,
    });

    await renderRoute("/teams/acme/agents/instances/inst-owned");
    expect(await screen.findByTestId("instance-concurrency-watermark")).toHaveTextContent("1 / 4");
    expect(screen.getByText("Edit this setting in the MetisWork plugin settings.")).toBeVisible();
    expect(screen.queryByLabelText("Max concurrent runs")).toBeNull();

    const scopeSwitch = screen.getByRole("switch", { name: "Allow team pool dispatch" });
    expect(scopeSwitch).toHaveAttribute("aria-checked", "false");
    fireEvent.click(scopeSwitch);

    await waitFor(() => {
      expect(updateSettingsSpy).toHaveBeenCalledWith("inst-owned", {
        version: 3,
        dispatchScope: "TeamPool",
      });
    });
    expect(await screen.findByRole("switch", { name: "Allow team pool dispatch" })).toHaveAttribute("aria-checked", "true");
  });

  it("re-seeds member checkboxes from the latest server state when refreshing after a 409 conflict", async () => {
    setupDefaultFetch();
    const getPoolSpy = vi.spyOn(agentPoolsApi, "get").mockResolvedValue(basePoolDetail);
    const replaceMembersSpy = vi
      .spyOn(agentPoolsApi, "replaceMembers")
      .mockRejectedValueOnce(new ApiError(409, "version_conflict", "Pool was updated by another member."));

    await renderRoute("/teams/acme/agents/pools");
    await screen.findByText("Frontend Pool");
    fireEvent.click(screen.getByRole("button", { name: "Members" }));

    const drawer = await screen.findByRole("dialog", { name: "Manage pool members" });
    const ownedCheckbox = (await within(drawer).findByLabelText("Include Owner MacBook in pool")) as HTMLInputElement;
    const teammateCheckbox = within(drawer).getByLabelText("Include Teammate Box in pool") as HTMLInputElement;

    expect(ownedCheckbox.checked).toBe(true);
    expect(teammateCheckbox.checked).toBe(false);

    // User toggles Teammate Box on, then save conflicts with another admin's change.
    fireEvent.click(teammateCheckbox);
    expect(teammateCheckbox.checked).toBe(true);
    fireEvent.click(within(drawer).getByRole("button", { name: "Save members" }));

    expect(await within(drawer).findByText("Pool was updated by another member.")).toBeVisible();
    const refreshBtn = within(drawer).getByRole("button", { name: "Refresh pool" });

    // Server state now contains only Teammate Box at version 3.
    getPoolSpy.mockResolvedValue({
      ...basePoolDetail,
      version: 3,
      memberCount: 1,
      members: [
        {
          agentInstanceId: "inst-other",
          displayName: "Teammate Box",
          agentHostType: "cloud",
          harness: "claude-code",
          model: null,
          lifecycleStatus: "Active",
          autoAcceptEnabled: true,
          dispatchScope: "OwnerAssignedOnly",
          connectionStatus: "Online",
          lastSeenAt: "2026-12-30T01:00:00Z",
          maxConcurrentRuns: 2,
          activeRunCount: 0,
          weight: 100,
          effectiveInPool: false,
          autoDispatchEligible: false,
          ineligibleReason: "PoolScopeDisabled",
          addedAt: "2026-12-30T00:00:00Z",
        },
      ],
    });

    fireEvent.click(refreshBtn);

    await waitFor(() => {
      expect(within(drawer).queryByText("Pool was updated by another member.")).toBeNull();
      expect(ownedCheckbox.checked).toBe(false);
      expect(teammateCheckbox.checked).toBe(true);
    });

    // Subsequent save uses fresh version 3 and refreshed membership.
    replaceMembersSpy.mockResolvedValueOnce({ ...basePoolDetail, version: 4, members: [] });
    fireEvent.click(within(drawer).getByRole("button", { name: "Save members" }));
    await waitFor(() => {
      expect(replaceMembersSpy).toHaveBeenLastCalledWith("pool-1", {
        version: 3,
        agentInstanceIds: ["inst-other"],
      });
    });
  });
});
