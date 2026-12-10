import { useEffect, useState } from "react";
import { AccountPicker } from "./features/account/AccountPicker";
import { AccountScreen } from "./features/account/AccountScreen";
import { lab, type AccountsApi } from "./lib/lab";
import { isAccountId } from "./lib/money";
import { forgetAccount, knownAccounts, rememberAccount } from "./lib/storage";

const route = (): string | undefined => {
  const match = /^#\/accounts\/([^/]+)$/.exec(window.location.hash);
  return match?.[1] && isAccountId(match[1]) ? match[1] : undefined;
};

export function App({ api = lab }: { api?: AccountsApi }) {
  const [id, setId] = useState(route);
  const [known, setKnown] = useState(() => knownAccounts());

  useEffect(() => {
    const onHash = () => setId(route());
    window.addEventListener("hashchange", onHash);
    return () => window.removeEventListener("hashchange", onHash);
  }, []);

  const open = (next: string) => {
    setKnown(rememberAccount(next));
    window.location.hash = `/accounts/${next}`;
  };

  return (
    <>
      <nav className="bar" aria-label="Principal">
        <strong>Console do Lab</strong>
        {id && <a href="#/">Todas as contas</a>}
      </nav>
      <main>
        {id ? <AccountScreen api={api} id={id} /> : <AccountPicker api={api} known={known} onOpen={open} onForget={(x) => setKnown(forgetAccount(x))} />}
      </main>
    </>
  );
}
