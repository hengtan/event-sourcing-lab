import { act, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { App } from "../../App";
import { endSession, getSession, startSession } from "../../lib/session";
import { customerId, knownAccounts, rememberAccount } from "../../lib/storage";
import { fakeIdentity, fakeLab } from "../../test/fakeFlows";
import { profile } from "../../test/sessions";
import { SecurityScreen } from "./SecurityScreen";
import { SignInScreen } from "./SignInScreen";

const signedIn = (customer = "c-1") => startSession(profile({ customerId: customer, expiresAt: Date.now() + 60_000 }));

afterEach(() => {
  endSession();
  sessionStorage.clear();
  localStorage.clear();
  vi.restoreAllMocks();
});

async function fill(email: string, password: string) {
  const user = userEvent.setup();
  await user.type(screen.getByLabelText("E-mail"), email);
  await user.type(screen.getByLabelText("Senha"), password);
  return user;
}

describe("SignInScreen", () => {
  it("signs in, trims the e-mail and keeps only the profile for the session", async () => {
    const { api, POST, mailbox } = fakeIdentity({ totpEnabled: false });
    await fakeUser(POST, mailbox);
    render(<SignInScreen api={api} />);
    const user = await fill("  ana@example.com ", "uma senha bem longa");
    await user.click(screen.getByRole("button", { name: "Entrar" }));

    await waitFor(() => expect(getSession()?.customerId).toBe("c-1"));
    expect(JSON.stringify(getSession())).not.toMatch(/token/i);
    expect(POST).toHaveBeenCalledWith("/bff/session", { body: { email: "ana@example.com", password: "uma senha bem longa", totpCode: undefined } });
  });

  it("says the e-mail or the password is wrong without saying which, and starts no session", async () => {
    const { api } = fakeIdentity();
    render(<SignInScreen api={api} />);
    const user = await fill("ana@example.com", "senha errada errada");
    await user.click(screen.getByRole("button", { name: "Entrar" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("E-mail ou senha incorretos, ou a conta ainda não foi confirmada.");
    expect(getSession()).toBeUndefined();
    expect(screen.getByLabelText("Senha")).toHaveValue("");
  });

  it("asks for the authenticator code when the account has two factor on, then signs in", async () => {
    const { api } = fakeIdentity({ totpEnabled: true });
    render(<SignInScreen api={api} />);
    const user = await fill("ana@example.com", "uma senha bem longa");
    await user.click(screen.getByRole("button", { name: "Entrar" }));

    expect(await screen.findByLabelText("Código de seis dígitos")).toBeInTheDocument();
    expect(await screen.findByRole("alert")).toHaveTextContent("código de seis dígitos");
    await user.type(screen.getByLabelText("Senha"), "uma senha bem longa");
    await user.type(screen.getByLabelText("Código de seis dígitos"), "123456");
    await user.click(screen.getByRole("button", { name: "Entrar" }));

    await waitFor(() => expect(getSession()?.customerId).toBe("c-1"));
  });

  it("creates the account without signing in, refuses a weak password and tells the person to check the e-mail", async () => {
    const { api, POST } = fakeIdentity();
    render(<SignInScreen api={api} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Criar uma conta" }));
    await user.type(screen.getByLabelText("E-mail"), "bia@example.com");
    await user.type(screen.getByLabelText("Senha"), "curta");
    await user.click(screen.getByRole("button", { name: "Criar conta" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("12 a 128 caracteres");

    await user.type(screen.getByLabelText("Senha"), "uma senha bem longa");
    await user.click(screen.getByRole("button", { name: "Criar conta" }));

    const heading = await screen.findByRole("heading", { level: 1, name: "Confira seu e-mail" });
    await waitFor(() => expect(heading).toHaveFocus());
    expect(screen.getByTestId("sent-to")).toHaveTextContent("bia@example.com");
    expect(getSession()).toBeUndefined();
    expect(POST.mock.calls.map((c) => c[0])).toEqual(["/customers", "/customers"]);
  });

  it("says exactly the same thing after registering an e-mail that already has an account", async () => {
    const { api, POST, mailbox } = fakeIdentity({ totpEnabled: false });
    await fakeUser(POST, mailbox);
    render(<SignInScreen api={api} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Criar uma conta" }));
    await user.type(screen.getByLabelText("E-mail"), "ana@example.com");
    await user.type(screen.getByLabelText("Senha"), "outra senha, tambem longa");
    await user.click(screen.getByRole("button", { name: "Criar conta" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Confira seu e-mail" })).toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(document.body).not.toHaveTextContent(/já existe|já tem conta|already/i);
    expect(getSession()).toBeUndefined();
  });

  it("resends the confirmation e-mail with one click and reports a rate limit without confirming anything", async () => {
    const { api, resent } = fakeIdentity();
    render(<SignInScreen api={api} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Criar uma conta" }));
    await user.type(screen.getByLabelText("E-mail"), "bia@example.com");
    await user.type(screen.getByLabelText("Senha"), "uma senha bem longa");
    await user.click(screen.getByRole("button", { name: "Criar conta" }));
    await screen.findByRole("heading", { name: "Confira seu e-mail" });

    await user.click(screen.getByRole("button", { name: "Reenviar o e-mail de confirmação" }));
    expect(await screen.findByRole("status")).toHaveTextContent("Se houver uma conta aguardando este endereço");
    await user.click(screen.getByRole("button", { name: "Reenviar o e-mail de confirmação" }));
    await user.click(screen.getByRole("button", { name: "Reenviar o e-mail de confirmação" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Muitos e-mails para este endereço");
    expect(resent).toEqual(["bia@example.com", "bia@example.com", "bia@example.com"]);
  });

  it("offers to resend after a failed sign in, never saying whether the account exists", async () => {
    const { api, resent } = fakeIdentity();
    render(<SignInScreen api={api} />);
    expect(screen.queryByRole("button", { name: "Reenviar o e-mail de confirmação" })).not.toBeInTheDocument();
    const user = await fill("ghost@example.com", "senha errada errada");
    await user.click(screen.getByRole("button", { name: "Entrar" }));
    await screen.findByRole("alert");

    await user.click(screen.getByRole("button", { name: "Reenviar o e-mail de confirmação" }));

    expect(await screen.findByText(/Se houver uma conta aguardando este endereço/)).toBeInTheDocument();
    expect(resent).toEqual(["ghost@example.com"]);
  });

  it("goes back to the sign in from the check your e-mail screen", async () => {
    const { api } = fakeIdentity();
    render(<SignInScreen api={api} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Criar uma conta" }));
    await user.type(screen.getByLabelText("E-mail"), "bia@example.com");
    await user.type(screen.getByLabelText("Senha"), "uma senha bem longa");
    await user.click(screen.getByRole("button", { name: "Criar conta" }));
    await screen.findByRole("heading", { name: "Confira seu e-mail" });

    await user.click(screen.getByRole("button", { name: "Voltar para entrar" }));

    expect(screen.getByRole("heading", { level: 1, name: "Entrar" })).toBeInTheDocument();
  });
});

async function fakeUser(POST: ReturnType<typeof fakeIdentity>["POST"], mailbox: Map<string, string>) {
  await POST("/customers", { body: { email: "ana@example.com", password: "uma senha bem longa" } });
  await POST("/customers/confirm", { body: { token: mailbox.get("ana@example.com") } });
}

describe("the session", () => {
  it("expires by itself and is forgotten when it does", () => {
    startSession(profile({ email: "a@b.c", expiresAt: 1_000 }));
    expect(getSession(999)?.customerId).toBe("c-1");
    expect(getSession(1_000)).toBeUndefined();
  });

  it("scopes the remembered accounts and the holder to the signed in customer", () => {
    signedIn("c-1");
    rememberAccount("a-1");
    expect(customerId()).toBe("c-1");
    endSession();
    signedIn("c-2");
    expect(customerId()).toBe("c-2");
    expect(knownAccounts()).toEqual([]);
    endSession();
    signedIn("c-1");
    expect(knownAccounts().map((a) => a.id)).toEqual(["a-1"]);
  });

  it("sends the cookie and the CSRF header, never an Authorization header, and ends the session when the BFF says session.expired", async () => {
    const seen: { auth: string | null; csrf: string | null; credentials: string }[] = [];
    vi.stubGlobal("fetch", async (input: Request) => {
      seen.push({ auth: input.headers.get("Authorization"), csrf: input.headers.get("X-Lab-Csrf"), credentials: input.credentials });
      return new Response(JSON.stringify({ title: "session.expired", status: 401 }), { status: 401, headers: { "content-type": "application/problem+json" } });
    });
    vi.resetModules();
    const fresh = await import("../../lib/lab");
    const freshSession = await import("../../lib/session");
    freshSession.startSession(profile({ expiresAt: Date.now() + 60_000 }));
    await fresh.lab.accounts.POST("/accounts", { params: { header: { "Idempotency-Key": "k" } }, body: { holderId: "h", currency: "BRL" } });

    expect(seen.at(-1)).toEqual({ auth: null, csrf: "1", credentials: "same-origin" });
    expect(freshSession.getSession()).toBeUndefined();
    expect(freshSession.getSignOutReason()).toBe("expired");
    vi.unstubAllGlobals();
  });
});

describe("starting the page", () => {
  const answer = (status: number, body: unknown) => vi.fn(async (_request?: unknown) => new Response(JSON.stringify(body), { status, headers: { "content-type": status >= 400 ? "application/problem+json" : "application/json" } }));

  it("asks the BFF who the cookie belongs to and keeps the person signed in across a reload", async () => {
    const fetchFn = answer(200, { customerId: "c-1", tenantId: "uk", email: "ana@example.com", roles: ["operator"], expiresAt: new Date(Date.now() + 3_600_000).toISOString() });
    vi.stubGlobal("fetch", fetchFn);
    vi.resetModules();
    const fresh = await import("../../lib/lab");
    const freshSession = await import("../../lib/session");
    await freshSession.bootstrapSession();

    const request = fetchFn.mock.calls[0]![0] as unknown as Request;
    expect(request.url).toMatch(/\/bff\/session$/);
    expect(request.method).toBe("GET");
    expect(freshSession.getSession()).toMatchObject({ customerId: "c-1", tenantId: "uk", roles: ["operator"] });
    expect(fresh.lab).toBeDefined();
    vi.unstubAllGlobals();
  });

  it("starts signed out, without a notice, when the BFF says there is no session", async () => {
    vi.stubGlobal("fetch", answer(401, { title: "session.required", status: 401 }));
    vi.resetModules();
    await import("../../lib/lab");
    const freshSession = await import("../../lib/session");
    await freshSession.bootstrapSession();

    expect(freshSession.isSessionReady()).toBe(true);
    expect(freshSession.getSession()).toBeUndefined();
    expect(freshSession.getSignOutReason()).toBeUndefined();
    vi.unstubAllGlobals();
  });
});

describe("App", () => {
  it("shows the sign in until there is a session, then the console, and goes back on sign out", async () => {
    const api = { ...fakeLab({}), ...fakeIdentity().api };
    render(<App api={api} />);
    expect(screen.getByRole("heading", { level: 1, name: "Entrar" })).toBeInTheDocument();
    expect(screen.queryByRole("navigation", { name: "Principal" })).not.toBeInTheDocument();

    signedIn();
    expect(await screen.findByRole("navigation", { name: "Principal" })).toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: /Menu de ana@example.com/ }));
    await user.click(await screen.findByRole("menuitem", { name: "Sair" }));

    expect(await screen.findByRole("heading", { level: 1, name: "Entrar" })).toBeInTheDocument();
    expect(screen.queryByRole("status")).not.toBeInTheDocument();
  });
});

describe("the confirmation link", () => {
  afterEach(() => {
    window.history.replaceState(null, "", "/");
  });

  const arrive = (hash: string) => window.history.replaceState(null, "", `/${hash}`);

  it("confirms the account from the link, scrubs the token from the address bar and leads to the sign in", async () => {
    const { api, POST, mailbox } = fakeIdentity();
    await POST("/customers", { body: { email: "bia@example.com", password: "uma senha bem longa" } });
    const token = mailbox.get("bia@example.com")!;
    arrive(`#/confirm-email?token=${token}`);
    render(<App api={{ ...fakeLab({}), ...api }} />);

    expect(await screen.findByRole("heading", { level: 1, name: "E-mail confirmado" })).toBeInTheDocument();
    expect(window.location.hash).toBe("");
    expect(window.location.href).not.toContain(token);
    expect(POST.mock.calls.filter((c) => c[0] === "/customers/confirm")).toHaveLength(1);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Entrar" }));
    expect(await screen.findByRole("heading", { level: 1, name: "Entrar" })).toBeInTheDocument();
  });

  it("shows one message for a used, expired or malformed link and lets the person ask for a new one", async () => {
    const { api, resent } = fakeIdentity();
    const lab = { ...fakeLab({}), ...api };
    for (const hash of ["#/confirm-email?token=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "#/confirm-email?token=bad token!", "#/confirm-email"]) {
      arrive(hash);
      const view = render(<App api={lab} />);
      expect(await screen.findByRole("heading", { level: 1, name: "Este link não funcionou" })).toBeInTheDocument();
      expect(screen.getByRole("alert")).toHaveTextContent("inválido, expirou ou já foi usado");
      view.unmount();
    }

    arrive("#/confirm-email?token=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
    render(<App api={lab} />);
    await screen.findByRole("heading", { name: "Este link não funcionou" });
    const user = userEvent.setup();
    await user.type(screen.getByLabelText("E-mail"), "bia@example.com");
    await user.click(screen.getByRole("button", { name: "Reenviar o e-mail de confirmação" }));
    expect(await screen.findByRole("status")).toHaveTextContent("Se houver uma conta aguardando");
    expect(resent).toEqual(["bia@example.com"]);
  });

  it("does not call the server for a link with no usable token", async () => {
    const { api, POST } = fakeIdentity();
    arrive("#/confirm-email?token=not%20valid");
    render(<App api={{ ...fakeLab({}), ...api }} />);

    await screen.findByRole("heading", { name: "Este link não funcionou" });
    expect(POST).not.toHaveBeenCalled();
  });
});

describe("session notice", () => {
  it.each([
    ["idle", "Sessão encerrada por inatividade"],
    ["expired", "Sua sessão expirou"],
    ["unauthorized", "Entre de novo"],
  ] as const)("explains a %s sign out on the sign in screen", async (reason, title) => {
    const api = { ...fakeLab({}), ...fakeIdentity().api };
    signedIn();
    render(<App api={api} />);
    await screen.findByRole("navigation", { name: "Principal" });
    act(() => endSession(sessionStorage, reason));
    expect(await screen.findByRole("status")).toHaveTextContent(title);
  });
});

describe("SecurityScreen", () => {
  it("turns on two factor: shows the key, refuses a wrong code and accepts the right one", async () => {
    const { api } = fakeIdentity({ totpEnabled: false });
    render(<SecurityScreen api={api} />);
    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Ativar" }));
    expect(screen.getByLabelText("Chave do autenticador")).toHaveTextContent("JBSWY3DPEHPK3PXP");

    await user.type(screen.getByLabelText("Código de seis dígitos"), "000000");
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("errado ou expirou");

    await user.type(screen.getByLabelText("Código de seis dígitos"), "123456");
    await user.click(screen.getByRole("button", { name: "Confirmar" }));
    expect(await screen.findByText(/Verificação em duas etapas ligada/)).toBeInTheDocument();
    expect(screen.queryByLabelText("Chave do autenticador")).not.toBeInTheDocument();
  });

  it("says it is already on when it is", async () => {
    const { api } = fakeIdentity({ totpEnabled: true });
    render(<SecurityScreen api={api} />);
    expect(await screen.findByText(/Ligada\./)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Ativar" })).not.toBeInTheDocument();
  });
});
