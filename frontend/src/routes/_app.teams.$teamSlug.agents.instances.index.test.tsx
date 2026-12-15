import { Outlet } from "@tanstack/react-router";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { agentInstancesApi as api, type AgentInstanceDto } from "@/api/agentInstances";
import { ApiError } from "@/api/request";
import { renderRoute, stubFetch } from "@/test/route-harness";

vi.mock("@/components/AppShell", () => ({ AppShell: () => <Outlet /> }));
const teams = ["acme", "beta"].map(slug => ({ slug, id: slug, name: slug, kind: "Workspace", role: "Member", permissions: [] }));
const me = { id: "u", email: "u@test.local", name: "U", teams, permissions: [], passwordMustChange: false };
const device: AgentInstanceDto = {
  id: "device-one", displayName: "成员·插件", deviceLabel: "工作机", agentHostType: "client", os: "macos",
  harness: "codex-cli", model: null, lifecycleStatus: "Active", pauseReason: null, autoAcceptEnabled: false,
  lastSeenAt: null, connectionStatus: "NeverConnected", acceptanceStatus: "Manual", labels: ["web", "ui"],
  repositoryIds: ["repo"], allowedActions: ["labels", "repository-grants", "settings", "pause", "revoke"], version: 7,
};
const root = "/teams/acme/agents/instances";
const page = { items: [device], nextCursor: null };
function setup() {
  stubFetch({ "/api/users/me": me, "/api/repositories": [{ id: "repo", fullPath: "acme/site", status: "Active", teamId: "acme" }],
    "/api/agent-instances/device-one/runs": { items: [], nextCursor: null },
    "/api/agent-instances/device-one": device, "/api/agent-instances": page });
}
afterEach(() => { vi.restoreAllMocks(); vi.unstubAllGlobals(); localStorage.clear(); });

it("status_matrix_and_router_roundtrip", async () => {
  setup();
  const list = vi.spyOn(api, "listInstances").mockResolvedValue({ items: [device, { ...device, id: "second", deviceLabel: "笔记本" }], nextCursor: null });
  const { router } = await renderRoute(`${root}?agentHostType=client&os=macos&harness=codex-cli&connectionStatus=NeverConnected&acceptanceStatus=Manual`);
  await screen.findByText("笔记本");
  expect(screen.getAllByText("CodeSpace built-in executor")).toHaveLength(1);
  expect(within(screen.getByRole("list")).getAllByText("Never connected")).toHaveLength(2);
  expect(list.mock.calls[0][0]).toMatchObject({ agentHostType: "client", os: "macos", harness: "codex-cli", connectionStatus: "NeverConnected", acceptanceStatus: "Manual" });
  expect(list.mock.calls[0][0]?.cursor).toBeUndefined();
  fireEvent.click(screen.getByText("工作机"));
  await screen.findByText("Run history");
  expect(screen.queryByText("CodeSpace built-in executor")).toBeNull();
  expect(router.state.location.pathname).toBe(`${root}/device-one`);
  await act(async () => router.history.back());
  await screen.findByText("笔记本");
  expect(router.state.location.search).toMatchObject({ os: "macos" });
});

it("builtin_once_on_empty_and_paged_lists", async () => {
  setup();
  const list = vi.spyOn(api, "listInstances").mockResolvedValueOnce({ items: [], nextCursor: "next" }).mockResolvedValue(page);
  await renderRoute(root);
  await screen.findByText("CodeSpace built-in executor");
  fireEvent.click(screen.getByText("Load more"));
  await screen.findByText("工作机");
  expect(screen.getAllByText("CodeSpace built-in executor")).toHaveLength(1);
  fireEvent.change(screen.getByLabelText("Host type"), { target: { value: "builtin" } });
  await waitFor(() => expect(screen.queryByText("工作机")).toBeNull());
  expect(list).toHaveBeenCalledTimes(2);
});

it("late_previous_team_response_is_ignored", async () => {
  setup();
  let resolve!: (value: typeof page) => void;
  const pending = new Promise<typeof page>(done => { resolve = done; });
  const list = vi.spyOn(api, "listInstances").mockReturnValueOnce(pending).mockResolvedValue({ items: [], nextCursor: null });
  const { router } = await renderRoute(root);
  await waitFor(() => expect(list).toHaveBeenCalled());
  await act(async () => { await router.navigate({ to: "/teams/$teamSlug/agents/instances", params: { teamSlug: "beta" } }); });
  await screen.findByText("No external agent instances are bound to this team.");
  await act(async () => resolve(page));
  expect(screen.queryByText("工作机")).toBeNull();
});

it("即使服务返回完整操作权限，网页也只展示配置", async () => {
  setup();
  await renderRoute(`${root}/device-one`);
  expect(await screen.findByText("acme/site")).toBeVisible();
  expect(screen.getByText("web")).toBeVisible();
  expect(screen.getByText("Disabled")).toBeVisible();
  expect(screen.queryByRole("switch")).toBeNull();
  expect(screen.queryByRole("checkbox")).toBeNull();
  expect(screen.queryByRole("button", { name: /Pause|Resume|Revoke|Remove label|Add label|Save|Clear/ })).toBeNull();
});

it("无权查看授权时不查询仓库", async () => {
  setup();
  vi.spyOn(api, "getInstance").mockResolvedValue({ ...device, repositoryIds: undefined, labels: undefined, allowedActions: [] });
  await renderRoute(`${root}/device-one`);
  expect(await screen.findByText("You do not have permission to view allowed repositories.")).toBeVisible();
  expect(screen.getByText("You do not have permission to view labels.")).toBeVisible();
});

it.each([403, 404])("详情返回 %i 后移除旧数据", async status => {
  setup();
  vi.spyOn(api, "getInstance").mockResolvedValueOnce(device).mockRejectedValue(new ApiError(status, "denied", "不可见"));
  await renderRoute(`${root}/device-one`);
  await screen.findByText(device.displayName);
  fireEvent.click(screen.getByLabelText("Refresh agent instance"));
  await screen.findByText(status === 403 ? "You do not have permission to view this content." : "Agent instance not found or unavailable.");
  expect(screen.queryByText(device.displayName)).toBeNull();
});

it("暂停状态展示原因而不提供恢复入口", async () => {
  setup();
  vi.spyOn(api, "getInstance").mockResolvedValue({ ...device, lifecycleStatus: "Paused", pauseReason: "Manual", allowedActions: ["resume"] });
  await renderRoute(`${root}/device-one`);
  expect(await screen.findByText("Paused manually")).toBeVisible();
  expect(screen.queryByRole("button", { name: "Resume" })).toBeNull();
});

it("reads_name_from_frozen_run", async () => {
  setup();
  vi.spyOn(api, "getInstanceRuns").mockResolvedValue({ items: [{ agentRunId: "r", displayName: "旧名称", createdAt: "2026-12-14T00:00:00Z",
    status: "Succeeded", agentHostType: "client", harness: "codex-cli", dispatchState: "Settled", sourceKind: "Trial", events: [] }], nextCursor: null });
  await renderRoute(`${root}/device-one`);
  await screen.findByText("旧名称");
  expect(screen.queryByText("CodeSpace built-in executor")).toBeNull();
});
