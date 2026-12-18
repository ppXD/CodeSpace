import { Link } from "@tanstack/react-router";
import { ChevronRight, Cloud, Laptop, Server } from "lucide-react";
import type { AgentInstanceDto } from "@/api/agentInstances";
import type { InstanceSearch } from "./InstanceFilters";
import { formatInstanceStatus, hosts, systems, timeText } from "./instanceStatus";

export function InstanceList({ items, teamSlug, search }: { items: AgentInstanceDto[]; teamSlug: string; search: InstanceSearch }) {
  const identities = new Set<string>();
  const duplicates = new Set<string>();
  for (const item of items) {
    const key = JSON.stringify([item.displayName, item.deviceLabel]);
    if (identities.has(key)) duplicates.add(key);
    identities.add(key);
  }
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
    {items.map(item => {
      const Icon = item.agentHostType === "cloud" ? Cloud : Laptop;
      const shortId = item.id.slice(-6);
      const showShortId = !item.deviceLabel || duplicates.has(JSON.stringify([item.displayName, item.deviceLabel]));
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
            <div className="ai-instance-meta">
              <span className="ai-pill-meta">{hosts[item.agentHostType]}</span>
              {item.os && <span className="ai-pill-meta">{systems[item.os]}</span>}
              <span className="ai-pill-meta">{item.harness}</span>
              {item.model && <span className="ai-pill-meta">{item.model}</span>}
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
    })}
  </ul>;
}
