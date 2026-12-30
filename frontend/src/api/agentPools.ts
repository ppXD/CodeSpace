import type { AgentInstanceDispatchScope } from "./agentInstances";
import { fetchJson } from "./request";

export const AGENT_POOL_ROUTING_STRATEGIES = {
  LEAST_BUSY: "least_busy",
} as const;

export type AgentPoolRoutingStrategy =
  (typeof AGENT_POOL_ROUTING_STRATEGIES)[keyof typeof AGENT_POOL_ROUTING_STRATEGIES];

export const SELECTOR_MAX_TOKENS = 20;
export const SELECTOR_MAX_TOKEN_LENGTH = 128;
export const SELECTOR_MAX_HARNESS_LENGTH = 64;

export interface BoardDispatchSelector {
  strategy?: string | null;
  requiredLabels?: string[] | null;
  preferredHarness?: string | null;
  requiredCapabilities?: string[] | null;
}

export interface AgentPoolSummaryDto {
  id: string;
  name: string;
  slug: string;
  description: string | null;
  routingStrategy: string;
  defaultSelector: BoardDispatchSelector | null;
  memberCount: number;
  effectiveMemberCount: number;
  onlineAutoMemberCount: number;
  totalSlots?: number;
  activeRunCount?: number;
  version: number;
  createdDate: string;
  lastModifiedDate: string;
}

export interface AgentPoolMemberDto {
  agentInstanceId: string;
  displayName: string;
  agentHostType: "client" | "cloud";
  harness: string;
  model: string | null;
  lifecycleStatus: "Active" | "Paused" | "Revoked";
  autoAcceptEnabled: boolean;
  dispatchScope: AgentInstanceDispatchScope;
  connectionStatus: "NeverConnected" | "Online" | "Offline";
  lastSeenAt: string | null;
  maxConcurrentRuns: number;
  activeRunCount: number;
  weight: number;
  effectiveInPool: boolean;
  autoDispatchEligible: boolean;
  ineligibleReason: string | null;
  // 缺失表示不可见，空数组表示有权查看且没有标签。
  labels?: string[];
  ownerUserId?: string | null;
  ownerName?: string | null;
  addedAt: string;
}

export interface AgentPoolDetailDto extends AgentPoolSummaryDto {
  members: AgentPoolMemberDto[];
}

export interface CreateAgentPoolInput {
  name: string;
  slug: string;
  description?: string | null;
  routingStrategy?: string | null;
  defaultSelector?: BoardDispatchSelector | null;
}

export interface UpdateAgentPoolInput {
  version: number;
  name?: string | null;
  description?: string | null;
  routingStrategy?: string | null;
  defaultSelector?: BoardDispatchSelector | null;
}

export interface ReplaceAgentPoolMembersInput {
  version: number;
  agentInstanceIds: string[];
}

export function parseSelectorTokens(raw: string): string[] {
  const seen = new Set<string>();
  const result: string[] = [];
  for (const part of raw.split(",")) {
    const normalized = part.trim().toLowerCase();
    if (!normalized || seen.has(normalized)) continue;
    seen.add(normalized);
    result.push(normalized);
  }
  return result.sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
}

export function validateSelectorTokens(tokens: string[], fieldLabel: string): string | null {
  if (tokens.length > SELECTOR_MAX_TOKENS) {
    return `${fieldLabel} supports at most ${SELECTOR_MAX_TOKENS} items.`;
  }
  if (tokens.some((token) => token.length > SELECTOR_MAX_TOKEN_LENGTH)) {
    return `Each ${fieldLabel.toLowerCase()} entry must be ${SELECTOR_MAX_TOKEN_LENGTH} characters or fewer.`;
  }
  return null;
}

const root = "/api/agent-pools";
const poolPath = (id: string) => `${root}/${encodeURIComponent(id)}`;

export const agentPoolsApi = {
  list: (signal?: AbortSignal) => fetchJson<AgentPoolSummaryDto[]>(root, { signal }),

  get: (id: string, signal?: AbortSignal) => fetchJson<AgentPoolDetailDto>(poolPath(id), { signal }),

  create: (input: CreateAgentPoolInput, signal?: AbortSignal) =>
    fetchJson<AgentPoolDetailDto>(root, {
      method: "POST",
      body: JSON.stringify(input),
      signal,
    }),

  update: (id: string, input: UpdateAgentPoolInput, signal?: AbortSignal) =>
    fetchJson<AgentPoolDetailDto>(poolPath(id), {
      method: "PATCH",
      body: JSON.stringify(input),
      signal,
    }),

  remove: (id: string, signal?: AbortSignal) =>
    fetchJson<void>(poolPath(id), {
      method: "DELETE",
      signal,
    }),

  replaceMembers: (id: string, input: ReplaceAgentPoolMembersInput, signal?: AbortSignal) =>
    fetchJson<AgentPoolDetailDto>(`${poolPath(id)}/members`, {
      method: "PUT",
      body: JSON.stringify({
        version: input.version,
        members: input.agentInstanceIds.map((agentInstanceId) => ({ agentInstanceId })),
      }),
      signal,
    }),
};
