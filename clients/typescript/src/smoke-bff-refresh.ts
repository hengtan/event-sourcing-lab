import { bffSmoke } from "./smoke-bff.js";

const lifetimeSeconds = Number(process.env.BFF_ACCESS_SECONDS ?? 60);
const covered = new Map<string, number>();

await bffSmoke(covered, { refreshWaitSeconds: lifetimeSeconds + 15 });

if (!covered.has("bffRefresh")) {
  console.error("the session did not survive the access token lifetime");
  process.exit(1);
}
console.log(`the session survived ${lifetimeSeconds + 15}s with an access token of ${lifetimeSeconds}s: the refresh is transparent`);
