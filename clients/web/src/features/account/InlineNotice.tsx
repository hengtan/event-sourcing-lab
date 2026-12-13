import { CircleAlert, RotateCw, TriangleAlert } from "lucide-react";
import type { ReactNode } from "react";
import { t } from "../../lib/i18n";
import { Button } from "../../ui";

interface Props {
  tone?: "warn" | "error";
  title?: string;
  children: ReactNode;
  onRetry?: () => void;
  retrying?: boolean;
  testId?: string;
}

export function InlineNotice({ tone = "warn", title, children, onRetry, retrying, testId }: Props) {
  const Icon = tone === "error" ? CircleAlert : TriangleAlert;
  return (
    <div className="inline-notice" data-tone={tone} role="alert" data-testid={testId}>
      <Icon size={18} aria-hidden="true" className="inline-notice-icon" />
      <div className="inline-notice-body">
        {title && <strong className="inline-notice-title">{title}</strong>}
        <p className="inline-notice-text">{children}</p>
      </div>
      {onRetry && (
        <Button variant="secondary" size="sm" icon={RotateCw} loading={retrying} onClick={onRetry} className="inline-notice-action">
          {t("state.retry")}
        </Button>
      )}
    </div>
  );
}
