import { RotateCcw } from "lucide-react";
import { fields, options, validateInstanceSearch, type InstanceSearch } from "./instanceSearch";
export type { InstanceSearch } from "./instanceSearch";

const names = { agentHostType: "Host type", os: "OS", harness: "Harness", connectionStatus: "Connection status", acceptanceStatus: "Acceptance status" };

export function InstanceFilters({ value, onChange }: { value: InstanceSearch; onChange: (next: InstanceSearch) => void }) {
  return <div className="ai-filters">
    {fields.map(key => <label key={key}>{names[key]}
      <select aria-label={names[key]} value={value[key] ?? ""} disabled={key !== "agentHostType" && value.agentHostType === "builtin"}
        onChange={e => onChange(validateInstanceSearch({ ...value, [key]: e.target.value }))}>
        <option value="">All</option>
        {Object.entries(options[key]).map(([code, label]) => <option key={code} value={code}>{label}</option>)}
      </select>
    </label>)}
    <button className="btn" disabled={!fields.some(key => value[key])} onClick={() => onChange({})}><RotateCcw size={14}/>Clear filters</button>
  </div>;
}
