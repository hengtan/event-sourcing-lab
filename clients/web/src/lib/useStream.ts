import { useEffect, useRef, useState } from "react";
import type { OpenStream } from "@lab/api-client";
import { useLoginEpoch, useSession } from "./session";

export type LiveState = "off" | "connecting" | "live" | "polling";

export interface StreamEvents<T> {
  onEvent: (event: T) => void;
  onOpen: () => void;
  onRetry: () => void;
}

export type StreamOpener<T> = (events: StreamEvents<T>) => OpenStream | undefined;

export function useStream<T>(open: StreamOpener<T> | undefined, onEvent: (event: T) => void): LiveState {
  const signedIn = useSession() !== undefined;
  const epoch = useLoginEpoch();
  const [state, setState] = useState<LiveState>("off");
  const handler = useRef(onEvent);
  handler.current = onEvent;

  useEffect(() => {
    if (!open || !signedIn) {
      setState("off");
      return;
    }
    let active = true;
    setState("connecting");
    const handle = open({
      onEvent: (event) => active && handler.current(event),
      onOpen: () => active && setState("live"),
      onRetry: () => active && setState("connecting"),
    });
    if (!handle) {
      setState("polling");
      return;
    }
    void handle.done.then((end) => {
      if (active) setState(end.reason === "ended" || end.reason === "closed" ? "off" : "polling");
    });
    return () => {
      active = false;
      handle.close();
    };
  }, [open, signedIn, epoch]);

  return state;
}
