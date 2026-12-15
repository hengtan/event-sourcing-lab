const mailpit = (): string => (process.env.MAILPIT_URL ?? "http://localhost:8025").replace(/\/$/, "");

interface Listing {
  messages?: { ID: string }[];
}

interface Message {
  Text?: string;
}

async function linkToken(email: string, route: string, what: string, seconds: number): Promise<string> {
  const pattern = new RegExp(`#/${route}\\?token=([A-Za-z0-9_-]{43})`);
  const until = Date.now() + seconds * 1000;
  for (;;) {
    const listing = (await (await fetch(`${mailpit()}/api/v1/search?query=${encodeURIComponent(`to:${email}`)}`)).json()) as Listing;
    for (const { ID } of listing.messages ?? []) {
      const message = (await (await fetch(`${mailpit()}/api/v1/message/${ID}`)).json()) as Message;
      const found = pattern.exec(message.Text ?? "");
      if (found) return found[1]!;
    }
    if (Date.now() > until) throw new Error(`no ${what} e-mail for ${email} reached the mailbox in ${seconds} seconds`);
    await new Promise((r) => setTimeout(r, 300));
  }
}

export const confirmationToken = (email: string, seconds = 20): Promise<string> => linkToken(email, "confirm-email", "confirmation", seconds);

export const passwordResetToken = (email: string, seconds = 20): Promise<string> => linkToken(email, "reset-password", "password reset", seconds);
