import { useEffect, useRef, useState } from "react";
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

function initialState(key, enabled) {
  const data = enabled ? getCached(key) : null;
  return { key, enabled, loading: enabled && !data, data, error: null, stale: false };
}

export function useConsoleRequest(key, loader, enabled = true) {
  const loaderRef = useRef(loader);
  const [state, setState] = useState(() => initialState(key, enabled));

  useEffect(() => {
    loaderRef.current = loader;
  }, [loader]);

  useEffect(() => {
    const pending = initialState(key, enabled);
    setState(pending);
    if (!enabled) return undefined;

    const controller = new AbortController();
    loaderRef.current(controller.signal)
      .then((data) => {
        if (controller.signal.aborted) return;
        cache.set(key, { at: Date.now(), data });
        setState({ ...pending, loading: false, data });
      })
      .catch((error) => {
        if (controller.signal.aborted || isAbortError(error)) return;
        // A missing record is authoritative, not a transient failure to refresh it.
        const missing = error?.status === 404;
        if (missing) cache.delete(key);
        const data = missing ? null : pending.data;
        setState({ ...pending, loading: false, data, error, stale: Boolean(data) });
      });

    return () => controller.abort();
  }, [enabled, key]);

  // A reused surface renders the new route before the previous effect is cleaned up.
  return state.key === key && state.enabled === enabled ? state : initialState(key, enabled);
}
