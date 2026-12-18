import { useMemo } from "react";

import { avatarColor } from "@/lib/avatarColor";
import { useTeamMembers } from "@/hooks/use-team-members";

import { SearchSelect, type SearchOption } from "./SearchSelect";

function useMemberOptions() {
  const members = useTeamMembers();
  const options: SearchOption[] = useMemo(
    () =>
      (members.data ?? []).map((m) => {
        const color = avatarColor(m.userId);
        return {
          id: m.userId,
          label: m.name,
          meta: m.email ?? undefined,
          avatar: { text: m.name.charAt(0).toUpperCase(), bg: color.bg, fg: color.fg },
        };
      }),
    [members.data],
  );
  return { options, isLoading: members.isLoading };
}

/**
 * Single-user picker. Lists the team's pickable members (bot-excluded); the saved value is the chosen
 * user's UUID. Used by the schema-driven form for a scalar field with `"x-selector": "user"` — generic,
 * not tied to any node. A scalar `user` field also gets the Pick ⇄ Expression toggle from SchemaForm,
 * so it can be bound to a `{{ }}` reference instead.
 */
export function UserSelector({ value, onChange }: { value: string; onChange: (next: string) => void }) {
  const { options, isLoading } = useMemberOptions();

  return (
    <SearchSelect
      options={options}
      value={value ? [value] : []}
      onChange={(ids) => onChange(ids[0] ?? "")}
      loading={isLoading}
      placeholder="Pick a user…"
      loadingText="Loading members…"
      emptyQueryText="No matching member."
      emptyAllText="No members available."
      unavailableLabel="Unknown member"
    />
  );
}

/**
 * Multi-user picker — a SEARCHABLE combobox whose value is an array of user UUIDs. Drives any
 * `"x-selector": "user"` field of type `array` (e.g. chat.post_message's allowedResponderUserIds).
 * Delegates directly to {@link SearchSelect} so single and multi member pickers share one warm look,
 * keyboard navigation, cap, and dropdown indicator.
 */
export function UserMultiSelector({ value, onChange }: { value: string[]; onChange: (next: string[]) => void }) {
  const { options, isLoading } = useMemberOptions();

  return (
    <SearchSelect
      multi
      options={options}
      value={value}
      onChange={onChange}
      loading={isLoading}
      placeholder="Search members…"
      inputAriaLabel="Search members"
      loadingText="Loading members…"
      emptyQueryText="No matching member."
      emptyAllText="Everyone's already added."
      unavailableLabel="Unknown member"
      hint={value.length === 0 ? "None selected — anyone in the conversation can respond." : `${value.length} selected — only these can respond.`}
    />
  );
}
