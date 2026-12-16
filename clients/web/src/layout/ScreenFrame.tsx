import { RotateCw } from "lucide-react";
import { Component, Suspense, useEffect, type ReactNode } from "react";
import { t } from "../lib/i18n";
import { ScreenLoadError } from "../lib/lazyScreen";
import { Button, ErrorState, PageHeader } from "../ui";

const reloadPage = () => window.location.reload();

interface BoundaryProps {
  where: string;
  title: string;
  reload: () => void;
  onShown: (where: string) => void;
  children: ReactNode;
}

interface BoundaryState {
  where: string;
  error?: { value: unknown };
}

class ScreenBoundary extends Component<BoundaryProps, BoundaryState> {
  override state: BoundaryState = { where: this.props.where };

  static getDerivedStateFromProps(props: BoundaryProps, state: BoundaryState): Partial<BoundaryState> | null {
    return props.where === state.where ? null : { where: props.where, error: undefined };
  }

  static getDerivedStateFromError(error: unknown): Partial<BoundaryState> {
    return { error: { value: error } };
  }

  override render(): ReactNode {
    const { error } = this.state;
    if (!error) return this.props.children;
    if (!(error.value instanceof ScreenLoadError)) throw error.value;
    return (
      <>
        <PageHeader title={this.props.title} />
        <ErrorState title={t("screen.loadFailedTitle")} extra={<Button icon={RotateCw} onClick={this.props.reload}>{t("screen.reload")}</Button>}>
          {t("screen.loadFailedText")}
        </ErrorState>
        <Shown where={this.props.where} onShown={this.props.onShown} />
      </>
    );
  }
}

function Shown({ where, onShown }: { where: string; onShown: (where: string) => void }) {
  useEffect(() => onShown(where), [where, onShown]);
  return null;
}

export function ScreenPending() {
  return (
    <div className="screen-pending">
      <span className="sr" role="status">{t("common.loading")}</span>
    </div>
  );
}

/**
 * Hosts the lazily loaded screen of the current route. `onShown` runs once that screen, or the page that says its code could not be
 * fetched, has committed, not when the route changed, so moving focus to its heading still works when the code arrives later. The
 * caller gives every visit its own `where`, so coming back to a screen that is already loaded reports it again. A screen whose code
 * could not be fetched shows its title and a reload; any other error keeps going up, as it did before the split.
 */
export function ScreenFrame({ title, where, onShown, reload = reloadPage, children }: { title: string; where: string; onShown: (where: string) => void; reload?: () => void; children: ReactNode }) {
  return (
    <ScreenBoundary where={where} title={title} reload={reload} onShown={onShown}>
      <Suspense fallback={<ScreenPending />}>
        {children}
        <Shown where={where} onShown={onShown} />
      </Suspense>
    </ScreenBoundary>
  );
}
