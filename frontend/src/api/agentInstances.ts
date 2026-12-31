import type { AgentRunStatus } from "./agents";
import { fetchJson } from "./request";

export type AgentInstanceAction = "pause" | "resume" | "revoke" | "labels" | "repository-grants" | "settings" | "rotate";
export type AgentDispatchState = "Queued" | "Leased" | "StartGranted" | "Started" | "Uncertain" | "Settled";
export type AgentInstanceDispatchScope = "OwnerAssignedOnly" | "TeamPool";
export type AgentInstanceSourceOrigin = "manual" | "metis_bot" | "cloud";

export interface AgentInstanceCapabilitiesSummary {
  skillNames: string[];
  mcpServerNames: string[];
}

export interface AgentInstanceDto {
  id: string;
  displayName: string;
  description?: string | null;
  hostDeviceKey?: string | null;
  deviceLabel: string | null;
  agentHostType: "client" | "cloud";
  os: "linux" | "macos" | "windows" | null;
  harness: string;
  model: string | null;
  lifecycleStatus: "Active" | "Paused" | "Revoked";
  pauseReason: "Manual" | "Logout" | null;
  autoAcceptEnabled: boolean;
  requireLabelMatch?: boolean;
  maxConcurrentRuns?: number;
  dispatchScope?: AgentInstanceDispatchScope;
  sourceOrigin?: AgentInstanceSourceOrigin | string;
  activeRunCount?: number;
  capabilitiesSummary?: AgentInstanceCapabilitiesSummary | null;
  lastSeenAt: string | null;
  connectionStatus: "NeverConnected" | "Online" | "Offline";
  acceptanceStatus: "Revoked" | "Paused" | "Uncertain" | "Busy" | "Auto" | "Manual";
  // 缺失表示不可见，空数组表示有权查看且没有记录。
  labels?: string[];
  repositoryIds?: string[];
  mappedRepositoryIds?: string[];
  allowedActions: AgentInstanceAction[];
  version: number;
}

export interface UpdateAgentInstanceSettingsInput {
  version: number;
  maxConcurrentRuns?: number;
  dispatchScope?: AgentInstanceDispatchScope;
}

export interface AgentInstancePage<T> {
  items: T[];
  nextCursor: string | null;
}

export interface AgentInstanceFilters {
  agentHostType?: AgentInstanceDto["agentHostType"];
  os?: AgentInstanceDto["os"];
  harness?: string;
  connectionStatus?: AgentInstanceDto["connectionStatus"];
  acceptanceStatus?: AgentInstanceDto["acceptanceStatus"];
  cursor?: string | null;
}

export interface AgentInstanceRunEventDto {
  eventSeq: number;
  eventKind: string;
  createdAt: string;
  message?: string | null;
}

export interface AgentInstanceRunDto {
  agentRunId: string;
  createdAt: string;
  displayName: string;
  agentHostType: AgentInstanceDto["agentHostType"];
  harness: string;
  status: AgentRunStatus;
  dispatchState: AgentDispatchState;
  sourceKind: "BoardCard" | "Trial";
  events: AgentInstanceRunEventDto[];
}

export interface AgentInstanceTrialResult {
  executionRequestId: string;
  dispatched: boolean;
  expiresAt: string;
}

const root = "/api/agent-instances";
const instancePath = (id: string) => `${root}/${encodeURIComponent(id)}`;

function queryString(filters: AgentInstanceFilters) {
  const params = new URLSearchParams();
  for (const key of ["agentHostType", "os", "harness", "connectionStatus", "acceptanceStatus", "cursor"] as const) {
    const value = filters[key];
    if (value) params.set(key, value);
  }
  return params.size ? `?${params}` : "";
}

export const agentInstancesApi = {
  listInstances: (filters: AgentInstanceFilters = {}, signal?: AbortSignal) =>
    fetchJson<AgentInstancePage<AgentInstanceDto>>(`${root}${queryString(filters)}`, { signal }),

  getInstance: (id: string, signal?: AbortSignal) =>
    fetchJson<AgentInstanceDto>(instancePath(id), { signal }),

  getInstanceRuns: (id: string, cursor?: string | null, signal?: AbortSignal) =>
    fetchJson<AgentInstancePage<AgentInstanceRunDto>>(`${instancePath(id)}/runs${queryString({ cursor })}`, { signal }),

  submitTrial: (id: string, input: { prompt?: string; requestId?: string } = {}, signal?: AbortSignal) =>
    fetchJson<AgentInstanceTrialResult>(`${instancePath(id)}/trials`, { method: "POST", body: JSON.stringify(input), signal }),

  updateSettings: (id: string, input: UpdateAgentInstanceSettingsInput, signal?: AbortSignal) =>
    fetchJson<AgentInstanceDto>(`${instancePath(id)}/settings`, { method: "PATCH", body: JSON.stringify(input), signal }),
};
