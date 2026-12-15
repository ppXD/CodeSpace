import { Link } from "@tanstack/react-router";
import { ChevronRight, Cloud, Laptop, Server } from "lucide-react";
import type { AgentInstanceDto } from "@/api/agentInstances";
import type { InstanceSearch } from "./InstanceFilters";
import { formatInstanceStatus, hosts, systems } from "./instanceStatus";

export function InstanceList({ items, teamSlug, search }: { items: AgentInstanceDto[]; teamSlug: string; search: InstanceSearch }) {
  const identities = new Set<string>();
  const duplicates = new Set<string>();
  for (const item of items) {
    const key = JSON.stringify([item.displayName, item.deviceLabel]);
    if (identities.has(key)) duplicates.add(key);
    identities.add(key);
  }
  return <ul className="ai-list">
    <li className="ai-row"><Server size={19}/><strong>CodeSpace built-in executor</strong><span>Built-in</span><span>Managed by CodeSpace</span></li>
    {items.map(item => {
      const Icon = item.agentHostType === "cloud" ? Cloud : Laptop;
      const suffix = !item.deviceLabel || duplicates.has(JSON.stringify([item.displayName, item.deviceLabel]));
      return <li key={item.id}>
        <Link className="ai-row" to="/teams/$teamSlug/agents/instances/$instanceId" params={{ teamSlug, instanceId: item.id }} search={search}>
          <Icon size={19}/>
          <span><strong>{item.displayName}</strong><small>{[item.deviceLabel, suffix && item.id.slice(-6)].filter(Boolean).join(" · ")}</small></span>
          <span>{hosts[item.agentHostType]}{item.os && ` · ${systems[item.os]}`}<small>{[item.harness, item.model].filter(Boolean).join(" · ")}</small></span>
          <span className="ai-status" data-connection={item.connectionStatus}>{formatInstanceStatus(item)}</span>
          <ChevronRight size={16}/>
        </Link>
      </li>;
    })}
  </ul>;
}
