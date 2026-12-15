import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { agentInstancesApi as api, type AgentInstanceDto } from "./agentInstances";
import { ApiError } from "./request";

const device: AgentInstanceDto = {
  id: "11111111-1111-4111-8111-111111111111",
  displayName: "成员·MetisWork",
  deviceLabel: null,
  agentHostType: "client",
  os: "macos",
  harness: "codex-cli",
  model: null,
  lifecycleStatus: "Active",
  pauseReason: null,
  autoAcceptEnabled: false,
  lastSeenAt: null,
  connectionStatus: "NeverConnected",
  acceptanceStatus: "Manual",
  allowedActions: [],
  version: 7,
};
const root = "/api/agent-instances";
const fetchMock = vi.fn<typeof fetch>();

function respond(body: unknown, status = 200) {
  fetchMock.mockResolvedValueOnce(new Response(JSON.stringify(body), { status }));
}

function request(index = 0) {
  const [url, init] = fetchMock.mock.calls[index];
  return {
    url: new URL(String(url), "http://localhost"),
    method: init?.method ?? "GET",
    headers: new Headers(init?.headers),
    body: typeof init?.body === "string" ? JSON.parse(init.body) as unknown : undefined,
  };
}

describe("agentInstancesApi", () => {
  beforeEach(() => {
    vi.stubGlobal("fetch", fetchMock);
    localStorage.setItem("codespace.activeTeamId", "team-a");
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    fetchMock.mockReset();
    localStorage.removeItem("codespace.activeTeamId");
  });

  it("maps_team_scoped_contract", async () => {
    const filters = {
      agentHostType: "client", os: "macos", harness: "cli +/工具", connectionStatus: "NeverConnected",
      acceptanceStatus: "Manual", cursor: "a+b&c=/",
    } as const;
    respond({ items: [device], nextCursor: "next" });
    const page = await api.listInstances({ ...filters });
    expect(request().url.pathname).toBe(root);
    expect(request().method).toBe("GET");
    expect(Object.fromEntries(request().url.searchParams)).toEqual(filters);
    expect(request().headers.get("X-Team-Id")).toBe("team-a");
    expect(page.items[0]).not.toHaveProperty("repositoryIds");
    expect(page.nextCursor).toBe("next");

    localStorage.setItem("codespace.activeTeamId", "team-b");
    respond({ ...device, repositoryIds: [], labels: [] });
    const detail = await api.getInstance(device.id);
    expect(request(1).headers.get("X-Team-Id")).toBe("team-b");
    expect(request(1).url.pathname).toBe(`${root}/${device.id}`);
    expect(detail.repositoryIds).toEqual([]);
    expect(detail.lastSeenAt).toBeNull();
  });

  it("空筛选和末页游标不生成查询参数", async () => {
    const page = { items: [], nextCursor: null };
    respond(page);
    respond(page);
    expect(await api.listInstances({ cursor: null, harness: "" })).toEqual(page);
    expect(await api.getInstanceRuns(device.id, null)).toEqual(page);
    expect(request().url.search).toBe("");
    expect(request(1).url.search).toBe("");
  });

  it("历史记录保留来源、运行状态和派发事件", async () => {
    const createdAt = "2026-12-14T01:00:00+00:00";
    const run = {
      agentRunId: "run", createdAt, displayName: "原名称", agentHostType: "client", harness: "codex-cli",
      status: "Succeeded", dispatchState: "Settled", sourceKind: "Trial",
      events: [{ eventSeq: 1, eventKind: "Delivered", createdAt }],
    };
    respond({ items: [run], nextCursor: null });
    expect((await api.getInstanceRuns(device.id, "a+b")).items).toEqual([run]);
    expect(request().url.pathname).toBe(`${root}/${device.id}/runs`);
    expect(request().url.searchParams.get("cursor")).toBe("a+b");
  });

  it("网页客户端只提供查询和试运行", () => {
    expect(Object.keys(api).sort()).toEqual(["getInstance", "getInstanceRuns", "listInstances", "submitTrial"]);
  });

  it("试运行冲突保留错误且不自动重试", async () => {
    const error = { code: "agent_instance_state_conflict", message: "设备状态已更新" };
    respond(error, 409);
    const result = api.submitTrial(device.id, { repositoryId: "repo", requestId: "request" });
    await expect(result).rejects.toBeInstanceOf(ApiError);
    await expect(result).rejects.toMatchObject({ status: 409, ...error });
    expect(fetchMock).toHaveBeenCalledOnce();
  });

  it("试运行重试沿用请求标识，通知不代表启动", async () => {
    const input = { repositoryId: "repo", requestId: "same-request", ownerUserId: "other" };
    const result = { executionRequestId: "execution", agentRunId: "run", dispatchState: "Queued", notified: true };
    for (const index of [0, 1]) {
      respond(result, 202);
      expect(await api.submitTrial(device.id, input)).toEqual(result);
      expect(request(index).url.pathname).toBe(`${root}/${device.id}/trials`);
      expect(request(index).method).toBe("POST");
      expect(request(index).body).toEqual({ repositoryId: "repo", requestId: "same-request" });
    }
  });
});
