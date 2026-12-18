import { useId, useMemo, useState } from "react";

import { useBoardGroups, useBoards } from "@/hooks/use-boards";

import { SearchSelect, type SearchOption } from "./SearchSelect";

interface GroupBoardSelectorProps {
  /** Selected board UUID ("" = none chosen yet). */
  value: string;
  onChange: (next: string) => void;
}

/**
 * Group → Board cascade picker (`"x-selector": "board"`). Mirrors {@link ProjectRepositorySelector}:
 * the Group box only narrows the board list (never stored); the saved value is the board's UUID.
 */
export function GroupBoardSelector({ value, onChange }: GroupBoardSelectorProps) {
  const groups = useBoardGroups();
  const boards = useBoards();
  const groupInputId = useId();
  const boardInputId = useId();

  const boardRows = useMemo(() => boards.data ?? [], [boards.data]);
  const [groupId, setGroupId] = useState("");

  const visibleBoards = useMemo(
    () => (groupId ? boardRows.filter((b) => b.groupId === groupId) : boardRows),
    [boardRows, groupId],
  );

  const groupOptions: SearchOption[] = (groups.data ?? []).map((g) => ({
    id: g.id,
    label: g.name,
    meta: `${g.boardCount} ${g.boardCount === 1 ? "board" : "boards"}`,
  }));

  const boardOptions: SearchOption[] = visibleBoards.map((b) => ({
    id: b.id,
    label: `${b.groupName} / ${b.name}`,
  }));

  return (
    <div className="wf-repo-pick">
      <div className="wf-repo-pick-field">
        <label className="wf-repo-pick-label" htmlFor={groupInputId}>Board group</label>
        <SearchSelect
          inputId={groupInputId}
          options={groupOptions}
          value={groupId ? [groupId] : []}
          onChange={(ids) => setGroupId(ids[0] ?? "")}
          loading={groups.isLoading}
          placeholder="All groups"
        />
      </div>

      <div className="wf-repo-pick-field">
        <label className="wf-repo-pick-label" htmlFor={boardInputId}>Board</label>
        <SearchSelect
          inputId={boardInputId}
          options={boardOptions}
          value={value ? [value] : []}
          onChange={(ids) => onChange(ids[0] ?? "")}
          loading={boards.isLoading}
          placeholder="Pick a board…"
        />
      </div>
    </div>
  );
}

interface BoardGroupSelectorProps {
  value: string;
  onChange: (next: string) => void;
}

/** Single board-group picker (`"x-selector": "boardGroup"`). Saves the chosen group's UUID. */
export function BoardGroupSelector({ value, onChange }: BoardGroupSelectorProps) {
  const groups = useBoardGroups();
  const options: SearchOption[] = (groups.data ?? []).map((g) => ({
    id: g.id,
    label: g.name,
    meta: `${g.boardCount} ${g.boardCount === 1 ? "board" : "boards"}`,
  }));

  return (
    <SearchSelect
      options={options}
      value={value ? [value] : []}
      onChange={(ids) => onChange(ids[0] ?? "")}
      loading={groups.isLoading}
      placeholder="Pick a board group…"
    />
  );
}
