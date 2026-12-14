import { errorCode } from "@lab/api-client";

export type QueueState = "waiting" | "released" | "admitted";

export interface QueueTicket {
  token: string;
  state: QueueState;
  position: number;
  queued: number;
  estimatedWaitSeconds: number;
  pollAfterSeconds: number;
}

const count = (value: unknown, fallback: number): number => (typeof value === "number" && Number.isFinite(value) && value >= 0 ? Math.ceil(value) : fallback);

export const QUEUE_HEADER = "Queue-Token";

export function queuedFrom(error: unknown): QueueTicket | undefined {
  if (errorCode(error) !== "transfer_queued" || typeof error !== "object" || error === null) return undefined;
  const body = error as Record<string, unknown>;
  if (typeof body.queueToken !== "string" || body.queueToken.length === 0 || body.queueToken.length > 256) return undefined;
  return {
    token: body.queueToken,
    state: "waiting",
    position: count(body.position, 1),
    queued: count(body.queued, count(body.position, 1)),
    estimatedWaitSeconds: count(body.estimatedWaitSeconds, 0),
    pollAfterSeconds: Math.max(1, count(body.retryAfterSeconds, 2)),
  };
}

export function ticketFrom(token: string, data: { state: string; position: number; queued: number; estimatedWaitSeconds: number; pollAfterSeconds: number }): QueueTicket {
  const state: QueueState = data.state === "released" || data.state === "admitted" ? data.state : "waiting";
  return {
    token,
    state,
    position: count(data.position, 0),
    queued: count(data.queued, 0),
    estimatedWaitSeconds: count(data.estimatedWaitSeconds, 0),
    pollAfterSeconds: Math.max(1, count(data.pollAfterSeconds, 2)),
  };
}
