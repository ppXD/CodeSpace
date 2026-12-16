import { Outlet } from "@tanstack/react-router";
import { act, fireEvent, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { MeResponse, MeTeam } from "@/api/types";
import { renderRoute, stubFetch } from "@/test/route-harness";
import { Sidebar } from "@/_imported/ai-code-space/sidebar";

// Not co-located with the source: vite.config.ts excludes `**/_imported/**` from test discovery.
// Same arrangement as src/lib/pager.test.tsx, which covers another component from that folder.
//
// The sidebar reads the router (active-nav highlight, navigation) and the /me query, so it is
// mounted where the app mounts it — inside the real route tree, standing in for the shell.
vi.mock("@/components/AppShell", () => ({ AppShell: () => <><Sidebar /><Outlet /></> }));
vi.mock("@/components/agents/AgentLearningTrendPanel", () => ({ AgentLearningTrendPanel: () => null }));

/**
 * The team switcher's footer.
 *
 * <p>The footer is nothing but the frame around "Create workspace" — it carries the divider and the
 * padding, and holds no content of its own. Gating only the action inside it left an empty frame
 * behind, drawing a rule under the last team with dead space below it, for every account that does
 * not hold <code>teams.create</code>. So the gate belongs on the frame.</p>
 */
describe("sidebar team switcher", () => {
  const team: MeTeam = {
    id: "t-1", slug: "platform-team", name: "Platform Team", kind: "Workspace",
    role: "Owner", permissions: [], memberCount: 1, repositoryCount: 0, projectCount: 0, workflowCount: 0,
  };

  const me = (permissions: string[]): MeResponse => ({
    id: "u-1", email: "v@test.local", name: "Viewer", passwordMustChange: false, permissions, teams: [team],
  });

  async function openSwitcher(permissions: string[]) {
    stubFetch({ "/api/users/me": me(permissions), "/api/teams/members": [], "/api/teams/invitations": [] });
    localStorage.setItem("codespace.activeTeamId", team.id);

    await renderRoute("/teams/platform-team/members");

    await waitFor(() => expect(screen.getAllByText("Platform Team").length).toBeGreaterThan(0));

    // The popover portals to document.body, so query the document rather than the container.
    fireEvent.click(document.querySelector(".sb-ws") as HTMLElement);

    await waitFor(() => expect(document.querySelector(".sb-pop")).toBeTruthy());
  }

  afterEach(() => { localStorage.clear(); vi.unstubAllGlobals(); });

  it("ends after the last team when this account may not create one", async () => {
    await openSwitcher([]);

    expect(screen.queryByText("Create workspace")).toBeNull();

    // Not "the action is hidden" — the FRAME must be gone too. An empty .sb-pop-foot still paints
    // its border-top and padding, which is the line under the last team the user reported.
    expect(document.querySelector(".sb-pop-foot")).toBeNull();
  });

  it("keeps the footer when this account may create one", async () => {
    await openSwitcher(["teams.create"]);

    expect(screen.getByText("Create workspace")).toBeTruthy();
    expect(document.querySelector(".sb-pop-foot")).toBeTruthy();
  });

  /**
   * The session is an HttpOnly cookie the page cannot delete, so signing out has to ask the API to clear it. Wiping
   * localStorage alone — what sign-out used to be — would leave the browser holding a live session.
   */
  it("signs out by having the API clear the session cookie, then forgets the session and leaves for /signin", async () => {
    stubFetch({ "/api/users/me": me([]), "/api/teams/members": [], "/api/teams/invitations": [], "/api/auth/session": {} });
    localStorage.setItem("codespace.activeTeamId", team.id);

    await renderRoute("/teams/platform-team/members");
    await waitFor(() => expect(screen.getAllByText("Platform Team").length).toBeGreaterThan(0));

    fireEvent.click(document.querySelector(".sb-foot") as HTMLElement);
    const signOut = await screen.findByText("Sign out");

    const assign = vi.fn();
    Object.defineProperty(window, "location", { configurable: true, value: { pathname: "/teams/platform-team/members", assign } });

    fireEvent.click(signOut);

    await waitFor(() => expect(assign).toHaveBeenCalledWith("/signin"));

    const cleared = vi.mocked(fetch).mock.calls.find(([url, init]) => String(url).endsWith("/api/auth/session") && init?.method === "DELETE");
    expect(cleared?.[1]?.credentials).toBe("include");
    expect(localStorage.getItem("codespace.session")).toBeNull();
    expect(localStorage.getItem("codespace.activeTeamId")).toBeNull();
  });
});

describe("sidebar agent navigation", () => {
  const team: MeTeam = {
    id: "t-1", slug: "platform-team", name: "Platform Team", kind: "Workspace",
    role: "Owner", permissions: [], memberCount: 1, repositoryCount: 0, projectCount: 0, workflowCount: 0,
  };

  const me: MeResponse = {
    id: "u-1", email: "v@test.local", name: "Viewer", passwordMustChange: false, permissions: [], teams: [team],
  };

  function setup(initialPath: string) {
    stubFetch({
      "/api/users/me": me,
      "/api/agents": [],
      "/api/agents/stats": { agents: [] },
      "/api/agent-instances/device-one/runs": { items: [], nextCursor: null },
      "/api/agent-instances/device-one": {
        id: "device-one", displayName: "Dev Mac", deviceLabel: "MacBook", agentHostType: "client", os: "macos",
        harness: "codex-cli", model: null, lifecycleStatus: "Active", pauseReason: null, autoAcceptEnabled: false,
        lastSeenAt: null, connectionStatus: "Online", acceptanceStatus: "Manual", labels: [], repositoryIds: [],
        allowedActions: [], version: 1,
      },
      "/api/agent-instances": { items: [], nextCursor: null },
      "/api/repositories": [],
    });
    localStorage.setItem("codespace.activeTeamId", team.id);
    return renderRoute(initialPath);
  }

  afterEach(() => { localStorage.clear(); vi.unstubAllGlobals(); });

  it("navigates to Agent instances from sidebar and separates active state from Agents", async () => {
    const { router } = await setup("/teams/platform-team/agents");
    await waitFor(() => expect(screen.getAllByText("Platform Team").length).toBeGreaterThan(0));

    const agentsNav = document.querySelector('.sb-nav-item[title="Agents"]') as HTMLElement;
    const instancesNav = document.querySelector('.sb-nav-item[title="Agent instances"]') as HTMLElement;
    expect(agentsNav).toBeTruthy();
    expect(instancesNav).toBeTruthy();
    expect(agentsNav.getAttribute("data-active")).toBe("true");
    expect(instancesNav.getAttribute("data-active")).toBe("false");

    fireEvent.click(instancesNav);
    await waitFor(() => expect(router.state.location.pathname).toBe("/teams/platform-team/agents/instances"));
    expect(agentsNav.getAttribute("data-active")).toBe("false");
    expect(instancesNav.getAttribute("data-active")).toBe("true");
  });

  it("highlights Agent instances (and not Agents) on instance detail routes", async () => {
    await setup("/teams/platform-team/agents/instances/device-one");
    await waitFor(() => expect(screen.getAllByText("Platform Team").length).toBeGreaterThan(0));

    const agentsNav = document.querySelector('.sb-nav-item[title="Agents"]') as HTMLElement;
    const instancesNav = document.querySelector('.sb-nav-item[title="Agent instances"]') as HTMLElement;
    expect(agentsNav.getAttribute("data-active")).toBe("false");
    expect(instancesNav.getAttribute("data-active")).toBe("true");
  });

  it("supports keyboard navigation for Agent instances via Enter and Space", async () => {
    const { router } = await setup("/teams/platform-team/agents");
    await waitFor(() => expect(screen.getAllByText("Platform Team").length).toBeGreaterThan(0));

    const instancesNav = screen.getByRole("button", { name: "Agent instances" });
    expect(instancesNav.getAttribute("tabindex")).toBe("0");

    fireEvent.keyDown(instancesNav, { key: "Enter" });
    await waitFor(() => expect(router.state.location.pathname).toBe("/teams/platform-team/agents/instances"));

    await act(async () => {
      await router.navigate({ to: "/teams/$teamSlug/agents", params: { teamSlug: "platform-team" } });
    });
    await waitFor(() => expect(router.state.location.pathname).toBe("/teams/platform-team/agents"));

    fireEvent.keyDown(instancesNav, { key: " " });
    await waitFor(() => expect(router.state.location.pathname).toBe("/teams/platform-team/agents/instances"));
  });
});
