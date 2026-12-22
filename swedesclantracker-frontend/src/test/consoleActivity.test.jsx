import { fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { ConsoleActivitySurface } from "../surfaces/ConsoleActivitySurface";
import { clearConsoleCache } from "../app/useConsoleRequest";

function renderActivity(query, onNavigate = vi.fn()) {
  return render(<ConsoleActivitySurface route={{ query: new URLSearchParams(query) }} onNavigate={onNavigate} />);
}

beforeEach(() => {
  clearConsoleCache();
  vi.stubGlobal("fetch", vi.fn(async () => Response.json({ items: [] })));
});

afterEach(() => vi.unstubAllGlobals());

it.each([
  ["2026-03-29", 2, 29],
  ["2026-10-25", 9, 25],
  ["2026-12-31", 11, 31],
])("sends consecutive local midnights for %s and keeps shareable calendar dates", async (day, month, date) => {
  const onNavigate = vi.fn();
  renderActivity(`from=${day}&to=${day}&status=DONE&player=Test`, onNavigate);
  await screen.findByText("No matching activity");
  const url = new URL(fetch.mock.calls[0][0], window.location.origin);
  expect(url.pathname).toBe("/api/app/console/activity");
  expect(url.searchParams.get("from")).toBe(new Date(2026, month, date).toISOString());
  expect(url.searchParams.get("before")).toBe(new Date(2026, month, date + 1).toISOString());
  expect(url.searchParams.has("to")).toBe(false);
  expect(url.searchParams.get("status")).toBe("DONE");
  expect(url.searchParams.get("player")).toBe("Test");
  expect(screen.getByLabelText("To")).toHaveValue(day);
  fireEvent.change(screen.getByLabelText("From"), { target: { value: "" } });
  expect(onNavigate).toHaveBeenCalledWith(`/activity?to=${day}&status=DONE&player=Test`);
});

it("shows an untracked subject without inventing a member link", async () => {
  fetch.mockResolvedValueOnce(Response.json({ items: [
    { eventId: "2", label: "WOM only", playerName: "Other", playerId: null, caseId: "wom-only:2" },
    { eventId: "1", label: "New player", playerName: "Tracked", playerId: 32 },
  ] }));
  renderActivity("");
  expect(await screen.findByText("Other")).toBeVisible();
  expect(screen.queryByRole("link", { name: "Other" })).not.toBeInTheDocument();
  expect(screen.getByRole("link", { name: "Tracked" })).toHaveAttribute("href", "/members/32");
  expect(screen.getByRole("link", { name: "Open related review case" })).toHaveAttribute("href", "/reviews/wom-only%3A2");
});

it("leaves explicit inclusive timestamps unchanged", async () => {
  const query = new URLSearchParams({ from: "2026-06-03T08:00:00Z", to: "2026-06-03T20:00:00+02:00" });
  renderActivity(query);
  await screen.findByText("No matching activity");
  expect(fetch.mock.calls[0][0]).toBe(`/api/app/console/activity?${query}`);
});

it("distinguishes no matches in the scanned window from no matching history", async () => {
  fetch.mockResolvedValueOnce(Response.json({ items: [], totalCount: 0, windowSize: 100, hasEarlierEvents: true }));
  renderActivity("player=Old&eventType=NEW_PLAYER");
  expect(await screen.findByText(/latest 100 events/i)).toBeVisible();
  expect(screen.getByText("No matches in this window")).toBeVisible();
  expect(screen.queryByText("No lifecycle events match the current filters.")).not.toBeInTheDocument();
});

it("resets the submitted player field on Back and shows only matching stale data", async () => {
  const onNavigate = vi.fn();
  const view = renderActivity("player=First", onNavigate);
  await screen.findByText("No matching activity");
  const field = screen.getByRole("textbox");
  fireEvent.change(field, { target: { value: "Edited" } });
  fireEvent.click(screen.getByRole("button", { name: "Apply activity filters" }));
  expect(onNavigate).toHaveBeenCalledWith("/activity?player=Edited");
  view.rerender(<ConsoleActivitySurface route={{ query: new URLSearchParams("player=Second") }} onNavigate={vi.fn()} />);
  await screen.findByText("No matching activity");
  expect(screen.getByRole("textbox")).toHaveValue("Second");
  fetch.mockResolvedValueOnce(Response.json({}, { status: 503 }));
  view.rerender(<ConsoleActivitySurface route={{ query: new URLSearchParams("player=First") }} onNavigate={vi.fn()} />);
  expect(await screen.findByText(/Showing cached data/)).toBeVisible();
  expect(screen.getByText("No matching activity")).toBeVisible();
  expect(screen.getByRole("textbox")).toHaveValue("First");
});

it("distinguishes a completed record from a successful Discord rank update", async () => {
  fetch.mockResolvedValueOnce(Response.json({ items: [{
    eventId: "8",
    eventType: "PROMOTION_DISCORD_RANK_ACTION_APPLIED",
    status: "DONE",
    label: "Discord rank update failed",
    evidence: [
      { label: "Observation", value: "Stone: Discord rank update failed: Requested rank: General." },
      { label: "Action", value: "set" },
      { label: "Requested rank", value: "General" },
    ],
  }] }));
  renderActivity("");
  expect(await screen.findByText("Discord rank update failed")).toBeVisible();
  expect(screen.getByText("Record: Done")).toBeVisible();
  expect(screen.queryByText("Done")).not.toBeInTheDocument();
  expect(screen.queryByText(/Accepted rank/i)).not.toBeInTheDocument();
});

it("highlights a recorded WOM result without treating the requested role as verified", async () => {
  fetch.mockResolvedValueOnce(Response.json({ items: [{
    eventId: "9",
    eventType: "WOM_RANK_MISMATCH_ACTION_APPLIED",
    status: "DONE",
    label: "Wise Old Man rank update recorded",
    evidence: [
      { label: "Observation", value: "Stone: Wise Old Man rank update recorded: Requested role: General; Recorded role: Captain." },
      { label: "Requested role", value: "General" },
      { label: "Recorded role", value: "Captain" },
    ],
  }] }));
  renderActivity("");
  expect(await screen.findByText("Wise Old Man rank update recorded")).toBeVisible();
  expect(screen.getByText("Recorded role:").parentElement).toHaveTextContent("Recorded role: Captain");
  expect(screen.queryByText(/Accepted role|rank synced/i)).not.toBeInTheDocument();
});
