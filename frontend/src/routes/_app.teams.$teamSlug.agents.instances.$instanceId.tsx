import { useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link } from "@tanstack/react-router";
import { ArrowLeft, RefreshCw } from "lucide-react";
import { agentInstancesApi as api } from "@/api/agentInstances";
import { InstanceDetail } from "@/components/agents/instances/InstanceDetail";
import { validateInstanceSearch } from "@/components/agents/instances/instanceSearch";
import { InstanceLoadState } from "@/components/agents/instances/InstanceLoadState";
import { loadFailure } from "@/components/agents/instances/instanceStatus";
import { resolveTeamByUrlSlug, useMe } from "@/hooks/use-me";

export const Route = createFileRoute("/_app/teams/$teamSlug/agents/instances/$instanceId")({
  validateSearch: validateInstanceSearch, component: DetailPage,
});

function DetailPage() {
  const { teamSlug, instanceId } = Route.useParams();
  const search = Route.useSearch();
  const team = resolveTeamByUrlSlug(useMe().data?.teams ?? [], teamSlug);
  const client = useQueryClient();
  const refresh = () => {
    if (!team) return;
    const prefix = ["agent-instances", teamSlug];
    void detail.refetch();
    void client.invalidateQueries({ queryKey: [...prefix, "history", instanceId], exact: true });
    void client.invalidateQueries({ queryKey: [...prefix, "repositories", team.id], exact: true });
  };
  const detail = useQuery({
    queryKey: ["agent-instances", teamSlug, "detail", instanceId],
    queryFn: ({ signal }) => api.getInstance(instanceId, signal), retry: false, enabled: !!team,
    refetchInterval: query => query.state.error ? false : 30000,
  });
  return <section className="ct ai-instances">
    <div className="ct-head">
      <div className="ct-crumbs"><Link className="crumb-link" to="/teams/$teamSlug/agents/instances" params={{ teamSlug }} search={search}>
        <ArrowLeft size={14}/> Back to agent instances</Link></div>
      <div className="ct-title-row"><h1 className="ct-title">Agent instance details</h1>
        <div className="ct-actions">
          <button
            type="button"
            className="btn btn-icon"
            aria-label="Refresh agent instance"
            title="Refresh agent instance"
            disabled={!team || detail.isFetching}
            onClick={refresh}
          >
            <RefreshCw size={14} className={detail.isFetching ? "ai-spin" : undefined} aria-hidden="true" />
          </button>
        </div>
      </div>
    </div>
    <div className="ct-body">
      {detail.isError ? <InstanceLoadState status={loadFailure(detail.error)} onRetry={() => detail.refetch()}/> :
        !team || detail.isPending ? <InstanceLoadState status="loading"/> :
        <InstanceDetail key={`${team.id}:${instanceId}`} instance={detail.data} teamId={team.id} teamSlug={teamSlug}/>}
    </div>
  </section>;
}
