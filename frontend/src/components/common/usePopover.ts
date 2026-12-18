import { useEffect, useLayoutEffect, useRef, useState } from "react";

/**
 * Anchored-popover state: tracks open + the button/popover refs, positions the menu under the button (fixed),
 * and closes on outside-click or scroll. Shared by the warm dropdowns ({@link Combo} + the launch composer's RowPop).
 * Its own file so it doesn't share a module with a component (react-refresh wants component-only exports).
 */
export interface PopoverPos {
  left: number;
  top?: number;
  bottom?: number;
  width: number;
  maxHeight: number;
}

export function usePopover(opts?: { minWidth?: number; disabled?: boolean }) {
  const minWidth = opts?.minWidth ?? 200;
  const disabled = Boolean(opts?.disabled);
  const [rawOpen, setRawOpen] = useState(false);
  const btnRef = useRef<HTMLButtonElement>(null);
  const popRef = useRef<HTMLDivElement>(null);
  const [pos, setPos] = useState<PopoverPos | null>(null);

  // Immediately drop open state when disabled so re-enabling never unexpectedly pops the menu
  // and no capture-phase Escape listener can linger while disabled.
  if (disabled && rawOpen) {
    setRawOpen(false);
  }
  const open = rawOpen && !disabled;

  const setOpen: typeof setRawOpen = (next) => {
    if (disabled) {
      setRawOpen(false);
      return;
    }
    setRawOpen(next);
  };

  useLayoutEffect(() => {
    if (open && btnRef.current) {
      const r = btnRef.current.getBoundingClientRect();
      const width = Math.max(r.width, minWidth);
      const viewportW = typeof window !== "undefined" ? window.innerWidth : width + 16;
      const viewportH = typeof window !== "undefined" ? window.innerHeight : 800;
      const left = Math.max(8, Math.min(r.left, viewportW - width - 8));
      const spaceBelow = viewportH - r.bottom - 13;
      const spaceAbove = r.top - 13;
      if (spaceBelow < 160 && spaceAbove > spaceBelow) {
        setPos({ left, bottom: viewportH - r.top + 5, width, maxHeight: Math.max(120, Math.min(340, spaceAbove)) });
      } else {
        setPos({ left, top: r.bottom + 5, width, maxHeight: Math.max(120, Math.min(340, spaceBelow)) });
      }
    }
  }, [open, minWidth]);

  useEffect(() => {
    if (!open) return;
    const inside = (n: EventTarget | null) => btnRef.current?.contains(n as Node) || popRef.current?.contains(n as Node);
    const onDown = (e: MouseEvent) => { if (!inside(e.target)) setRawOpen(false); };
    const onScroll = (e: Event) => { if (!popRef.current?.contains(e.target as Node)) setRawOpen(false); };
    const onKey = (e: KeyboardEvent) => {
      if (e.key !== "Escape" || e.isComposing || e.keyCode === 229) return;
      e.preventDefault();
      e.stopPropagation();
      setRawOpen(false);
      btnRef.current?.focus();
    };
    document.addEventListener("mousedown", onDown);
    window.addEventListener("scroll", onScroll, true);
    window.addEventListener("keydown", onKey, true);
    return () => {
      document.removeEventListener("mousedown", onDown);
      window.removeEventListener("scroll", onScroll, true);
      window.removeEventListener("keydown", onKey, true);
    };
  }, [open]);

  return { open, setOpen, btnRef, popRef, pos };
}
