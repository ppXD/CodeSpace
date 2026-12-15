import { useInfiniteQuery } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { ChevronDown, RefreshCw } from "lucide-react";
import { agentInstancesApi as api } from "@/api/agentInstances";
import { AgentSectionTabs } from "@/components/agents/instances/AgentSectionTabs";
import { InstanceFilters } from "@/components/agents/instances/InstanceFilters";
import { validateInstanceSearch } from "@/components/agents/instances/instanceSearch";
import { InstanceList } from "@/components/agents/instances/InstanceList";
import { InstanceLoadState } from "@/components/agents/instances/InstanceLoadState";
import { loadFailure } from "@/components/agents/instances/instanceStatus";

export const Route = createFileRoute("/_app/teams/$teamSlug/agents/instances/")({
  validateSearch: validateInstanceSearch, component: InstancesPage,
});

function InstancesPage() {
  const { teamSlug } = Route.useParams();
  const search = Route.useSearch();
  const navigate = Route.useNavigate();
  const builtin = search.agentHostType === "builtin";
  const list = useInfiniteQuery({
    queryKey: ["agent-instances", teamSlug, "list", search], enabled: !builtin, retry: false,
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam, signal }) => api.listInstances({ ...search, agentHostType: search.agentHostType === "builtin" ? undefined : search.agentHostType, cursor: pageParam }, signal),
    getNextPageParam: page => page.nextCursor ?? undefined,
  });
  const items = Array.from(new Map(list.data?.pages.flatMap(p => p.items.map(item => [item.id, item] as const))).values());
  return <section className="ct ai-instances">
    <div className="ct-head">
      <div className="ct-crumbs"><span className="cur">Agents</span></div>
      <div className="ct-title-row"><h1 className="ct-title">Agents</h1>
        <div className="ct-actions">
          {!builtin && <button className="btn" aria-label="Refresh agent instances" title="Refresh agent instances" disabled={list.isFetching} onClick={() => list.refetch()}><RefreshCw size={14}/></button>}
          <details className="ai-help"><summary className="btn">Bind an agent instance<ChevronDown size={14}/></summary>
            <p>Sign in to the MetisWork plugin, select this team, choose allowed repositories and set your auto-accept preference. Then bind this device.</p>
          </details>
        </div>
      </div>
      <AgentSectionTabs teamSlug={teamSlug} section="instances" search={search}/>
    </div>
    <div className="ct-body">
      <InstanceFilters value={search} onChange={next => navigate({ search: next })}/>
      {builtin ? <InstanceList teamSlug={teamSlug} items={[]} search={search}/> : list.isError ?
        <InstanceLoadState status={loadFailure(list.error)} onRetry={() => list.refetch()}/> : list.isPending ?
        <InstanceLoadState status="loading"/> : <>
          <InstanceList teamSlug={teamSlug} items={items} search={search}/>
          {!items.length && !list.hasNextPage && <InstanceLoadState status={Object.keys(search).length ? "filtered" : "empty"}/>}
          {list.hasNextPage && <button className="btn" disabled={list.isFetching} onClick={() => list.fetchNextPage()}>Load more</button>}
        </>}
    </div>
  </section>;
}
