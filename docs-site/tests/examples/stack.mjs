import { manifest } from "../../scripts/lib.mjs";

export const urls = Object.fromEntries(Object.entries(manifest.servicePorts).map(([name, port]) => [name, process.env[`DOCS_TEST_${name.toUpperCase()}`] ?? `http://localhost:${port}`]));
export const mailpit = (process.env.MAILPIT_URL ?? "http://localhost:8025").replace(/\/$/, "");

export async function stackIsUp() {
  try {
    const answers = await Promise.all(["identity", "accounts", "transfers"].map((s) => fetch(`${urls[s]}/health`, { signal: AbortSignal.timeout(3000) })));
    return answers.every((r) => r.ok);
  } catch {
    return false;
  }
}

export async function confirmationToken(email, seconds = 20) {
  const until = Date.now() + seconds * 1000;
  for (;;) {
    const listing = await (await fetch(`${mailpit}/api/v1/search?query=${encodeURIComponent(`to:${email}`)}`)).json();
    for (const { ID } of listing.messages ?? []) {
      const message = await (await fetch(`${mailpit}/api/v1/message/${ID}`)).json();
      const found = /[?&]token=([A-Za-z0-9_-]{43})/.exec(message.Text ?? "");
      if (found) return found[1];
    }
    if (Date.now() > until) throw new Error(`no confirmation e-mail for ${email} in ${seconds} seconds`);
    await new Promise((r) => setTimeout(r, 300));
  }
}
