import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { setLocale } from "../lib/i18n";
import { Sidebar } from "./Sidebar";

const ui = (over: Partial<Parameters<typeof Sidebar>[0]> = {}) => (
  <Sidebar current="accounts" staff={false} details={false} engineeringOn={false} onEngineering={vi.fn()} email="carla@example.com" onSignOut={vi.fn()} {...over} />
);

afterEach(() => vi.unstubAllEnvs());

describe("Sidebar, the way back", () => {
  it("makes the brand a link to the accounts, named by where it goes", async () => {
    const onNavigate = vi.fn();
    render(ui({ onNavigate }));
    const brand = screen.getByRole("link", { name: "Meridian, ir para Contas" });
    expect(brand).toHaveAttribute("href", "#/");
    expect(brand).toHaveTextContent("Meridian");
    await userEvent.setup().click(brand);
    expect(onNavigate).toHaveBeenCalledTimes(1);
  });

  it.each([
    ["a customer", {}],
    ["staff", { staff: true, details: true }],
    ["a bank admin", { admin: true }],
  ])("sends the brand to the same place as the Contas item for %s", (_, role) => {
    render(ui(role));
    const accounts = within(screen.getByRole("navigation", { name: "Principal" })).getByRole("link", { name: "Contas" });
    expect(screen.getByRole("link", { name: "Meridian, ir para Contas" })).toHaveAttribute("href", accounts.getAttribute("href"));
  });

  it("shows no documentation link until the build says where the documentation lives", () => {
    render(ui());
    expect(screen.queryByTestId("docs-link")).not.toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Documentação" })).not.toBeInTheDocument();
  });

  it("links to the documentation in the foot, outside the main navigation, when the build names it", () => {
    vi.stubEnv("VITE_LAB_DOCS_URL", "/docs/");
    render(ui());
    const docs = screen.getByRole("link", { name: "Documentação" });
    expect(docs).toHaveAttribute("href", "/docs/");
    expect(docs).not.toHaveAttribute("target");
    expect(within(screen.getByRole("navigation", { name: "Principal" })).queryByRole("link", { name: "Documentação" })).not.toBeInTheDocument();
  });

  it("refuses a documentation address that is not a safe link", () => {
    vi.stubEnv("VITE_LAB_DOCS_URL", "javascript:alert(1)");
    render(ui());
    expect(screen.queryByTestId("docs-link")).not.toBeInTheDocument();
  });

  it("leaves through a visible button that says whose session ends", async () => {
    const onSignOut = vi.fn();
    render(ui({ onSignOut }));
    const exit = screen.getByRole("button", { name: "Sair de carla@example.com" });
    expect(exit).toHaveTextContent("Sair");
    await userEvent.setup().click(exit);
    expect(onSignOut).toHaveBeenCalledTimes(1);
  });

  it("keeps the same way out inside the user menu", async () => {
    const onSignOut = vi.fn();
    render(ui({ onSignOut }));
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "Menu de carla@example.com" }));
    await user.click(await screen.findByRole("menuitem", { name: "Sair" }));
    expect(onSignOut).toHaveBeenCalledTimes(1);
  });

  it("names the brand link and the exit in English too", () => {
    setLocale("en");
    vi.stubEnv("VITE_LAB_DOCS_URL", "/docs/");
    render(ui());
    expect(screen.getByRole("link", { name: "Meridian, go to Accounts" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Documentation" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Sign out carla@example.com" })).toHaveTextContent("Sign out");
  });
});
