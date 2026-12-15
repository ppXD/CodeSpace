import type { AgentInstanceDto } from "@/api/agentInstances";
import type { RepositorySummary } from "@/api/types";

export function InstanceGrants({ instance, repositories }: { instance: AgentInstanceDto; repositories: RepositorySummary[] }) {
  const current = instance.repositoryIds;
  if (!current) return <div className="ai-section"><h2>Allowed repositories</h2>You do not have permission to view allowed repositories.</div>;
  const visible = repositories.filter(repo => current.includes(repo.id));
  const unavailable = current.some(id => !repositories.some(repo => repo.id === id));
  return <div className="ai-section">
    <h2>Allowed repositories</h2>
    {!current.length && <p>No repositories allowed.</p>}
    {unavailable && <p>Some allowed repositories are currently unavailable.</p>}
    <div className="ai-repos">{visible.map(repo => <span key={repo.id}>{repo.fullPath}</span>)}</div>
  </div>;
}
