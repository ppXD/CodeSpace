import { Outlet } from "@tanstack/react-router";
import { act, fireEvent, screen, waitFor, within } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import { agentInstancesApi as api, type AgentInstanceDto, type AgentInstanceRunDto } from "@/api/agentInstances";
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
  stubFetch({ "/api/users/me": me, "/api/agents": [], "/api/repositories": [{ id: "repo", fullPath: "acme/site", status: "Active", teamId: "acme" }],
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

it("除 Owner 可切换 dispatchScope 外，client 实例其余配置在网页保持只读", async () => {
  setup();
  await renderRoute(`${root}/device-one`);
  expect(await screen.findByText("acme/site")).toBeVisible();
  expect(screen.getByText("web")).toBeVisible();
  expect(screen.getByText("Disabled")).toBeVisible();
  expect(screen.getByRole("switch", { name: "Allow team pool dispatch" })).toBeVisible();
  expect(screen.getByText("Edit this setting in the MetisWork plugin settings.")).toBeVisible();
  expect(screen.queryByLabelText("Max concurrent runs")).toBeNull();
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
  expect(screen.queryByRole("button", { name: /Run trial/ })).toBeNull();
});

it("内置执行器行跳转到内置 Agent 配置页", async () => {
  setup();
  const { router } = await renderRoute(root);
  const link = (await screen.findByText("CodeSpace built-in executor")).closest("a");
  expect(link).toHaveTextContent("Configure built-in roles & models");
  fireEvent.click(link!);
  await waitFor(() => expect(router.state.location.pathname).toBe("/teams/acme/agents"));
});

it.each([
  [{ connectionStatus: "Offline", autoAcceptEnabled: true }, "Trial runs require the device to be online."],
  [{ connectionStatus: "Online", autoAcceptEnabled: false }, "Trial runs require auto-accept to be enabled."],
  [{ connectionStatus: "NeverConnected", autoAcceptEnabled: false }, "Trial runs require the device to be online and auto-accept to be enabled."],
] as const)("试运行条件不满足时禁用并提示 %o", async (patch, hint) => {
  setup();
  vi.spyOn(api, "getInstance").mockResolvedValue({ ...device, ...patch });
  const submit = vi.spyOn(api, "submitTrial");
  await renderRoute(`${root}/device-one`);
  expect(await screen.findByRole("button", { name: /Run trial/ })).toBeDisabled();
  expect(screen.getByText(hint)).toBeVisible();
  expect(submit).not.toHaveBeenCalled();
});

it("试运行成功后反馈派发结果并在 15 秒内刷新历史", async () => {
  setup();
  const online = { ...device, connectionStatus: "Online", autoAcceptEnabled: true } as const;
  vi.spyOn(api, "getInstance").mockResolvedValue(online);
  const trialRun: Omit<AgentInstanceRunDto, "status" | "dispatchState"> = { agentRunId: "trial-run", displayName: "试运行",
    createdAt: "2026-12-15T00:00:00Z", agentHostType: "client", harness: "codex-cli", sourceKind: "Trial", events: [] };
  const runs = vi.spyOn(api, "getInstanceRuns").mockResolvedValue({ items: [], nextCursor: null });
  const submit = vi.spyOn(api, "submitTrial").mockResolvedValue({ executionRequestId: "22222222-2222-4222-8222-222222222222", dispatched: true, expiresAt: "2026-12-15T01:00:00Z" });
  await renderRoute(`${root}/device-one`);
  await screen.findByText("No runs yet.");
  vi.useFakeTimers({ shouldAdvanceTime: true });
  try {
    runs.mockResolvedValue({ items: [{ ...trialRun, status: "Running", dispatchState: "Started" }], nextCursor: null });
    fireEvent.change(screen.getByLabelText("Trial prompt"), { target: { value: "  say hi  " } });
    fireEvent.click(screen.getByRole("button", { name: /Run trial/ }));
    expect(await screen.findByText(/Trial 22222222 dispatched to device\. Waiting for device claim/)).toBeVisible();
    expect(submit).toHaveBeenCalledWith("device-one", { prompt: "say hi", requestId: expect.any(String) });
    expect(await screen.findByText(/Running/)).toBeVisible();

    runs.mockResolvedValue({ items: [{ ...trialRun, status: "Succeeded", dispatchState: "Settled" }], nextCursor: null });
    const beforePoll = runs.mock.calls.length;
    await act(async () => { await vi.advanceTimersByTimeAsync(3000); });
    expect(runs.mock.calls.length).toBe(beforePoll + 1);
    expect(await screen.findByText(/Succeeded/)).toBeVisible();

    await act(async () => { await vi.advanceTimersByTimeAsync(15_000); });
    const settled = runs.mock.calls.length;
    await act(async () => { await vi.advanceTimersByTimeAsync(10_000); });
    expect(runs.mock.calls.length).toBe(settled);
  } finally {
    vi.useRealTimers();
  }
});

it.each(["", "ping"])("提示词不变时超时复用请求号，明确过期后下次点击换号：%s", async prompt => {
  setup();
  vi.spyOn(api, "getInstance").mockResolvedValue({ ...device, connectionStatus: "Online", autoAcceptEnabled: true });
  const submit = vi.spyOn(api, "submitTrial")
    .mockRejectedValueOnce(new Error("timeout"))
    .mockRejectedValueOnce(new ApiError(409, "agent_instance_trial_request_expired", "请求已过期"))
    .mockResolvedValueOnce({ executionRequestId: "22222222-2222-4222-8222-222222222222", dispatched: true, expiresAt: "2026-12-15T01:00:00Z" });
  await renderRoute(`${root}/device-one`);
  const run = await screen.findByRole("button", { name: /Run trial/ });
  if (prompt) fireEvent.change(screen.getByLabelText("Trial prompt"), { target: { value: prompt } });
  fireEvent.click(run);
  await screen.findByText("Trial failed: timeout");
  fireEvent.click(run);
  await screen.findByText("Trial failed: 请求已过期");
  expect(submit).toHaveBeenCalledTimes(2);
  const first = submit.mock.calls[0][1];
  expect(first?.requestId).toEqual(expect.any(String));
  expect(submit.mock.calls[1][1]).toEqual(first);
  fireEvent.click(run);
  await screen.findByText(/Trial 22222222 dispatched to device/);
  expect(submit.mock.calls[2][1]).toEqual({ ...first, requestId: expect.any(String) });
  expect(submit.mock.calls[2][1]?.requestId).not.toBe(first?.requestId);
});

it("留空提示词使用后端默认值，失败时展示错误并复用 requestId 重试", async () => {
  setup();
  vi.spyOn(api, "getInstance").mockResolvedValue({ ...device, connectionStatus: "Online", autoAcceptEnabled: true });
  const submit = vi.spyOn(api, "submitTrial")
    .mockRejectedValueOnce(new ApiError(409, "conflict", "执行端未处于活跃状态，无法发起试运行。"))
    .mockResolvedValueOnce({ executionRequestId: "22222222-2222-4222-8222-222222222222", dispatched: true, expiresAt: "2026-12-15T01:00:00Z" })
    .mockResolvedValueOnce({ executionRequestId: "33333333-3333-4333-8333-333333333333", dispatched: true, expiresAt: "2026-12-15T01:00:00Z" });
  await renderRoute(`${root}/device-one`);
  const runButton = await screen.findByRole("button", { name: /Run trial/ });

  fireEvent.click(runButton);
  expect(await screen.findByRole("alert")).toHaveTextContent("Trial failed: 执行端未处于活跃状态，无法发起试运行。");
  const firstRequestId = submit.mock.calls[0][1]?.requestId;
  expect(firstRequestId).toEqual(expect.any(String));
  expect(submit).toHaveBeenCalledWith("device-one", { requestId: firstRequestId });
  expect(screen.queryByText(/dispatched to device/)).toBeNull();

  // Retry without editing prompt reuses the exact same requestId idempotently.
  fireEvent.click(runButton);
  expect(await screen.findByText(/Trial 22222222 dispatched to device/)).toBeVisible();
  expect(submit.mock.calls[1][1]).toEqual({ requestId: firstRequestId });

  // After success, the next submission rotates requestId.
  fireEvent.click(runButton);
  expect(await screen.findByText(/Trial 33333333 dispatched to device/)).toBeVisible();
  expect(submit.mock.calls[2][1]?.requestId).not.toBe(firstRequestId);
});

it("非设备所有者不显示试运行入口", async () => {
  setup();
  vi.spyOn(api, "getInstance").mockResolvedValue({ ...device, connectionStatus: "Online", autoAcceptEnabled: true, allowedActions: [] });
  await renderRoute(`${root}/device-one`);
  await screen.findByText(device.displayName);
  expect(screen.queryByRole("button", { name: /Run trial/ })).toBeNull();
});

it("支持按 metis-work 与自定义 harness 筛选", async () => {
  setup();
  const metisDevice: AgentInstanceDto = { ...device, id: "metis-one", deviceLabel: "Metis 工作机", harness: "metis-work" };
  const customDevice: AgentInstanceDto = { ...device, id: "custom-one", deviceLabel: "自定义工作机", harness: "custom-agent" };
  const allDevices = [metisDevice, customDevice];
  const list = vi.spyOn(api, "listInstances").mockImplementation(async filters => ({
    items: filters?.harness ? allDevices.filter(item => item.harness === filters.harness) : allDevices,
    nextCursor: null,
  }));

  const { router } = await renderRoute(root);
  await screen.findByText("Metis 工作机");
  expect(screen.getByText("自定义工作机")).toBeVisible();

  const select = screen.getByLabelText("Harness") as HTMLSelectElement;
  expect(Array.from(select.options, option => option.value)).toContain("custom-agent");

  fireEvent.change(select, { target: { value: "metis-work" } });
  await waitFor(() => expect(router.state.location.search).toMatchObject({ harness: "metis-work" }));
  await waitFor(() => expect(list).toHaveBeenLastCalledWith(expect.objectContaining({ harness: "metis-work" }), expect.anything()));
  await waitFor(() => expect(screen.queryByText("自定义工作机")).toBeNull());
  expect(screen.getByText("Metis 工作机")).toBeVisible();
  expect(select.value).toBe("metis-work");
  // Previously discovered custom harness remains selectable after filtering to metis-work.
  expect(Array.from(select.options, option => option.value)).toContain("custom-agent");

  fireEvent.change(select, { target: { value: "custom-agent" } });
  await waitFor(() => expect(router.state.location.search).toMatchObject({ harness: "custom-agent" }));
  await waitFor(() => expect(list).toHaveBeenLastCalledWith(expect.objectContaining({ harness: "custom-agent" }), expect.anything()));
  expect(select.value).toBe("custom-agent");
  await screen.findByText("自定义工作机");
  expect(screen.queryByText("Metis 工作机")).toBeNull();
});

it("reads_name_from_frozen_run", async () => {
  setup();
  vi.spyOn(api, "getInstanceRuns").mockResolvedValue({ items: [{ agentRunId: "r", displayName: "旧名称", createdAt: "2026-12-14T00:00:00Z",
    status: "Succeeded", agentHostType: "client", harness: "codex-cli", dispatchState: "Settled", sourceKind: "Trial", events: [] }], nextCursor: null });
  await renderRoute(`${root}/device-one`);
  await screen.findByText("旧名称");
  expect(screen.queryByText("CodeSpace built-in executor")).toBeNull();
});

it("renders standalone Agent instances title without nested Agents section tabs", async () => {
  setup();
  await renderRoute(root);
  expect(await screen.findByRole("heading", { level: 1, name: "Agent instances" })).toBeVisible();
  expect(document.querySelector(".ct-crumbs .cur")).toHaveTextContent("Agent instances");
  expect(screen.queryByRole("navigation", { name: "Agents" })).toBeNull();
  expect(screen.queryByRole("link", { name: "Roles" })).toBeNull();

  fireEvent.click(await screen.findByText("工作机"));
  expect(await screen.findByRole("heading", { level: 1, name: "Agent instance details" })).toBeVisible();
  expect(screen.queryByRole("navigation", { name: "Agents" })).toBeNull();
  expect(screen.queryByRole("link", { name: "Roles" })).toBeNull();
});

it("groups instances sharing hostDeviceKey and shows description and capabilities", async () => {
  setup();
  const fe: AgentInstanceDto = {
    ...device,
    id: "prof-fe",
    displayName: "Frontend Specialist",
    description: "Handles React and CSS tasks",
    hostDeviceKey: "mbp-shared",
    deviceLabel: "Alice MBP",
    requireLabelMatch: true,
    capabilitiesSummary: { skillNames: ["react", "ui-ux"], mcpServerNames: ["figma"] },
  };
  const be: AgentInstanceDto = {
    ...device,
    id: "prof-be",
    displayName: "Backend Specialist",
    description: "Handles .NET APIs",
    hostDeviceKey: "mbp-shared",
    deviceLabel: "Alice MBP",
    capabilitiesSummary: { skillNames: ["dotnet"], mcpServerNames: [] },
  };
  vi.spyOn(api, "listInstances").mockResolvedValue({ items: [fe, be], nextCursor: null });
  vi.spyOn(api, "getInstance").mockResolvedValue(fe);

  await renderRoute(root);
  const list = await screen.findByRole("list");
  expect(within(list).getByText("Alice MBP", { selector: ".ai-device-group-label" })).toBeVisible();
  expect(within(list).getByText("Handles React and CSS tasks")).toBeVisible();
  expect(within(list).getByText("2 skills")).toBeVisible();
  expect(within(list).getByText("1 MCP")).toBeVisible();

  fireEvent.click(within(list).getByText("Frontend Specialist"));
  expect(await screen.findByText("Capabilities")).toBeVisible();
  expect(screen.getByText("Label match required")).toBeVisible();
  expect(screen.getByText("react")).toBeVisible();
  expect(screen.getByText("figma")).toBeVisible();
  expect(screen.getByText("Handles React and CSS tasks")).toBeVisible();
});

it("prefers connected instance deviceLabel for group header and does not group a single instance", async () => {
  setup();
  const newerDisconnected: AgentInstanceDto = {
    ...device,
    id: "prof-new-abcdef",
    displayName: "Newer Offline",
    hostDeviceKey: "mbp-mixed",
    deviceLabel: "abcdef",
    lastSeenAt: null,
    connectionStatus: "NeverConnected",
  };
  const olderConnected: AgentInstanceDto = {
    ...device,
    id: "prof-old-123456",
    displayName: "Older Online",
    hostDeviceKey: "mbp-mixed",
    deviceLabel: "Alice MBP",
    lastSeenAt: "2026-12-22T01:00:00Z",
    connectionStatus: "Online",
  };
  const solo: AgentInstanceDto = {
    ...device,
    id: "prof-solo",
    displayName: "Solo Device",
    hostDeviceKey: "solo-key",
    deviceLabel: "Solo Mac",
  };
  vi.spyOn(api, "listInstances").mockResolvedValue({ items: [newerDisconnected, olderConnected, solo], nextCursor: null });

  await renderRoute(root);
  const list = await screen.findByRole("list");
  expect(within(list).getByText("Alice MBP", { selector: ".ai-device-group-label" })).toBeVisible();
  expect(within(list).queryByText("abcdef", { selector: ".ai-device-group-label" })).toBeNull();
  expect(within(list).queryByText("Solo Mac", { selector: ".ai-device-group-label" })).toBeNull();
  expect(document.querySelectorAll(".ai-device-group-header")).toHaveLength(1);
});

it("skips a connected instance's 6-char fallback label when another instance in the group has a real deviceLabel", async () => {
  setup();
  const newerConnectedFallback: AgentInstanceDto = {
    ...device,
    id: "prof-new-abcdef",
    displayName: "Newer Online Fallback",
    hostDeviceKey: "mbp-fallback",
    deviceLabel: "abcdef",
    lastSeenAt: "2026-12-22T02:00:00Z",
    connectionStatus: "Online",
  };
  const olderRealLabel: AgentInstanceDto = {
    ...device,
    id: "prof-old-123456",
    displayName: "Older Real Label",
    hostDeviceKey: "mbp-fallback",
    deviceLabel: "Alice MBP",
    lastSeenAt: null,
    connectionStatus: "NeverConnected",
  };
  vi.spyOn(api, "listInstances").mockResolvedValue({ items: [newerConnectedFallback, olderRealLabel], nextCursor: null });

  await renderRoute(root);
  const list = await screen.findByRole("list");
  expect(within(list).getByText("Alice MBP", { selector: ".ai-device-group-label" })).toBeVisible();
  expect(within(list).queryByText("abcdef", { selector: ".ai-device-group-label" })).toBeNull();
});
