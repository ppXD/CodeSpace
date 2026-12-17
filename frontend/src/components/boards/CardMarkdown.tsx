import type { AnchorHTMLAttributes, ReactNode } from "react";
import ReactMarkdown from "react-markdown";
import remarkGfm from "remark-gfm";

import { MarkdownImage } from "@/components/markdown/MarkdownImage";

import { isSafeMarkdownHref } from "./cardMarkdownUtils";

/**
 * Link renderer for board markdown. Card content comes from workflows and agents, so links always open in a new tab
 * (never navigating the SPA away) and only http(s)/mailto hrefs become anchors — anything else renders as plain text.
 */
function SafeLink({ href, children }: AnchorHTMLAttributes<HTMLAnchorElement> & { node?: unknown; children?: ReactNode }) {
  if (!isSafeMarkdownHref(href)) return <span>{children}</span>;
  return (
    <a href={href} target="_blank" rel="noopener noreferrer">
      {children}
    </a>
  );
}

/** Compact GFM markdown for board cards (description, delivery summary, timeline bodies). */
export function CardMarkdown({ children, className }: { children: string; className?: string }) {
  return (
    <div className={["prd-markdown", "brd-md", className].filter(Boolean).join(" ")}>
      <ReactMarkdown remarkPlugins={[remarkGfm]} components={{ img: MarkdownImage, a: SafeLink }}>
        {children}
      </ReactMarkdown>
    </div>
  );
}
