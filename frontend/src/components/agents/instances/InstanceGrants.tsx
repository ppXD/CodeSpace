import { AlertTriangle, FolderGit2, GitBranch, Lock } from "lucide-react";
import type { AgentInstanceDto } from "@/api/agentInstances";
import type { RepositorySummary } from "@/api/types";

export function InstanceGrants({ instance, repositories }: { instance: AgentInstanceDto; repositories: RepositorySummary[] }) {
  const current = instance.repositoryIds;
  if (!current) {
    return <section className="ai-card">
      <div className="ai-card-head">
        <span className="ai-card-title"><FolderGit2 size={15} aria-hidden="true" /><h2>Allowed repositories</h2></span>
      </div>
      <div className="ai-muted-note"><Lock size={14} aria-hidden="true" /><span>You do not have permission to view allowed repositories.</span></div>
    </section>;
  }
  const visible = repositories.filter(repo => current.includes(repo.id));
  const unavailable = current.some(id => !repositories.some(repo => repo.id === id));
  return <section className="ai-card">
    <div className="ai-card-head">
      <span className="ai-card-title"><FolderGit2 size={15} aria-hidden="true" /><h2>Allowed repositories</h2></span>
      {current.length > 0 && <span className="ai-count-badge">{current.length}</span>}
    </div>
    {!current.length && <p className="ai-empty-inline">No repositories allowed.</p>}
    {unavailable && <div className="ai-banner ai-banner-warn">
      <AlertTriangle size={14} aria-hidden="true" />
      <span>Some allowed repositories are currently unavailable.</span>
    </div>}
    {visible.length > 0 && <ul className="ai-repo-list">
      {visible.map(repo => <li key={repo.id} className="ai-repo-item">
        <GitBranch size={13} aria-hidden="true" />
        <span>{repo.fullPath}</span>
      </li>)}
    </ul>}
  </section>;
}
