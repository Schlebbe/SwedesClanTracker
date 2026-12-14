import { useEffect, useMemo } from "react";
import { AppShell } from "./components/shell/AppShell";
import { ErrorState, LoadingState } from "./components/console/Primitives";
import { ConsoleOverviewSurface } from "./surfaces/ConsoleOverviewSurface";
import { ConsoleMembersSurface } from "./surfaces/ConsoleMembersSurface";
import { ConsoleProfileSurface } from "./surfaces/ConsoleProfileSurface";
import { ConsoleReviewsQueueSurface, ConsoleReviewDetailSurface } from "./surfaces/ConsoleReviewsSurface";
import { ConsoleActivitySurface } from "./surfaces/ConsoleActivitySurface";
import { ConsoleSystemSurface } from "./surfaces/ConsoleSystemSurface";
import { ConsoleLoginSurface, ConsoleNotFoundSurface } from "./surfaces/ConsoleLoginSurface";
import { isInternalHref, useBrowserRoute, routeHref } from "./app/router";
import { AccessLostContext, useConsoleRequest } from "./app/useConsoleRequest";
import { useConsoleSession } from "./app/useConsoleSession";
import { fetchConsoleOverview } from "./data/appDataApi";
import { mapOverviewToViewModel } from "./data/viewModels/consoleViewModels";

const navItems = [
  { id: "overview", route: "overview", label: "Overview", icon: "dashboard", href: "/" },
  { id: "members", route: "members", label: "Members", icon: "members", href: "/members" },
  { id: "reviews", route: "reviews", label: "Reviews", icon: "review", href: "/reviews" },
  { id: "activity", route: "activity", label: "Activity", icon: "activity", href: "/activity" },
  { id: "system", route: "system", label: "System", icon: "readiness", href: "/system" },
];

export default function App() {
  const { route, navigate } = useBrowserRoute();
  const { session, signIn, signOut, onAccessLost } = useConsoleSession();
  const returnTo = route.name === "login" ? route.query.get("returnTo") : `${route.path}${window.location.search}`;

  useEffect(() => {
    if (session.status === "unauthenticated" && route.name !== "login") {
      navigate(routeHref("login", { returnTo }), { replace: true });
    }
    if (session.status === "authenticated" && route.name === "login") {
      const destination = isInternalHref(returnTo) && !returnTo.startsWith("/login") ? returnTo : "/";
      navigate(destination, { replace: true });
    }
  }, [navigate, returnTo, route.name, session.status]);

  function handleLogout() {
    signOut();
    navigate(routeHref("login", { returnTo: "/" }), { replace: true });
  }

  if (session.status === "loading" || (session.status === "authenticated" && route.name === "login")) {
    return <main className="boot-shell"><LoadingState label="Checking authenticated session…" /></main>;
  }
  if (session.status === "signing-out") {
    return <main className="boot-shell"><LoadingState label="Logging out…" /></main>;
  }
  if (session.status === "logout-failed") {
    return <main className="boot-shell"><ErrorState title="Could not confirm sign-out"
      error={{ message: "You may still be signed in on this device. Retry before leaving." }} onRetry={handleLogout} /></main>;
  }
  if (session.status === "error") {
    return <main className="boot-shell"><ErrorState title="Session bootstrap unavailable" error={session.error} onRetry={() => window.location.reload()} /></main>;
  }
  if (session.status === "unauthenticated") {
    return <ConsoleLoginSurface returnTo={returnTo} submitting={session.submitting} error={session.message} onSubmit={signIn} />;
  }

  return (
    <AccessLostContext.Provider value={onAccessLost}>
      <AuthenticatedConsole session={session.data} route={route} navigate={navigate} onLogout={handleLogout} />
    </AccessLostContext.Provider>
  );
}

async function loadOverview(signal) {
  const data = await fetchConsoleOverview({ signal });
  if (!data) throw new Error("The tracker returned no overview.");
  return mapOverviewToViewModel(data);
}

function AuthenticatedConsole({ session, route, navigate, onLogout }) {
  const overview = useConsoleRequest("overview", loadOverview, { poll: true });
  const content = useMemo(() => {
    if (route.name === "overview") return null;
    if (route.name === "members") return <ConsoleMembersSurface route={route} onNavigate={navigate} />;
    if (route.name === "profile") return <ConsoleProfileSurface route={route} onNavigate={navigate} />;
    if (route.name === "reviews") return <ConsoleReviewsQueueSurface route={route} onNavigate={navigate} />;
    if (route.name === "review-detail") return <ConsoleReviewDetailSurface route={route} onNavigate={navigate} />;
    if (route.name === "activity") return <ConsoleActivitySurface route={route} onNavigate={navigate} />;
    if (route.name === "system") return <ConsoleSystemSurface route={route} onNavigate={navigate} />;
    return <ConsoleNotFoundSurface onNavigate={navigate} />;
  }, [navigate, route]);

  return (
    <AppShell navItems={navItems} route={route} session={session} health={overview.data?.health}
      healthError={overview.error} onNavigate={navigate} onLogout={onLogout}>
      {route.name === "overview" ? <ConsoleOverviewSurface request={overview} onNavigate={navigate} /> : content}
    </AppShell>
  );
}
