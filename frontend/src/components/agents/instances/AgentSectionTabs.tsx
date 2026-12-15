import { Link } from "@tanstack/react-router";
import { createContext, useContext, useState, type ReactNode } from "react";
import type { validateAgentsSearch } from "@/routes/_app.teams.$teamSlug.agents.index";
import type { InstanceSearch } from "./InstanceFilters";

type Searches = { roles: ReturnType<typeof validateAgentsSearch>; instances: InstanceSearch };
type Tab = { [K in keyof Searches]: { section: K; search: Searches[K] } }[keyof Searches];
const Memory = createContext<{ saved: Searches; remember: (tab: Tab) => void } | null>(null);

export function AgentTabMemory({ children }: { children: ReactNode }) {
  const [saved, setSaved] = useState<Searches>({ roles: {}, instances: {} });
  function remember(tab: Tab) {
    setSaved(prev => ({ ...prev, [tab.section]: tab.search }));
  }
  return <Memory.Provider value={{ saved, remember }}>{children}</Memory.Provider>;
}

export function AgentSectionTabs(props: Tab & { teamSlug: string }) {
  const { saved, remember } = useContext(Memory)!;
  const params = { teamSlug: props.teamSlug };
  const roles = props.section === "roles";
  return <nav className="ct-tabs ai-tabs" aria-label="Agents">
    <Link className="ct-tab" data-current={roles} to="/teams/$teamSlug/agents" params={params}
      search={roles ? props.search : saved.roles} onClick={() => remember(props)} activeOptions={{ exact: true }}>Roles</Link>
    <Link className="ct-tab" data-current={!roles} to="/teams/$teamSlug/agents/instances" params={params}
      search={roles ? saved.instances : props.search} onClick={() => remember(props)}>Agent instances</Link>
  </nav>;
}
