import { RotateCcw } from "lucide-react";
import { fields, harnessOptions, options, validateInstanceSearch, type InstanceSearch } from "./instanceSearch";
export type { InstanceSearch } from "./instanceSearch";

const names = { agentHostType: "Host type", os: "OS", harness: "Harness", connectionStatus: "Connection status", acceptanceStatus: "Acceptance status" };

export function InstanceFilters({ value, harnesses, onChange }: {
  value: InstanceSearch;
  harnesses?: readonly string[];
  onChange: (next: InstanceSearch) => void;
}) {
  const hasFilters = fields.some(key => value[key]);
  const harnessChoices = harnessOptions(harnesses, value.harness);
  return <div className="ai-card ai-filters">
    {fields.map(key => (
      <label key={key} className="ai-filter-field">
        <span className="ai-filter-label">{names[key]}</span>
        <select
          className="ai-input"
          aria-label={names[key]}
          value={value[key] ?? ""}
          disabled={key !== "agentHostType" && value.agentHostType === "builtin"}
          onChange={e => onChange(validateInstanceSearch({ ...value, [key]: e.target.value }))}
        >
          <option value="">All</option>
          {(key === "harness" ? harnessChoices : Object.entries(options[key])).map(([code, label]) => (
            <option key={code} value={code}>{label}</option>
          ))}
        </select>
      </label>
    ))}
    {hasFilters && (
      <button type="button" className="btn ai-filters-clear" onClick={() => onChange({})}>
        <RotateCcw size={14} aria-hidden="true" />
        Clear filters
      </button>
    )}
  </div>;
}
