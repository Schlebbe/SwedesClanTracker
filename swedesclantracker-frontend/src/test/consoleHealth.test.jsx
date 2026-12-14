import { render, screen, within } from "@testing-library/react";
import { expect, it, vi } from "vitest";
import { ConsoleOverviewSurface } from "../surfaces/ConsoleOverviewSurface";
import { mapOverviewToViewModel } from "../data/viewModels/consoleViewModels";

it("keeps the Tracker, Discord and full roster visible beside the newest sync", () => {
  const data = mapOverviewToViewModel({
    health: {
      overall: "warning",
      worker: { state: "offline", detail: "Tracker: Waiting; last reported yesterday." },
      discord: { state: "working" },
      latestSync: { state: "healthy", detail: "Fresh synced today." },
      rosterSync: { state: "stale", detail: "3 non-removed players: 1 over 24h, 1 never synced." },
    },
  });
  render(<ConsoleOverviewSurface data={data} onNavigate={vi.fn()} />);
  const brief = within(screen.getByRole("region", { name: "Tracker health brief" }));
  for (const text of ["Tracker", "Offline", "Discord", "Working", "Roster sync", "Stale"]) {
    expect(brief.getByText(text)).toBeInTheDocument();
  }
  expect(brief.getByText(/1 never synced/)).toBeInTheDocument();
  expect(brief.getByText(/Fresh synced today/)).toBeInTheDocument();
});
