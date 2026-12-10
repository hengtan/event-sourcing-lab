import { afterEach, describe, expect, it } from "vitest";
import { applyTheme, getTheme, readTheme, setTheme, THEME_KEY } from "./theme";

afterEach(() => {
  setTheme("auto");
  localStorage.clear();
});

describe("theme", () => {
  it("reads a saved choice and falls back to automatic for anything else", () => {
    expect(readTheme({ getItem: () => "dark" })).toBe("dark");
    expect(readTheme({ getItem: () => "purple" })).toBe("auto");
    expect(readTheme({ getItem: () => null })).toBe("auto");
    expect(
      readTheme({
        getItem: () => {
          throw new Error("blocked");
        },
      }),
    ).toBe("auto");
  });

  it("sets the attribute on the root and saves the choice", () => {
    setTheme("dark");
    expect(document.documentElement.getAttribute("data-theme")).toBe("dark");
    expect(localStorage.getItem(THEME_KEY)).toBe("dark");
    expect(getTheme()).toBe("dark");
    setTheme("light");
    expect(document.documentElement.getAttribute("data-theme")).toBe("light");
  });

  it("removes the attribute and the saved value on automatic", () => {
    setTheme("dark");
    setTheme("auto");
    expect(document.documentElement.hasAttribute("data-theme")).toBe(false);
    expect(localStorage.getItem(THEME_KEY)).toBeNull();
  });

  it("ignores values that are not a theme", () => {
    setTheme("dark");
    setTheme("neon" as never);
    expect(getTheme()).toBe("dark");
  });

  it("applies to a given element without touching the document", () => {
    const el = document.createElement("div");
    applyTheme("light", el);
    expect(el.getAttribute("data-theme")).toBe("light");
    applyTheme("auto", el);
    expect(el.hasAttribute("data-theme")).toBe(false);
  });
});
