import { useEffect, useReducer, useRef, useState } from "react";
import { isAbortError } from "../data/apiClient";

const cache = new Map();
const CACHE_TTL = 30_000;

export function getCached(key) {
  const item = cache.get(key);
  return item && Date.now() - item.at < CACHE_TTL ? item.data : null;
}

export function clearConsoleCache() {
  cache.clear();
}

function initialState(key) {
  const data = getCached(key);
  return { key, loading: !data, data, error: null, stale: false };
}

export function useConsoleRequest(key, loader, { poll = false } = {}) {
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
    let timer;
    // Keep the mounted view's last good read across polls, even after the navigation cache expires.
    let data = pending.data;

    async function load() {
      try {
        const result = await loaderRef.current(controller.signal);
        if (controller.signal.aborted) return;
        data = result;
        cache.set(key, { at: Date.now(), data });
        setState({ ...pending, loading: false, data });
      } catch (error) {
        if (controller.signal.aborted || isAbortError(error)) return;
        // A missing record is authoritative, not a transient failure to refresh it.
        if (error?.status === 404) {
          cache.delete(key);
          data = null;
        }
        setState({ ...pending, loading: false, data, error, stale: Boolean(data) });
      } finally {
        if (poll && !controller.signal.aborted) {
          timer = window.setTimeout(load, document.visibilityState === "hidden" ? 60_000 : 30_000);
        }
      }
    }

    load();
    return () => {
      controller.abort();
      window.clearTimeout(timer);
    };
  }, [attempt, key, poll]);

  // A reused surface renders the new route before the previous effect is cleaned up.
  return { ...(state.key === key ? state : initialState(key)), retry };
}
