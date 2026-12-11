import type { components as AccountsComponents } from "./generated/accounts.js";
import type { components as TransfersComponents } from "./generated/transfers.js";

export type AccountChanged = AccountsComponents["schemas"]["AccountChangedEvent"];
export type TransferState = TransfersComponents["schemas"]["TransferStateEvent"];

export type SseItem =
  | { kind: "event"; id?: string; event: string; data: string }
  | { kind: "comment"; text: string }
  | { kind: "retry"; ms: number };

export class SseParser {
  private buffer = "";
  private started = false;
  private id: string | undefined;
  private event = "";
  private data: string[] = [];
  private dispatchable = false;

  feed(chunk: string): SseItem[] {
    this.buffer += chunk;
    if (!this.started && this.buffer.length > 0) {
      this.started = true;
      if (this.buffer.charCodeAt(0) === 0xfeff) this.buffer = this.buffer.slice(1);
    }
    const items: SseItem[] = [];
    for (;;) {
      const match = /\r\n|\n|\r/.exec(this.buffer);
      if (!match) break;
      if (match[0] === "\r" && match.index === this.buffer.length - 1) break;
      const line = this.buffer.slice(0, match.index);
      this.buffer = this.buffer.slice(match.index + match[0].length);
      this.line(line, items);
    }
    return items;
  }

  private line(line: string, items: SseItem[]): void {
    if (line === "") {
      if (this.dispatchable) {
        items.push({ kind: "event", id: this.id, event: this.event || "message", data: this.data.join("\n") });
      }
      this.event = "";
      this.data = [];
      this.dispatchable = false;
      return;
    }
    if (line.startsWith(":")) {
      items.push({ kind: "comment", text: line.slice(1).trimStart() });
      return;
    }
    const colon = line.indexOf(":");
    const field = colon < 0 ? line : line.slice(0, colon);
    let value = colon < 0 ? "" : line.slice(colon + 1);
    if (value.startsWith(" ")) value = value.slice(1);
    if (field === "event") this.event = value;
    else if (field === "data") {
      this.data.push(value);
      this.dispatchable = true;
    } else if (field === "id") {
      if (!value.includes("\0")) this.id = value;
    } else if (field === "retry" && /^\d+$/.test(value)) items.push({ kind: "retry", ms: Number(value) });
  }
}

export type StreamEndReason =
  | "ended"
  | "closed"
  | "unauthorized"
  | "forbidden"
  | "not_found"
  | "too_many"
  | "failed"
  | "unsupported";

export interface StreamEnd {
  reason: StreamEndReason;
  status?: number;
  serverReason?: string;
}

export interface StreamConfig {
  url: string;
  /** Returns the access token to send as a Bearer header. Leave it out when the session is a cookie the browser carries on its own, as with the BFF. */
  token?: () => string | undefined;
  /** Sends the cookie with the request. "same-origin" is what the BFF mode uses. */
  credentials?: RequestCredentials;
  /** Extra headers on every connection, for example an Origin outside a browser. */
  headers?: Record<string, string>;
  lastEventId?: string;
  signal?: AbortSignal;
  fetch?: typeof fetch;
  backoffMs?: readonly number[];
  maxFailures?: number;
  idleTimeoutMs?: number;
  sleep?: (ms: number, signal: AbortSignal) => Promise<void>;
  onUnauthorized?: () => void;
  /** Tries to renew the session when the stream is refused with 401. True means a new token is ready and the stream connects again with it. */
  refresh?: (rejectedToken: string) => Promise<boolean>;
  /** Subscribes to renewed tokens. Each one makes the open connection give way to a new one that carries it and the last event id, without counting as a failure. */
  onTokenChange?: (listener: () => void) => () => void;
}

export interface StreamHandlers {
  onMessage: (message: { id?: string; event: string; data: string }) => void;
  onOpen?: () => void;
  onRetry?: (attempt: number, delayMs: number) => void;
}

export interface OpenStream {
  close(): void;
  done: Promise<StreamEnd>;
}

export const defaultBackoffMs: readonly number[] = [500, 1000, 2000, 4000, 8000];
export const defaultIdleTimeoutMs = 45_000;

const wait = (ms: number, signal: AbortSignal): Promise<void> =>
  new Promise((resolve) => {
    if (signal.aborted) return resolve();
    const timer = setTimeout(done, ms);
    function done() {
      signal.removeEventListener("abort", done);
      clearTimeout(timer);
      resolve();
    }
    signal.addEventListener("abort", done, { once: true });
  });

const terminalStatus: Record<number, StreamEndReason> = { 401: "unauthorized", 403: "forbidden", 404: "not_found", 429: "too_many" };

