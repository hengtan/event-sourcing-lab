import { expect, test, type Page } from "@playwright/test";

const email = process.env.DEMO_EMAIL ?? "ana@uk.demo.test";
const password = process.env.DEMO_PASSWORD ?? "";
const shots = process.env.LAB_SHOTS;

test.skip(!password, "set DEMO_PASSWORD");

async function signIn(page: Page, scheme: "light" | "dark") {
  await page.emulateMedia({ colorScheme: scheme });
  await page.addInitScript(() => localStorage.setItem("lab.locale", "en"));
  await page.goto("/");
  await page.getByLabel(/e-?mail/i).fill(email);
  await page.getByLabel(/password/i).fill(password);
  await page.getByRole("button", { name: /^sign in$/i }).click();
  await expect(page.getByRole("button", { name: /^Menu for / })).toBeVisible();
}

for (const scheme of ["light", "dark"] as const) {
  test(`login and accounts on the public URL (${scheme})`, async ({ page, context }) => {
    const problems: string[] = [];
    page.on("pageerror", (e) => problems.push(e.message));
    await signIn(page, scheme);
    const cookie = (await context.cookies()).find((c) => c.name === "__Host-lab_session");
    expect(cookie, "session cookie").toBeTruthy();
    expect(cookie).toMatchObject({ httpOnly: true, secure: true, sameSite: "Strict", path: "/" });
    expect(await page.evaluate(() => document.cookie)).not.toContain("lab_session");
    await expect(page.getByText(/Corner Coffee|Deposit|Balance/i).first()).toBeVisible();
    await page.waitForLoadState("networkidle");
    if (shots) await page.screenshot({ path: `${shots}/live-console-${scheme}.png`, fullPage: false });
    expect(problems).toEqual([]);
  });
}
