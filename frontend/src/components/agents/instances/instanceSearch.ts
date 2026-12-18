import { acceptance, connections, hosts, systems } from "./instanceStatus";

const HARNESS_SLUG_RE = /^[a-z0-9][a-z0-9._-]{0,63}$/;

export const options = {
  agentHostType: hosts, os: systems,
  harness: { "codex-cli": "Codex CLI", "claude-code": "Claude Code", "metis-work": "MetisWork" },
  connectionStatus: connections, acceptanceStatus: acceptance,
};
type Field = keyof typeof options;
export const fields = Object.keys(options) as Field[];
export type InstanceSearch = {
  [K in Exclude<Field, "harness">]?: keyof (typeof options)[K];
} & {
  harness?: string;
};

export function harnessOptions(discovered: readonly string[] = [], selected?: string): [string, string][] {
  const custom = new Set<string>();
  for (const raw of [...discovered, ...(selected ? [selected] : [])]) {
    if (HARNESS_SLUG_RE.test(raw) && !Object.hasOwn(options.harness, raw)) custom.add(raw);
  }
  return [
    ...Object.entries(options.harness),
    ...Array.from(custom).sort().map((slug): [string, string] => [slug, slug]),
  ];
}

export function validateInstanceSearch(search: Record<string, unknown>): InstanceSearch {
  return Object.fromEntries(fields.flatMap<[Field, string]>(key => {
    const value = search[key];
    if (typeof value !== "string") return [];
    if (key === "harness") return HARNESS_SLUG_RE.test(value) ? [[key, value]] : [];
    return Object.hasOwn(options[key], value) ? [[key, value]] : [];
  }));
}
