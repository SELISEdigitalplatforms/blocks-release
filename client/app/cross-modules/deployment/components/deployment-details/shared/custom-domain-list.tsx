import { CopyToClipboardButton } from "@/components/copy-to-clipboard-button/copy-to-clipboard-button";
import {
  customDomains,
  type IDomainTarget,
} from "@blocks-deployment/utils/custom-domain.utils";

interface CustomDomainListProps {
  /** The repository or build whose custom domains are shown. */
  target?: IDomainTarget | null;
  /** Translated text shown when there is no custom domain. The list holds no text of its own. */
  emptyText: string;
  /** The view's link colour, e.g. `text-blue-600` or `text-primary`. */
  linkClassName: string;
  /** Extra classes for the empty text, e.g. `font-medium` where the view uses it. */
  emptyClassName?: string;
}

/**
 * Every custom domain of a repository or build, primary first, each its own copyable link.
 * Links wrap rather than overflow, so several long hosts stay readable on narrow screens.
 */
export const CustomDomainList = ({
  target,
  emptyText,
  linkClassName,
  emptyClassName,
}: CustomDomainListProps) => {
  const domains = customDomains(target);

  if (domains.length === 0) {
    return (
      <span
        className={["block truncate text-sm", emptyClassName].filter(Boolean).join(" ")}
        data-testid="custom-domain-list-empty">
        {emptyText}
      </span>
    );
  }

  return (
    <div className="space-y-1" data-testid="custom-domain-list">
      {domains.map((domain) => (
        <CopyToClipboardButton key={domain} textToCopy={domain} isHoverable={false}>
          <a
            href={domain}
            target="_blank"
            rel="noopener noreferrer"
            className={`block break-all text-sm ${linkClassName} hover:underline`}
            onClick={(e) => e.stopPropagation()}>
            {domain}
          </a>
        </CopyToClipboardButton>
      ))}
    </div>
  );
};

export default CustomDomainList;
