import { Fragment } from "react";
import { Link } from "@tanstack/react-router";
import { ChevronRight, Cloud, Laptop, Monitor, Server } from "lucide-react";
import type { AgentInstanceDto } from "@/api/agentInstances";
import type { InstanceSearch } from "./InstanceFilters";
import { formatConcurrency, formatDispatchScope, formatInstanceStatus, hosts, systems, timeText } from "./instanceStatus";

interface InstanceEntry {
  kind: "flat" | "group";
  key: string;
  label?: string;
  items: AgentInstanceDto[];
}

function getRealDeviceLabel(item: AgentInstanceDto): string | null {
  const label = item.deviceLabel?.trim();
  return label && label !== item.id.slice(-6) ? label : null;
}

function resolveGroupLabel(bucket: AgentInstanceDto[], key: string): string {
  const connected = bucket.find((item) => item.lastSeenAt && getRealDeviceLabel(item));
  if (connected) return getRealDeviceLabel(connected)!;

  const nonFallback = bucket.find((item) => getRealDeviceLabel(item));
  if (nonFallback) return getRealDeviceLabel(nonFallback)!;

  return bucket.find((item) => item.deviceLabel?.trim())?.deviceLabel?.trim() || key;
}

function buildEntries(items: AgentInstanceDto[]): InstanceEntry[] {
  const counts = new Map<string, number>();
  for (const item of items) {
    const key = item.hostDeviceKey?.trim();
    if (key) counts.set(key, (counts.get(key) ?? 0) + 1);
  }

  const grouped = new Map<string, AgentInstanceDto[]>();
  const entries: InstanceEntry[] = [];
  for (const item of items) {
    const key = item.hostDeviceKey?.trim();
    if (key && (counts.get(key) ?? 0) >= 2) {
      let bucket = grouped.get(key);
      if (!bucket) {
        bucket = [];
        grouped.set(key, bucket);
        entries.push({
          kind: "group",
          key,
          items: bucket,
        });
      }
      bucket.push(item);
    } else {
      entries.push({ kind: "flat", key: item.id, items: [item] });
    }
  }
  for (const entry of entries) {
    if (entry.kind === "group") {
      entry.label = resolveGroupLabel(entry.items, entry.key);
    }
  }
  return entries;
}

function renderCard(
  item: AgentInstanceDto,
  teamSlug: string,
  search: InstanceSearch,
  duplicates: Set<string>,
) {
  const Icon = item.agentHostType === "cloud" ? Cloud : Laptop;
  const shortId = item.id.slice(-6);
  const showShortId = !item.deviceLabel || duplicates.has(JSON.stringify([item.displayName, item.deviceLabel]));
  const skillCount = item.capabilitiesSummary?.skillNames?.length ?? 0;
  const mcpCount = item.capabilitiesSummary?.mcpServerNames?.length ?? 0;
  const dispatchScope = item.dispatchScope ?? "OwnerAssignedOnly";
  const mappedRepoCount = item.mappedRepositoryIds?.length;
  return <li key={item.id}>
    <Link className="ai-instance-card" to="/teams/$teamSlug/agents/instances/$instanceId" params={{ teamSlug, instanceId: item.id }} search={search}>
      <div className="ai-instance-top">
        <div className="ai-instance-icon" data-host={item.agentHostType} aria-hidden="true">
          <Icon size={18} />
        </div>
        <span
          className="ai-status-pill"
          data-connection={item.connectionStatus}
          data-lifecycle={item.lifecycleStatus}
          data-acceptance={item.acceptanceStatus}
        >
          <span className="ai-dot" aria-hidden="true" />
          {formatInstanceStatus(item)}
        </span>
      </div>
      <div className="ai-instance-title-row">
        <strong className="ai-instance-name" title={item.displayName}>{item.displayName}</strong>
        {item.deviceLabel && <code className="ai-id-chip ai-device-chip" title={item.deviceLabel}>{item.deviceLabel}</code>}
        {showShortId && <code className="ai-id-chip">#{shortId}</code>}
      </div>
      <div className="ai-instance-body">
        {item.description && <p className="ai-instance-desc" title={item.description}>{item.description}</p>}
        <div className="ai-instance-meta">
          <span className="ai-pill-meta">{hosts[item.agentHostType]}</span>
          {item.os && <span className="ai-pill-meta">{systems[item.os]}</span>}
          <span className="ai-pill-meta">{item.harness}</span>
          {item.model && <span className="ai-pill-meta">{item.model}</span>}
          {skillCount > 0 && <span className="ai-pill-meta">{skillCount} {skillCount === 1 ? "skill" : "skills"}</span>}
          {mcpCount > 0 && <span className="ai-pill-meta">{mcpCount} MCP</span>}
          <span className="ai-pill-meta ai-tnum" title="Active runs / max concurrent runs">
            {formatConcurrency(item.activeRunCount, item.maxConcurrentRuns)} runs
          </span>
          <span className="ai-pill-scope" data-scope={dispatchScope}>
            {formatDispatchScope(dispatchScope, true)}
          </span>
          {mappedRepoCount !== undefined && (
            <span className="ai-pill-meta ai-tnum">
              {mappedRepoCount} mapped {mappedRepoCount === 1 ? "repo" : "repos"}
            </span>
          )}
        </div>
      </div>
      <div className="ai-instance-foot">
        <span className={item.lastSeenAt ? "ai-instance-foot-text ai-tnum" : "ai-instance-foot-text"}>
          {item.lastSeenAt ? `Last heartbeat ${timeText(item.lastSeenAt)}` : "View details & run trial"}
        </span>
        <ChevronRight size={15} className="ai-instance-chevron" aria-hidden="true" />
      </div>
    </Link>
  </li>;
}

export function InstanceList({ items, teamSlug, search }: { items: AgentInstanceDto[]; teamSlug: string; search: InstanceSearch }) {
  const identities = new Set<string>();
  const duplicates = new Set<string>();
  for (const item of items) {
    const key = JSON.stringify([item.displayName, item.deviceLabel]);
    if (identities.has(key)) duplicates.add(key);
    identities.add(key);
  }
  const entries = buildEntries(items);
  return <ul className="ai-list">
    <li>
      <Link className="ai-instance-card ai-instance-card-builtin" to="/teams/$teamSlug/agents" params={{ teamSlug }}>
        <div className="ai-instance-top">
          <div className="ai-instance-icon" data-host="builtin" aria-hidden="true">
            <Server size={18} />
          </div>
          <span className="ai-pill-builtin">Built-in</span>
        </div>
        <div className="ai-instance-title-row">
          <strong className="ai-instance-name" title="CodeSpace built-in executor">CodeSpace built-in executor</strong>
        </div>
        <div className="ai-instance-body">
          <div className="ai-instance-sub">Configure built-in roles &amp; models</div>
        </div>
        <div className="ai-instance-foot">
          <span className="ai-instance-foot-text">Managed by CodeSpace</span>
          <ChevronRight size={15} className="ai-instance-chevron" aria-hidden="true" />
        </div>
      </Link>
    </li>
    {entries.map(entry => entry.kind === "group" ? (
      <Fragment key={`group:${entry.key}`}>
        <li className="ai-device-group-header" role="presentation">
          <Monitor size={14} aria-hidden="true" />
          <span className="ai-device-group-label">{entry.label}</span>
          <span className="ai-count-badge">{entry.items.length}</span>
        </li>
        {entry.items.map(item => renderCard(item, teamSlug, search, duplicates))}
      </Fragment>
    ) : renderCard(entry.items[0], teamSlug, search, duplicates))}
  </ul>;
}
