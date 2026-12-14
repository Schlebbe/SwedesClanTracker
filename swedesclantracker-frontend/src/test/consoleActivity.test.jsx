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

it("leaves explicit inclusive timestamps unchanged", async () => {
  const query = new URLSearchParams({ from: "2026-06-03T08:00:00Z", to: "2026-06-03T20:00:00+02:00" });
  renderActivity(query);
  await screen.findByText("No matching activity");
  expect(fetch.mock.calls[0][0]).toBe(`/api/app/console/activity?${query}`);
});
