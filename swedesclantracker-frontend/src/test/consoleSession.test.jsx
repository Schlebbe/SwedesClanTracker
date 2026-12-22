import { StrictMode } from "react";
import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import App from "../App";
import { clearConsoleCache, getCached } from "../app/useConsoleRequest";

const pending = [];
const session = "/auth/session";
const overview = "/app/console/overview";
const profile = "/app/console/players/7/profile?range=30d";
const path = "/members/7?range=30d";
const profileKey = "profile:7:30d";
const operator = { username: "First operator", roles: ["Admin"] };

beforeEach(() => {
  clearConsoleCache();
  pending.length = 0;
  vi.useFakeTimers();
  // Keep the API client and real route components. Aborts deliberately do not settle the fetch.
  vi.stubGlobal("fetch", (url, options) => new Promise((resolve, reject) => {
    pending.push({ url, ...options, resolve, reject });
  }));
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function take(endpoint) {
  const index = pending.findIndex(({ url }) => url === "/api" + endpoint);
  expect(index, `Expected a request to ${endpoint}`).toBeGreaterThanOrEqual(0);
  return pending.splice(index, 1)[0];
}

async function reply(endpoint, data, status = 200) {
  const request = take(endpoint);
  await act(async () => request.resolve(Response.json(data, { status })));
}

async function start(route = path) {
  window.history.replaceState({}, "", route);
  const app = render(<App />);
  await reply(session, operator);
  return app;
}

function popTo(route) {
  window.history.replaceState({}, "", route);
  fireEvent.popState(window);
}

function signIn() {
  fireEvent.change(screen.getByLabelText("Username"), { target: { value: "Next operator" } });
  fireEvent.change(screen.getByLabelText("Password"), { target: { value: "test input" } });
  fireEvent.click(screen.getByRole("button", { name: "Sign in" }));
}

it.each([401, 403])("expires the current session on a cached route's %i and ignores an earlier poll after login", async (status) => {
  await start();
  const oldPoll = take(overview);
  await reply(profile, { playerId: 7, username: "Earlier record" });
  popTo("/");
  popTo(path);
  expect(screen.getByRole("heading", { level: 1, name: "Earlier record" })).toBeVisible();
  await reply(profile, {}, status);
  expect(screen.queryAllByText("Earlier record")).toHaveLength(0);
  expect(getCached(profileKey)).toBeNull();
  expect(screen.getByRole("alert")).toHaveTextContent(status === 401 ? /session has expired/i : /access has changed/i);
  expect(oldPoll.signal.aborted).toBe(true);
  expect(new URLSearchParams(location.search).get("returnTo")).toBe(path);

  signIn();
  await reply("/auth/login", null);
  await reply(session, { username: "Next operator", roles: [] });
  expect(location.pathname + location.search).toBe(path);
  expect(screen.getByText("Next operator")).toBeVisible();
  expect(screen.queryAllByText("Earlier record")).toHaveLength(0);
  await reply(profile, { playerId: 7, username: "Fresh record" });
  await act(async () => oldPoll.resolve(new Response(null, { status: 401 })));
  expect(screen.getByRole("heading", { level: 1, name: "Fresh record" })).toBeVisible();
  expect(getCached(profileKey)?.username).toBe("Fresh record");
});

it("expires on a denied poll even if the body fails, stops polling and ignores the concurrent route response", async () => {
  await start("/");
  await reply(overview, { health: { overall: "healthy" } });
  popTo(path);
  const inFlight = take(profile);
  await act(async () => vi.advanceTimersByTimeAsync(30_000));
  const denied = new Response(null, { status: 401 });
  denied.text = async () => { throw new Error("Unreadable body"); };
  await act(async () => take(overview).resolve(denied));
  expect(screen.queryByText("First operator")).not.toBeInTheDocument();
  expect(screen.getByRole("alert")).toHaveTextContent(/session has expired/i);
  expect(inFlight.signal.aborted).toBe(true);
  await act(async () => inFlight.resolve(Response.json({ playerId: 7, username: "Late record" })));
  await act(async () => vi.advanceTimersByTimeAsync(90_000));
  expect(getCached(profileKey)).toBeNull();
  expect(getCached("overview")).toBeNull();
  expect(pending).toHaveLength(0);

  signIn();
  await reply("/auth/login", {}, 401);
  expect(screen.getByRole("alert")).toHaveTextContent("Invalid username or password.");
  expect(pending).toHaveLength(0);
});

it("expires for supporting queries too, even if a successful response settles in the same turn", async () => {
  await start("/reviews");
  await reply(overview, { health: { overall: "healthy" } });
  const denied = take("/app/console/reviews/ignored-policies");
  const queue = take("/app/console/reviews");
  await act(async () => {
    denied.resolve(new Response(null, { status: 401 }));
    queue.resolve(Response.json({ items: [] }));
  });
  expect(screen.getByRole("heading", { name: "Operator sign-in" })).toBeVisible();
  expect(getCached("overview")).toBeNull();
  expect(getCached("reviews:")).toBeNull();
});

it.each([503, 403, "offline"])("hides data immediately and offers retry if logout is unconfirmed (%s)", async (failure) => {
  await start();
  await reply(profile, { playerId: 7, username: "Earlier record" });
  fireEvent.click(screen.getByRole("button", { name: "Log out" }));
  const logout = take("/auth/logout");
  expect(logout).toMatchObject({ method: "POST", credentials: "include" });
  expect(screen.queryAllByText("Earlier record")).toHaveLength(0);
  expect(getCached(profileKey)).toBeNull();
  expect(take(overview).signal.aborted).toBe(true);
  await act(async () => {
    if (failure === "offline") logout.reject(new TypeError("Network unavailable"));
    else logout.resolve(new Response(null, { status: failure }));
  });
  expect(screen.getByRole("alert")).toHaveTextContent(/may still be signed in/i);
  expect(screen.queryByText("First operator")).not.toBeInTheDocument();
  fireEvent.click(screen.getByRole("button", { name: /retry/i }));
  await reply("/auth/logout", {}, 401);
  expect(screen.getByRole("heading", { name: "Operator sign-in" })).toBeVisible();
  expect(screen.queryByRole("alert")).not.toBeInTheDocument();
});

it("starts a fresh cache when a new bootstrap has a different account or role scope", async () => {
  const app = await start();
  await reply(overview, { health: { overall: "healthy" } });
  await reply(profile, { playerId: 7, username: "Earlier record" });
  app.unmount();
  render(<App />);
  await reply(session, { username: "First operator", roles: [] });
  expect(screen.queryAllByText("Earlier record")).toHaveLength(0);
  expect(getCached("overview")).toBeNull();
  expect(getCached(profileKey)).toBeNull();
  await reply(profile, {}, 503);
  expect(screen.getByRole("alert")).toHaveTextContent("Request failed 503");
  expect(screen.getByText("First operator")).toBeVisible();
});

it("does not grant a console session on an empty bootstrap response", async () => {
  window.history.replaceState({}, "", "/");
  render(<App />);
  await reply(session, null);
  expect(screen.getByRole("alert")).toHaveTextContent("Session bootstrap unavailable");
  expect(pending).toHaveLength(0);
});

it("returns to the sign-in form after logout and rechecks session on reload", async () => {
  const app = await start("/");
  await reply(overview, { health: { overall: "healthy" } });
  fireEvent.click(screen.getByRole("button", { name: "Log out" }));
  await act(async () => take("/auth/logout").resolve(new Response()));
  expect(getCached("overview")).toBeNull();
  expect(screen.getByRole("heading", { name: "Operator sign-in" })).toBeVisible();
  app.unmount();
  render(<App />);
  await reply(session, {}, 401);
  expect(screen.getByRole("heading", { name: "Operator sign-in" })).toBeVisible();
  expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  expect(pending).toHaveLength(0);
});

it("doesn't let an abandoned bootstrap replace a later login, or reuse browser-cached reads", async () => {
  window.history.replaceState({}, "", "/");
  render(<StrictMode><App /></StrictMode>);
  const obsolete = take(session);
  expect(obsolete.signal.aborted).toBe(true);
  await reply(session, {}, 401);
  signIn();
  await reply("/auth/login", null);
  await reply(session, { username: "Next operator" });
  await act(async () => obsolete.resolve(Response.json(operator)));
  expect(screen.getByText("Next operator")).toBeVisible();
  expect(screen.queryByText("First operator")).not.toBeInTheDocument();
  expect(obsolete).toMatchObject({ cache: "no-store", credentials: "include" });
  expect(take(overview)).toMatchObject({ cache: "no-store", credentials: "include" });
});
