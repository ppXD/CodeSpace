import type { AgentInstanceDto, AgentDispatchState } from "@/api/agentInstances";
import { ApiError } from "@/api/request";

export function loadFailure(error: unknown) {
  if (error instanceof ApiError && error.status === 403) return "forbidden";
  if (error instanceof ApiError && error.status === 404) return "missing";
  return "error";
}

export const systems = { linux: "Linux", macos: "macOS", windows: "Windows" };
export const hosts = { builtin: "Built-in", client: "Client", cloud: "Cloud" };
export const connections = { NeverConnected: "Never connected", Online: "Online", Offline: "Offline" };
export const acceptance = { Auto: "Auto-accept", Manual: "Manual", Busy: "Busy", Uncertain: "Uncertain", Paused: "Paused", Revoked: "Revoked" };
export const dispatchText: Record<AgentDispatchState, string> = {
  Queued: "Awaiting claim", Leased: "Claimed", StartGranted: "Start granted", Started: "Started", Uncertain: "Uncertain", Settled: "Settled",
};

export function formatInstanceStatus(item: Pick<AgentInstanceDto, "connectionStatus" | "lifecycleStatus" | "acceptanceStatus" | "autoAcceptEnabled">) {
  const connection = connections[item.connectionStatus];
  if (item.lifecycleStatus !== "Active") return `${connection} · ${acceptance[item.lifecycleStatus]}`;
  if (item.acceptanceStatus !== "Auto" && item.acceptanceStatus !== "Manual") return `${connection} · ${acceptance[item.acceptanceStatus]}`;
  if (item.connectionStatus !== "Online") return connection;
  return `${connection} · ${item.autoAcceptEnabled ? acceptance.Auto : acceptance.Manual}`;
}

export function timeText(value: string) {
  return new Date(value).toLocaleString("en-US", { hour12: false });
}
