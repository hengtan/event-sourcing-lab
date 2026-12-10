import { openAccountStream, openStream, SseParser, type StreamConfig, type StreamEnd } from "@lab/api-client";
import { describe, expect, it, vi } from "vitest";

const encoder = new TextEncoder();

let abortable: AbortSignal | undefined;

function body(chunks: string[], hang = false): ReadableStream<Uint8Array> {
  let i = 0;
  return new ReadableStream({
    start(controller) {
      abortable?.addEventListener("abort", () => controller.error(new DOMException("aborted", "AbortError")), { once: true });
    },
    pull(controller) {
      if (i < chunks.length) controller.enqueue(encoder.encode(chunks[i++]));
      else if (!hang) controller.close();
      else return new Promise(() => undefined);
    },
  });
}

const ok = (chunks: string[], hang = false) => () => new Response(body(chunks, hang), { status: 200, headers: { "content-type": "text/event-stream" } });

const balance = (revision: number, amount = revision) =>
  `id: ${revision}\nevent: balance\ndata: ${JSON.stringify({ balance: amount, currency: "BRL", revision, occurredAt: "2026-12-10T12:00:00Z" })}\n\n`;

const instant = () => Promise.resolve();

type Reply = Response | Error | (() => Response);

function run(responses: Reply[], extra: Partial<StreamConfig> = {}) {
  const calls: { headers: Record<string, string> }[] = [];
  const delays: number[] = [];
  const fetchFn = vi.fn(async (_url: string, init: RequestInit) => {
    calls.push({ headers: init.headers as Record<string, string> });
    abortable = init.signal ?? undefined;
    const next = responses.shift() ?? new Error("no more responses");
    if (next instanceof Error) throw next;
    return typeof next === "function" ? next() : next;
  }) as unknown as typeof fetch;
  const seen: { id?: string; balance: number; revision: number }[] = [];
  const stream = openAccountStream(
    "http://localhost:5080",
    "acc-1",
    { token: () => "tok-1", fetch: fetchFn, sleep: async (ms) => void delays.push(ms), backoffMs: [100, 200, 400], ...extra },
    { onChange: (c, meta) => seen.push({ id: meta.id, balance: c.balance, revision: c.revision }), onRetry: (_n, ms) => void ms },
  );
  return { stream, calls, delays, seen, fetchFn };
}

describe("SseParser", () => {
  it("returns whole events however the bytes are split", () => {
    const text = "id: 4\nevent: balance\ndata: {\"a\":1}\n\n";
    const parser = new SseParser();
    const items = [...text].flatMap((c) => parser.feed(c));
    expect(items).toEqual([{ kind: "event", id: "4", event: "balance", data: '{"a":1}' }]);
  });

  it("handles CRLF, comments, multi-line data, missing event names and a byte order mark", () => {
    const parser = new SseParser();
    const items = parser.feed("﻿: heartbeat\r\ndata: one\r\ndata: two\r\n\r\nretry: 1500\n\n");
    expect(items).toEqual([
      { kind: "comment", text: "heartbeat" },
      { kind: "event", id: undefined, event: "message", data: "one\ntwo" },
      { kind: "retry", ms: 1500 },
    ]);
  });

  it("does not dispatch a block without data and keeps the last id for later blocks", () => {
    const parser = new SseParser();
    expect(parser.feed("id: 9\n\n")).toEqual([]);
    expect(parser.feed("data: x\n\n")).toEqual([{ kind: "event", id: "9", event: "message", data: "x" }]);
  });

  it("waits for the rest of a line that ends in a lone CR", () => {
    const parser = new SseParser();
    expect(parser.feed("data: x\r")).toEqual([]);
    expect(parser.feed("\n\n")).toEqual([{ kind: "event", id: undefined, event: "message", data: "x" }]);
  });
});

