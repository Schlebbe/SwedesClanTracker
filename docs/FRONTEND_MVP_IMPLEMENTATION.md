# Frontend implementation guide

## Mission

Maintain a lightweight React/Vite/Tailwind frontend that presents the existing SwedesClanTracker API clearly and honestly. The current implementation is an OSRS-inspired clan operations console, not a mockup of unsupported game statistics.

## Architecture

Pages live in `swedesclantracker-frontend/src/surfaces`. API responses are mapped in `src/data/viewModels` before they reach components. Shared shell and OSRS components live under `src/components`.

The main app orchestrates authentication, navigation, loading, and API calls. It should not become a large page component or contain business rules.

## Current API-backed surfaces

[appDataApi.js](../swedesclantracker-frontend/src/data/appDataApi.js)
uses [the console controller](../SwedesClanTracker.Api/Controllers/ReadOnlyConsoleController.cs)
for authenticated, read-only data. Older dashboard and admin endpoints are
not the browser's data source; other clients and operator scripts may still
use them.

| Surface | GET | Purpose |
| --- | --- | --- |
| Overview | `/api/app/console/overview` | health, roster summary, open work, meaningful changes |
| Clan members | `/api/app/console/roster` | search, status, freshness, flags, profile entry |
| Player profiles | `/api/app/console/players/{playerId}/profile` | persisted player state, cases, lifecycle events |
| Review queues | `/api/app/console/reviews`, `/api/app/console/reviews/{caseId}`, `/api/app/console/reviews/ignored-policies` | inspect current work and ignored policies |
| Activity log | `/api/app/console/activity` | lifecycle and tracker activity |
| System | `/api/app/console/system` | runtime and configuration signals |

Authentication uses `GET /api/auth/session`, `POST /api/auth/login` and
`POST /api/auth/logout`. Start with [the local setup](../README.md#run-locally-on-windows).

## Non-goals

Do not add mock statistics, fake charts, placeholder quick actions, visual-target annotations, or developer-facing explanatory copy to production UI. Do not change Core, Worker, sync behavior, or existing API contracts as part of frontend work.

## Validation

From `swedesclantracker-frontend` run:

```text
npm ci
npm test
npm run lint
npm run build
npm run verify:bundle
```

If API code changes later, also run the relevant .NET build from the repository root.
