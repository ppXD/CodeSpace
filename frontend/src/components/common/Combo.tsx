import { useEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";

import { Ic } from "@/_imported/ai-code-space/icons";

import { usePopover } from "./usePopover";

/** A selectable option for {@link Combo}. `desc` renders as a dim second line in the menu. */
export interface Option { value: string; label: string; desc?: string }

/**
 * In-house warm-theme dropdown (no native &lt;select&gt;). With `label`, renders as a compact settings ROW
 * (label · value · ›); without, a boxed select / pill. Optional top search for long lists. The single warm
 * dropdown shared across the launch composer + the agent editor.
 */
export function Combo({ label, value, options, onChange, placeholder, searchable, buttonClassName, disabled, ariaLabel, listboxLabel, popoverMinWidth }: {
  label?: string;
  value: string;
  options: Option[];
  onChange: (v: string) => void;
  placeholder?: string;
  searchable?: boolean;
  buttonClassName?: string;
  disabled?: boolean;
  ariaLabel?: string;
  listboxLabel?: string;
  popoverMinWidth?: number;
}) {
  const { open, setOpen, btnRef, popRef, pos } = usePopover({ minWidth: popoverMinWidth, disabled });
  const [q, setQ] = useState("");
  const [activeIndex, setActiveIndex] = useState(0);
  const initialFocusIndexRef = useRef(0);
  const optionRefs = useRef<Array<HTMLButtonElement | null>>([]);
  const sel = options.find(o => o.value === value);
  const filtered = searchable && q.trim()
    ? options.filter((o) => {
        const needle = q.trim().toLowerCase();
        return o.label.toLowerCase().includes(needle) || (o.desc?.toLowerCase().includes(needle) ?? false);
      })
    : options;
  const isRow = label !== undefined;
  const clampedActiveIndex = filtered.length === 0 ? 0 : Math.min(activeIndex, filtered.length - 1);

  const openMenu = (initialIndex?: number) => {
    if (disabled) return;
    setQ("");
    const selectedIdx = options.findIndex(o => o.value === value);
    const startIdx = initialIndex ?? (selectedIdx >= 0 ? selectedIdx : 0);
    const clamped = options.length === 0 ? 0 : Math.max(0, Math.min(startIdx, options.length - 1));
    initialFocusIndexRef.current = clamped;
    setActiveIndex(clamped);
    setOpen(true);
  };

  const selectOption = (nextValue: string) => {
    onChange(nextValue);
    setOpen(false);
    setQ("");
    btnRef.current?.focus();
  };

  const focusOption = (next: number) => {
    setActiveIndex(next);
    optionRefs.current[next]?.focus();
  };

  const menuMounted = Boolean(open && pos);

  useEffect(() => {
    if (!menuMounted || searchable) return;
    optionRefs.current[initialFocusIndexRef.current]?.focus();
  }, [menuMounted, searchable]);

  const handleOptionKeyDown = (e: React.KeyboardEvent<HTMLButtonElement>, index: number) => {
    const count = filtered.length;
    if (count === 0) return;
    if (e.key === "ArrowDown") {
      e.preventDefault();
      focusOption((index + 1) % count);
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      focusOption((index - 1 + count) % count);
    } else if (e.key === "Home") {
      e.preventDefault();
      focusOption(0);
    } else if (e.key === "End") {
      e.preventDefault();
      focusOption(count - 1);
    } else if (e.key === "Tab") {
      btnRef.current?.focus();
      setOpen(false);
    }
  };

  const handleSearchKeyDown = (e: React.KeyboardEvent<HTMLInputElement>) => {
    if (e.nativeEvent.isComposing || e.keyCode === 229) return;
    const count = filtered.length;
    if (e.key === "ArrowDown" && count > 0) {
      e.preventDefault();
      const next = (clampedActiveIndex + 1) % count;
      setActiveIndex(next);
      optionRefs.current[next]?.scrollIntoView?.({ block: "nearest" });
    } else if (e.key === "ArrowUp" && count > 0) {
      e.preventDefault();
      const next = (clampedActiveIndex - 1 + count) % count;
      setActiveIndex(next);
      optionRefs.current[next]?.scrollIntoView?.({ block: "nearest" });
    } else if (e.key === "Enter" && count > 0 && filtered[clampedActiveIndex]) {
      e.preventDefault();
      selectOption(filtered[clampedActiveIndex].value);
    } else if (e.key === "Tab") {
      btnRef.current?.focus();
      setOpen(false);
    }
  };

  return (
    <>
      <button
        ref={btnRef}
        type="button"
        className={buttonClassName ?? (isRow ? "lt3-srow" : "lt3-combo-btn")}
        aria-label={ariaLabel}
        aria-haspopup="listbox"
        aria-expanded={open}
        data-open={open}
        disabled={disabled}
        onClick={() => { if (open) setOpen(false); else openMenu(); }}
        onKeyDown={(e) => {
          if (disabled) return;
          if (!open && (e.key === "ArrowDown" || e.key === "ArrowUp")) {
            e.preventDefault();
            openMenu();
          }
        }}
      >
        {isRow && <span className="lt3-srow-l">{label}</span>}
        <span className="lt3-combo-v">{sel?.label ?? placeholder ?? "Select"}</span>
        {isRow ? <Ic.ChevronRight size={15} /> : <Ic.ChevronDown size={14} />}
      </button>
      {open && pos && createPortal(
        <div
          ref={popRef}
          className="lt3-pop lt3-combo-pop"
          style={{
            position: "fixed",
            left: pos.left,
            ...(pos.bottom != null ? { bottom: pos.bottom } : { top: pos.top }),
            minWidth: pos.width,
            maxHeight: pos.maxHeight,
          }}
        >
          {searchable && (
            <input
              className="lt3-search"
              placeholder="Search"
              value={q}
              onChange={e => { setQ(e.target.value); setActiveIndex(0); }}
              onKeyDown={handleSearchKeyDown}
              autoFocus
            />
          )}
          <div className="lt3-combo-list" role="listbox" aria-label={listboxLabel ?? ariaLabel ?? label ?? placeholder ?? "Options"}>
            {filtered.map((o, idx) => (
              <button
                key={o.value}
                ref={(el) => { optionRefs.current[idx] = el; }}
                type="button"
                role="option"
                aria-selected={o.value === value}
                tabIndex={searchable ? -1 : (idx === clampedActiveIndex ? 0 : -1)}
                className="lt3-opt"
                data-on={o.value === value}
                data-active={idx === clampedActiveIndex || undefined}
                onMouseEnter={() => setActiveIndex(idx)}
                onFocus={() => setActiveIndex(idx)}
                onKeyDown={(e) => handleOptionKeyDown(e, idx)}
                onClick={() => selectOption(o.value)}
              >
                <span className="lt3-opt-m"><span className="lt3-opt-t">{o.label}</span>{o.desc && <span className="lt3-opt-d">{o.desc}</span>}</span>
                {o.value === value && <Ic.Check size={14} />}
              </button>
            ))}
            {filtered.length === 0 && <div className="lt3-rempty">No matches</div>}
          </div>
        </div>,
        document.body,
      )}
    </>
  );
}
