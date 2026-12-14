import { Profiler } from "react";
import { act, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import App from "../App";
import { clearConsoleCache, getCached } from "../app/useConsoleRequest";

const first = "/reviews/temple-missing%3A1";
const second = "/reviews/wom-missing%3A2";
const detail = {
  case: {
    caseId: "temple-missing:1",
    family: "temple-missing",
    subject: "First subject",
    summary: "First case evidence",
    relatedCases: [{ caseId: "wom-missing:2", family: "wom-missing", relationship: "related", subject: "Other case" }],
  },
};
const profile = { playerId: 7, username: "First player" };
const requests = [];

beforeEach(() => {
  clearConsoleCache();
  requests.length = 0;
  // Keep the real API client, router and surfaces. Deliberately allow an aborted fetch to finish.
  vi.stubGlobal("fetch", (url, { signal }) => {
    if (url === "/api/auth/session") return Promise.resolve(Response.json({ username: "operator" }));
    if (url === "/api/app/console/overview") return Promise.resolve(Response.json({}));
    return new Promise((resolve) => requests.push({ url, signal, resolve }));
  });
});

afterEach(() => vi.unstubAllGlobals());

async function reply(path, data, status = 200) {
  const request = requests.shift();
  expect(request?.url).toBe("/api/app/console" + path);
  await act(async () => request.resolve(Response.json(data, { status })));
}

async function start(path, onRender = () => {}) {
  window.history.replaceState({}, "", path);
  render(<Profiler id="console" onRender={onRender}><App /></Profiler>);
  await screen.findByRole("heading", { name: /^Loading (case|profile)/ });
}

function popTo(path) {
  window.history.replaceState({}, "", path);
  fireEvent.popState(window);
}

function openRelated() {
  fireEvent.click(screen.getByRole("link", { name: /Other case/ }));
  expect(window.location.pathname).toBe(second);
}

it.each([404, 503])("clears the old case on the first commit and handles a delayed %i", async (status) => {
  const frames = [];
  await start(first, () => {
    if (window.location.pathname === second) frames.push(document.body.textContent);
  });
  await reply(first, detail);
  openRelated();
  expect.soft(frames[0]).toContain("Loading case");
  expect.soft(frames[0]).not.toContain("First case evidence");
  expect.soft(screen.queryByText(/^Loading case/)).toBeInTheDocument();
  await reply(second, {}, status);
  expect.soft(screen.queryByText("First subject")).not.toBeInTheDocument();
  if (status === 404) expect(screen.getByRole("heading", { name: "Case not found" })).toBeVisible();
  else expect(screen.getByRole("alert")).toHaveTextContent("Request failed 503");
});

it.each([404, 503])("hides the previous player when a new profile fails (%i)", async (status) => {
  await start("/members/7");
  await reply("/players/7/profile?range=90d", profile);
  expect(screen.getByRole("heading", { level: 1 })).toHaveTextContent("First player");
  popTo("/members/8");
  expect.soft(screen.queryByText(/^Loading profile/)).toBeInTheDocument();
  await reply("/players/8/profile?range=90d", {}, status);
  expect.soft(screen.queryAllByText("First player")).toHaveLength(0);
  if (status === 404) expect(screen.getByText("Player not found")).toBeVisible();
  else expect(screen.getByRole("alert")).toHaveTextContent("Request failed 503");
});

it("does not relabel an old trend range or carry an error into a new request", async () => {
  const frames = [];
  await start("/members/7", () => {
    if (window.location.pathname === "/members/8") frames.push(document.body.textContent);
  });
  await reply("/players/7/profile?range=90d", profile);
  fireEvent.click(screen.getByRole("tab", { name: "30d" }));
  expect(screen.getByText(/^Loading profile/)).toBeVisible();
  await reply("/players/7/profile?range=30d", {}, 503);
  expect(screen.getByRole("alert")).toHaveTextContent("Request failed 503");
  popTo("/members/8");
  expect(frames[0]).toContain("Loading profile");
  expect(frames[0]).not.toContain("Request failed 503");
  await reply("/players/8/profile?range=90d", { playerId: 8, username: "Next player" });
  expect(screen.getByRole("heading", { level: 1 })).toHaveTextContent("Next player");
});

it("ignores an aborted result after Back and labels only the matching cached case stale", async () => {
  await start(first);
  await reply(first, detail);
  openRelated();
  popTo(first);
  expect(requests[0].signal.aborted).toBe(true);
  await reply(second, { case: { subject: "Late result" } });
  expect(getCached("review-detail:wom-missing:2")).toBeNull();
  expect(screen.getByText("First case evidence")).toBeVisible();
  await reply(first, {}, 503);
  expect(screen.getByText("First case evidence")).toBeVisible();
  expect(screen.getByText(/Showing cached data/)).toBeVisible();
});

it("drops a cached case when a refresh confirms it no longer exists", async () => {
  await start(first);
  await reply(first, detail);
  openRelated();
  popTo(first);
  await reply(second, {}, 503);
  expect(screen.queryByRole("alert")).not.toBeInTheDocument();
  await reply(first, {}, 404);
  expect(screen.getByText("Case not found")).toBeVisible();
  expect(getCached("review-detail:temple-missing:1")).toBeNull();
});
