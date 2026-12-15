import { RefreshCw } from "lucide-react";

const messages = { loading: "Loading…", empty: "No external agent instances are bound to this team.", filtered: "No agent instances match these filters.",
  forbidden: "You do not have permission to view this content.", missing: "Agent instance not found or unavailable.", error: "Could not load data. Try again later." };

export function InstanceLoadState({ status, onRetry }: { status: keyof typeof messages; onRetry?: () => void }) {
  return <div className="ai-message" role={status === "error" ? "alert" : "status"}>
    {messages[status]}
    {status === "error" && onRetry && <button className="btn" onClick={onRetry}><RefreshCw size={14}/>Retry</button>}
  </div>;
}
