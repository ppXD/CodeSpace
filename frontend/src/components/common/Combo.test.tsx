import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import { Combo, type Option } from "./Combo";

const OPTIONS: Option[] = [
  { value: "alpha", label: "Alpha", desc: "First option" },
  { value: "beta", label: "Beta", desc: "Second option" },
  { value: "gamma", label: "Gamma", desc: "Third option" },
];

describe("Combo & usePopover", () => {
  it("supports full keyboard navigation (ArrowDown/Up/Home/End/Enter/Tab) and restores focus on selection", () => {
    const onChange = vi.fn();
    render(<Combo ariaLabel="Mode" value="alpha" options={OPTIONS} onChange={onChange} />);

    const trigger = screen.getByRole("button", { name: "Mode" });
    trigger.focus();
    fireEvent.keyDown(trigger, { key: "ArrowDown" });

    const options = screen.getAllByRole("option");
    expect(document.activeElement).toBe(options[0]);

    fireEvent.keyDown(options[0], { key: "ArrowDown" });
    expect(document.activeElement).toBe(options[1]);

    fireEvent.keyDown(options[1], { key: "End" });
    expect(document.activeElement).toBe(options[2]);

    fireEvent.keyDown(options[2], { key: "Home" });
    expect(document.activeElement).toBe(options[0]);

    fireEvent.keyDown(options[0], { key: "ArrowUp" });
    expect(document.activeElement).toBe(options[2]);

    fireEvent.click(options[2]);
    expect(onChange).toHaveBeenCalledWith("gamma");
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(document.activeElement).toBe(trigger);

    // Mouse hover highlights visually without stealing focus away from the active option.
    fireEvent.click(trigger);
    const reopenedOptions = screen.getAllByRole("option");
    expect(document.activeElement).toBe(reopenedOptions[0]);
    fireEvent.mouseEnter(reopenedOptions[2]);
    expect(reopenedOptions[2]).toHaveAttribute("data-active", "true");
    expect(document.activeElement).toBe(reopenedOptions[0]);

    // Tab restores focus to the trigger before closing so keyboard focus stays in form order.
    fireEvent.keyDown(reopenedOptions[0], { key: "Tab" });
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(document.activeElement).toBe(trigger);
  });

  it("supports keyboard navigation, Enter selection, and Tab focus restoration in searchable mode", () => {
    const onChange = vi.fn();
    render(<Combo ariaLabel="Model" searchable value="alpha" options={OPTIONS} onChange={onChange} />);

    const trigger = screen.getByRole("button", { name: "Model" });
    fireEvent.click(trigger);

    const search = screen.getByPlaceholderText("Search");
    fireEvent.change(search, { target: { value: "a" } });
    fireEvent.keyDown(search, { key: "ArrowDown" });
    fireEvent.keyDown(search, { key: "Enter" });

    expect(onChange).toHaveBeenCalledWith("beta");
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(document.activeElement).toBe(trigger);

    fireEvent.click(trigger);
    fireEvent.keyDown(screen.getByPlaceholderText("Search"), { key: "Tab" });
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(document.activeElement).toBe(trigger);
  });

  it("flips popover upward and clamps maxHeight and horizontal left when near viewport edges", () => {
    const origInnerHeight = window.innerHeight;
    const origInnerWidth = window.innerWidth;
    Object.defineProperty(window, "innerHeight", { configurable: true, value: 420 });
    Object.defineProperty(window, "innerWidth", { configurable: true, value: 320 });
    try {
      render(<Combo ariaLabel="Edge" value="alpha" options={OPTIONS} onChange={vi.fn()} popoverMinWidth={240} />);
      const trigger = screen.getByRole("button", { name: "Edge" });
      vi.spyOn(trigger, "getBoundingClientRect").mockReturnValue({
        top: 360,
        bottom: 396,
        left: 200,
        right: 300,
        width: 100,
        height: 36,
        x: 200,
        y: 360,
        toJSON: () => ({}),
      });

      fireEvent.click(trigger);
      const pop = screen.getByRole("listbox", { name: "Edge" }).closest(".lt3-pop") as HTMLElement;
      expect(pop).not.toBeNull();
      // Only 11px below vs 347px above -> flips above trigger using `bottom: 420 - 360 + 5 = 65px`, clamped maxHeight, and left clamped inside 320px viewport.
      expect(pop.style.bottom).toBe("65px");
      expect(pop.style.top).toBe("");
      expect(Number.parseInt(pop.style.maxHeight, 10)).toBeLessThanOrEqual(340);
      expect(Number.parseInt(pop.style.left, 10)).toBeLessThanOrEqual(72);
    } finally {
      Object.defineProperty(window, "innerHeight", { configurable: true, value: origInnerHeight });
      Object.defineProperty(window, "innerWidth", { configurable: true, value: origInnerWidth });
    }
  });

  it("closes only the dropdown on first Escape, restores focus, and lets a second Escape reach outer handlers", () => {
    const outerEscape = vi.fn();
    const onWindowKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") outerEscape();
    };
    window.addEventListener("keydown", onWindowKey);
    try {
      render(<Combo ariaLabel="Unit" value="alpha" options={OPTIONS} onChange={vi.fn()} />);
      const trigger = screen.getByRole("button", { name: "Unit" });
      fireEvent.click(trigger);
      expect(screen.getByRole("listbox", { name: "Unit" })).toBeInTheDocument();

      fireEvent.keyDown(window, { key: "Escape" });
      expect(screen.queryByRole("listbox")).toBeNull();
      expect(document.activeElement).toBe(trigger);
      expect(outerEscape).not.toHaveBeenCalled();

      fireEvent.keyDown(window, { key: "Escape" });
      expect(outerEscape).toHaveBeenCalledTimes(1);
    } finally {
      window.removeEventListener("keydown", onWindowKey);
    }
  });

  it("unmounts Escape capture and clears open state when disabled becomes true while open", () => {
    const outerEscape = vi.fn();
    const onWindowKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") outerEscape();
    };
    window.addEventListener("keydown", onWindowKey);
    try {
      const { rerender } = render(<Combo ariaLabel="Policy" value="alpha" options={OPTIONS} onChange={vi.fn()} />);
      fireEvent.click(screen.getByRole("button", { name: "Policy" }));
      expect(screen.getByRole("listbox")).toBeInTheDocument();

      // Target becomes disabled while dropdown is open -> closes menu and stops intercepting Escape.
      rerender(<Combo ariaLabel="Policy" value="alpha" options={OPTIONS} disabled onChange={vi.fn()} />);
      expect(screen.queryByRole("listbox")).toBeNull();

      fireEvent.keyDown(window, { key: "Escape" });
      expect(outerEscape).toHaveBeenCalledTimes(1);

      // Re-enabling later must not unexpectedly reopen the stale dropdown.
      rerender(<Combo ariaLabel="Policy" value="alpha" options={OPTIONS} disabled={false} onChange={vi.fn()} />);
      expect(screen.queryByRole("listbox")).toBeNull();
    } finally {
      window.removeEventListener("keydown", onWindowKey);
    }
  });

  it("ignores Enter during IME composition in searchable mode and selects normally after composition ends", () => {
    const onChange = vi.fn();
    render(<Combo ariaLabel="Member" searchable value="alpha" options={OPTIONS} onChange={onChange} />);

    fireEvent.click(screen.getByRole("button", { name: "Member" }));
    const search = screen.getByPlaceholderText("Search");
    fireEvent.change(search, { target: { value: "be" } });

    const composingEnter = new KeyboardEvent("keydown", { key: "Enter", bubbles: true, cancelable: true });
    Object.defineProperty(composingEnter, "isComposing", { value: true });
    search.dispatchEvent(composingEnter);

    expect(onChange).not.toHaveBeenCalled();
    expect(screen.getByRole("listbox", { name: "Member" })).toBeInTheDocument();

    fireEvent.keyDown(search, { key: "Enter" });
    expect(onChange).toHaveBeenCalledWith("beta");
    expect(screen.queryByRole("listbox")).toBeNull();
  });
});
