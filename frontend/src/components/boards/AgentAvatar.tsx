import { Ic } from "@/_imported/ai-code-space/icons";
import { avatarColor } from "@/lib/avatarColor";

/**
 * Compact warm-theme robot avatar badge for local AI agents on board cards,
 * active lease banners, and timeline entries. Uses a stable palette swatch per
 * agent name so multiple local agents are visually distinguishable at a glance.
 */
export function AgentAvatar({
  name,
  working = false,
  muted = false,
  size = "sm",
}: {
  name: string;
  working?: boolean;
  muted?: boolean;
  size?: "sm" | "md";
}) {
  const swatch = muted ? null : avatarColor(name.trim() || "agent");
  // Match even inner box dimensions (16px for sm, 20px for md) so the SVG lands on
  // exact integer margins without 0.5px subpixel snapping drift.
  const iconSize = size === "md" ? 14 : 12;

  return (
    <span
      className="brd-agent-avatar"
      data-size={size}
      data-working={working || undefined}
      data-muted={muted || undefined}
      style={swatch ? { background: swatch.bg, color: swatch.fg } : undefined}
      aria-hidden="true"
    >
      <span className="brd-agent-avatar-ic">
        <Ic.Bot size={iconSize} />
      </span>
      {working && <span className="brd-agent-pulse" />}
    </span>
  );
}
