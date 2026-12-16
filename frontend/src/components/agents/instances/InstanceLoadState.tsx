import { AlertCircle, Loader2, Lock, RefreshCw, SearchX } from "lucide-react";

const messages = {
  loading: "Loading…",
  empty: "No external agent instances are bound to this team.",
  filtered: "No agent instances match these filters.",
  forbidden: "You do not have permission to view this content.",
  missing: "Agent instance not found or unavailable.",
  error: "Could not load data. Try again later.",
};

function StateIcon({ status }: { status: keyof typeof messages }) {
  if (status === "loading") return <Loader2 size={15} className="ai-spin" aria-hidden="true" />;
  if (status === "error") return <AlertCircle size={15} aria-hidden="true" />;
  if (status === "forbidden") return <Lock size={15} aria-hidden="true" />;
  return <SearchX size={15} aria-hidden="true" />;
}

export function InstanceLoadState({ status, onRetry }: { status: keyof typeof messages; onRetry?: () => void }) {
  return <div className="ai-message" data-state={status} role={status === "error" ? "alert" : "status"}>
    <StateIcon status={status} />
    <span>{messages[status]}</span>
    {status === "error" && onRetry && <button type="button" className="btn" onClick={onRetry}><RefreshCw size={14} aria-hidden="true" />Retry</button>}
  </div>;
}
