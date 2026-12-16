import { lazy, type ComponentType, type LazyExoticComponent } from "react";

export class ScreenLoadError extends Error {
  constructor(cause: unknown) {
    super("screen.load_failed", { cause });
    this.name = "ScreenLoadError";
  }
}

export type LazyScreen<P extends object> = LazyExoticComponent<ComponentType<P>> & { preload(): Promise<void> };

type Module<P extends object> = { default: ComponentType<P> };

const settled = <T>(value: T): Promise<T> => ({ then: (resolve: (v: T) => unknown) => resolve(value) }) as unknown as Promise<T>;

/**
 * A screen whose code is fetched the first time it renders or is preloaded, and never again. When the code is already here at that
 * first render, React gets a thenable that settles synchronously, so a preloaded screen shows at once instead of suspending for a
 * frame. A failed fetch stays failed and surfaces as a {@link ScreenLoadError}, because a browser does not reliably fetch a failed
 * module again and a deploy may have removed the old chunk: the way back is a page reload, which the screen frame offers.
 */
export function lazyScreen<P extends object>(load: () => Promise<ComponentType<P>>): LazyScreen<P> {
  let loaded: ComponentType<P> | undefined;
  let loading: Promise<ComponentType<P>> | undefined;
  const fetch = (): Promise<ComponentType<P>> =>
    (loading ??= load().then(
      (component) => (loaded = component),
      (cause: unknown) => {
        throw new ScreenLoadError(cause);
      },
    ));

  const Screen = lazy<ComponentType<P>>(() => (loaded ? settled<Module<P>>({ default: loaded }) : fetch().then((component) => ({ default: component }))));
  return Object.assign(Screen, { preload: () => fetch().then(() => undefined, () => undefined) });
}
