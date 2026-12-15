import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { change, fakeStreams } from "../test/fakeStreams";
import { endSession, startSession } from "./session";
import { profile } from "../test/sessions";
import type { AccountChanged } from "@lab/api-client";
import { useStream, type StreamOpener } from "./useStream";

const signIn = () => startSession(profile());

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

  it("reconnects after a new sign in, and never keeps two streams", async () => {
    signIn();
    const { fake, hook } = setup();
    act(() => fake.account.open());
    act(() => signIn());
    await waitFor(() => expect(fake.account.opened).toBe(2));
    expect(fake.account.close).toHaveBeenCalledTimes(1);
    expect(hook.result.current).toBe("connecting");
  });

  it("reconnects when a new login starts, so a stream never outlives the session it was opened for", () => {
    signIn();
    const { fake, hook } = setup();
    act(() => fake.account.open());

    act(() => startSession(profile()));

    expect(fake.account.close).toHaveBeenCalledTimes(1);
    expect(hook.result.current).toBe("connecting");
  });

  it("closes the stream while the tab is hidden and opens a fresh one when it is visible again", () => {
    signIn();
    const { fake, seen, hook } = setup();
    act(() => fake.account.open());
    const visibility = vi.spyOn(document, "visibilityState", "get");
    try {
      visibility.mockReturnValue("hidden");
      act(() => {
        document.dispatchEvent(new Event("visibilitychange"));
      });
      expect(fake.account.close).toHaveBeenCalledTimes(1);
      expect(hook.result.current).toBe("off");
      fake.account.emit(change(1, 4));
      expect(seen).toEqual([]);

      visibility.mockReturnValue("visible");
      act(() => {
        document.dispatchEvent(new Event("visibilitychange"));
      });
      expect(fake.account.opened).toBe(2);
      expect(hook.result.current).toBe("connecting");
      act(() => fake.account.open());
      act(() => fake.account.emit(change(2, 5)));
      expect(seen).toEqual([5]);
    } finally {
      visibility.mockRestore();
    }
  });
});
