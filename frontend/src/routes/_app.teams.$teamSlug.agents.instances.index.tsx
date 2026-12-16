import { useEffect, useState } from "react";
import { useInfiniteQuery } from "@tanstack/react-query";
import { createFileRoute } from "@tanstack/react-router";
import { ChevronDown, Plug, RefreshCw } from "lucide-react";
import { agentInstancesApi as api } from "@/api/agentInstances";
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
  const loadedHarnessesKey = items.map(item => item.harness).sort().join(",");
  const [seenHarnesses, setSeenHarnesses] = useState<{ teamSlug: string; values: string[] }>({ teamSlug, values: [] });
  useEffect(() => {
    const nextLoaded = loadedHarnessesKey ? loadedHarnessesKey.split(",") : [];
    setSeenHarnesses(prev => {
      const base = prev.teamSlug === teamSlug ? prev.values : [];
      const merged = Array.from(new Set([...base, ...nextLoaded]));
      if (prev.teamSlug === teamSlug && merged.length === prev.values.length) return prev;
      return { teamSlug, values: merged };
    });
  }, [teamSlug, loadedHarnessesKey]);
  const harnesses = seenHarnesses.teamSlug === teamSlug
    ? Array.from(new Set([...seenHarnesses.values, ...items.map(item => item.harness)]))
    : items.map(item => item.harness);
  return <section className="ct ai-instances">
    <div className="ct-head">
      <div className="ct-crumbs"><span className="cur">Agent instances</span></div>
      <div className="ct-title-row"><h1 className="ct-title">Agent instances</h1>
        <div className="ct-actions">
          {!builtin && (
            <button
              type="button"
              className="btn btn-icon"
              aria-label="Refresh agent instances"
              title="Refresh agent instances"
              disabled={list.isFetching}
              onClick={() => list.refetch()}
            >
              <RefreshCw size={14} className={list.isFetching ? "ai-spin" : undefined} aria-hidden="true" />
            </button>
          )}
          <details className="ai-help">
            <summary className="btn">
              <Plug size={14} aria-hidden="true" />
              Bind an agent instance
              <ChevronDown size={14} className="ai-help-chevron" aria-hidden="true" />
            </summary>
            <div className="ai-help-popover">
              <div className="ai-help-title">Bind a device via MetisWork</div>
              <div className="ai-help-steps">
                <div className="ai-help-step"><span className="ai-help-num">1</span><span>Sign in to the MetisWork plugin and select this team.</span></div>
                <div className="ai-help-step"><span className="ai-help-num">2</span><span>Choose allowed repositories and set your auto-accept preference.</span></div>
                <div className="ai-help-step"><span className="ai-help-num">3</span><span>Bind this device to start receiving runs.</span></div>
              </div>
            </div>
          </details>
        </div>
      </div>
    </div>
    <div className="ct-body">
      <div className="ai-list-page">
        <InstanceFilters value={search} harnesses={harnesses} onChange={next => navigate({ search: next })} />
        {builtin ? <InstanceList teamSlug={teamSlug} items={[]} search={search} /> : list.isError ? (
          <div className="ai-card ai-state-card">
            <InstanceLoadState status={loadFailure(list.error)} onRetry={() => list.refetch()} />
          </div>
        ) : list.isPending ? (
          <div className="ai-card ai-state-card">
            <InstanceLoadState status="loading" />
          </div>
        ) : <>
          <InstanceList teamSlug={teamSlug} items={items} search={search} />
          {!items.length && !list.hasNextPage && (
            <div className="ai-card ai-state-card">
              <InstanceLoadState status={Object.keys(search).length ? "filtered" : "empty"} />
            </div>
          )}
          {list.hasNextPage && (
            <div className="ai-list-more">
              <button type="button" className="btn" disabled={list.isFetching} onClick={() => list.fetchNextPage()}>Load more</button>
            </div>
          )}
        </>}
      </div>
    </div>
  </section>;
}
