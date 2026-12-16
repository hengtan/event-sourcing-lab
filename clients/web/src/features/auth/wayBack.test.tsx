import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { dictionary, setLocale } from "../../lib/i18n";
import type { AuthApi } from "../../lib/lab";
import { fakeIdentity } from "../../test/fakeFlows";
import { AuthShell } from "./AuthShell";
import { SignInScreen } from "./SignInScreen";

const banks = [
  { id: "br", name: "Meridian Brasil", currency: "BRL", timeZone: "America/Sao_Paulo", locale: "pt-BR" },
  { id: "uk", name: "Meridian UK", currency: "GBP", timeZone: "Europe/London", locale: "en-GB" },
];

const withBanks = (list: typeof banks): AuthApi =>
  ({ identity: { GET: vi.fn(async () => ({ data: list, response: new Response() })), POST: vi.fn() }, bff: { POST: vi.fn() } }) as unknown as AuthApi;

afterEach(() => {
  vi.unstubAllEnvs();
  sessionStorage.clear();
  localStorage.clear();
});

describe("AuthShell, the way back", () => {
  it("keeps the brand as plain text when the build names no documentation", () => {
    render(<AuthShell>x</AuthShell>);
    expect(screen.getByText("Meridian")).toBeInTheDocument();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
  });

  it("links the brand and a named link back to the documentation when the build names it", () => {
    vi.stubEnv("VITE_LAB_DOCS_URL", "/docs/");
    render(<AuthShell>x</AuthShell>);
    const brand = screen.getByRole("link", { name: "Meridian, voltar para a documentação" });
    expect(brand).toHaveAttribute("href", "/docs/");
    expect(brand).toHaveTextContent("Meridian");
    const back = screen.getByRole("link", { name: "Voltar para a documentação" });
    expect(back).toHaveAttribute("href", "/docs/");
    expect(back).not.toHaveAttribute("target");
  });

  it("says the same in English", () => {
    setLocale("en");
    vi.stubEnv("VITE_LAB_DOCS_URL", "https://docs.example.com/");
    render(<AuthShell>x</AuthShell>);
    expect(screen.getByRole("link", { name: "Meridian, back to the documentation" })).toHaveAttribute("href", "https://docs.example.com/");
    expect(screen.getByRole("link", { name: "Back to the documentation" })).toBeInTheDocument();
  });
});

describe("SignInScreen, choices explained in place", () => {
  it("shows no demo note on a build that is not the public demo", () => {
    render(<SignInScreen api={fakeIdentity().api} />);
    expect(screen.queryByTestId("demo-note")).not.toBeInTheDocument();
  });

  it("explains the public demo and points at the list of demo users, in a new tab", () => {
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL", "https://example.com/en/demo#users");
    render(<SignInScreen api={fakeIdentity().api} />);
    const note = screen.getByRole("complementary", { name: "Demonstração pública" });
    expect(note).toHaveTextContent("O cadastro está fechado nesta demonstração.");
    expect(note).toHaveTextContent("usando a senha que veio junto com este endereço");
    const link = within(note).getByRole("link", { name: "Ver os usuários de demonstração" });
    expect(link).toHaveAttribute("href", "https://example.com/en/demo#users");
    expect(link).toHaveAttribute("target", "_blank");
    expect(link).toHaveAttribute("rel", "noopener noreferrer");
  });

  it("sends each reader to the page in their language when the build has both", () => {
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL", "https://example.com/en/demo#users");
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL_PT", "https://example.com/pt/demo#usuarios");
    const { unmount } = render(<SignInScreen api={fakeIdentity().api} />);
    expect(screen.getByRole("link", { name: "Ver os usuários de demonstração" })).toHaveAttribute("href", "https://example.com/pt/demo#usuarios");
    unmount();
    setLocale("en");
    render(<SignInScreen api={fakeIdentity().api} />);
    expect(screen.getByRole("complementary", { name: "Public demo" })).toHaveTextContent("Sign-up is closed in this demo.");
    expect(screen.getByRole("link", { name: "See the demo users" })).toHaveAttribute("href", "https://example.com/en/demo#users");
  });

  it("keeps the note while creating an account, where sign-up being closed matters most", async () => {
    vi.stubEnv("VITE_LAB_DEMO_GUIDE_URL", "https://example.com/en/demo#users");
    render(<SignInScreen api={withBanks(banks)} />);
    await userEvent.setup().click(screen.getByRole("button", { name: "Criar uma conta" }));
    expect(await screen.findByRole("heading", { name: "Criar sua conta" })).toBeInTheDocument();
    expect(screen.getByTestId("demo-note")).toBeInTheDocument();
  });

  it("never ships a demo user or a password in the copy", () => {
    for (const locale of ["pt-BR", "en"] as const) {
      const text = Object.values(dictionary[locale]).join(" ");
      expect(text).not.toMatch(/demo\.test|DEMO_PASSWORD/i);
    }
  });

  it("explains the bank choice under the field and shows each bank's currency", async () => {
    render(<SignInScreen api={withBanks(banks)} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Criar uma conta" }));
    const bank = await screen.findByRole("combobox", { name: "Banco" });
    expect(bank).toHaveAccessibleDescription("Cada banco funciona separado, com a própria moeda. Suas contas ficam no banco que você escolher, e um banco não vê os dados do outro.");
    expect(bank).toHaveTextContent("Meridian Brasil");
    expect(bank).toHaveTextContent("BRL");
  });

  it("asks for no bank, and explains none, when there is only one", async () => {
    render(<SignInScreen api={withBanks(banks.slice(0, 1))} />);
    await userEvent.setup().click(screen.getByRole("button", { name: "Criar uma conta" }));
    await screen.findByRole("heading", { name: "Criar sua conta" });
    expect(screen.queryByRole("combobox", { name: "Banco" })).not.toBeInTheDocument();
    expect(screen.queryByText(/Cada banco funciona separado/)).not.toBeInTheDocument();
  });
});
