import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { isOnline, lastFresh, markFresh, useLastFresh, useOnline } from "./online";

const setOnline = (value: boolean) => vi.spyOn(navigator, "onLine", "get").mockReturnValue(value);

afterEach(() => vi.restoreAllMocks());

describe("online", () => {
  it("follows the browser online and offline events", () => {
    setOnline(true);
    const { result } = renderHook(() => useOnline());
    expect(result.current).toBe(true);
    act(() => {
      setOnline(false);
      window.dispatchEvent(new Event("offline"));
    });
    expect(result.current).toBe(false);
    act(() => {
      setOnline(true);
      window.dispatchEvent(new Event("online"));
    });
    expect(result.current).toBe(true);
  });

  it("remembers when data was last fresh, and does not refresh while offline", () => {
    setOnline(true);
    const { result } = renderHook(() => useLastFresh());
    act(() => markFresh(1000));
    expect(result.current).toBe(1000);
    setOnline(false);
    act(() => markFresh(2000));
    expect(lastFresh()).toBe(1000);
    expect(isOnline()).toBe(false);
  });
});