export function openStream(config: StreamConfig, handlers: StreamHandlers): OpenStream {
  const control = new AbortController();
  config.signal?.addEventListener("abort", () => control.abort(), { once: true });
  const doFetch = config.fetch ?? (typeof fetch === "function" ? fetch : undefined);
  const backoff = config.backoffMs ?? defaultBackoffMs;
  const maxFailures = config.maxFailures ?? 5;
  const idleMs = config.idleTimeoutMs ?? defaultIdleTimeoutMs;
  const pause = config.sleep ?? wait;

  const run = async (): Promise<StreamEnd> => {
    if (!doFetch) return { reason: "unsupported" };
    const live = { swap: false, attempt: new AbortController() };
    const unsubscribe = config.onTokenChange?.(() => {
      live.swap = true;
      live.attempt.abort();
    });
    try {
      return await connect(doFetch, live);
    } finally {
      unsubscribe?.();
    }
  };

  const connect = async (doFetch: typeof fetch, live: { swap: boolean; attempt: AbortController }): Promise<StreamEnd> => {
    let lastEventId = config.lastEventId;
    let serverRetry = 0;
    let failures = 0;
    let refusals = 0;
    attempts: for (;;) {
      if (control.signal.aborted) return { reason: "closed" };
      const attempt = new AbortController();
      live.attempt = attempt;
      live.swap = false;
      const abort = () => attempt.abort();
      control.signal.addEventListener("abort", abort, { once: true });
      let idle: ReturnType<typeof setTimeout> | undefined;
      const rearm = () => {
        clearTimeout(idle);
        idle = setTimeout(() => attempt.abort(), idleMs);
      };
      try {
        const headers: Record<string, string> = { ...config.headers, Accept: "text/event-stream" };
        const token = config.token?.();
        if (token) headers.Authorization = `Bearer ${token}`;
        if (lastEventId !== undefined) headers["Last-Event-ID"] = lastEventId;
        rearm();
        const response = await doFetch(config.url, { headers, signal: attempt.signal, cache: "no-store", ...(config.credentials ? { credentials: config.credentials } : {}) });
        const terminal = terminalStatus[response.status];
        if (terminal) {
          if (terminal === "unauthorized" && token && config.refresh && refusals++ === 0) {
            void response.body?.cancel();
            if (await config.refresh(token)) continue;
          }
          if (terminal === "unauthorized") config.onUnauthorized?.();
          void response.body?.cancel();
          return { reason: terminal, status: response.status };
        }
        if (!response.ok || !response.body) throw new Error(`stream answered ${response.status}`);
        refusals = 0;
        handlers.onOpen?.();
        const parser = new SseParser();
        const decoder = new TextDecoder();
        const reader = response.body.getReader();
        for (;;) {
          const { done, value } = await reader.read();
          if (done) break;
          rearm();
          for (const item of parser.feed(decoder.decode(value, { stream: true }))) {
            if (item.kind === "retry") serverRetry = item.ms;
            if (item.kind !== "event") continue;
            failures = 0;
            if (item.id !== undefined) lastEventId = item.id;
            if (item.event === "end") {
              let serverReason: string | undefined;
              try {
                serverReason = (JSON.parse(item.data) as { reason?: string }).reason;
              } catch {
                serverReason = undefined;
              }
              void reader.cancel();
              if (serverReason === "token_expired" && refusals++ === 0 && (token ? config.refresh && (await config.refresh(token)) : config.credentials !== undefined)) continue attempts;
              return { reason: "ended", serverReason };
            }
            handlers.onMessage({ id: item.id, event: item.event, data: item.data });
          }
        }
      } catch {
        if (control.signal.aborted) return { reason: "closed" };
      } finally {
        clearTimeout(idle);
        control.signal.removeEventListener("abort", abort);
      }
      if (control.signal.aborted) return { reason: "closed" };
      if (live.swap) continue;
      failures++;
      if (failures > maxFailures) return { reason: "failed" };
      const delay = Math.max(backoff[Math.min(failures - 1, backoff.length - 1)] ?? 1000, serverRetry);
      handlers.onRetry?.(failures, delay);
      await pause(delay, control.signal);
    }
  };

  return { close: () => control.abort(), done: run() };
}

const streamUrl = (base: string, resource: string, id: string): string => `${base.replace(/\/+$/, "")}/${resource}/${encodeURIComponent(id)}/stream`;

const parsed = <T>(data: string): T | undefined => {
  try {
    return JSON.parse(data) as T;
  } catch {
    return undefined;
  }
};

export type StreamOptions = Omit<StreamConfig, "url">;

export function openAccountStream(
  baseUrl: string,
  accountId: string,
  options: StreamOptions,
  handlers: { onChange: (change: AccountChanged, meta: { id?: string }) => void } & Omit<StreamHandlers, "onMessage">,
): OpenStream {
  return openStream({ ...options, url: streamUrl(baseUrl, "accounts", accountId) }, {
    onOpen: handlers.onOpen,
    onRetry: handlers.onRetry,
    onMessage: (m) => {
      const change = m.event === "balance" ? parsed<AccountChanged>(m.data) : undefined;
      if (change) handlers.onChange(change, { id: m.id });
    },
  });
}

export function openTransferStream(
  baseUrl: string,
  transferId: string,
  options: StreamOptions,
  handlers: { onState: (state: TransferState, meta: { id?: string }) => void } & Omit<StreamHandlers, "onMessage">,
): OpenStream {
  return openStream({ ...options, url: streamUrl(baseUrl, "transfers", transferId) }, {
    onOpen: handlers.onOpen,
    onRetry: handlers.onRetry,
    onMessage: (m) => {
      const state = m.event === "transfer" ? parsed<TransferState>(m.data) : undefined;
      if (state) handlers.onState(state, { id: m.id });
    },
  });
}
