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

const END = "event: end\ndata: {}\n\n";

describe("openStream with a session that renews", () => {
  it("reconnects with the renewed token and the last event id the moment the token changes, without counting a failure", async () => {
    let token = "tok-1";
    let announce: () => void = () => undefined;
    const run2 = run([ok([balance(1), balance(2)], true), ok([balance(3), END])], {
      token: () => token,
      onTokenChange: (listener) => {
        announce = listener;
        return () => undefined;
      },
    });
    await vi.waitFor(() => expect(run2.seen.map((s) => s.revision)).toEqual([1, 2]));

    token = "tok-2";
    announce();
    const end = await run2.stream.done;

    expect(run2.calls.map((c) => c.headers.Authorization)).toEqual(["Bearer tok-1", "Bearer tok-2"]);
    expect(run2.calls[1]?.headers["Last-Event-ID"]).toBe("2");
    expect(run2.seen.map((s) => s.revision)).toEqual([1, 2, 3]);
    expect(run2.delays).toEqual([]);
    expect(end.reason).toBe("ended");
  });

  it("stops listening for renewed tokens once the stream is closed", async () => {
    const unsubscribe = vi.fn();
    const handle = run([ok([balance(1)], true)], { onTokenChange: () => unsubscribe });
    await vi.waitFor(() => expect(handle.seen.length).toBe(1));
    handle.stream.close();
    await handle.stream.done;
    expect(unsubscribe).toHaveBeenCalledTimes(1);
  });

  it("renews and connects again when the server answers 401, then carries on", async () => {
    let token = "stale";
    const refresh = vi.fn(async (rejected: string) => {
      expect(rejected).toBe("stale");
      token = "fresh";
      return true;
    });
    const onUnauthorized = vi.fn();
    const handle = run([new Response(null, { status: 401 }), ok([balance(5), END])], { token: () => token, refresh, onUnauthorized });

    expect((await handle.stream.done).reason).toBe("ended");
    expect(handle.seen.map((s) => s.revision)).toEqual([5]);

    expect(handle.calls.map((c) => c.headers.Authorization)).toEqual(["Bearer stale", "Bearer fresh"]);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(onUnauthorized).not.toHaveBeenCalled();
    expect(handle.delays).toEqual([]);
  });

  it("ends as unauthorized when the renewal fails, and asks only once when the new token is refused too", async () => {
    const failed = vi.fn(async () => false);
    const onUnauthorized = vi.fn();
    const first = run([new Response(null, { status: 401 })], { refresh: failed, onUnauthorized });
    expect((await first.stream.done).reason).toBe("unauthorized");
    expect(onUnauthorized).toHaveBeenCalledTimes(1);

    const again = vi.fn(async () => true);
    const second = run([new Response(null, { status: 401 }), new Response(null, { status: 401 })], { refresh: again, onUnauthorized });
    expect((await second.stream.done).reason).toBe("unauthorized");
    expect(again).toHaveBeenCalledTimes(1);
    expect(second.calls.length).toBe(2);
  });

  it("renews and reconnects when the server ends the stream because the token expired, and resumes from the last event", async () => {
    let token = "old";
    const refresh = vi.fn(async () => {
      token = "new";
      return true;
    });
    const handle = run([ok([balance(1), 'event: end\ndata: {"reason":"token_expired"}\n\n']), ok([balance(2), END])], { token: () => token, refresh });

    expect((await handle.stream.done).reason).toBe("ended");

    expect(handle.seen.map((s) => s.revision)).toEqual([1, 2]);
    expect(handle.calls.map((c) => c.headers.Authorization)).toEqual(["Bearer old", "Bearer new"]);
    expect(handle.calls[1]?.headers["Last-Event-ID"]).toBe("1");
    expect(refresh).toHaveBeenCalledTimes(1);
  });

  it("ends for good when the token expired and the renewal is not possible", async () => {
    const handle = run([ok([balance(1), 'event: end\ndata: {"reason":"token_expired"}\n\n'])], { refresh: async () => false });

    const end = await handle.stream.done;

    expect(end).toEqual({ reason: "ended", serverReason: "token_expired" });
  });
});

describe("openStream with the BFF cookie", () => {
  const cookie = { token: undefined, credentials: "same-origin" as const };

  it("sends no Authorization header, asks the browser to send the cookie, and keeps delivering typed events", async () => {
    const calls: RequestInit[] = [];
    const fetchFn = vi.fn(async (_url: string, init: RequestInit) => {
      calls.push(init);
      return ok([balance(1), balance(2), END])();
    }) as unknown as typeof fetch;
    const handle = run([], { ...cookie, fetch: fetchFn });

    expect((await handle.stream.done).reason).toBe("ended");

    expect(handle.seen.map((s) => s.revision)).toEqual([1, 2]);
    expect(calls[0]?.credentials).toBe("same-origin");
    expect(JSON.stringify(calls[0]?.headers)).not.toMatch(/authorization/i);
  });

  it("resumes with Last-Event-ID after the connection drops, still with the cookie and no token", async () => {
    const handle = run([ok([balance(1)]), ok([balance(2), END])], cookie);

    expect((await handle.stream.done).reason).toBe("ended");

    expect(handle.calls[1]?.headers["Last-Event-ID"]).toBe("1");
    expect(handle.calls.every((c) => c.headers.Authorization === undefined)).toBe(true);
    expect(handle.delays.length).toBe(1);
  });

  it("reconnects once when the server ends the stream because the access token expired, since the BFF renews it for the next connection", async () => {
    const handle = run([ok([balance(1), 'event: end\ndata: {"reason":"token_expired"}\n\n']), ok([balance(2), END])], cookie);

    expect((await handle.stream.done).reason).toBe("ended");

    expect(handle.seen.map((s) => s.revision)).toEqual([1, 2]);
    expect(handle.calls[1]?.headers["Last-Event-ID"]).toBe("1");
  });

  it("ends as unauthorized and tells the app when the BFF answers 401, so the session is treated as gone", async () => {
    const onUnauthorized = vi.fn();
    const handle = run([new Response(null, { status: 401 })], { ...cookie, onUnauthorized });

    expect(await handle.stream.done).toEqual({ reason: "unauthorized", status: 401 });
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
  });

  it("falls back to polling territory on repeated failures instead of looping", async () => {
    const handle = run([new Error("x"), new Error("x"), new Error("x"), new Error("x")], { ...cookie, maxFailures: 2 });

    expect((await handle.stream.done).reason).toBe("failed");
  });
});
