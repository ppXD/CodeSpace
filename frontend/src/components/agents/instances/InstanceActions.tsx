import { useMutation } from "@tanstack/react-query";
import { Play } from "lucide-react";
import { useState } from "react";
import { agentInstancesApi as api, type AgentInstanceDto, type AgentInstanceTrialResult } from "@/api/agentInstances";
import { ApiError } from "@/api/request";
import type { RepositorySummary } from "@/api/types";

interface Props {
  instance: AgentInstanceDto;
  repositories: RepositorySummary[];
  onTrial: (result: AgentInstanceTrialResult) => void;
  onRefresh: () => Promise<void>;
}

export function InstanceActions({ instance, repositories, onTrial, onRefresh }: Props) {
  const [selection, select] = useState("");
  const allowed = instance.allowedActions;
  const choices = repositories.filter(repo => instance.repositoryIds?.includes(repo.id));
  const repositoryId = choices.find(repo => repo.id === selection)?.id ?? choices[0]?.id;
  const submit = useMutation({
    mutationFn: (input: { repositoryId: string; requestId: string }) => api.submitTrial(instance.id, input), retry: false,
    onSuccess: result => onTrial(result),
    onError: async error => {
      if (error instanceof ApiError && [403, 404, 409].includes(error.status)) await onRefresh();
    },
  });
  function start() {
    if (repositoryId) submit.mutate({ repositoryId, requestId: crypto.randomUUID() });
  }
  if (!allowed.includes("trial") || instance.connectionStatus !== "Online" || instance.lifecycleStatus !== "Active") return null;
  return <div className="ai-section">
    <div className="ai-line">
      {repositoryId ? <select aria-label="Trial run repository" value={repositoryId}
        onChange={e => { select(e.target.value); submit.reset(); }}>
        {choices.map(repo => <option key={repo.id} value={repo.id}>{repo.fullPath}</option>)}
      </select> : <span>No allowed repositories are available for a trial run.</span>}
      <button className="btn btn-primary" disabled={!repositoryId} onClick={start}><Play size={14}/>Trial run</button>
      {submit.isPending && <span role="status">Submitting…</span>}
    </div>
    {submit.isError && <p role="alert">Could not confirm the trial run. Check the run history. Clicking again creates a new task.</p>}
  </div>;
}
