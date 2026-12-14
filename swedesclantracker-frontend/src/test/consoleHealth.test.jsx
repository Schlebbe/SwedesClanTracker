import { render, screen, within } from "@testing-library/react";
import { afterEach, expect, it, vi } from "vitest";
import App from "../App";
import { clearConsoleCache } from "../app/useConsoleRequest";

afterEach(() => {
  vi.unstubAllGlobals();
  clearConsoleCache();
});

it("keeps the Tracker, Discord and full roster visible beside the newest sync", async () => {
  window.history.replaceState({}, "", "/");
  const overview = {
    health: {
      overall: "warning",
      worker: { state: "offline", detail: "Tracker: Waiting; last reported yesterday." },
      discord: { state: "working" },
      latestSync: { state: "healthy", detail: "Fresh synced today." },
      rosterSync: { state: "stale", detail: "3 non-removed players: 1 over 24h, 1 never synced." },
    },
  };
  const fetchMock = vi.fn(async (url) => {
    if (url === "/api/auth/session") return Response.json({ username: "operator" });
    if (url === "/api/app/console/overview") return Response.json(overview);
    throw new Error(`Unexpected URL: ${url}`);
  });
  vi.stubGlobal("fetch", fetchMock);

  render(<App />);
  const brief = within(await screen.findByRole("region", { name: "Tracker health brief" }));
  expect(fetchMock.mock.calls.map(([url]) => url)).toEqual(["/api/auth/session", "/api/app/console/overview"]);
  expect(screen.getByText("WATCHTOWER BRIEF").closest("header")).toHaveTextContent("Warning");
  for (const text of ["Tracker", "Offline", "Discord", "Working", "Roster sync", "Stale"]) {
    expect(brief.getByText(text)).toBeInTheDocument();
  }
  expect(brief.getByText(/1 never synced/)).toBeInTheDocument();
  expect(brief.getByText(/Fresh synced today/)).toBeInTheDocument();
});
