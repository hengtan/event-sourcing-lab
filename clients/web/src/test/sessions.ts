import type { Session } from "../lib/session";

export const profile = (over: Partial<Session> = {}): Session => ({
  customerId: "c-1",
  tenantId: "default",
  email: "ana@example.com",
  roles: ["customer"],
  expiresAt: Date.now() + 600_000,
  ...over,
});
