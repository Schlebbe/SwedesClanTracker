import { createContext, useContext, useEffect, useReducer, useRef, useState } from "react";
import { isAbortError, isUnauthorized } from "../data/apiClient";

export const AccessLostContext = createContext(null);
const cache = new Map();
let generation = 0;
const CACHE_TTL = 30_000;

export function getCached(key) {
  const item = cache.get(key);
  return item && Date.now() - item.at < CACHE_TTL ? item.data : null;
}

export function clearConsoleCache() {
  // Invalidate concurrent responses synchronously, before React runs effect cleanup.
  generation += 1;
  cache.clear();
}

function initialState(key) {
  const data = getCached(key);
  return { key, loading: !data, data, error: null, stale: false };
}

export function useConsoleRequest(key, loader, { poll = false } = {}) {
  const onAccessLost = useContext(AccessLostContext);
  const loaderRef = useRef(loader);
  const [state, setState] = useState(() => initialState(key));
  const [attempt, retry] = useReducer((n) => n + 1, 0);

  useEffect(() => {
    loaderRef.current = loader;
  }, [loader]);

  useEffect(() => {
    const pending = initialState(key);
    setState(pending);
    const controller = new AbortController();
    const scope = generation;
    const current = () => !controller.signal.aborted && scope === generation;
    let timer;
    // Keep the mounted view's last good read across polls, even after the navigation cache expires.
    let data = pending.data;

    async function load() {
      if (!current()) return;
      try {
        const result = await loaderRef.current(controller.signal);
        if (!current()) return;
        data = result;
        cache.set(key, { at: Date.now(), data });
        setState({ ...pending, loading: false, data });
      } catch (error) {
        if (!current() || isAbortError(error)) return;
        if (isUnauthorized(error)) {
          clearConsoleCache();
          onAccessLost?.(error.status);
          data = null;
        } else if (error?.status === 404) {
          // A missing record is authoritative, not a transient failure to refresh it.
          cache.delete(key);
          data = null;
        }
        setState({ ...pending, loading: false, data, error, stale: Boolean(data) });
      } finally {
        if (poll && current()) {
          timer = window.setTimeout(load, document.visibilityState === "hidden" ? 60_000 : 30_000);
        }
      }
    }

    load();
    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [attempt, key, onAccessLost, poll]);

  // A reused surface renders the new route before the previous effect is cleaned up.
  return { ...(state.key === key ? state : initialState(key)), retry };
}
