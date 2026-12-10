import { CircleAlert, RotateCw } from "lucide-react";
import type { ReactNode } from "react";
import { t } from "../lib/i18n";
import { Button } from "./Button";

interface Props {
  title?: string;
  children?: ReactNode;
  code?: string;
  onRetry?: () => void;
  retrying?: boolean;
  extra?: ReactNode;
}

export function ErrorState({ title, children, code, onRetry, retrying, extra }: Props) {
  return (
    <div className="error-state" role="alert">
      <div className="error-top">
        <span className="error-icon" aria-hidden="true"><CircleAlert size={20} /></span>
        <div>
          <h3 className="error-title">{title ?? t("state.errorTitle")}</h3>
          <p className="error-text">{children ?? t("state.errorText")}</p>
        </div>
      </div>
      {code && <span className="error-code">{code}</span>}
      {(onRetry || extra) && (
        <div className="error-actions">
          {onRetry && <Button variant="secondary" icon={RotateCw} loading={retrying} onClick={onRetry}>{t("state.retry")}</Button>}
          {extra}
        </div>
      )}
    </div>
  );
}
