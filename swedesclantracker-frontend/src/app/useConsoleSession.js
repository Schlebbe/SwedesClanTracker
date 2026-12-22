import { useCallback, useEffect, useState } from "react";
import { fetchSession, login, logout } from "../data/appDataApi";
import { isAbortError, isUnauthorized } from "../data/apiClient";
import { clearConsoleCache } from "./useConsoleRequest";

export function useConsoleSession() {
  const [session, setSession] = useState({ status: "loading" });

  useEffect(() => {
    clearConsoleCache();
    const controller = new AbortController();
    fetchSession({ signal: controller.signal })
      .then((data) => {
        if (!controller.signal.aborted) setSession({ status: "authenticated", data });
      })
      .catch((error) => {
        if (controller.signal.aborted || isAbortError(error)) return;
        setSession(isUnauthorized(error) ? { status: "unauthenticated" } : { status: "error", error });
      });
    return () => controller.abort();
  }, []);

  const onAccessLost = useCallback((status) => {
    const message = status === 403 ? "Your access has changed." : "Your session has expired.";
    setSession({ status: "unauthenticated", message: `${message} Sign in again to continue.` });
  }, []);

  async function signIn(username, password) {
    if (session.submitting) return;
    clearConsoleCache();
    setSession({ status: "unauthenticated", submitting: true });
    try {
      await login(username, password);
      const data = await fetchSession();
      setSession({ status: "authenticated", data });
    } catch (error) {
      const message = isUnauthorized(error) ? "Invalid username or password." : error.message;
      setSession({ status: "unauthenticated", message });
    }
  }

  async function signOut() {
    // Drop local data before awaiting the server, but don't claim a failed sign-out succeeded.
    clearConsoleCache();
    setSession({ status: "signing-out" });
    try {
      await logout();
    } catch (error) {
      // Only a 401 from this authenticated endpoint means there is no session left to end.
      if (error?.status !== 401) {
        setSession({ status: "logout-failed" });
        return;
      }
    }
    setSession({ status: "unauthenticated" });
  }

  return { session, onAccessLost, signIn, signOut };
}