describe("openStream", () => {
  it("sends the bearer token in a header and delivers typed events with their ids", async () => {
    const { stream, calls, seen } = run([ok([balance(1), balance(2)]), ok([], true)]);
    await vi.waitFor(() => expect(seen.map((s) => s.revision)).toEqual([1, 2]));
    expect(calls[0]!.headers.Authorization).toBe("Bearer tok-1");
    expect(calls[0]!.headers.Accept).toBe("text/event-stream");
    expect(calls[0]!.headers["Last-Event-ID"]).toBeUndefined();
    stream.close();
  });

  it("reconnects with Last-Event-ID after the connection drops, waiting the backoff, and resets after data", async () => {
    const { stream, calls, delays, seen } = run([ok([balance(1)]), new TypeError("Failed to fetch"), ok([balance(5)]), ok([], true)]);
    await vi.waitFor(() => expect(seen.map((s) => s.revision)).toEqual([1, 5]));
    expect(calls[1]!.headers["Last-Event-ID"]).toBe("1");
    expect(calls[2]!.headers["Last-Event-ID"]).toBe("1");
    expect(delays).toEqual([100, 200, 100]);
    stream.close();
  });

  it("grows the backoff while nothing arrives and gives up after maxFailures", async () => {
    const errors = Array.from({ length: 4 }, () => new TypeError("Failed to fetch"));
    const { stream, delays } = run(errors, { maxFailures: 3 });
    const end = await stream.done;
    expect(end.reason).toBe("failed");
    expect(delays).toEqual([100, 200, 400]);
  });

  it("treats a 5xx like a failure and a missing body as one too", async () => {
    const { stream, delays } = run([new Response("boom", { status: 503 }), new Response(null, { status: 200 }), ok([balance(1)]), ok([], true)]);
    await vi.waitFor(() => expect(delays.length).toBe(3));
    stream.close();
  });

  it.each([
    [401, "unauthorized"],
    [403, "forbidden"],
    [404, "not_found"],
    [429, "too_many"],
  ] as const)("stops for good on a %i without retrying", async (status, reason) => {
    const onUnauthorized = vi.fn();
    const { stream, fetchFn, delays } = run([new Response("{}", { status })], { onUnauthorized });
    const end = await stream.done;
    expect(end).toEqual({ reason, status });
    expect(fetchFn).toHaveBeenCalledTimes(1);
    expect(delays).toEqual([]);
    expect(onUnauthorized).toHaveBeenCalledTimes(status === 401 ? 1 : 0);
  });

  it("stops when the server says it is done, with the reason it gave", async () => {
    const { stream, fetchFn } = run([ok([balance(1), 'event: end\ndata: {"reason":"token_expired"}\n\n'])]);
    const end = await stream.done;
    expect(end).toEqual({ reason: "ended", serverReason: "token_expired" });
    expect(fetchFn).toHaveBeenCalledTimes(1);
  });

  it("drops a connection that goes silent past the idle timeout and reconnects", async () => {
    vi.useFakeTimers();
    try {
      const { stream, calls, delays } = run([ok([balance(1)], true), ok([], true)], { idleTimeoutMs: 1000 });
      await vi.advanceTimersByTimeAsync(1500);
      expect(calls.length).toBe(2);
      expect(delays).toEqual([100]);
      expect(calls[1]!.headers["Last-Event-ID"]).toBe("1");
      stream.close();
    } finally {
      vi.useRealTimers();
    }
  });

  it("closes cleanly while waiting to retry, and when its signal aborts", async () => {
    const control = new AbortController();
    const { stream } = run([ok([balance(1)], true)], { signal: control.signal });
    await vi.waitFor(() => undefined);
    control.abort();
    const end: StreamEnd = await stream.done;
    expect(end.reason).toBe("closed");
  });

  it("reports an unsupported runtime instead of throwing", async () => {
    vi.stubGlobal("fetch", undefined);
    try {
      const end = await openStream({ url: "http://x/stream", token: () => undefined }, { onMessage: () => undefined }).done;
      expect(end.reason).toBe("unsupported");
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("honours a server retry hint as the minimum delay", async () => {
    const { stream, delays } = run([ok(["retry: 5000\n\n", balance(1)]), ok([], true)]);
    await vi.waitFor(() => expect(delays).toEqual([5000]));
    stream.close();
  });
});

describe("labStreams", () => {
  const events = { onEvent: () => undefined, onOpen: () => undefined, onRetry: () => undefined };

  it("refuses to open a stream for an id that could change the path, before any request is made", async () => {
    const { labStreams } = await import("./lab");
    const fetchFn = vi.fn(() => new Promise<Response>(() => undefined));
    vi.stubGlobal("fetch", fetchFn);
    try {
      expect(labStreams.account("../admin", events)).toBeUndefined();
      expect(labStreams.transfer("a/b", events)).toBeUndefined();
      expect(labStreams.account("a%2Fb", events)).toBeUndefined();
      expect(fetchFn).not.toHaveBeenCalled();
    } finally {
      vi.unstubAllGlobals();
    }
  });

  it("opens a stream for a safe id against an allowed origin and closes it", async () => {
    const { labStreams } = await import("./lab");
    vi.stubGlobal("fetch", vi.fn((_url: string, init: RequestInit) => new Promise<Response>((_resolve, reject) => init.signal?.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError"))))));
    try {
      const handle = labStreams.account("0b0c3f2e-0a4f-4d3c-9d3e-8b7d6a5c4b3a", events);
      expect(handle).toBeDefined();
      handle!.close();
      expect((await handle!.done).reason).toBe("closed");
    } finally {
      vi.unstubAllGlobals();
    }
  });
});
