import type { AccountChanged, OpenStream, StreamEnd, TransferState } from "@lab/api-client";
import { vi, type Mock } from "vitest";
import type { LabStreams } from "../lib/lab";
import type { StreamEvents } from "../lib/useStream";

export interface FakeChannel<T> {
  events?: StreamEvents<T>;
  close: Mock<() => void>;
  opened: number;
  open(): void;
  emit(event: T): void;
  end(end: StreamEnd): void;
}

function channel<T>(refuse: () => boolean): { channel: FakeChannel<T>; make: (events: StreamEvents<T>) => OpenStream | undefined } {
  let finish: (end: StreamEnd) => void = () => undefined;
  const c: FakeChannel<T> = {
    close: vi.fn<() => void>(() => finish({ reason: "closed" })),
    opened: 0,
    open: () => c.events?.onOpen(),
    emit: (event) => c.events?.onEvent(event),
    end: (end) => finish(end),
  };
  return {
    channel: c,
    make: (events) => {
      if (refuse()) return undefined;
      c.opened++;
      c.events = events;
      const done = new Promise<StreamEnd>((resolve) => {
        finish = resolve;
      });
      return { close: c.close, done };
    },
  };
}

export function fakeStreams(options: { refuse?: boolean } = {}) {
  const account = channel<AccountChanged>(() => options.refuse === true);
  const transfer = channel<TransferState>(() => options.refuse === true);
  const streams: LabStreams = { account: (_id, events) => account.make(events), transfer: (_id, events) => transfer.make(events) };
  return { streams, account: account.channel, transfer: transfer.channel };
}

export const change = (balance: number, revision: number): AccountChanged => ({ balance, currency: "BRL", revision, occurredAt: "2026-12-10T12:00:00Z" });

export const state = (value: string, revision: number, step: string | null = null): TransferState => ({ state: value, step, at: "2026-12-10T12:00:00Z", revision, failureReason: null });
