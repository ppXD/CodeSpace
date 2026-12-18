import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import { BoardGroupSelector, GroupBoardSelector } from "./GroupBoardSelector";

vi.mock("@/hooks/use-boards", () => ({
  useBoardGroups: () => ({
    isLoading: false,
    data: [
      { id: "g-fe", name: "Frontend Team", slug: "fe", boardCount: 2 },
      { id: "g-be", name: "Backend Team", slug: "be", boardCount: 1 },
    ],
  }),
  useBoards: () => ({
    isLoading: false,
    data: [
      { id: "b-1", groupId: "g-fe", groupName: "Frontend Team", name: "Feature Board", slug: "req" },
      { id: "b-2", groupId: "g-fe", groupName: "Frontend Team", name: "Bug Board", slug: "bug" },
      { id: "b-3", groupId: "g-be", groupName: "Backend Team", name: "API Board", slug: "api" },
    ],
  }),
}));

describe("GroupBoardSelector", () => {
  it("narrows boards by group and emits only the chosen board UUID", () => {
    const onChange = vi.fn();
    render(<GroupBoardSelector value="" onChange={onChange} />);

    // Narrow to Frontend Team
    fireEvent.focus(screen.getByRole("textbox", { name: "All groups" }));
    fireEvent.mouseDown(screen.getByRole("option", { name: /Frontend Team/ }));

    // Open board picker: only Frontend Team boards appear
    fireEvent.focus(screen.getByRole("textbox", { name: "Pick a board…" }));
    expect(screen.getByRole("option", { name: "Frontend Team / Feature Board" })).toBeInTheDocument();
    expect(screen.getByRole("option", { name: "Frontend Team / Bug Board" })).toBeInTheDocument();
    expect(screen.queryByRole("option", { name: "Backend Team / API Board" })).not.toBeInTheDocument();

    fireEvent.mouseDown(screen.getByRole("option", { name: "Frontend Team / Feature Board" }));
    expect(onChange).toHaveBeenCalledWith("b-1");
  });

  it("does not clear a selected board or group when clicking the field label, and focuses the search input instead", () => {
    const onChange = vi.fn();
    render(<GroupBoardSelector value="b-1" onChange={onChange} />);

    // Select a group too so both selectors render a chip with a leading remove button.
    fireEvent.focus(screen.getByRole("textbox", { name: "All groups" }));
    fireEvent.mouseDown(screen.getByRole("option", { name: /Frontend Team/ }));

    const boardLabel = screen.getByText("Board");
    const boardInput = screen.getByRole("textbox", { name: "Pick a board…" });
    expect(boardLabel.tagName).toBe("LABEL");
    expect(boardLabel.getAttribute("for")).toBe(boardInput.id);

    fireEvent.click(boardLabel);
    expect(onChange).not.toHaveBeenCalled();
    expect(screen.getByText("Frontend Team / Feature Board")).toBeInTheDocument();

    const groupLabel = screen.getByText("Board group");
    const groupInput = screen.getByRole("textbox", { name: "All groups" });
    expect(groupLabel.tagName).toBe("LABEL");
    expect(groupLabel.getAttribute("for")).toBe(groupInput.id);

    fireEvent.click(groupLabel);
    expect(screen.getByText("Frontend Team")).toBeInTheDocument();
  });
});

describe("BoardGroupSelector", () => {
  it("emits the chosen board group UUID", () => {
    const onChange = vi.fn();
    render(<BoardGroupSelector value="" onChange={onChange} />);

    fireEvent.focus(screen.getByRole("textbox", { name: "Pick a board group…" }));
    fireEvent.mouseDown(screen.getByRole("option", { name: /Backend Team/ }));
    expect(onChange).toHaveBeenCalledWith("g-be");
  });
});
