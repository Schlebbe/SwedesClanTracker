import { IconGlyph } from "../components/osrs/IconGlyph";
import { ConsoleLink, EmptyState, ErrorState, Panel, PageFrame, LifecycleState, StaleNotice, TimeStamp } from "../components/console/Primitives";
import { humanize, mapActivityToViewModel } from "../data/viewModels/consoleViewModels";
import { useConsoleRequest } from "../app/useConsoleRequest";
import { fetchConsoleActivity } from "../data/appDataApi";

// The displayed timestamps and date inputs share the browser's local calendar.
// Advance to the next local midnight, not 24 elapsed hours across a DST change.
function localBoundary(value, nextDay = false) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) return null;
  const date = new Date(`${value}T00:00:00`);
  const [year, month, day] = value.split("-").map(Number);
  if (!year || date.getFullYear() !== year || date.getMonth() + 1 !== month || date.getDate() !== day) return null;
  if (nextDay) date.setHours(24, 0, 0, 0);
  return date.toISOString();
}

function activityRequestQuery(routeQuery) {
  const params = new URLSearchParams(routeQuery);
  const from = localBoundary(params.get("from"));
  const before = localBoundary(params.get("to"), true);
  if (from) params.set("from", from);
  if (before) {
    params.delete("to");
    params.set("before", before);
  }
  return params.toString();
}

export function ConsoleActivitySurface({ route, onNavigate }) {
  const queryString = activityRequestQuery(route.query);
  const player = route.query.get("player") ?? "";
  const request = useConsoleRequest(`activity:${queryString}`, (signal) => fetchConsoleActivity(queryString, { signal }));
  const data = mapActivityToViewModel(request.data);

  function updateQuery(updates) {
    const query = new URLSearchParams(route.query);
    Object.entries(updates).forEach(([key, value]) => {
      if (value === undefined || value === null || value === "") query.delete(key);
      else query.set(key, value);
    });
    onNavigate(`/activity${query.toString() ? `?${query.toString()}` : ""}`);
  }

  return <PageFrame eyebrow="Activity log" title="Activity" description="Dates include the entire selected day in your local time." actions={<ConsoleLink href="/" onNavigate={onNavigate} className="outline-link"><IconGlyph name="dashboard" size={15} />Overview</ConsoleLink>}>
    {request.stale ? <StaleNotice /> : null}
    <Panel className="filter-panel" title="Activity filters" eyebrow="No audit fields are invented" icon="filter">
      <form className="filter-form activity-filter-form" onSubmit={(event) => { event.preventDefault(); updateQuery({ player: new FormData(event.currentTarget).get("player"), page: undefined }); }}>
        <label className="field field-search"><span>Player or PlayerId</span><div className="input-with-icon"><IconGlyph name="search" size={16} /><input key={player} name="player" defaultValue={player} placeholder="RSN or numeric ID…" /></div></label>
        <label className="field"><span>Event type</span><select value={route.query.get("eventType") ?? ""} onChange={(event) => updateQuery({ eventType: event.target.value })}><option value="">All event types</option>{data.eventTypes.map((eventType) => <option value={eventType} key={eventType}>{humanize(eventType)}</option>)}</select></label>
        <label className="field"><span>Status</span><select value={route.query.get("status") ?? ""} onChange={(event) => updateQuery({ status: event.target.value })}><option value="">All statuses</option>{data.statuses.map((status) => <option value={status} key={status}>{humanize(status)}</option>)}</select></label>
        <label className="field"><span>From</span><input type="date" value={route.query.get("from") ?? ""} onChange={(event) => updateQuery({ from: event.target.value })} /></label>
        <label className="field"><span>To</span><input type="date" value={route.query.get("to") ?? ""} onChange={(event) => updateQuery({ to: event.target.value })} /></label>
        <button className="icon-button" type="submit" aria-label="Apply activity filters"><IconGlyph name="arrow-right" size={16} /></button>
      </form>
    </Panel>
    {request.loading && !request.data ? <Panel title="Activity"><div className="table-state"><span className="loading-mark" />Loading lifecycle events…</div></Panel> : null}
    {request.error && !request.data ? <ErrorState error={request.error} onRetry={() => window.location.reload()} /> : null}
    {request.data ? <Panel title="Lifecycle events" eyebrow={`${data.totalCount} returned events`} icon="history">
      {data.hasEarlierEvents ? <p className="panel-footnote">Only the latest {data.windowSize} events for these dates, event type and status were searched. Choose an earlier date range to check older events.</p> : null}
      {data.items.length
        ? <div className="activity-list">{data.items.map((item) => <ActivityRow key={item.eventId} item={item} onNavigate={onNavigate} />)}</div>
        : data.hasEarlierEvents
          ? <EmptyState title="No matches in this window" detail="Older events may still match your filters." icon="search" />
          : <EmptyState title="No matching activity" detail="No lifecycle events match the current filters." icon="search" />}
    </Panel> : null}
  </PageFrame>;
}

function ActivityRow({ item, onNavigate }) {
  const isAction = item.eventType?.endsWith("_ACTION_APPLIED") || item.eventType === "WOM_ROLE_UPDATE_APPLIED" || item.eventType === "DISCORD_MARK_RENAME_SUSPECT";
  const highlights = item.evidence?.filter((evidence) => ["Previous name", "New name", "Accepted rank", "Accepted role", "Database rank after", "Wise Old Man rank after"].includes(evidence.label) && evidence.value) ?? [];
  return <article className="activity-row"><div className="activity-row-mark"><IconGlyph name={item.eventType?.includes("MISMATCH") ? "rank-mismatch" : item.eventType?.includes("PROMOTION") ? "badge" : "activity"} size={16} /></div><div className="activity-row-main"><div className="activity-row-head"><strong>{item.label}</strong><LifecycleState event={item} /></div><p>{item.evidence?.find((evidence) => evidence.label === "Observation")?.value ?? "Observation unavailable"}</p>{highlights.length ? <div className="activity-row-meta">{highlights.map((evidence) => <span key={evidence.label}><b>{evidence.label}:</b> {evidence.value}</span>)}</div> : null}<div className="activity-row-meta"><span>{item.playerName && item.playerId > 0 ? <ConsoleLink href={`/members/${item.playerId}`} onNavigate={onNavigate}>{item.playerName}</ConsoleLink> : item.playerName ?? "Unknown subject"}</span>{isAction ? <span>Handled by {item.actor ?? "Unavailable (historical event)"}</span> : null}<span>{item.source ?? "Source unavailable"}</span><span>Event #{item.eventId}</span>{item.correlationId ? <span>Correlation {item.correlationId}</span> : null}</div></div><TimeStamp value={item.occurredAt} />{item.caseId ? <ConsoleLink href={`/reviews/${encodeURIComponent(item.caseId)}`} onNavigate={onNavigate} className="row-link" aria-label="Open related review case"><IconGlyph name="chevron-right" size={16} /></ConsoleLink> : null}</article>;
}
