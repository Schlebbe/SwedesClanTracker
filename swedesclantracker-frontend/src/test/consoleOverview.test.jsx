import { act, fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import App from "../App";
import { clearConsoleCache, getCached } from "../app/useConsoleRequest";

const polls = [];
const brief = (overall) => ({
  health: { overall, readiness: { detail: `Readiness: ${overall}` } },
  openWork: [{ lane: "promotion", label: `Promotions: ${overall}`, count: 3, route: "/reviews?family=promotion" }],
  rosterAttention: [{ kind: "stale", label: "Stale members", count: 2, route: "/members" }],
});

beforeEach(() => {
  clearConsoleCache();
  polls.length = 0;
  window.history.replaceState({}, "", "/");
  vi.useFakeTimers();
  vi.spyOn(document, "visibilityState", "get").mockReturnValue("visible");
  vi.stubGlobal("fetch", (url, { signal }) => {
    if (url === "/api/auth/session") return Promise.resolve(Response.json({ username: "operator" }));
    if (url === "/api/auth/logout") return Promise.resolve(new Response());
    if (url === "/api/app/console/system") return Promise.resolve(Response.json({ checks: [] }));
    if (url !== "/api/app/console/overview") throw new Error(`Unexpected URL: ${url}`);
    return new Promise((resolve) => polls.push({ signal, resolve }));
  });
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

async function start() {
  await act(async () => { render(<App />); });
}

async function reply(data, status = 200) {
  await act(async () => polls.at(-1).resolve(Response.json(data, { status })));
}

async function advance(ms) {
  await act(async () => vi.advanceTimersByTimeAsync(ms));
}

function header() {
  return screen.getByText("WATCHTOWER BRIEF").closest("header");
}

it("shares one non-overlapping poll across the shell, mapped Overview and route changes", async () => {
  await start();
  expect(polls).toHaveLength(1);
  expect(screen.getByText(/Loading the current tracker brief/)).toBeVisible();
  await reply(brief("healthy"));
  expect(header()).toHaveTextContent("Healthy");
  expect(screen.getByRole("link", { name: /Promotions: healthy/ })).toHaveAttribute("href", "/reviews?family=promotion");
  expect(screen.getByRole("link", { name: /Stale members/ })).toHaveTextContent("2");
  await advance(29_999);
  expect(polls).toHaveLength(1);
  await advance(1);
  expect(polls).toHaveLength(2);
  await advance(90_000);
  expect(polls).toHaveLength(2);

  vi.spyOn(document, "visibilityState", "get").mockReturnValue("hidden");
  await reply(brief("degraded"));
  expect(header()).toHaveTextContent("Degraded");
  expect(screen.getByText("Readiness: degraded")).toBeVisible();
  expect(screen.queryByText("Promotions: healthy")).not.toBeInTheDocument();
  await act(async () => fireEvent.click(within(screen.getByRole("navigation")).getByRole("link", { name: "System" })));
  await advance(59_999);
  expect(polls).toHaveLength(2);
  await advance(1);
  expect(polls).toHaveLength(3);
  await reply(brief("healthy"));
  expect(header()).toHaveTextContent("Healthy");
  fireEvent.click(screen.getByRole("link", { name: "Overview" }));
  expect(screen.getByText("Readiness: healthy")).toBeVisible();
  expect(polls).toHaveLength(3);
});

it("retries an initial failure once and marks the last good shell and body stale until recovery", async () => {
  await start();
  await reply({}, 503);
  expect(screen.getByRole("alert")).toHaveTextContent("Overview unavailable");
  expect(header()).toHaveTextContent(/unavailable/i);
  await advance(5_000);
  fireEvent.click(screen.getByRole("button", { name: "Retry" }));
  expect(polls).toHaveLength(2);
  await reply(brief("healthy"));
  await advance(29_999);
  expect(polls).toHaveLength(2);
  await advance(1);
  await reply({}, 503);
  expect(header()).toHaveTextContent(/stale/i);
  expect(screen.getByText("Readiness: healthy")).toBeVisible();
  expect(screen.getByText(/Showing cached data/)).toBeVisible();

  await advance(30_000);
  await reply(brief("degraded"));
  expect(header()).toHaveTextContent("Degraded");
  expect(header()).not.toHaveTextContent(/stale/i);
  expect(screen.getByText("Readiness: degraded")).toBeVisible();
  expect(screen.queryByText(/Showing cached data/)).not.toBeInTheDocument();
});

it("cancels the in-flight poll at logout and ignores its late success", async () => {
  await start();
  await act(async () => fireEvent.click(screen.getByRole("button", { name: "Log out" })));
  expect(polls[0].signal.aborted).toBe(true);
  await reply(brief("healthy"));
  await advance(90_000);
  expect(polls).toHaveLength(1);
  expect(getCached("overview")).toBeNull();
  expect(screen.getByRole("heading", { name: "Operator sign-in" })).toBeVisible();
});
