import { acceptance, connections, hosts, systems } from "./instanceStatus";

export const options = {
  agentHostType: hosts, os: systems, harness: { "codex-cli": "Codex CLI", "claude-code": "Claude Code" },
  connectionStatus: connections, acceptanceStatus: acceptance,
};
type Field = keyof typeof options;
export const fields = Object.keys(options) as Field[];
export type InstanceSearch = { [K in Field]?: keyof (typeof options)[K] };

export function validateInstanceSearch(search: Record<string, unknown>): InstanceSearch {
  return Object.fromEntries(fields.flatMap(key => {
    const value = search[key];
    return typeof value === "string" && Object.hasOwn(options[key], value) ? [[key, value]] : [];
  }));
}
