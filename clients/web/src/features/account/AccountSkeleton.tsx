import { t } from "../../lib/i18n";
import { Skeleton, SkeletonRows } from "../../ui";
import { CashflowSkeleton } from "./CashflowCard";

export function AccountSkeleton({ title }: { title: string }) {
  return (
    <div className="stack stack-6" data-testid="account-skeleton" aria-busy="true">
      <span className="sr" role="status">{t("account.fetching")}</span>
      <header className="hero grid">
        <div className="col-main hero-main">
          <div className="hero-top">
            <h1 className="hero-label">{title}</h1>
            <Skeleton width={96} height={24} className="skeleton-pill" />
          </div>
          <span className="hero-amount-skeleton"><Skeleton width={280} height={56} /></span>
          <span className="hero-meta-skeleton"><Skeleton width={220} height={14} /></span>
        </div>
        <div className="col-aside hero-side">
          <Skeleton width={112} height={40} className="hero-btn-skel" />
        </div>
      </header>
      <section className="sec" aria-hidden="true">
        <div className="sec-head">
          <Skeleton width={190} height={24} />
          <Skeleton width={128} height={40} className="cf-seg-skel" />
        </div>
        <CashflowSkeleton announce={false} />
      </section>
      <div className="grid" aria-hidden="true">
        <div className="col-main">
          <Skeleton width={220} height={40} />
          <SkeletonRows rows={4} label={t("account.fetching")} />
        </div>
        <aside className="col-aside">
          <Skeleton height={248} className="cf-skeleton-aside" />
        </aside>
      </div>
    </div>
  );
}
