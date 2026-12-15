import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import type { AgentInstanceDto, AgentInstanceTrialResult } from "@/api/agentInstances";
import { repositoriesApi } from "@/api/repositories";
import { InstanceActions } from "./InstanceActions";
import { InstanceGrants } from "./InstanceGrants";
import { InstanceHistory } from "./InstanceHistory";
import { InstanceLoadState } from "./InstanceLoadState";
import { formatInstanceStatus, hosts, loadFailure, systems, timeText } from "./instanceStatus";
import { useInstanceHistory } from "./useInstanceHistory";

export function InstanceDetail({ instance, teamId, teamSlug }: { instance: AgentInstanceDto; teamId: string; teamSlug: string }) {
  const client = useQueryClient();
  const [trial, setTrial] = useState<AgentInstanceTrialResult>();
  const history = useInstanceHistory(teamSlug, instance.id, trial);
  const prefix = ["agent-instances", teamSlug];
  const refresh = () => client.invalidateQueries({ queryKey: prefix });
  const repos = useQuery({
    queryKey: [...prefix, "repositories", teamId], queryFn: () => repositoriesApi.list(),
    enabled: instance.repositoryIds !== undefined, retry: false,
  });
  const repositories = repos.isError ? [] : (repos.data ?? []).filter(repo => repo.teamId === teamId && repo.status === "Active");
  return <div className="ai-detail">
    <div className="ai-section">
      <h2>{instance.displayName}</h2>
      <span className="ai-status" data-connection={instance.connectionStatus}>{formatInstanceStatus(instance)}</span>
      <dl className="ai-facts">
        <div><dt>Device</dt><dd>{instance.deviceLabel || instance.id.slice(-6)}</dd></div>
        <div><dt>Host type</dt><dd>{hosts[instance.agentHostType]}</dd></div>
        <div><dt>OS</dt><dd>{instance.os ? systems[instance.os] : "Not provided"}</dd></div>
        <div><dt>Harness</dt><dd>{instance.harness}</dd></div>
        <div><dt>Model</dt><dd>{instance.model || "Not specified"}</dd></div>
        <div><dt>Last heartbeat</dt><dd>{instance.lastSeenAt ? timeText(instance.lastSeenAt) : "Never connected"}</dd></div>
        <div><dt>Auto-accept</dt><dd>{instance.autoAcceptEnabled ? "Enabled" : "Disabled"}</dd></div>
        {instance.pauseReason && <div><dt>Pause reason</dt><dd>{instance.pauseReason === "Logout" ? "Signed out" : "Paused manually"}</dd></div>}
      </dl>
    </div>
    <InstanceActions instance={instance} repositories={repositories}
      onTrial={result => { setTrial(result); void refresh(); }} onRefresh={refresh}/>
    <div className="ai-section">
      <h2>Labels</h2>
      <div className="ai-line">
        {!instance.labels ? "You do not have permission to view labels." : !instance.labels.length ? "No labels" :
          instance.labels.map(label => <span key={label} className="ai-tag">{label}</span>)}
      </div>
    </div>
    {instance.repositoryIds !== undefined && (repos.isError || repos.isPending) ?
      <InstanceLoadState status={repos.isError ? loadFailure(repos.error) : "loading"} onRetry={() => repos.refetch()}/> :
      <InstanceGrants instance={instance} repositories={repositories}/>}
    <p>Only the device owner can change these settings in the local plugin.</p>
    <InstanceHistory data={history} trial={trial}/>
  </div>;
}
