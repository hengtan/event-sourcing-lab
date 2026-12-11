import { act, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { App } from "../../App";
import { endSession, getSession, startSession } from "../../lib/session";
import { customerId, knownAccounts, rememberAccount } from "../../lib/storage";
import { fakeIdentity, fakeLab } from "../../test/fakeFlows";
import { SecurityScreen } from "./SecurityScreen";
import { SignInScreen } from "./SignInScreen";

const signedIn = (customer = "c-1") => startSession({ token: "t", customerId: customer, email: "ana@example.com", expiresAt: Date.now() + 60_000 });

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
  it("signs in, trims the e-mail and keeps the token for the session", async () => {
    const { api, POST } = fakeIdentity({ totpEnabled: false });
    await fakeUser(POST);
    render(<SignInScreen api={api} />);
    const user = await fill("  ana@example.com ", "uma senha bem longa");
    await user.click(screen.getByRole("button", { name: "Entrar" }));

    await waitFor(() => expect(getSession()?.token).toBe("token-1"));
    expect(getSession()?.customerId).toBe("c-1");
    expect(POST).toHaveBeenCalledWith("/sessions", { body: { email: "ana@example.com", password: "uma senha bem longa", totpCode: undefined } });
  });

  it("says the e-mail or the password is wrong without saying which, and starts no session", async () => {
    const { api } = fakeIdentity();
    render(<SignInScreen api={api} />);
    const user = await fill("ana@example.com", "senha errada errada");
    await user.click(screen.getByRole("button", { name: "Entrar" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("E-mail ou senha incorretos.");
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

    await waitFor(() => expect(getSession()?.token).toBe("token-1"));
  });

  it("creates the account and signs in, and refuses a weak password with a clear message", async () => {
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
    await waitFor(() => expect(getSession()?.token).toBe("token-1"));
    expect(POST.mock.calls.map((c) => c[0])).toEqual(["/customers", "/customers", "/sessions"]);
  });

  it("registering an e-mail that already exists looks the same as registering a new one, and the sign-in that follows explains without confirming anything", async () => {
    const { api, POST } = fakeIdentity({ totpEnabled: false });
    await POST("/customers", { body: { email: "ana@example.com", password: "a senha original, bem longa" } });
    render(<SignInScreen api={api} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Criar uma conta" }));
    await user.type(screen.getByLabelText("E-mail"), "ana@example.com");
    await user.type(screen.getByLabelText("Senha"), "outra senha, tambem longa");
    await user.click(screen.getByRole("button", { name: "Criar conta" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Não foi possível concluir o cadastro");
    expect(screen.getByRole("alert")).not.toHaveTextContent("Já existe");
    expect(getSession()).toBeUndefined();
  });
});

async function fakeUser(POST: ReturnType<typeof fakeIdentity>["POST"]) {
  await POST("/customers", { body: { email: "ana@example.com", password: "uma senha bem longa" } });
}

describe("the session", () => {
  it("expires by itself and is forgotten when it does", () => {
    startSession({ token: "t", customerId: "c-1", email: "a@b.c", expiresAt: 1_000 });
    expect(getSession(999)?.token).toBe("t");
    expect(getSession(1_000)).toBeUndefined();
    expect(sessionStorage.getItem("lab.session")).toBeNull();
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

  it("sends the bearer token on every call and ends the session when a service says 401", async () => {
    const seen: (string | null)[] = [];
    vi.stubGlobal("fetch", async (input: Request) => {
      seen.push(input.headers.get("Authorization"));
      return new Response("{}", { status: 401, headers: { "content-type": "application/json" } });
    });
    vi.resetModules();
    const fresh = await import("../../lib/lab");
    const freshSession = await import("../../lib/session");
    freshSession.startSession({ token: "t", customerId: "c-1", email: "ana@example.com", expiresAt: Date.now() + 60_000 });
    await fresh.lab.accounts.GET("/accounts/{id}/ledger", { params: { path: { id: "0b6f9d1e-6a35-4f5e-9d3a-1c2b3d4e5f60" }, header: {} } });

    expect(seen).toEqual(["Bearer t"]);
    expect(freshSession.getSession()).toBeUndefined();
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
