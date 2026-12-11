import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { change, fakeStreams } from "../test/fakeStreams";
import { endSession, rotateSession, startSession } from "./session";
import type { AccountChanged } from "@lab/api-client";
import { useStream, type StreamOpener } from "./useStream";

const signIn = (token = "t-1") => startSession({ token, customerId: "c-1", email: "ana@example.com", expiresAt: Date.now() + 60_000 });

afterEach(() => {
  endSession();
  sessionStorage.clear();
});

const setup = (refuse = false) => {
  const fake = fakeStreams({ refuse });
  const seen: number[] = [];
  const opener: StreamOpener<AccountChanged> = (events) => fake.streams.account("a", events);
  const hook = renderHook(() => useStream(opener, (c) => seen.push(c.revision)));
  return { fake, seen, hook };
};

describe("useStream", () => {
  it("stays off and opens nothing while nobody is signed in", () => {
    const { fake, hook } = setup();
    expect(hook.result.current).toBe("off");
    expect(fake.account.opened).toBe(0);
  });

  it("connects, goes live when the stream opens and hands events to the latest callback", async () => {
    signIn();
    const { fake, seen, hook } = setup();
    expect(hook.result.current).toBe("connecting");
    act(() => fake.account.open());
    expect(hook.result.current).toBe("live");
    act(() => fake.account.emit(change(10, 3)));
    expect(seen).toEqual([3]);
  });

  it("shows connecting again while the client retries", () => {
    signIn();
    const { fake, hook } = setup();
    act(() => fake.account.open());
    act(() => fake.account.events?.onRetry());
    expect(hook.result.current).toBe("connecting");
  });

  it("falls back to polling when the client gives up, and when streaming is refused outright", async () => {
    signIn();
    const gaveUp = setup();
    act(() => gaveUp.fake.account.open());
    await act(async () => gaveUp.fake.account.end({ reason: "failed" }));
    expect(gaveUp.hook.result.current).toBe("polling");
    gaveUp.hook.unmount();

    const refused = setup(true);
    await waitFor(() => expect(refused.hook.result.current).toBe("polling"));
    expect(refused.fake.account.opened).toBe(0);
  });

  it("falls back for too many streams and for an unsupported runtime, but not for a normal end", async () => {
    signIn();
    for (const [reason, expected] of [["too_many", "polling"], ["unsupported", "polling"], ["ended", "off"]] as const) {
      const { fake, hook } = setup();
      await act(async () => fake.account.end({ reason }));
      expect(hook.result.current).toBe(expected);
      hook.unmount();
    }
  });

  it("closes the stream and ignores late events after unmount", () => {
    signIn();
    const { fake, seen, hook } = setup();
    act(() => fake.account.open());
    hook.unmount();
    expect(fake.account.close).toHaveBeenCalledTimes(1);
    fake.account.emit(change(1, 9));
    expect(seen).toEqual([]);
  });

  it("closes the stream when the person signs out", async () => {
    signIn();
    const { fake, hook } = setup();
    act(() => fake.account.open());
    act(() => endSession(undefined, "idle"));
    await waitFor(() => expect(hook.result.current).toBe("off"));
    expect(fake.account.close).toHaveBeenCalled();
  });

  it("reconnects with the new token after a new sign in, and never keeps two streams", async () => {
    signIn("t-1");
    const { fake, hook } = setup();
    act(() => fake.account.open());
    act(() => signIn("t-2"));
    await waitFor(() => expect(fake.account.opened).toBe(2));
    expect(fake.account.close).toHaveBeenCalledTimes(1);
    expect(hook.result.current).toBe("connecting");
  });

  it("keeps the same stream open when the token is only renewed, leaving the swap to the client", () => {
    signIn("t-1");
    const { fake, hook } = setup();
    act(() => fake.account.open());

    act(() => rotateSession({ token: "t-2", refreshToken: "r-2", expiresAt: Date.now() + 300_000 }));

    expect(fake.account.opened).toBe(1);
    expect(fake.account.close).not.toHaveBeenCalled();
    expect(hook.result.current).toBe("live");
  });
});
